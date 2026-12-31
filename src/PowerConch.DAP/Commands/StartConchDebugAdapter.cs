using System;
using System.IO;
using System.Management.Automation;

namespace PowerConch.DAP.Commands;

[Cmdlet(VerbsLifecycle.Start, "ConchDebugAdapter")]
public sealed class StartConchDebugAdapter : PSCmdlet
{
    protected override void EndProcessing()
    {
        // The debuggee runs with this pwsh and this copy of the module, bin/<tfm>/../../<module>.psd1.
        string assemblyDir = Path.GetDirectoryName(typeof(StartConchDebugAdapter).Assembly.Location)!;
        string modulePath = Path.GetFullPath(Path.Combine(assemblyDir, "..", "..", "PowerConch.DAP.psd1"));
        string pwshPath = Environment.ProcessPath
            ?? throw new InvalidOperationException("Failed to find the path of the pwsh executable");

        // The raw streams, anything PowerShell writes to its console would corrupt the DAP messages.
        using Stream input = Console.OpenStandardInput();
        using Stream output = Console.OpenStandardOutput();
        try
        {
            new DapAdapter(input, output, pwshPath, modulePath).Run();
        }
        catch (Exception e) when (e is IOException or InvalidDataException or System.Text.Json.JsonException)
        {
            ThrowTerminatingError(new ErrorRecord(e, "DapProtocolError", ErrorCategory.ProtocolError, null));
        }
    }
}
