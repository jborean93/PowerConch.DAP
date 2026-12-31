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
/// after the other until the process exits. There is only one per process as
/// it follows every runspace the process opens.
/// </summary>
internal sealed class AttachListener
{
    private static readonly object s_lock = new();
    private static AttachListener? s_current;

    private readonly Socket _socket;
    private readonly string _cwd;
    private readonly Thread _thread;
    private volatile Stream? _client;

    private AttachListener(Socket socket, string cwd)
    {
        _socket = socket;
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
    /// Listens on the endpoint for clients to debug the runspace and the ones
    /// opened from now on. Returns the current listener when it already
    /// listens there, so a script that starts one can run again.
    /// </summary>
    public static AttachListener Start(EndPoint endpoint, Runspace runspace, string cwd)
    {
        lock (s_lock)
        {
            if (s_current is null)
            {
                if (RunspaceOpenHook.IsInstalled)
                {
                    throw new InvalidOperationException("This PowerShell process is already being debugged");
                }
                AttachListener listener = new(DapSocket.Listen(endpoint), cwd);
                listener.HookError = RunspaceOpenHook.Install(listener.Target.Add);
                AppDomain.CurrentDomain.ProcessExit += listener.OnProcessExit;
                listener._thread.Start();
                s_current = listener;
            }
            else if (!s_current.IsListeningOn(endpoint))
            {
                throw new InvalidOperationException($"This PowerShell process already listens on {s_current.EndPoint}");
            }
            s_current.Target.Add(runspace);
            return s_current;
        }
    }

    /// <summary>Ends the listener and its session, a launched script is debugged by the session that launched it.</summary>
    public static void Stop()
    {
        lock (s_lock)
        {
            if (s_current is not AttachListener listener)
            {
                return;
            }
            s_current = null;
            AppDomain.CurrentDomain.ProcessExit -= listener.OnProcessExit;
            listener._socket.Dispose();
            listener._client?.Dispose();
            listener._thread.Join(TimeSpan.FromSeconds(5));
            RunspaceOpenHook.Uninstall();
        }
    }

    private bool IsListeningOn(EndPoint endpoint)
        => endpoint.ToString() == EndPoint.ToString()
            || (endpoint is IPEndPoint { Port: 0 } any && EndPoint is IPEndPoint current && any.Address.Equals(current.Address));

    private void Serve()
    {
        while (true)
        {
            Socket socket;
            try
            {
                // Not Accept, on macOS disposing a Unix domain socket does not end one that is blocked and waits for it.
                socket = _socket.AcceptAsync().GetAwaiter().GetResult();
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException)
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
                _client = null;
                Target.Configured.Reset();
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
