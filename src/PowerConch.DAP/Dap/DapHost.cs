using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Management.Automation;
using System.Management.Automation.Host;
using System.Security;

namespace PowerConch.DAP;

/// <summary>
/// The host of the runspace the debuggee runs in, its output is sent to the
/// client as output events.
/// </summary>
internal sealed class DapHost : PSHost
{
    private readonly DapHostUI _ui;

    public DapHost(Action<string, string> output)
    {
        _ui = new DapHostUI(output);
    }

    public override string Name => "PowerConch.DAP";
    public override Version Version { get; } = typeof(DapHost).Assembly.GetName().Version ?? new Version(0, 0);
    public override Guid InstanceId { get; } = Guid.NewGuid();
    public override PSHostUserInterface UI => _ui;
    public override CultureInfo CurrentCulture => CultureInfo.CurrentCulture;
    public override CultureInfo CurrentUICulture => CultureInfo.CurrentUICulture;

    public override void SetShouldExit(int exitCode) { }
    public override void EnterNestedPrompt() => throw new NotSupportedException();
    public override void ExitNestedPrompt() => throw new NotSupportedException();
    public override void NotifyBeginApplication() { }
    public override void NotifyEndApplication() { }
}

internal sealed class DapHostUI : PSHostUserInterface
{
    private const string NoInput = "Interactive input is not supported by the PowerConch debug host";

    private readonly Action<string, string> _output;

    public DapHostUI(Action<string, string> output)
    {
        _output = output;
    }

    // shortcut: no RawUI so formatting uses its default width and progress is dropped, add one when the client can report a size.
    public override PSHostRawUserInterface? RawUI => null;

    public override void Write(string value) => _output("stdout", value);
    public override void Write(ConsoleColor foregroundColor, ConsoleColor backgroundColor, string value) => _output("stdout", value);
    public override void WriteLine(string value) => _output("stdout", value + "\n");
    public override void WriteErrorLine(string value) => _output("stderr", value + "\n");
    public override void WriteDebugLine(string message) => _output("stdout", $"DEBUG: {message}\n");
    public override void WriteVerboseLine(string message) => _output("stdout", $"VERBOSE: {message}\n");
    public override void WriteWarningLine(string message) => _output("stdout", $"WARNING: {message}\n");
    public override void WriteProgress(long sourceId, ProgressRecord record) { }

    public override string ReadLine() => throw new NotSupportedException(NoInput);
    public override SecureString ReadLineAsSecureString() => throw new NotSupportedException(NoInput);
    public override Dictionary<string, PSObject> Prompt(string caption, string message, Collection<FieldDescription> descriptions)
        => throw new NotSupportedException(NoInput);
    public override int PromptForChoice(string caption, string message, Collection<ChoiceDescription> choices, int defaultChoice)
        => throw new NotSupportedException(NoInput);
    public override PSCredential PromptForCredential(string caption, string message, string userName, string targetName)
        => throw new NotSupportedException(NoInput);
    public override PSCredential PromptForCredential(string caption, string message, string userName, string targetName,
        PSCredentialTypes allowedCredentialTypes, PSCredentialUIOptions options)
        => throw new NotSupportedException(NoInput);
}
