using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Host;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Text.Json.Nodes;
using System.Threading;

namespace PowerConch.DAP;

/// <summary>
/// The breakpoints and stepping of a session. Each runspace being debugged is
/// a DAP thread, thread 1 is the one the launched script runs in and the
/// runspaces it opens while it runs are added as they open. Breakpoints are
/// kept per file and set on the debugger of every thread. A stop blocks the
/// runspace's thread in OnDebuggerStop which runs the work the request
/// thread queues to it, like getting the call stack, until one returns how
/// to resume.
/// </summary>
internal sealed partial class DapSession
{
    // shortcut: the host's own handlers, like ConsoleHost's [DBG] prompt, are taken off the event through its private
    // backing field while a script runs, replace once PowerShell has a public way to own the stops of a runspace.
    private static readonly FieldInfo? s_debuggerStopField = typeof(Debugger).GetField(
        "DebuggerStop",
        BindingFlags.NonPublic | BindingFlags.Instance);

    // See GetEngineDebugger.
    private static readonly PropertyInfo? s_executionContextProperty = typeof(Runspace).GetProperty(
        "GetExecutionContext",
        BindingFlags.NonPublic | BindingFlags.Instance);

    private static readonly StringComparer s_pathComparer = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    // A frame id is (ordinal - 1) * FramesPerThread + its index, the ordinal counts the threads of the session so the
    // launched script's frames start at 0.
    private const int FramesPerThread = 100000;

    // Long values, like a big array, are cut so a variables response stays small.
    private const int MaxValueLength = 4096;

    /// <summary>
    /// A runspace being debugged. Its DAP thread id is the runspace's Id,
    /// what [Runspace]::DefaultRunspace.Id, Get-Runspace and Debug-Runspace
    /// show, unique in its process like a thread id is in the session.
    /// </summary>
    private sealed class DebugThread
    {
        public DebugThread(int id, int ordinal, string name, Debugger debugger, Runspace? runspace, bool isMain)
        {
            Id = id;
            Ordinal = ordinal;
            Name = name;
            Debugger = debugger;
            Runspace = runspace;
            IsMain = isMain;
        }

        public int Id { get; }
        /// <summary>1 for the first thread of the session, counting up, its frame ids come from it.</summary>
        public int Ordinal { get; }
        public string Name { get; }
        public Debugger Debugger { get; }
        /// <summary>Null for the launched script's runspace, its lifetime is the session's.</summary>
        public Runspace? Runspace { get; }
        /// <summary>The launched script's runspace, its frames are cut to the script's.</summary>
        public bool IsMain { get; }
        /// <summary>The console's runspace, what is typed at the prompt of a stop runs with its host.</summary>
        public bool IsConsole { get; set; }

        public EventHandler<DebuggerStopEventArgs>? StopHandler { get; set; }
        public EventHandler<RunspaceStateEventArgs>? StateHandler { get; set; }
        public EventHandler<RunspaceAvailabilityEventArgs>? BusyHandler { get; set; }
        public Delegate? HostHandlers { get; set; }
        // The runspace's $Host and its DebuggerEnabled before the first stop turned it off, set with _debugLock.
        public PSHost? Host { get; set; }
        public bool HostDebuggerEnabled { get; set; }
        // The debugger that wraps Debugger once the runspace is a remoting server, like a job's, and its DebugMode
        // before RemoteScript was taken off, set with _debugLock.
        public Debugger? ServerDebugger { get; set; }
        public DebugModes ServerDebugMode { get; set; }
        public Dictionary<string, List<Breakpoint>> Breakpoints { get; } = new(s_pathComparer);

        // Set with _debugLock.
        public BlockingCollection<Func<DebuggerResumeAction?>>? Stop { get; set; }
        public string NextStopReason { get; set; } = "pause";
        public int StopCount { get; set; }
        // Cancelled once the thread resumes from its stop, the work queued for the prompt then does not run.
        public CancellationTokenSource? StopEnded { get; set; }

        // Only used on the stopped runspace's thread, valid until it resumes like the client expects.
        public List<CallStackFrame> Frames { get; set; } = [];
    }

    private readonly object _debugLock = new();
    private readonly Dictionary<string, int[]> _breakpointLines = new(s_pathComparer);
    private readonly Dictionary<int, DebugThread> _threads = [];
    private readonly Dictionary<int, (DebugThread Thread, int Frame, int StopCount)> _variableRefs = [];
    private int _nextOrdinal = 2;
    private int _nextVariableRef;
    private string? _scriptPath;
    private bool _debugging;
    // Attached to this process rather than launched a script, see AttachTarget.
    private bool _attached;
    // The terminalPrompt attach argument, the client can type the key that ends the prompt, see SendKeyPressEvent.
    private bool _terminalPrompt;
    private IDisposable? _subprocessEnvironment;
    // The clientID of the initialize request, the client the session talks to.
    private string? _clientId;
    // The launched script and the files with breakpoints, a block run from its text is looked up in them, see
    // ScriptTextSource.
    private readonly Dictionary<string, Ast> _sources = new(s_pathComparer);
    private Dictionary<string, List<ScriptTextSource.Block>>? _sourceBlocks;
    // The texts of more than one block with a breakpoint a warning was written for, see WarnSameText.
    private readonly HashSet<string> _sameTextWarned = new(StringComparer.Ordinal);
    // The injectScriptBlockSource launch or attach argument, false runs every block from its text like without the debugger.
    private bool _injectScriptBlockSource = true;

    /// <summary>Validates the breakpoints of a setBreakpoints request and sets them on the running threads.</summary>
    private JsonArray SetBreakpoints(JsonObject args)
    {
        string? path = (string?)args["source"]?["path"];
        JsonArray requested = args["breakpoints"] as JsonArray ?? [];
        Ast? ast = null;
        string? error = null;
        if (path is null)
        {
            error = "Breakpoints need a source with a path";
        }
        else
        {
            path = Path.GetFullPath(path);
            if (File.Exists(path))
            {
                ast = Parser.ParseFile(path, out _, out _);
            }
            else
            {
                error = $"The source '{path}' does not exist";
            }
        }

        JsonArray result = [];
        List<int> lines = [];
        foreach (JsonNode? breakpoint in requested)
        {
            int line = breakpoint?["line"]?.GetValue<int>() ?? 0;
            int? statementLine = ast is null ? null : FindStatementLine(ast, line);
            if (statementLine is int actual)
            {
                lines.Add(actual);
                result.Add(new JsonObject
                {
                    ["verified"] = true,
                    ["line"] = actual,
                    ["source"] = new JsonObject { ["path"] = path },
                });
            }
            else
            {
                result.Add(new JsonObject
                {
                    ["verified"] = false,
                    ["line"] = line,
                    ["message"] = error ?? "There is no statement on or after this line",
                });
            }
        }

        if (path is not null)
        {
            lock (_debugLock)
            {
                if (ast is not null)
                {
                    _sources[path] = ast;
                    _sourceBlocks = null;
                }
                _breakpointLines[path] = [.. lines.Distinct()];
                foreach (DebugThread thread in _threads.Values)
                {
                    // shortcut: set from the request thread while the script runs, the debugger's breakpoint tables
                    // are concurrent but queue it to the runspace's thread if that ever misbehaves.
                    ApplyBreakpoints(thread, path);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The first line on or after line that starts a statement, PowerShell
    /// only stops on a line breakpoint at the start of one.
    /// </summary>
    internal static int? FindStatementLine(Ast ast, int line)
    {
        int? found = null;
        foreach (Ast statement in ast.FindAll(
            a => a is StatementAst and not UsingStatementAst and not TypeDefinitionAst,
            searchNestedScriptBlocks: true))
        {
            int start = statement.Extent.StartLineNumber;
            if (start >= line && (found is null || start < found))
            {
                found = start;
            }
        }
        return found;
    }

    /// <summary>Called on the script's thread before it runs, it is thread 1.</summary>
    private void AttachDebugger(Debugger debugger, int runspaceId, string scriptPath, string? subprocessEndpoint, bool inHostRunspace)
    {
        if (inHostRunspace)
        {
            CaptureConsoleHost();
        }
        DebugThread main = new(runspaceId, ordinal: 1, "Main", debugger, runspace: null, isMain: true) { IsConsole = true };
        lock (_debugLock)
        {
            _scriptPath = scriptPath;
            _debugging = true;
            _threads[main.Id] = main;
        }
        if (File.Exists(scriptPath))
        {
            Ast script = Parser.ParseFile(scriptPath, out _, out _);
            lock (_debugLock)
            {
                _sources.TryAdd(scriptPath, script);
                _sourceBlocks = null;
            }
        }
        AttachThread(main);
        WarnIfHostStopsNotOwned();

        // The runspaces the script opens from now are debugged too, the script's own one is already open.
        if (RunspaceOpenHook.Install(OnRunspaceOpened) is string error)
        {
            SendOutput("console", $"PowerConch: the runspaces the script opens cannot be debugged: {error}\n");
        }
        WarnIfNoScriptTextSource();

        // The pwsh processes the script starts are debugged as child sessions.
        if (subprocessEndpoint is not null)
        {
            _subprocessEnvironment = SubprocessDebugger.EnableForChildren(
                subprocessEndpoint,
                terminal: _consoleHost is not null && StopPrompt.IsTerminal ? NoPromptBanner.GetTerminalId() : null);
        }
    }

    /// <summary>Starts debugging the runspaces of this process, the first runspace opened has the first frame ids.</summary>
    private void AttachProcess(AttachTarget target, string? subprocessEndpoint)
    {
        lock (_debugLock)
        {
            _debugging = true;
            _attached = true;
            _nextOrdinal = 1;
        }
        WarnIfHostStopsNotOwned();
        WarnIfNoScriptTextSource();
        target.Attach(this);

        // The pwsh processes started from now are debugged as child sessions until this one detaches. They do not get
        // the terminal, a job's banner could be written over the line being typed at the console's prompt.
        if (subprocessEndpoint is not null)
        {
            _subprocessEnvironment = SubprocessDebugger.EnableForChildren(subprocessEndpoint, terminal: null);
        }
    }

    // Without the field the host's own stop handlers, other than ConsoleHost's, run too.
    private void WarnIfHostStopsNotOwned()
    {
        if (s_debuggerStopField is null)
        {
            SendOutput("console", "PowerConch: the host's handling of debugger stops cannot be turned off: Debugger.DebuggerStop has no backing field in this PowerShell version\n");
        }
    }

    /// <summary>Reads the injectScriptBlockSource argument of a launch or attach request.</summary>
    private void SetInjectScriptBlockSource(JsonObject args, string command)
    {
        bool value = args.GetBool(command, "injectScriptBlockSource", defaultValue: true);
        lock (_debugLock)
        {
            _injectScriptBlockSource = value;
            _sourceBlocks = null;
        }
    }

    private void WarnIfNoScriptTextSource()
    {
        bool inject;
        lock (_debugLock)
        {
            inject = _injectScriptBlockSource;
        }
        if (inject && ScriptTextSource.Unavailable is string error)
        {
            SendOutput("console", $"PowerConch: script blocks run from their text, like ForEach-Object -Parallel, cannot be debugged in their file: {error}\n");
        }
    }

    /// <summary>Stops debugging the runspaces of this process, a stopped one carries on.</summary>
    private void DetachProcess()
    {
        AttachTarget?.Detach(this);
        ReleaseStop();
        DetachDebugger(uninstallHooks: false);
    }

    /// <summary>
    /// Tells the client this process is exiting and gives it a moment to
    /// disconnect. The connection is closed here as Windows resets one that is
    /// still open when the process ends, the client then loses the events it
    /// has not read yet.
    /// </summary>
    internal void ProcessExited(int exitCode)
    {
        SendEvent("exited", new JsonObject { ["exitCode"] = exitCode });
        SendEvent("terminated");
        _clientDone.Wait(s_exitTimeout);
        _connection.Dispose();
    }

    /// <summary>Called on the script's thread once it ended, leaves the debuggers like they were.</summary>
    private void DetachDebugger(bool uninstallHooks = true)
    {
        EndPrompt();
        // An attached process' runspace hooks belong to SubprocessDebugger or AttachListener.
        if (uninstallHooks)
        {
            RunspaceOpenHook.Uninstall();
        }
        _subprocessEnvironment?.Dispose();
        _subprocessEnvironment = null;

        List<DebugThread> threads;
        lock (_debugLock)
        {
            _debugging = false;
            threads = [.. _threads.Values];
            _threads.Clear();
            _variableRefs.Clear();
        }
        foreach (DebugThread thread in threads)
        {
            DetachThread(thread);
        }
    }

    internal void OnRunspaceOpened(Runspace runspace)
    {
        if (GetEngineDebugger(runspace) is not Debugger debugger)
        {
            return;
        }

        DebugThread thread;
        lock (_debugLock)
        {
            if (!_debugging)
            {
                return;
            }
            if (_threads.ContainsKey(runspace.Id))
            {
                return;
            }
            thread = new DebugThread(runspace.Id, _nextOrdinal++, runspace.Name, debugger, runspace, isMain: false);
            _threads[thread.Id] = thread;
        }
        AttachThread(thread);

        thread.StateHandler = (_, e) =>
        {
            if (e.RunspaceStateInfo.State is RunspaceState.Closed or RunspaceState.Broken)
            {
                RemoveThread(thread);
            }
        };
        runspace.StateChanged += thread.StateHandler;
        thread.BusyHandler = (_, e) =>
        {
            if (e.RunspaceAvailability == RunspaceAvailability.Busy)
            {
                OnRunspaceBusy(thread, runspace);
            }
        };
        runspace.AvailabilityChanged += thread.BusyHandler;
        // One that was already open can have a pipeline running, or have closed before the handler was added.
        lock (_debugLock)
        {
            DisableServerStops(thread, runspace);
        }
        if (runspace.RunspaceStateInfo.State is RunspaceState.Closed or RunspaceState.Broken)
        {
            RemoveThread(thread);
            return;
        }
        if (debugger.InBreakpoint)
        {
            SendOutput("console", $"PowerConch: runspace {runspace.Id} '{runspace.Name}' is already stopped in another debugger, like the [DBG] prompt of its terminal, continue it there to debug it here\n");
        }
        SendEvent("thread", new JsonObject { ["reason"] = "started", ["threadId"] = thread.Id });
    }

    // shortcut: Runspace.Debugger of a remoting server that is already running, like a job's, is the debugger that wraps
    // the one that stops, which is only in the runspace's internal execution context. Use Runspace.Debugger once it has
    // a public way to get it.
    private static Debugger? GetEngineDebugger(Runspace runspace)
    {
        object? context = s_executionContextProperty?.GetValue(runspace);
        return context?.GetType()
            .GetProperty("Debugger", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            ?.GetValue(context) as Debugger ?? runspace.Debugger;
    }

    /// <summary>
    /// Called on the pipeline's thread when a pipeline starts in the thread's
    /// runspace, before its commands are parsed.
    /// </summary>
    private void OnRunspaceBusy(DebugThread thread, Runspace runspace)
    {
        try
        {
            Dictionary<string, List<ScriptTextSource.Block>> blocks;
            lock (_debugLock)
            {
                if (!_threads.ContainsKey(thread.Id))
                {
                    return;
                }
                DisableServerStops(thread, runspace);
                // A runspace that is used again, like those of ForEach-Object -Parallel, has its breakpoints cleared.
                if (thread.Breakpoints.Values.Any(l => l.Any(b => thread.Debugger.GetBreakpoint(b.Id) is null)))
                {
                    foreach (string path in _breakpointLines.Keys)
                    {
                        ApplyBreakpoints(thread, path);
                    }
                }
                if (!_injectScriptBlockSource)
                {
                    return;
                }
                blocks = _sourceBlocks ??= ScriptTextSource.Index(_sources);
            }
            // The command that runs a block in its file calls methods, a runspace in ConstrainedLanguage cannot.
            if (runspace.SessionStateProxy.LanguageMode == PSLanguageMode.FullLanguage)
            {
                ScriptTextSource.Replace(runspace, blocks, WarnSameText);
            }
        }
        catch (Exception)
        {
            // The pipeline runs like it would have without the debugger.
        }
    }

    // Must be called with _debugLock. A remoting server's debugger, like a job's, subscribes after ours and with
    // RemoteScript it waits at every stop for its client to debug it, which never does, Receive-Job does not.
    private static void DisableServerStops(DebugThread thread, Runspace runspace)
    {
        if (runspace.Debugger is Debugger server && !ReferenceEquals(server, thread.Debugger)
            && (server.DebugMode & DebugModes.RemoteScript) != 0)
        {
            if (thread.ServerDebugger is null)
            {
                thread.ServerDebugger = server;
                thread.ServerDebugMode = server.DebugMode;
            }
            server.SetDebugMode(server.DebugMode & ~DebugModes.RemoteScript);
        }
    }

    /// <summary>
    /// Tells the client a command ran from its text as more than one block
    /// has that text, once per text and only when one of them has a
    /// breakpoint, it is why that breakpoint is not hit.
    /// </summary>
    private void WarnSameText(string text, List<ScriptTextSource.Block> blocks)
    {
        lock (_debugLock)
        {
            bool hasBreakpoint = blocks.Any(b => _breakpointLines.TryGetValue(b.Path, out int[]? lines)
                && lines.Any(l => l >= b.StartLine && l <= b.EndLine));
            if (!hasBreakpoint || !_sameTextWarned.Add(text))
            {
                return;
            }
        }
        string where = string.Join(", ", blocks.Select(b => $"{b.Path}:{b.StartLine}"));
        SendOutput("console", $"PowerConch: a script block run from its text, like with ForEach-Object -Parallel, Start-Job or pwsh {{ }}, has the same text as the blocks at {where}, it is not known which it is so it runs from its text and their breakpoints are not hit in it. Change the text of one of them to debug it.\n");
    }

    private void RemoveThread(DebugThread thread)
    {
        lock (_debugLock)
        {
            if (!_threads.Remove(thread.Id))
            {
                return;
            }
            thread.Stop?.CompleteAdding();
        }
        DetachThread(thread);
        SendEvent("thread", new JsonObject { ["reason"] = "exited", ["threadId"] = thread.Id });
    }

    private void AttachThread(DebugThread thread)
    {
        lock (_debugLock)
        {
            foreach (string path in _breakpointLines.Keys)
            {
                ApplyBreakpoints(thread, path);
            }
        }

        thread.HostHandlers = s_debuggerStopField?.GetValue(thread.Debugger) as Delegate;
        s_debuggerStopField?.SetValue(thread.Debugger, null);
        thread.StopHandler = (_, e) => OnDebuggerStop(thread, e);
        thread.Debugger.DebuggerStop += thread.StopHandler;
    }

    private void DetachThread(DebugThread thread)
    {
        if (thread.Runspace is not null && thread.StateHandler is not null)
        {
            thread.Runspace.StateChanged -= thread.StateHandler;
            thread.Runspace.AvailabilityChanged -= thread.BusyHandler;
        }
        thread.Debugger.DebuggerStop -= thread.StopHandler;
        lock (_debugLock)
        {
            thread.ServerDebugger?.SetDebugMode(thread.ServerDebugMode);
            thread.ServerDebugger = null;
        }
        if (s_debuggerStopField is not null && thread.HostHandlers is not null)
        {
            s_debuggerStopField.SetValue(
                thread.Debugger,
                Delegate.Combine(s_debuggerStopField.GetValue(thread.Debugger) as Delegate, thread.HostHandlers));
        }
        RestoreHostDebugger(thread);

        lock (_debugLock)
        {
            foreach (Breakpoint breakpoint in thread.Breakpoints.Values.SelectMany(b => b))
            {
                try
                {
                    thread.Debugger.RemoveBreakpoint(breakpoint);
                }
                catch (Exception e) when (e is PSInvalidOperationException or ObjectDisposedException)
                {
                    // The runspace is already closed.
                }
            }
            thread.Breakpoints.Clear();
        }
    }

    /// <summary>
    /// Turns off the host's debugger, ConsoleHost's [DBG] handler returns
    /// straight away when $Host.DebuggerEnabled is false. It is run before
    /// the handlers after ours in this stop, like the one pwsh subscribes
    /// after a debugged subprocess attached to its runspace.
    /// </summary>
    private void DisableHostDebugger(DebugThread thread)
    {
        PSHost? host;
        lock (_debugLock)
        {
            host = thread.Host;
        }
        if (host is null)
        {
            using PowerShell ps = PowerShell.Create(RunspaceMode.CurrentRunspace);
            host = ps.AddScript("$Host").Invoke<PSHost>().FirstOrDefault();
            if (host is null)
            {
                return;
            }
        }

        lock (_debugLock)
        {
            // A detached thread keeps the value it was given back.
            if (!_threads.ContainsKey(thread.Id))
            {
                return;
            }
            try
            {
                bool enabled = host.DebuggerEnabled;
                // Set at every stop, Debug-Runspace turns it back on.
                host.DebuggerEnabled = false;
                if (thread.Host is null)
                {
                    thread.HostDebuggerEnabled = enabled;
                    thread.Host = host;
                }
            }
            catch (NotImplementedException)
            {
                // A host without a debugger has no prompt to turn off.
            }
        }
    }

    private void RestoreHostDebugger(DebugThread thread)
    {
        lock (_debugLock)
        {
            if (thread.Host is PSHost host)
            {
                host.DebuggerEnabled = thread.HostDebuggerEnabled;
                thread.Host = null;
            }
        }
    }

    // Must be called with _debugLock.
    private void ApplyBreakpoints(DebugThread thread, string path)
    {
        if (thread.Breakpoints.TryGetValue(path, out List<Breakpoint>? existing))
        {
            foreach (Breakpoint breakpoint in existing)
            {
                thread.Debugger.RemoveBreakpoint(breakpoint);
            }
        }

        List<Breakpoint> breakpoints = [.. _breakpointLines[path].Select(line => (Breakpoint)new LineBreakpoint(path, line))];
        thread.Debugger.SetBreakpoints(breakpoints);
        thread.Breakpoints[path] = breakpoints;
    }

    private void OnDebuggerStop(DebugThread thread, DebuggerStopEventArgs e)
    {
        DisableHostDebugger(thread);
        List<CallStackFrame> frames = GetScriptFrames(thread, out bool inScript, out bool inWrapper, out bool atBlockStart);
        // A step that left the script lands in the statements that run it, like the one that gets the exit code.
        if (thread.IsMain && e.Breakpoints.Count == 0 && !inScript)
        {
            e.ResumeAction = DebuggerResumeAction.Continue;
            return;
        }
        // The statements that run a block in its file, see ScriptTextSource, the step carries on into the block.
        if (inWrapper)
        {
            e.ResumeAction = DebuggerResumeAction.StepInto;
            return;
        }
        // The opening brace of a block run in its file, a block run in the file it is in never stops there. A
        // breakpoint on its line is for the statement the block is written in.
        if (atBlockStart)
        {
            e.ResumeAction = e.Breakpoints.Count > 0 ? DebuggerResumeAction.Continue : DebuggerResumeAction.StepInto;
            return;
        }
        thread.Frames = frames;

        BlockingCollection<Func<DebuggerResumeAction?>> stop = [];
        string reason;
        lock (_debugLock)
        {
            if (_stopping || !_threads.ContainsKey(thread.Id))
            {
                e.ResumeAction = _attached ? DebuggerResumeAction.Continue : DebuggerResumeAction.Stop;
                return;
            }
            thread.Stop = stop;
            thread.StopEnded = new CancellationTokenSource();
            thread.StopCount++;
            reason = e.Breakpoints.Count > 0 ? "breakpoint" : thread.NextStopReason;
            thread.NextStopReason = "pause";
        }

        // The console's prompt, see DapSession.Prompt.cs, or else a banner in a terminal saying to use the client, and
        // the client is told so in the stop, it shows that with the thread, like the Call Stack of VSCode.
        // An attached process that prompts has none, the console can be reading a line where it would be written.
        bool prompt = IsPromptAvailable(thread);
        bool banner = !prompt && !(_attached && _terminalPrompt) && NoPromptBanner.IsAvailable;
        JsonObject stopped = new()
        {
            ["reason"] = reason,
            ["threadId"] = thread.Id,
            ["allThreadsStopped"] = false,
        };
        if (!prompt)
        {
            stopped["description"] = GetNoPromptDescription(reason);
        }
        SendEvent("stopped", stopped);

        // Ending the session or closing the runspace completes the queue, the script is then stopped. An attached
        // process carries on, it was not started by this session.
        DebuggerResumeAction action = _attached ? DebuggerResumeAction.Continue : DebuggerResumeAction.Stop;
        try
        {
            if (prompt)
            {
                AddPromptTarget(thread);
            }
            else if (banner)
            {
                NoPromptBanner.Show(thread, GetNoPromptText(thread, frames));
            }
            foreach (Func<DebuggerResumeAction?> work in stop.GetConsumingEnumerable())
            {
                if (work() is DebuggerResumeAction resume)
                {
                    action = resume;
                    break;
                }
            }
        }
        finally
        {
            CancellationTokenSource? ended;
            lock (_debugLock)
            {
                thread.Stop = null;
                ended = thread.StopEnded;
                thread.StopEnded = null;
            }
            // The prompt's work for this stop that did not run is dropped before it stops reading for it.
            ended?.Cancel();
            if (prompt)
            {
                EndPromptTarget(thread);
            }
            else if (banner)
            {
                bool others;
                lock (_debugLock)
                {
                    others = _threads.Values.Any(t => t != thread && t.Stop is null);
                }
                NoPromptBanner.Hide(thread, others);
            }
            stop.Dispose();
        }

        e.ResumeAction = action;
    }

    // VSCode calls its REPL the Debug Console, the DAP name for it is the evaluate request.
    private string GetReplName() => _clientId == "vscode" ? "the Debug Console" : "the debugger's REPL (DAP evaluate)";

    /// <summary>The description of a stop without a prompt, what the client shows rather than its own like "Paused on breakpoint".</summary>
    private string GetNoPromptDescription(string reason)
    {
        string paused = reason == "pause" ? "Paused" : $"Paused on {reason}";
        return $"{paused}, use {GetReplName()}";
    }

    /// <summary>The banner while the thread is stopped without a prompt, see NoPromptBanner.</summary>
    private string GetNoPromptText(DebugThread thread, List<CallStackFrame> frames)
    {
        string where = frames.FirstOrDefault() is { ScriptName: string file } frame
            ? $" at {Path.GetFileName(file)}:{frame.ScriptLineNumber}"
            : "";
        return $"PowerConch: runspace {thread.Id} '{thread.Name}' stopped{where} without a prompt here, run PowerShell in it from {GetReplName()}";
    }

    /// <summary>
    /// The custom event asking the client to type a key in the terminal, a
    /// cancelled ReadLine only returns once it reads a key and the read
    /// cannot be cancelled. PSReadLine drops the key of a cancelled read.
    /// </summary>
    internal const string SendKeyPressEvent = "powerconch/sendKeyPress";

    /// <summary>
    /// The frames of the thread, top first. For the launched script only it
    /// and what it called, the frames below it run the script, like the
    /// launch script and this cmdlet. The frames of the wrapper that runs a
    /// block in its file are left out, inWrapper when the top one is one and
    /// atBlockStart when the top one is at the opening brace of that block.
    /// </summary>
    private List<CallStackFrame> GetScriptFrames(DebugThread thread, out bool inScript, out bool inWrapper, out bool atBlockStart)
    {
        string? scriptPath;
        lock (_debugLock)
        {
            scriptPath = _scriptPath;
        }

        List<CallStackFrame> frames = [.. thread.Debugger.GetCallStack()];
        inWrapper = frames.Count > 0 && ScriptTextSource.IsWrapperFrame(frames[0]);
        atBlockStart = frames.Count > 1 && frames[0].Position?.Text == "{" && ScriptTextSource.IsWrapperFrame(frames[1]);
        frames.RemoveAll(ScriptTextSource.IsWrapperFrame);
        if (!thread.IsMain)
        {
            inScript = true;
            return frames;
        }
        int last = frames.FindLastIndex(f => f.ScriptName is not null && s_pathComparer.Equals(f.ScriptName, scriptPath));
        inScript = last >= 0;
        return inScript ? [.. frames.Take(last + 1)] : frames;
    }

    private DebugThread? GetThread(JsonObject args)
    {
        lock (_debugLock)
        {
            return args["threadId"]?.GetValue<int>() is int id ? _threads.GetValueOrDefault(id) : GetDefaultThread();
        }
    }

    // Must be called with _debugLock. The launched script's, or the first one of an attached process.
    private DebugThread? GetDefaultThread() => _threads.Values.OrderBy(t => t.Ordinal).FirstOrDefault();

    // Must be called with _debugLock.
    private DebugThread? GetFrameThread(int frameId)
        => frameId < 0 ? null : _threads.Values.FirstOrDefault(t => t.Ordinal == (frameId / FramesPerThread) + 1);

    /// <summary>Queues work to the thread while it is stopped, false if it is not stopped.</summary>
    private bool QueueToStop(DebugThread? thread, Func<DebuggerResumeAction?> work)
    {
        lock (_debugLock)
        {
            return thread?.Stop?.TryAdd(work) == true;
        }
    }

    /// <summary>Answers the request with the body built on the stopped thread.</summary>
    private void RespondWhenStopped(JsonObject request, DebugThread? thread, Func<JsonObject> getBody)
    {
        bool queued = QueueToStop(thread, () =>
        {
            try
            {
                Respond(request, getBody());
            }
            catch (Exception e) when (e is RuntimeException or InvalidOperationException or ArgumentException)
            {
                Respond(request, error: e.Message);
            }
            return null;
        });
        if (!queued)
        {
            Respond(request, error: "The script is not stopped");
        }
    }

    private void Threads(JsonObject request)
    {
        JsonArray threads = [];
        lock (_debugLock)
        {
            foreach (DebugThread thread in _threads.Values.OrderBy(t => t.Id))
            {
                threads.Add(new JsonObject { ["id"] = thread.Id, ["name"] = thread.Name });
            }
        }
        if (threads.Count == 0)
        {
            threads.Add(new JsonObject { ["id"] = ThreadId, ["name"] = "Main" });
        }
        Respond(request, new JsonObject { ["threads"] = threads });
    }

    private void Resume(JsonObject request, JsonObject args, DebuggerResumeAction action, string nextStopReason)
    {
        DebugThread? thread = GetThread(args);
        // Answered first, the client expects the response before the next stopped event.
        Respond(request, action == DebuggerResumeAction.Continue
            ? new JsonObject { ["allThreadsContinued"] = false }
            : null);
        QueueToStop(thread, () =>
        {
            lock (_debugLock)
            {
                thread!.NextStopReason = nextStopReason;
            }
            return action;
        });
    }

    private void Pause(JsonObject request, JsonObject args)
    {
        DebugThread? thread = GetThread(args);
        lock (_debugLock)
        {
            if (thread is not null)
            {
                thread.NextStopReason = "pause";
            }
        }
        thread?.Debugger.SetDebuggerStepMode(true);
        Respond(request);
    }

    private void StackTrace(JsonObject request, JsonObject args)
    {
        DebugThread? thread = GetThread(args);
        RespondWhenStopped(request, thread, () =>
        {
            JsonArray result = [];
            for (int i = 0; i < thread!.Frames.Count; i++)
            {
                CallStackFrame frame = thread.Frames[i];
                JsonObject json = new()
                {
                    ["id"] = ((thread.Ordinal - 1) * FramesPerThread) + i,
                    ["name"] = frame.FunctionName,
                    ["line"] = frame.Position?.StartLineNumber ?? frame.ScriptLineNumber,
                    ["column"] = frame.Position?.StartColumnNumber ?? 1,
                };
                if (frame.Position is IScriptExtent extent)
                {
                    json["endLine"] = extent.EndLineNumber;
                    json["endColumn"] = extent.EndColumnNumber;
                }
                if (frame.ScriptName is string name)
                {
                    json["source"] = new JsonObject { ["name"] = Path.GetFileName(name), ["path"] = name };
                }
                result.Add(json);
            }
            return new JsonObject { ["stackFrames"] = result, ["totalFrames"] = thread.Frames.Count };
        });
    }

    private void Scopes(JsonObject request, JsonObject args)
    {
        int frameId = args["frameId"]?.GetValue<int>() ?? -1;
        DebugThread? thread;
        lock (_debugLock)
        {
            thread = GetFrameThread(frameId) ?? GetDefaultThread();
        }

        RespondWhenStopped(request, thread, () =>
        {
            int index = frameId % FramesPerThread;
            if (frameId < 0 || thread!.Ordinal != (frameId / FramesPerThread) + 1 || index >= thread.Frames.Count)
            {
                throw new ArgumentException($"The frame {frameId} does not exist");
            }

            int reference;
            lock (_debugLock)
            {
                reference = ++_nextVariableRef;
                _variableRefs[reference] = (thread, index, thread.StopCount);
            }
            return new JsonObject
            {
                ["scopes"] = new JsonArray(new JsonObject
                {
                    ["name"] = "Variables",
                    ["presentationHint"] = "locals",
                    ["variablesReference"] = reference,
                    ["expensive"] = false,
                }),
            };
        });
    }

    private void Variables(JsonObject request, JsonObject args)
    {
        int reference = args["variablesReference"]?.GetValue<int>() ?? 0;
        (DebugThread Thread, int Frame, int StopCount) found;
        DebugThread? thread;
        lock (_debugLock)
        {
            _variableRefs.TryGetValue(reference, out found);
            thread = found.Thread ?? GetDefaultThread();
        }

        RespondWhenStopped(request, thread, () =>
        {
            // A reference handed out before the thread last resumed is gone.
            if (found.Thread is null || found.StopCount != thread!.StopCount)
            {
                throw new ArgumentException($"The variables reference {reference} does not exist");
            }

            JsonArray result = [];
            foreach (PSVariable variable in GetFrameVariables(thread, found.Frame).OrderBy(v => v.Name, StringComparer.OrdinalIgnoreCase))
            {
                (string value, string? type) = FormatValue(variable);
                JsonObject json = new()
                {
                    ["name"] = $"${variable.Name}",
                    ["value"] = value,
                    ["evaluateName"] = $"${variable.Name}",
                    // shortcut: values are not expanded yet, give objects a reference to their properties to do so.
                    ["variablesReference"] = 0,
                };
                if (type is not null)
                {
                    json["type"] = type;
                }
                result.Add(json);
            }
            return new JsonObject { ["variables"] = result };
        });
    }

    /// <summary>
    /// Runs PowerShell in the stopped frame for the Debug Console and the
    /// watches, its output, errors and other streams as text. A variable, or
    /// a property of one, is read from the frame's variables so it can be
    /// shown for any frame and on hover, which only shows those as it is
    /// asked for what is under the cursor, like a command name.
    /// </summary>
    private void Evaluate(JsonObject request, JsonObject args)
    {
        string expression = (string?)args["expression"]
            ?? throw new ArgumentException("The evaluate request needs an 'expression'");
        string context = (string?)args["context"] ?? "repl";
        int frameId = args["frameId"]?.GetValue<int>() ?? -1;
        DebugThread? thread;
        lock (_debugLock)
        {
            thread = GetFrameThread(frameId);
        }
        if (thread is null)
        {
            Respond(request, error: "PowerShell can only be run while the script is stopped, in one of its frames");
            return;
        }

        RespondWhenStopped(request, thread, () =>
        {
            int index = frameId % FramesPerThread;
            if (index >= thread.Frames.Count)
            {
                throw new ArgumentException($"The frame {frameId} does not exist");
            }

            if (GetVariablePath(expression) is (string name, string[] members))
            {
                PSVariable variable = GetFrameVariables(thread, index)
                    .FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new ArgumentException($"The variable ${name} does not exist in this frame");
                object? value = variable.Value;
                bool found = true;
                foreach (string member in members)
                {
                    // Not one of its properties, like the Count PowerShell adds to anything, is left to PowerShell.
                    if (PSObject.AsPSObject(value).Properties[member] is not PSPropertyInfo property)
                    {
                        found = false;
                        break;
                    }
                    value = property.Value;
                }
                if (found)
                {
                    (string display, string? type) = FormatValue(new PSVariable(name, value));
                    JsonObject body = new() { ["result"] = display, ["variablesReference"] = 0 };
                    if (type is not null)
                    {
                        body["type"] = type;
                    }
                    return body;
                }
            }
            if (context == "hover")
            {
                throw new ArgumentException("Only a variable is shown on hover");
            }
            if (index != 0)
            {
                throw new ArgumentException("PowerShell can only run a command in the stopped frame, the top one");
            }

            using PowerShell ps = PowerShell.Create(RunspaceMode.CurrentRunspace);
            ps.AddScript(expression);
            ps.Commands.Commands[0].MergeMyResults(PipelineResultTypes.All, PipelineResultTypes.Output);
            ps.AddCommand("Out-String");
            return new JsonObject
            {
                ["result"] = string.Concat(ps.Invoke<string>()).TrimEnd(),
                ["variablesReference"] = 0,
            };
        });
    }

    /// <summary>The variable and the properties read from it, like $a.B.C, null when it is anything else.</summary>
    private static (string Name, string[] Members)? GetVariablePath(string expression)
    {
        ScriptBlockAst ast = Parser.ParseInput(expression, out _, out ParseError[] errors);
        if (errors.Length > 0 || ast.BeginBlock is not null || ast.ProcessBlock is not null
            || ast.EndBlock?.Statements is not [PipelineAst { PipelineElements: [CommandExpressionAst command] }])
        {
            return null;
        }

        List<string> members = [];
        ExpressionAst current = command.Expression;
        while (current is MemberExpressionAst { Static: false, Member: StringConstantExpressionAst member } access
            and not InvokeMemberExpressionAst)
        {
            members.Insert(0, member.Value);
            current = access.Expression;
        }
        if (current is not VariableExpressionAst { VariablePath.IsVariable: true } variable)
        {
            return null;
        }
        string path = variable.VariablePath.UserPath;
        return (path[(path.IndexOf(':') + 1)..], members.ToArray());
    }

    /// <summary>What Get-Variable shows in the frame, the stopped frame runs it in its scope.</summary>
    private static IEnumerable<PSVariable> GetFrameVariables(DebugThread thread, int frame)
    {
        if (frame == 0)
        {
            return InvokeGetVariable(scope: null);
        }

        // shortcut: PowerShell cannot run a command in a caller's scope, its variables are those of it and its callers
        // then the global scope. A function in a module has the module's scope as parent instead of its caller.
        Dictionary<string, PSVariable> variables = new(StringComparer.OrdinalIgnoreCase);
        for (int i = frame; i < thread.Frames.Count; i++)
        {
            foreach (PSVariable variable in thread.Frames[i].GetFrameVariables().Values)
            {
                variables.TryAdd(variable.Name, variable);
            }
        }
        foreach (PSVariable variable in InvokeGetVariable(scope: "Global"))
        {
            variables.TryAdd(variable.Name, variable);
        }
        return variables.Values;
    }

    // A nested pipeline on the stopped thread runs in the scope of the stopped frame of its runspace.
    private static IEnumerable<PSVariable> InvokeGetVariable(string? scope)
    {
        using PowerShell ps = PowerShell.Create(RunspaceMode.CurrentRunspace);
        ps.AddCommand("Get-Variable");
        if (scope is not null)
        {
            ps.AddParameter("Scope", scope);
        }
        return ps.Invoke<PSVariable>();
    }

    private static (string Value, string? Type) FormatValue(PSVariable variable)
    {
        object? value;
        try
        {
            value = variable.Value;
        }
        catch (Exception e)
        {
            return ($"<error: {e.Message}>", null);
        }

        object? baseValue = value is PSObject pso ? pso.BaseObject : value;
        string? type = baseValue?.GetType().Name;
        string display;
        try
        {
            display = baseValue switch
            {
                null => "$null",
                bool b => b ? "$true" : "$false",
                string s => $"\"{s}\"",
                // The PSObject string of a collection is its items joined with a space.
                _ => PSObject.AsPSObject(value).ToString(),
            };
        }
        catch (Exception e)
        {
            display = $"<error: {e.Message}>";
        }
        return (display.Length > MaxValueLength ? display[..MaxValueLength] + "..." : display, type);
    }

    /// <summary>Releases the stopped threads so StopScript can stop the script.</summary>
    private void ReleaseStop()
    {
        lock (_debugLock)
        {
            foreach (DebugThread thread in _threads.Values)
            {
                thread.Stop?.CompleteAdding();
            }
        }
    }
}
