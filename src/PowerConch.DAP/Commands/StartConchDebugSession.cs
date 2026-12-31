using System;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Net;
using System.Threading;

namespace PowerConch.DAP.Commands;

/// <summary>Listens in the background for a client that attaches to this process.</summary>
[Cmdlet(VerbsLifecycle.Start, "ConchDebugSession", DefaultParameterSetName = TcpSet)]
public sealed class StartConchDebugSession : ConchDebugSessionCommand
{
    [Parameter(Position = 0, ParameterSetName = TcpSet)]
    [ValidateRange(IPEndPoint.MinPort, IPEndPoint.MaxPort)]
    public int Port { get; set; }

    [Parameter]
    public SwitchParameter Wait { get; set; }

    private protected override int TcpPort => Port;

    private protected override void Run(EndPoint endpoint, CancellationToken cancellationToken)
    {
        AttachListener listener;
        try
        {
            listener = AttachListener.Start(
                endpoint,
                Runspace.DefaultRunspace,
                SessionState.Path.CurrentFileSystemLocation.ProviderPath);
        }
        catch (InvalidOperationException e)
        {
            ThrowTerminatingError(new ErrorRecord(e, "AlreadyDebugged", ErrorCategory.ResourceBusy, endpoint));
            return;
        }

        if (listener.HookError is string error)
        {
            WriteWarning($"Runspaces opened from now on cannot be debugged: {error}");
        }
        if (listener.Target.Configured.IsSet)
        {
            return;
        }

        // Shown like Write-Host so it is not part of the output of a script that calls this.
        string message = Wait
            ? $"Waiting for a debugger to attach to {listener.EndPoint}"
            : $"A debugger can attach to {listener.EndPoint}";
        WriteInformation(new HostInformationMessage { Message = message }, ["PSHOST"]);
        if (Wait)
        {
            listener.Target.Configured.Wait(cancellationToken);
        }
    }
}
