using System;
using System.Diagnostics;
using System.IO;
using System.Management.Automation.Runspaces;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;

namespace PowerConch.DAP;

/// <summary>
/// Debugs a pwsh started by a debugged script. A debuggee sets
/// DOTNET_STARTUP_HOOKS for the processes its script starts, in a pwsh the
/// startup hook, PowerConch.DAP.StartupHook, loads this module and calls
/// Start before PowerShell runs anything. It hooks the runspaces like a
/// launched script does, listens on its own socket and tells the debug
/// adapter of the parent it waits for a debugger there. The adapter asks the
/// client to start a child session that attaches to it, the first runspace
/// waits for that session to be configured so its breakpoints are set before
/// it runs anything.
/// </summary>
internal static class SubprocessDebugger
{
    /// <summary>The launch argument the adapter gives the debuggee with the endpoint subprocesses tell they wait at.</summary>
    public const string EndpointArgument = "__subprocessEndpoint";

    /// <summary>The environment variable a subprocess gets that endpoint from.</summary>
    public const string EndpointVariable = "POWERCONCH_DAP_SUBPROCESS";

    private const string StartupHooksVariable = "DOTNET_STARTUP_HOOKS";

    // shortcut: a fixed wait for the client to attach, make it configurable if a slow client needs longer.
    private static readonly TimeSpan s_attachTimeout = TimeSpan.FromSeconds(30);

    private static readonly AttachTarget s_target = new();

    /// <summary>
    /// Whether this process was started by a debugged script, its parent set
    /// the startup hook for it. It shares the terminal with the parent and
    /// never shows the stop prompt however it was started.
    /// </summary>
    public static bool IsSubprocess { get; private set; }

    /// <summary>
    /// Sets the environment the processes the debugged script starts get so a
    /// pwsh among them is debugged, disposing it restores what it was.
    /// </summary>
    public static IDisposable EnableForChildren(string endpoint, string? terminal)
    {
        string hook = Path.Combine(
            Path.GetDirectoryName(typeof(SubprocessDebugger).Assembly.Location)!,
            "PowerConch.DAP.StartupHook.dll");
        string? oldHooks = Environment.GetEnvironmentVariable(StartupHooksVariable);
        string? oldEndpoint = Environment.GetEnvironmentVariable(EndpointVariable);
        string? oldTerminal = Environment.GetEnvironmentVariable(NoPromptBanner.TerminalVariable);

        Environment.SetEnvironmentVariable(
            StartupHooksVariable,
            string.IsNullOrEmpty(oldHooks) ? hook : $"{oldHooks}{Path.PathSeparator}{hook}");
        Environment.SetEnvironmentVariable(EndpointVariable, endpoint);
        // A subprocess whose stdout is not the terminal, like a job's, writes its banner to the terminal instead when
        // it is this one.
        Environment.SetEnvironmentVariable(NoPromptBanner.TerminalVariable, terminal);
        return new Restore(() =>
        {
            Environment.SetEnvironmentVariable(NoPromptBanner.TerminalVariable, oldTerminal);
            Environment.SetEnvironmentVariable(StartupHooksVariable, oldHooks);
            Environment.SetEnvironmentVariable(EndpointVariable, oldEndpoint);
        });
    }

    /// <summary>Called by the startup hook with the endpoint of the parent's debug adapter.</summary>
    public static void Start(string parentEndpoint)
    {
        IsSubprocess = true;

        string dir = DapSocket.CreatePrivateDirectory();
        string socketPath = Path.Combine(dir, "dap.sock");
        Socket? listener = null;
        try
        {
            listener = DapSocket.Listen(new UnixDomainSocketEndPoint(socketPath));
            if (RunspaceOpenHook.Install(OnRunspaceOpened) is not null)
            {
                throw new InvalidOperationException("The runspace hook failed");
            }

            using (CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5)))
            using (Stream stream = DapSocket.GetStream(DapSocket.Connect(DapSocket.Parse(parentEndpoint), timeout.Token)))
            {
                JsonObject info = new()
                {
                    ["processId"] = Environment.ProcessId,
                    ["endpoint"] = DapSocket.UnixPrefix + socketPath,
                };
                stream.Write(Encoding.UTF8.GetBytes(info.ToJsonString() + "\n"));
            }
        }
        catch (Exception)
        {
            // Without a debugger the process runs like it would have.
            Stop(listener, dir);
            return;
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) => s_target.Session?.ProcessExited(Environment.ExitCode);
        Thread serve = new(() => Serve(listener, dir))
        {
            IsBackground = true,
            Name = "PowerConch subprocess debugger",
        };
        serve.Start();
    }

    private static void Serve(Socket listener, string dir)
    {
        try
        {
            Socket socket;
            using (CancellationTokenSource timeout = new(s_attachTimeout))
            {
                socket = listener.AcceptAsync(timeout.Token).AsTask().GetAwaiter().GetResult();
            }
            listener.Dispose();

            using Stream stream = DapSocket.GetStream(socket);
            DapSession session = new(stream, Environment.CurrentDirectory) { AttachTarget = s_target };
            session.Run();
        }
        catch (Exception e)
        {
            Trace.WriteLine($"PowerConch subprocess debugger ended: {e.Message}");
        }
        finally
        {
            Stop(listener, dir);
        }
    }

    private static void Stop(Socket? listener, string dir)
    {
        s_target.Configured.Set();
        RunspaceOpenHook.Uninstall();
        listener?.Dispose();
        DapSocket.DeleteDirectory(dir);
    }

    private static void OnRunspaceOpened(Runspace runspace)
    {
        s_target.Add(runspace);

        // The first runspace, the one pwsh runs its script in, waits for the debugger. The rest go straight through.
        s_target.Configured.Wait(s_attachTimeout);
    }

    private sealed class Restore : IDisposable
    {
        private Action? _restore;

        public Restore(Action restore)
        {
            _restore = restore;
        }

        public void Dispose()
        {
            _restore?.Invoke();
            _restore = null;
        }
    }
}
