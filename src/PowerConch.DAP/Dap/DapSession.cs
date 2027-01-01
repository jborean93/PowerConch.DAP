using System;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PowerConch.DAP;

/// <summary>
/// A DAP session with a single client. Requests are read on a background
/// thread, work that must run on the pipeline thread of the runspace that
/// called Run, like the launched script, is queued to it.
/// </summary>
internal sealed partial class DapSession
{
    // The thread of the runspace the launched script runs in, the runspaces it opens get the next ids.
    private const int ThreadId = 1;

    // How long a process that is exiting waits for the client to disconnect.
    private static readonly TimeSpan s_exitTimeout = TimeSpan.FromSeconds(2);

    private readonly Stream _connection;
    private readonly DapStream _stream;
    private readonly string _defaultCwd;
    private readonly BlockingCollection<Action> _pipelineWork = [];
    private readonly object _stateLock = new();
    private readonly ManualResetEventSlim _scriptDone = new();
    // Set once the client disconnected and has its response.
    private readonly ManualResetEventSlim _clientDone = new();
    private LaunchInfo? _launch;
    private PowerShell? _ps;
    // Also read by the debugger stop handler under its own lock.
    private volatile bool _stopping;

    /// <summary>
    /// The launch arguments. InHostRunspace, the default, runs the script in the
    /// runspace and host of the caller, otherwise it runs in a new runspace whose host
    /// sends its output to the client as output events. DotSource runs it in
    /// the caller's scope so its variables and functions are left once it ends.
    /// </summary>
    private sealed record LaunchInfo(
        string Script,
        string[] Args,
        string Cwd,
        bool InHostRunspace,
        bool DotSource,
        bool LoadProfile,
        string? SubprocessEndpoint);

    /// <summary>
    /// What the client attaches to, the session then cannot launch a script.
    /// Null for a session that launches one.
    /// </summary>
    internal AttachTarget? AttachTarget { get; init; }

    public DapSession(Stream stream, string defaultCwd)
    {
        _connection = stream;
        _stream = new DapStream(stream);
        _defaultCwd = defaultCwd;
    }

    /// <summary>
    /// Serves the client until it disconnects, must be called on the pipeline
    /// thread of the runspace a script launched in the host runspace runs in.
    /// </summary>
    public void Run()
    {
        Task reader = Task.Run(ReadRequests);
        foreach (Action work in _pipelineWork.GetConsumingEnumerable())
        {
            work();
        }
        reader.GetAwaiter().GetResult();
    }

    private void ReadRequests()
    {
        try
        {
            while (_stream.Read() is JsonObject message)
            {
                if ((string?)message["type"] == "request" && !HandleRequest(message))
                {
                    return;
                }
            }
        }
        finally
        {
            _clientDone.Set();
            // However the client went away the script is stopped, an attached process is left running.
            if (_attached)
            {
                DetachProcess();
            }
            else
            {
                StopScript();
            }
            _pipelineWork.CompleteAdding();
        }
    }

    /// <summary>Handles a request, returns false once the client disconnected.</summary>
    private bool HandleRequest(JsonObject request)
    {
        string command = (string?)request["command"] ?? "";
        JsonObject args = request["arguments"] as JsonObject ?? [];
        try
        {
            switch (command)
            {
                case "initialize":
                    _clientId = (string?)args["clientID"];
                    Respond(request, Capabilities());
                    SendEvent("initialized");
                    break;

                case "launch":
                    if (AttachTarget is not null)
                    {
                        throw new InvalidOperationException("This PowerShell process can only be attached to, use the attach request");
                    }
                    SetInjectScriptBlockSource(args, "launch");
                    _launch = ParseLaunch(args);
                    Respond(request);
                    break;

                case "attach":
                    if (AttachTarget is null)
                    {
                        throw new InvalidOperationException("This PowerShell process can only launch a script, use Start-ConchDebugSession in the one to attach to");
                    }
                    SetInjectScriptBlockSource(args, "attach");
                    _terminalPrompt = args.GetBool("attach", "terminalPrompt", defaultValue: false);
                    AttachProcess(AttachTarget, (string?)args[DapContract.SubprocessEndpointArgument]);
                    Respond(request);
                    break;

                case "setBreakpoints":
                    Respond(request, new JsonObject { ["breakpoints"] = SetBreakpoints(args) });
                    break;

                case "setExceptionBreakpoints":
                    Respond(request);
                    break;

                case "configurationDone":
                    if (_attached)
                    {
                        Respond(request);
                        AttachTarget?.Configured.Set();
                        break;
                    }
                    if (_launch is not null)
                    {
                        LaunchInfo launch = _launch;
                        _pipelineWork.Add(() => RunScript(launch));
                    }
                    Respond(request);
                    break;

                case "threads":
                    Threads(request);
                    break;

                case "continue":
                    Resume(request, args, DebuggerResumeAction.Continue, "pause");
                    break;

                case "next":
                    Resume(request, args, DebuggerResumeAction.StepOver, "step");
                    break;

                case "stepIn":
                    Resume(request, args, DebuggerResumeAction.StepInto, "step");
                    break;

                case "stepOut":
                    Resume(request, args, DebuggerResumeAction.StepOut, "step");
                    break;

                case "pause":
                    Pause(request, args);
                    break;

                case "stackTrace":
                    StackTrace(request, args);
                    break;

                case "scopes":
                    Scopes(request, args);
                    break;

                case "variables":
                    Variables(request, args);
                    break;

                case "evaluate":
                    Evaluate(request, args);
                    break;

                case "disconnect":
                    // An attached process keeps running, the session detaches once this returns.
                    if (_attached)
                    {
                        // While the client still types the key that ends it.
                        EndPromptRead();
                    }
                    else
                    {
                        StopScript();
                    }
                    Respond(request);
                    return false;

                default:
                    Respond(request, error: $"Unsupported command '{command}'");
                    break;
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            Respond(request, error: e.Message);
        }

        return true;
    }

    /// <summary>The initialize response body, the adapter answers with it before this session starts.</summary>
    /// <summary>What this module supports, the adapter sends it to the client in a capabilities event.</summary>
    private static JsonObject Capabilities() => new()
    {
        ["supportsConfigurationDoneRequest"] = true,
        ["supportsEvaluateForHovers"] = true,
    };

    private LaunchInfo ParseLaunch(JsonObject args)
    {
        string cwd = Path.GetFullPath((string?)args["cwd"] ?? _defaultCwd, _defaultCwd);
        if (!Directory.Exists(cwd))
        {
            throw new ArgumentException($"The launch cwd '{cwd}' does not exist");
        }
        string script = (string?)args["script"]
            ?? throw new ArgumentException("The launch request needs the 'script' to run");
        script = Path.GetFullPath(script, cwd);
        if (!File.Exists(script))
        {
            throw new ArgumentException($"The launch script '{script}' does not exist");
        }

        string[] scriptArgs = [.. (args["args"] as JsonArray ?? []).Select(a => a?.ToString() ?? "")];

        // The names VSCode uses, the terminals are the console of the host the server runs in.
        bool inHostRunspace = (string?)args["console"] switch
        {
            null or "integratedTerminal" or "externalTerminal" => true,
            "internalConsole" => false,
            string other => throw new ArgumentException(
                $"The launch console '{other}' is not supported, use internalConsole, integratedTerminal or externalTerminal"),
        };

        bool dotSource = args.GetBool("launch", "dotSource", defaultValue: true);
        bool loadProfile = args.GetBool("launch", "loadProfile", defaultValue: true);

        // Set by the adapter unless subprocesses are not debugged.
        string? subprocessEndpoint = (string?)args[DapContract.SubprocessEndpointArgument];

        return new LaunchInfo(script, scriptArgs, cwd, inHostRunspace, dotSource, loadProfile, subprocessEndpoint);
    }

    private void RunScript(LaunchInfo launch)
    {
        int exitCode = 1;
        Runspace? runspace = null;
        Debugger? debugger = null;
        try
        {
            PowerShell ps;
            if (launch.InHostRunspace)
            {
                ps = PowerShell.Create(RunspaceMode.CurrentRunspace);
                debugger = Runspace.DefaultRunspace.Debugger;
            }
            else
            {
                runspace = RunspaceFactory.CreateRunspace(new DapHost(SendOutput), InitialSessionState.CreateDefault2());
                runspace.Open();
                if (launch.LoadProfile)
                {
                    LoadProfile(runspace);
                }
                ps = PowerShell.Create(runspace);
                debugger = runspace.Debugger;
            }
            AttachDebugger(debugger, (runspace ?? Runspace.DefaultRunspace).Id, launch.Script, launch.SubprocessEndpoint, launch.InHostRunspace);

            using (ps)
            {
                // Separate statements so the errors of the script keep its position, not the one of a wrapper.
                ps.AddCommand("Set-Location").AddParameter("LiteralPath", launch.Cwd)
                    .AddStatement().AddScript("$global:LASTEXITCODE = 0")
                    .AddStatement().AddCommand(launch.Script, useLocalScope: !launch.DotSource);
                foreach (string arg in launch.Args)
                {
                    ps.AddArgument(arg);
                }
                // Errors go through Out-Default so the host shows them like the console would.
                ps.Commands.Commands[^1].MergeMyResults(PipelineResultTypes.Error, PipelineResultTypes.Output);
                ps.AddCommand("Out-Default")
                    .AddStatement().AddScript("[int]$global:LASTEXITCODE");

                lock (_stateLock)
                {
                    if (_stopping)
                    {
                        return;
                    }
                    // shortcut: a stop between here and Invoke is missed, nested pipelines cannot BeginInvoke, revisit with the debugger loop.
                    _ps = ps;
                }

                try
                {
                    Collection<int> result = ps.Invoke<int>();
                    exitCode = result.Count > 0 ? result[^1] : 1;

                    // A terminating error only ends its statement, it is written here as the script's
                    // own errors were merged into its output.
                    foreach (ErrorRecord error in ps.Streams.Error)
                    {
                        WriteError(runspace, error);
                        exitCode = 1;
                    }
                }
                catch (PipelineStoppedException)
                {
                }
                finally
                {
                    lock (_stateLock)
                    {
                        _ps = null;
                    }
                }
            }
        }
        catch (Exception e)
        {
            SendOutput("stderr", $"Failed to run '{launch.Script}': {e.Message}\n");
        }
        finally
        {
            if (debugger is not null)
            {
                DetachDebugger();
            }
            runspace?.Dispose();
            SendEvent("exited", new JsonObject { ["exitCode"] = exitCode });
            SendEvent("terminated");
            _scriptDone.Set();
        }
    }

    /// <summary>
    /// Runs the profile scripts of the calling runspace's host in the new one, before it is debugged like the
    /// profile of a terminal's pwsh. Only a host like the console sets $PROFILE, without it there is nothing to run.
    /// </summary>
    private void LoadProfile(Runspace runspace)
    {
        PSObject? profile;
        using (PowerShell current = PowerShell.Create(RunspaceMode.CurrentRunspace))
        {
            profile = current.AddScript("$global:PROFILE").Invoke().FirstOrDefault();
        }
        if (profile is null)
        {
            return;
        }
        runspace.SessionStateProxy.SetVariable("PROFILE", profile);

        // The order the console loads them in.
        foreach (string name in new[] { "AllUsersAllHosts", "AllUsersCurrentHost", "CurrentUserAllHosts", "CurrentUserCurrentHost" })
        {
            if (profile.Properties[name]?.Value is not string path || !File.Exists(path))
            {
                continue;
            }

            using PowerShell ps = PowerShell.Create(runspace);
            ps.AddCommand(path, useLocalScope: false);
            ps.Commands.Commands[0].MergeMyResults(PipelineResultTypes.Error, PipelineResultTypes.Output);
            ps.AddCommand("Out-Default");
            lock (_stateLock)
            {
                if (_stopping)
                {
                    return;
                }
                _ps = ps;
            }

            try
            {
                ps.Invoke();
            }
            catch (PipelineStoppedException)
            {
            }
            catch (RuntimeException e)
            {
                // Like the console a profile that fails does not stop the script.
                WriteError(runspace, e.ErrorRecord);
            }
            finally
            {
                lock (_stateLock)
                {
                    _ps = null;
                }
            }
        }
    }

    // Formatted like the console shows an uncaught error and written to the host as an error, Out-Default would
    // write the record as output and Write-Error -ErrorRecord loses its position.
    private static void WriteError(Runspace? runspace, ErrorRecord error)
    {
        using PowerShell ps = runspace is null ? PowerShell.Create(RunspaceMode.CurrentRunspace) : PowerShell.Create(runspace);
        ps.AddScript("param ($ErrorRecord) $Host.UI.WriteErrorLine(($ErrorRecord | Out-String).TrimEnd())")
            .AddArgument(error)
            .Invoke();
    }

    private void StopScript()
    {
        PowerShell? ps;
        lock (_stateLock)
        {
            _stopping = true;
            ps = _ps;
        }
        // A script stopped at a breakpoint is blocked in the stop handler until released.
        ReleaseStop();
        if (ps is not null)
        {
            // Waits for RunScript so its terminated event is sent before the disconnect response.
            // shortcut: a script stuck in a call PowerShell cannot stop is abandoned after 5s, revisit with attach/terminate support.
            ps.BeginStop(null, null);
            _scriptDone.Wait(TimeSpan.FromSeconds(5));
        }
    }

    private void Respond(JsonObject request, JsonObject? body = null, string? error = null)
    {
        JsonObject response = new()
        {
            ["type"] = "response",
            ["request_seq"] = request["seq"]?.GetValue<int>() ?? 0,
            ["success"] = error is null,
            ["command"] = (string?)request["command"],
        };
        if (error is not null)
        {
            response["message"] = error;
        }
        if (body is not null)
        {
            response["body"] = body;
        }
        _stream.Write(response);
    }

    private void SendOutput(string category, string output)
        => SendEvent("output", new JsonObject { ["category"] = category, ["output"] = output });

    private void SendEvent(string name, JsonObject? body = null)
    {
        JsonObject message = new()
        {
            ["type"] = "event",
            ["event"] = name,
        };
        if (body is not null)
        {
            message["body"] = body;
        }

        try
        {
            _stream.Write(message);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The client is gone, the script still runs to the end or until stopped.
        }
    }
}
