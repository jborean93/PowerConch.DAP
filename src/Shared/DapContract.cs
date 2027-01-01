namespace PowerConch.DAP;

/// <summary>What the debug adapter and the debuggee, the module, must agree on. They are released separately.</summary>
internal static class DapContract
{
    /// <summary>The launch or attach argument the adapter gives the debuggee with the endpoint subprocesses tell they wait at.</summary>
    public const string SubprocessEndpointArgument = "__subprocessEndpoint";
}
