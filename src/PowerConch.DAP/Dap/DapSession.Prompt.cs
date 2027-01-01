using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Host;
using System.Management.Automation.Runspaces;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PowerConch.DAP;

/// <summary>
/// The console's PSReadLine prompt while threads of a launched script are
/// stopped in a terminal. In an attached process it is only for the console's
/// thread, the console can be reading its own prompt while the others are
/// stopped. PSReadLine reads in a runspace of its own on its
/// own thread, with the console's host, a stopped thread only runs the work
/// queued to it like a stop without a prompt. A line typed runs in the
/// stopped frame of the thread the prompt is for, the last one that stopped,
/// and tab completion is the stopped frame's through a TabExpansion2 of the
/// prompt's runspace that asks that thread.
/// </summary>
internal sealed partial class DapSession
{
    private readonly object _promptLock = new();
    // The stopped threads the prompt can be for, the last one that stopped is last.
    private readonly List<DebugThread> _promptTargets = [];
    // The console's host and language mode, the script runs in its runspace, null without a console.
    private PSHost? _consoleHost;
    private PSLanguageMode _consoleLanguageMode;
    // Set with _promptLock.
    private DebugThread? _promptTarget;
    private CancellationTokenSource? _promptCancel;
    private bool _promptReading;
    private bool _promptKeySent;
    private bool _promptEnded;
    private Thread? _promptThread;
    private Runspace? _promptRunspace;

    /// <summary>Called on the script's thread, the runspace it runs in is the console's.</summary>
    private void CaptureConsoleHost()
    {
        // A pwsh the script started shares the terminal with it, only the launched one prompts.
        if (SubprocessDebugger.IsSubprocess)
        {
            return;
        }
        using PowerShell ps = PowerShell.Create(RunspaceMode.CurrentRunspace);
        Collection<PSObject> found = ps.AddScript("$Host; $ExecutionContext.SessionState.LanguageMode").Invoke();
        if (found.Count == 2 && found[0]?.BaseObject is PSHost host && host.Name == "ConsoleHost")
        {
            _consoleHost = host;
            _consoleLanguageMode = (PSLanguageMode)found[1].BaseObject;
        }
    }

    /// <summary>Called on the stopped thread.</summary>
    private bool IsPromptAvailable(DebugThread thread)
    {
        if (_attached)
        {
            // The console opens the first runspace, others can have its host.
            if (!_terminalPrompt || thread.Runspace?.Id != 1)
            {
                return false;
            }
            if (_consoleHost is null)
            {
                CaptureConsoleHost();
            }
            thread.IsConsole = _consoleHost is not null;
            // A key handler or tab completion runs on the console's thread while it reads a line.
            return thread.IsConsole && StopPrompt.IsTerminal && StopPrompt.Load() && !StopPrompt.IsReading();
        }
        return _consoleHost is not null && StopPrompt.IsTerminal && StopPrompt.Load();
    }

    /// <summary>Called on the stopped thread, the prompt is for it from now.</summary>
    private void AddPromptTarget(DebugThread thread)
    {
        lock (_promptLock)
        {
            if (_promptEnded)
            {
                return;
            }
            _promptTargets.Add(thread);
            if (_promptTarget is not null && _promptTarget != thread)
            {
                CancelPromptRead();
            }
            if (_promptThread is null)
            {
                _promptThread = new Thread(RunPrompt) { IsBackground = true, Name = "PowerConch prompt" };
                _promptThread.Start();
            }
            Monitor.PulseAll(_promptLock);
        }
    }

    /// <summary>
    /// Called on the stopped thread as it resumes, returns once the prompt
    /// stopped reading for it. Two reads of PSReadLine cannot overlap and the
    /// console reads again once the script ended.
    /// </summary>
    private void EndPromptTarget(DebugThread thread)
    {
        lock (_promptLock)
        {
            _promptTargets.Remove(thread);
            if (_promptTarget == thread)
            {
                CancelPromptRead();
                while (_promptTarget == thread)
                {
                    Monitor.Wait(_promptLock);
                }
            }
        }
    }

    /// <summary>Ends the prompt with the session, it only reads while a thread is stopped.</summary>
    private void EndPrompt()
    {
        lock (_promptLock)
        {
            _promptEnded = true;
            CancelPromptRead();
            Monitor.PulseAll(_promptLock);
        }
    }

    /// <summary>
    /// Ends the prompt before the client is gone and gives it a moment to type
    /// the key a read waits for, the stopped thread cannot resume until then.
    /// </summary>
    private void EndPromptRead()
    {
        EndPrompt();
        Stopwatch waited = Stopwatch.StartNew();
        lock (_promptLock)
        {
            while (_promptTarget is not null && s_exitTimeout - waited.Elapsed is TimeSpan left && left > TimeSpan.Zero)
            {
                Monitor.Wait(_promptLock, left);
            }
        }
    }

    // Must be called with _promptLock. A cancelled read only returns once it reads a key, the client is asked to
    // type one in the terminal, only while a read waits for it so the key is not left for whatever reads next.
    private void CancelPromptRead()
    {
        _promptCancel?.Cancel();
        if (_promptReading && !_promptKeySent)
        {
            _promptKeySent = true;
            SendEvent(SendKeyPressEvent);
        }
    }

    private void RunPrompt()
    {
        while (true)
        {
            DebugThread target;
            CancellationToken token;
            lock (_promptLock)
            {
                while (!_promptEnded && _promptTargets.Count == 0)
                {
                    Monitor.Wait(_promptLock);
                }
                if (_promptEnded)
                {
                    _promptThread = null;
                    break;
                }
                target = _promptTargets[^1];
                _promptTarget = target;
                _promptCancel = new CancellationTokenSource();
                _promptKeySent = false;
                token = _promptCancel.Token;
            }

            try
            {
                PromptOnce(target, token);
            }
            catch (Exception e) when (e is RuntimeException or InvalidOperationException or System.IO.IOException)
            {
                // The prompt carries on, the thread can still be resumed from the client.
                SendOutput("console", $"PowerConch: the prompt failed: {e.Message}\n");
            }
            finally
            {
                lock (_promptLock)
                {
                    _promptTarget = null;
                    _promptCancel?.Dispose();
                    _promptCancel = null;
                    Monitor.PulseAll(_promptLock);
                }
            }
        }

        _promptRunspace?.Dispose();
        _promptRunspace = null;
    }

    private void PromptOnce(DebugThread target, CancellationToken token)
    {
        string? prompt = RunOnStopped(target, () => target.IsConsole ? StopPrompt.GetPrompt() : $"[runspace {target.Id}] {StopPrompt.GetPrompt()}");
        if (prompt is null)
        {
            return;
        }
        lock (_promptLock)
        {
            if (token.IsCancellationRequested)
            {
                return;
            }
            _promptReading = true;
        }

        string line;
        try
        {
            Console.Out.Write(prompt);
            Console.Out.Flush();
            line = ReadInPromptRunspace(prompt, token);
        }
        finally
        {
            lock (_promptLock)
            {
                _promptReading = false;
            }
        }

        if (token.IsCancellationRequested)
        {
            // What the script writes next starts on its own line rather than after the prompt.
            Console.Out.Write("\n");
            Console.Out.Flush();
            return;
        }
        if (!string.IsNullOrWhiteSpace(line))
        {
            int width = GetConsoleWidth();
            string? output = RunOnStopped(target, () => target.IsConsole ? RunConsoleLine(line) : FormatLine(line, width));
            if (!string.IsNullOrEmpty(output))
            {
                Console.Out.Write(output);
                Console.Out.Flush();
            }
        }
    }

    private string ReadInPromptRunspace(string prompt, CancellationToken token)
    {
        using PowerShell ps = PowerShell.Create();
        ps.Runspace = GetPromptRunspace();
        ps.AddCommand(ReadPromptLineCommand.Name)
            .AddParameter("Prompt", prompt)
            .AddParameter("Read", new Func<EngineIntrinsics, string>(engine => StopPrompt.ReadLine(Runspace.DefaultRunspace, engine, token)));
        return ps.Invoke<string>().FirstOrDefault() ?? "";
    }

    /// <summary>
    /// The runspace PSReadLine reads in, with the console's host and language
    /// mode. Its TabExpansion2 and prompt are the stopped frame's, the
    /// commands it calls are compiled so they also run in ConstrainedLanguage.
    /// </summary>
    private Runspace GetPromptRunspace()
    {
        if (_promptRunspace is not null)
        {
            return _promptRunspace;
        }

        InitialSessionState iss = InitialSessionState.CreateDefault2();
        iss.LanguageMode = _consoleLanguageMode;
        iss.Commands.Remove("TabExpansion2", typeof(SessionStateFunctionEntry));
        iss.Commands.Remove("prompt", typeof(SessionStateFunctionEntry));
        iss.Commands.Add(new SessionStateCmdletEntry(ReadPromptLineCommand.Name, typeof(ReadPromptLineCommand), null));
        iss.Commands.Add(new SessionStateCmdletEntry(CompletePromptLineCommand.Name, typeof(CompletePromptLineCommand), null));
        iss.Commands.Add(new SessionStateFunctionEntry(
            "TabExpansion2",
            $"param ($inputScript, $cursorColumn, $options) {CompletePromptLineCommand.Name} -Complete ${CompletePromptLineCommand.Variable} -InputScript $inputScript -CursorColumn $cursorColumn -Options $options"));
        // PSReadLine calls prompt to draw it again, like for Ctrl+L.
        iss.Commands.Add(new SessionStateFunctionEntry("prompt", $"${ReadPromptLineCommand.Variable}"));
        iss.Variables.Add(new SessionStateVariableEntry(
            CompletePromptLineCommand.Variable,
            new Func<string, int, Hashtable?, CommandCompletion?>(Complete),
            "The tab completion of the stopped frame"));

        Runspace runspace = RunspaceFactory.CreateRunspace(_consoleHost, iss);
        RunspaceOpenHook.Ignore(runspace);
        runspace.Open();
        _promptRunspace = runspace;
        return runspace;
    }

    // Called by TabExpansion2 of the prompt's runspace while PSReadLine reads.
    private CommandCompletion? Complete(string input, int cursor, Hashtable? options)
    {
        DebugThread? target;
        lock (_promptLock)
        {
            target = _promptTarget;
        }
        return target is null ? null : RunOnStopped(target, () =>
        {
            using PowerShell ps = PowerShell.Create(RunspaceMode.CurrentRunspace);
            return CommandCompletion.CompleteInput(input, cursor, options, ps);
        });
    }

    /// <summary>
    /// Runs the work on the stopped thread and returns what it returned,
    /// null when the thread resumed before it ran.
    /// </summary>
    private T? RunOnStopped<T>(DebugThread thread, Func<T?> work) where T : class
    {
        CancellationToken ended;
        lock (_debugLock)
        {
            if (thread.StopEnded is null)
            {
                return null;
            }
            ended = thread.StopEnded.Token;
        }

        TaskCompletionSource<T?> done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!QueueToStop(thread, () =>
        {
            try
            {
                done.TrySetResult(work());
            }
            catch (Exception e)
            {
                done.TrySetException(e);
            }
            return null;
        }))
        {
            return null;
        }

        try
        {
            done.Task.Wait(ended);
            return done.Task.Result;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (AggregateException e) when (e.InnerException is RuntimeException or InvalidOperationException)
        {
            return null;
        }
    }

    // Runs in the scope of the stopped frame of the console's runspace, written to its host like the console would.
    private static string? RunConsoleLine(string line)
    {
        using PowerShell ps = PowerShell.Create(RunspaceMode.CurrentRunspace);
        ps.AddScript(line);
        ps.Commands.Commands[0].MergeMyResults(PipelineResultTypes.Error, PipelineResultTypes.Output);
        ps.AddCommand("Out-Default");
        try
        {
            ps.Invoke(null, new PSInvocationSettings { AddToHistory = true });
        }
        catch (RuntimeException e)
        {
            WriteError(null, e.ErrorRecord);
        }
        return null;
    }

    /// <summary>
    /// Runs in the scope of the stopped frame of a runspace that is not the
    /// console's, its host cannot write to the terminal. Its output and
    /// streams are formatted there, where their types and formats are, and
    /// written by the prompt. Errors, warnings and the like are coloured
    /// here, $PSStyle.OutputRendering is the process' and is not changed.
    /// </summary>
    private static string FormatLine(string line, int width)
    {
        using PowerShell ps = PowerShell.Create(RunspaceMode.CurrentRunspace);
        ps.AddScript(line);
        ps.Commands.Commands[0].MergeMyResults(PipelineResultTypes.All, PipelineResultTypes.Output);
        Collection<PSObject> results;
        try
        {
            results = ps.Invoke(null, new PSInvocationSettings { AddToHistory = true });
        }
        catch (RuntimeException e)
        {
            return Style(PSStyle.Instance.Formatting.Error, OutString([new PSObject(e.ErrorRecord)], width).TrimEnd()) + "\n";
        }

        StringBuilder text = new();
        List<PSObject> output = [];
        void Flush()
        {
            if (output.Count > 0)
            {
                text.Append(OutString(output, width));
                output.Clear();
            }
        }
        foreach (PSObject result in results)
        {
            string? record = result?.BaseObject switch
            {
                ErrorRecord => Style(PSStyle.Instance.Formatting.Error, OutString([result], width).TrimEnd()) + "\n",
                WarningRecord w => Style(PSStyle.Instance.Formatting.Warning, $"WARNING: {w.Message}") + "\n",
                VerboseRecord v => Style(PSStyle.Instance.Formatting.Verbose, $"VERBOSE: {v.Message}") + "\n",
                DebugRecord d => Style(PSStyle.Instance.Formatting.Debug, $"DEBUG: {d.Message}") + "\n",
                InformationRecord { MessageData: HostInformationMessage { NoNewLine: true } message } => message.Message,
                InformationRecord i => $"{i.MessageData}\n",
                _ => null,
            };
            if (record is null)
            {
                if (result is not null)
                {
                    output.Add(result);
                }
                continue;
            }
            Flush();
            text.Append(record);
        }
        Flush();
        return text.ToString();
    }

    private static string OutString(IEnumerable<PSObject> values, int width)
    {
        using PowerShell ps = PowerShell.Create(RunspaceMode.CurrentRunspace);
        ps.AddCommand("Out-String").AddParameter("Width", width);
        return string.Concat(ps.Invoke<string>(values));
    }

    private static string Style(string style, string text)
        => PSStyle.Instance.OutputRendering == OutputRendering.PlainText ? text : $"{style}{text}{PSStyle.Instance.Reset}";

    private static int GetConsoleWidth()
    {
        try
        {
            return Console.WindowWidth > 0 ? Console.WindowWidth : 120;
        }
        catch (Exception e) when (e is System.IO.IOException or PlatformNotSupportedException)
        {
            return 120;
        }
    }
}

/// <summary>Reads a line with PSReadLine on the prompt runspace's thread, see DapSession.Prompt.cs.</summary>
[Cmdlet(VerbsCommunications.Read, "PowerConchPromptLine")]
internal sealed class ReadPromptLineCommand : PSCmdlet
{
    public const string Name = "Read-PowerConchPromptLine";

    /// <summary>The variable the prompt function of the runspace returns.</summary>
    public const string Variable = "__PowerConchPrompt";

    [Parameter(Mandatory = true)]
    public string Prompt { get; set; } = "";

    [Parameter(Mandatory = true)]
    public Func<EngineIntrinsics, string> Read { get; set; } = null!;

    protected override void EndProcessing()
    {
        SessionState.PSVariable.Set(Variable, Prompt);
        WriteObject(Read((EngineIntrinsics)GetVariableValue("ExecutionContext")));
    }
}

/// <summary>Tab completion of the stopped frame for the prompt's TabExpansion2, see DapSession.Prompt.cs.</summary>
[Cmdlet(VerbsLifecycle.Complete, "PowerConchPromptLine")]
internal sealed class CompletePromptLineCommand : PSCmdlet
{
    public const string Name = "Complete-PowerConchPromptLine";

    /// <summary>The variable with the delegate that asks the stopped frame.</summary>
    public const string Variable = "__PowerConchComplete";

    [Parameter(Mandatory = true)]
    public Func<string, int, Hashtable?, CommandCompletion?> Complete { get; set; } = null!;

    [Parameter]
    public string InputScript { get; set; } = "";

    [Parameter]
    public int CursorColumn { get; set; }

    [Parameter]
    public Hashtable? Options { get; set; }

    protected override void EndProcessing()
    {
        WriteObject(Complete(InputScript, CursorColumn, Options)
            ?? new CommandCompletion([], -1, CursorColumn, 0));
    }
}
