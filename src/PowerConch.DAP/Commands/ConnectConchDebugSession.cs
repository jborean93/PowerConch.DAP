using System;
using System.IO;
using System.Management.Automation;
using System.Net;
using System.Text.Json;
using System.Threading;

namespace PowerConch.DAP.Commands;

/// <summary>Connects to a client and runs the script it launches, how the debug adapter runs one in a new pwsh.</summary>
[Cmdlet(VerbsCommunications.Connect, "ConchDebugSession", DefaultParameterSetName = TcpSet)]
public sealed class ConnectConchDebugSession : ConchDebugSessionCommand
{
    [Parameter(Mandatory = true, Position = 0, ParameterSetName = TcpSet)]
    [ValidateRange(1, IPEndPoint.MaxPort)]
    public int Port { get; set; }

    private protected override int TcpPort => Port;

    private protected override void Run(EndPoint endpoint, CancellationToken cancellationToken)
    {
        // Like one started in the user's profile.
        AttachListener.Stop();

        using Stream stream = DapSocket.GetStream(DapSocket.Connect(endpoint, cancellationToken));
        using (cancellationToken.Register(stream.Dispose))
        {
            DapSession session = new(stream, SessionState.Path.CurrentFileSystemLocation.ProviderPath);
            try
            {
                session.Run();
            }
            catch (Exception) when (cancellationToken.IsCancellationRequested)
            {
                // Ctrl+C closed the client to stop the read.
            }
            catch (Exception e) when (e is IOException or InvalidDataException or JsonException)
            {
                ThrowTerminatingError(new ErrorRecord(e, "DapProtocolError", ErrorCategory.ProtocolError, null));
            }
        }
    }
}
