using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;

namespace PowerConch.DAP.Commands;

/// <summary>A process a client can attach to.</summary>
public sealed class ConchDebugProcess
{
    internal ConchDebugProcess(int processId, string endpoint)
    {
        ProcessId = processId;
        Endpoint = endpoint;
    }

    public int ProcessId { get; }

    /// <summary>Where it listens, unix: and the path of a socket or an IP address and port.</summary>
    public string Endpoint { get; }
}

/// <summary>
/// Makes another PowerShell process listen for a client without running
/// anything in it first, how the debug adapter attaches to a process id. It
/// connects to the process like Enter-PSHostProcess and runs itself there
/// with the id of that process, which starts the listener.
/// </summary>
[Cmdlet(VerbsLifecycle.Enable, "ConchDebugProcess")]
[OutputType(typeof(ConchDebugProcess))]
public sealed class EnableConchDebugProcess : PSCmdlet
{
    private const int OpenTimeoutMilliseconds = 5000;

    // How long the connection to this process can take to close, see RestoreNativeCommands.
    private static readonly TimeSpan s_closeTimeout = TimeSpan.FromSeconds(30);

    // Checked before the module is imported, its manifest's error does not say which process is too old.
    private const string TargetScript = """
        param ($Module, $Id, $UnixSocketPath)

        $ErrorActionPreference = 'Stop'
        $version = $PSVersionTable.PSVersion
        if ($version.Major -lt 7 -or ($version.Major -eq 7 -and $version.Minor -lt 4)) {
            throw "Process $Id runs PowerShell $version, it must be 7.4 or newer to be debugged"
        }
        Import-Module -Name $Module
        Enable-ConchDebugProcess -Id $Id -UnixSocketPath $UnixSocketPath
        """;

    [Parameter(Mandatory = true, Position = 0)]
    public int Id { get; set; }

    [Parameter(Mandatory = true)]
    public string UnixSocketPath { get; set; } = "";

    protected override void EndProcessing()
    {
        string socketPath = GetUnresolvedProviderPathFromPSPath(UnixSocketPath);
        try
        {
            WriteObject(Id == Environment.ProcessId ? EnableThisProcess(socketPath) : EnableProcess(socketPath));
        }
        catch (Exception e) when (e is InvalidOperationException or ArgumentException or SocketException or RuntimeException)
        {
            ThrowTerminatingError(new ErrorRecord(e, "EnableDebugProcessFailed", ErrorCategory.InvalidOperation, Id));
        }
    }

    private ConchDebugProcess EnableThisProcess(string socketPath)
    {
        bool fromConnection = false;
        // The runspace of the connection only runs this and closes, it is not one to debug.
        if (Host.Name == "ServerRemoteHost")
        {
            RunspaceOpenHook.Ignore(Runspace.DefaultRunspace);
            fromConnection = true;
        }
        AttachListener listener;
        try
        {
            listener = AttachListener.StartOnce(
                new UnixDomainSocketEndPoint(socketPath),
                SessionState.Path.CurrentFileSystemLocation.ProviderPath);
        }
        finally
        {
            // Also when it fails, the connection was made.
            if (fromConnection)
            {
                RestoreNativeCommands();
            }
        }
        if (listener.HookError is string error)
        {
            WriteWarning($"Runspaces opened from now on cannot be debugged: {error}");
        }
        return new ConchDebugProcess(Id, DapSocket.Format(listener.EndPoint));
    }

    // shortcut: PowerShell marks the process as a remoting server when it is connected to and never takes that back, the
    // programs run at its prompt then do not get the terminal, like an editor or another pwsh. The mark is internal,
    // remove this once PowerShell does not leave it set after Enter-PSHostProcess.
    private void RestoreNativeCommands()
    {
        // A process that is a server by itself, like a job's, has a runspace of its client.
        if (RunspaceOpenHook.GetOpened().Any(r => r.Name == "RemoteHost"))
        {
            return;
        }
        PropertyInfo? isServerSide = typeof(PSObject).Assembly
            .GetType("System.Management.Automation.NativeCommandProcessor")
            ?.GetProperty("IsServerSide", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        if (isServerSide is null)
        {
            WriteWarning("Programs run in the process may not get its terminal: NativeCommandProcessor.IsServerSide was not found in this PowerShell version");
            return;
        }
        isServerSide.SetValue(null, false);
        // It is marked again as the connection closes, which is once this has returned.
        new Thread(() =>
        {
            Stopwatch waited = Stopwatch.StartNew();
            while (waited.Elapsed < s_closeTimeout)
            {
                if (isServerSide.GetValue(null) is true)
                {
                    isServerSide.SetValue(null, false);
                    return;
                }
                Thread.Sleep(10);
            }
        })
        {
            IsBackground = true,
            Name = "PowerConch connection close",
        }.Start();
    }

    private ConchDebugProcess EnableProcess(string socketPath)
    {
        ThrowIfNotHostProcess();

        using Runspace runspace = RunspaceFactory.CreateRunspace(new NamedPipeConnectionInfo(Id, "", OpenTimeoutMilliseconds));
        try
        {
            runspace.Open();
        }
        catch (RuntimeException e)
        {
            // It only takes one connection at a time, its own error says nothing about the process.
            throw new InvalidOperationException(
                $"Failed to connect to PowerShell process {Id}, it may belong to another user or already be used by Enter-PSHostProcess: {(e.InnerException ?? e).Message}",
                e);
        }

        string module = Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(typeof(EnableConchDebugProcess).Assembly.Location)!, "..", "..", "PowerConch.DAP.psd1"));
        using PowerShell ps = PowerShell.Create(runspace);
        Collection<PSObject> result = ps.AddScript(TargetScript)
            .AddArgument(module)
            .AddArgument(Id)
            .AddArgument(socketPath)
            .Invoke();
        foreach (WarningRecord warning in ps.Streams.Warning)
        {
            WriteWarning(warning.Message);
        }
        // Deserialized, it is not the type this process has.
        return result.LastOrDefault()?.Properties["Endpoint"]?.Value is string endpoint
            ? new ConchDebugProcess(Id, endpoint)
            : throw new InvalidOperationException($"PowerShell process {Id} did not start listening for a debugger");
    }

    private void ThrowIfNotHostProcess()
    {
        string name;
        try
        {
            using Process process = Process.GetProcessById(Id);
            name = process.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            throw new InvalidOperationException($"Process {Id} does not exist", e);
        }

        using PowerShell ps = PowerShell.Create(RunspaceMode.CurrentRunspace);
        ps.AddCommand(@"Microsoft.PowerShell.Core\Get-PSHostProcessInfo")
            .AddParameter("Id", Id)
            .AddParameter("ErrorAction", ActionPreference.Ignore);
        if (ps.Invoke().Count == 0)
        {
            throw new InvalidOperationException(
                $"Process {Id} '{name}' is not a PowerShell process that can be attached to, one started with POWERSHELL_DIAGNOSTICS_OPTOUT cannot be");
        }
    }
}
