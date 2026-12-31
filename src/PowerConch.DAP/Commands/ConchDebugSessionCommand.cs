using System;
using System.Management.Automation;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace PowerConch.DAP.Commands;

/// <summary>A cmdlet that debugs this process over a TCP port or Unix domain socket.</summary>
public abstract class ConchDebugSessionCommand : PSCmdlet, IDisposable
{
    private protected const string TcpSet = "Tcp";
    private protected const string UnixSocketSet = "UnixSocket";

    private readonly CancellationTokenSource _cancel = new();

    [Parameter(ParameterSetName = TcpSet)]
    [ValidateNotNull]
    public IPAddress Address { get; set; } = IPAddress.Loopback;

    [Parameter(Mandatory = true, ParameterSetName = UnixSocketSet)]
    public string UnixSocketPath { get; set; } = "";

    private protected abstract int TcpPort { get; }

    private protected abstract void Run(EndPoint endpoint, CancellationToken cancellationToken);

    protected override void EndProcessing()
    {
        try
        {
            EndPoint endpoint = ParameterSetName == UnixSocketSet
                ? new UnixDomainSocketEndPoint(GetUnresolvedProviderPathFromPSPath(UnixSocketPath))
                : new IPEndPoint(Address, TcpPort);
            Run(endpoint, _cancel.Token);
        }
        catch (OperationCanceledException)
        {
            // Ctrl+C.
        }
        catch (ArgumentException e)
        {
            // Like a socket path longer than the OS allows.
            ThrowTerminatingError(new ErrorRecord(e, "InvalidEndpoint", ErrorCategory.InvalidArgument, null));
        }
        catch (SocketException e)
        {
            ThrowTerminatingError(new ErrorRecord(e, "DapConnectionError", ErrorCategory.ConnectionError, null));
        }
    }

    protected override void StopProcessing() => _cancel.Cancel();

    public void Dispose() => _cancel.Dispose();
}
