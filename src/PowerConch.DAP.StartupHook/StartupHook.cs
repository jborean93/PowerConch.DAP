using System;
using System.IO;
using System.Reflection;

/// <summary>
/// Run by .NET before Main in each process started with DOTNET_STARTUP_HOOKS,
/// PowerConch.DAP sets it for the processes a debugged script starts. In a
/// pwsh it loads the module like its psm1 does, through
/// PowerConch.DAP.Loader into the module's load context so MonoMod and the
/// module's other dependencies stay out of the default one, and starts
/// PowerConch.DAP.SubprocessDebugger. Any other process is left alone.
/// </summary>
/// <remarks>
/// .NET requires the StartupHook class outside of any namespace.
/// </remarks>
internal static class StartupHook
{
    private const string EndpointVariable = "POWERCONCH_DAP_SUBPROCESS";

    public static void Initialize()
    {
        try
        {
            string? endpoint = Environment.GetEnvironmentVariable(EndpointVariable);
            if (string.IsNullOrEmpty(endpoint) || Assembly.GetEntryAssembly()?.GetName().Name != "pwsh")
            {
                return;
            }

            string dir = Path.GetDirectoryName(typeof(StartupHook).Assembly.Location);
            Assembly loader = Assembly.LoadFrom(Path.Combine(dir, "PowerConch.DAP.Loader.dll"));
            Assembly module = (Assembly)loader
                .GetType("PowerConch.DAP.Loader.LoadContext", throwOnError: true)
                .GetMethod("Initialize", BindingFlags.Public | BindingFlags.Static)
                .Invoke(null, ["PowerConch.DAP"]);
            module
                .GetType("PowerConch.DAP.SubprocessDebugger", throwOnError: true)
                .GetMethod("Start", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
                .Invoke(null, [endpoint]);
        }
        catch (Exception)
        {
            // A debugger that cannot start must never stop the process from running.
        }
    }
}
