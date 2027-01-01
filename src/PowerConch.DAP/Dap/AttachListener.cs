using System;
using System.Diagnostics;
using System.IO;
using System.Management.Automation.Runspaces;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace PowerConch.DAP;

/// <summary>
/// Listens in the background for clients that attach to this process, one
/// after the other until the process exits, or for only one client when it was
/// started from another process. There is only one per process as it follows
/// every runspace of the process.
/// </summary>
internal sealed class AttachListener
{
    private static readonly object s_lock = new();
    private static AttachListener? s_current;

    // How long one for a single client waits for it, it was started for a client that is about to connect.
    private static readonly TimeSpan s_onceTimeout = TimeSpan.FromSeconds(30);

    // How long to wait for the client before to be gone, it can attach again as soon as it has its disconnect response.
    private static readonly TimeSpan s_endTimeout = TimeSpan.FromSeconds(2);

    private readonly Socket _socket;
    private readonly bool _once;
    private readonly string _cwd;
    private readonly Thread _thread;
    private volatile Stream? _client;
    // Set once a listener for a single client had it.
    private volatile bool _served;

    private AttachListener(Socket socket, string cwd, bool once)
    {
        _socket = socket;
        _once = once;
        _cwd = cwd;
        EndPoint = socket.LocalEndPoint!;
        _thread = new Thread(Serve)
        {
            IsBackground = true,
            Name = "PowerConch attach listener",
        };
    }

    public EndPoint EndPoint { get; }

    public AttachTarget Target { get; } = new();

    /// <summary>Why the runspaces opened from now on cannot be debugged, null when they can.</summary>
    public string? HookError { get; private set; }

    /// <summary>
    /// Listens on the endpoint for clients to debug the runspaces of this
    /// process, those already open and the ones opened from now on. Returns the current listener when it already
    /// listens there, so a script that starts one can run again.
    /// </summary>
    public static AttachListener Start(EndPoint endpoint, Runspace runspace, string cwd)
    {
        lock (s_lock)
        {
            if (s_current is null)
            {
                StartNew(endpoint, cwd, once: false);
            }
            else if (!s_current.IsListeningOn(endpoint))
            {
                throw new InvalidOperationException($"This PowerShell process already listens on {s_current.EndPoint}");
            }
            s_current!.Target.Add(runspace);
            return s_current;
        }
    }

    /// <summary>
    /// Listens on the endpoint for a single client, or returns the listener
    /// this process already has when no client is attached to it.
    /// </summary>
    public static AttachListener StartOnce(EndPoint endpoint, string cwd)
    {
        Stopwatch waited = Stopwatch.StartNew();
        while (true)
        {
            lock (s_lock)
            {
                if (s_current is null)
                {
                    return StartNew(endpoint, cwd, once: true);
                }
                // One for a single client that had it is about to end.
                if (s_current._client is null && !s_current._served)
                {
                    return s_current;
                }
            }
            if (waited.Elapsed > s_endTimeout)
            {
                throw new InvalidOperationException("This PowerShell process is already being debugged");
            }
            Thread.Sleep(20);
        }
    }

    // Must be called with s_lock.
    private static AttachListener StartNew(EndPoint endpoint, string cwd, bool once)
    {
        if (RunspaceOpenHook.IsInstalled)
        {
            throw new InvalidOperationException("This PowerShell process is already being debugged");
        }
        AttachListener listener = new(DapSocket.Listen(endpoint), cwd, once);
        listener.HookError = RunspaceOpenHook.Install(listener.Target.Add);
        foreach (Runspace opened in RunspaceOpenHook.GetOpened())
        {
            listener.Target.Add(opened);
        }
        AppDomain.CurrentDomain.ProcessExit += listener.OnProcessExit;
        listener._thread.Start();
        s_current = listener;
        return listener;
    }

    /// <summary>Ends the listener and its session, a launched script is debugged by the session that launched it.</summary>
    public static void Stop()
    {
        AttachListener? listener;
        lock (s_lock)
        {
            listener = s_current;
            listener?.End();
        }
        // Not with the lock, the thread takes it when it ends by itself.
        listener?._client?.Dispose();
        listener?._thread.Join(TimeSpan.FromSeconds(5));
    }

    // Must be called with s_lock.
    private void End()
    {
        s_current = null;
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        _socket.Dispose();
        RunspaceOpenHook.Uninstall();
    }

    private bool IsListeningOn(EndPoint endpoint)
        => endpoint.ToString() == EndPoint.ToString()
            || (endpoint is IPEndPoint { Port: 0 } any && EndPoint is IPEndPoint current && any.Address.Equals(current.Address));

    private void Serve()
    {
        try
        {
            ServeClients();
        }
        finally
        {
            lock (s_lock)
            {
                if (s_current == this)
                {
                    End();
                }
            }
        }
    }

    private void ServeClients()
    {
        using CancellationTokenSource timeout = new();
        if (_once)
        {
            timeout.CancelAfter(s_onceTimeout);
        }
        while (true)
        {
            Socket socket;
            try
            {
                // Not Accept, on macOS disposing a Unix domain socket does not end one that is blocked and waits for it.
                socket = _socket.AcceptAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or OperationCanceledException)
            {
                return;
            }

            try
            {
                using Stream stream = DapSocket.GetStream(socket);
                _client = stream;
                new DapSession(stream, _cwd) { AttachTarget = Target }.Run();
            }
            catch (Exception e)
            {
                // A client that went away or did not speak DAP, the next one can still attach.
                Trace.WriteLine($"PowerConch attach session ended: {e.Message}");
            }
            finally
            {
                _served = _once;
                _client = null;
                Target.Configured.Reset();
            }
            if (_once)
            {
                return;
            }
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        Target.Session?.ProcessExited(Environment.ExitCode);
        // Also deletes the file of a Unix domain socket.
        _socket.Dispose();
    }
}
