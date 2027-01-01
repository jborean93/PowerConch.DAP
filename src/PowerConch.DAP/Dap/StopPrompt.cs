using System;
using System.Diagnostics;
using System.Linq;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Reflection;
using System.Threading;

namespace PowerConch.DAP;

/// <summary>
/// PSReadLine's public static API for the prompt while a script is stopped,
/// found at runtime as the console loads PSReadLine itself. The prompt reads
/// lines in a runspace of its own, see DapSession.Prompt.cs.
/// </summary>
internal static class StopPrompt
{
    private static readonly object s_lock = new();
    private static bool s_loaded;
    private static Func<Runspace, EngineIntrinsics, CancellationToken, bool?, string>? s_readLine;

    /// <summary>
    /// Whether stdin and stdout are a terminal. A minishell, pwsh { }, has
    /// the terminal as stdin but when its output is captured its stdout is
    /// the CLIXML it sends the process that started it.
    /// </summary>
    public static bool IsTerminal => !Console.IsInputRedirected && !Console.IsOutputRedirected;

    /// <summary>Whether PSReadLine is loaded in the process with the ReadLine this uses.</summary>
    public static bool Load()
    {
        lock (s_lock)
        {
            if (s_loaded)
            {
                return s_readLine is not null;
            }

            // PSReadLine before 2.4, like in PowerShell 7.4 and 7.5, has a 2 at the end of its assembly's name.
            Type? psrl = AppDomain.CurrentDomain.GetAssemblies()
                .FirstOrDefault(a => a.GetName().Name is "Microsoft.PowerShell.PSReadLine" or "Microsoft.PowerShell.PSReadLine2")
                ?.GetType("Microsoft.PowerShell.PSConsoleReadLine");
            if (psrl is null)
            {
                // It may be loaded later, like by the console once it reaches its prompt.
                return false;
            }
            s_loaded = true;
            try
            {
                s_readLine = psrl.GetMethod(
                        "ReadLine",
                        BindingFlags.Public | BindingFlags.Static,
                        [typeof(Runspace), typeof(EngineIntrinsics), typeof(CancellationToken), typeof(bool?)])
                    ?.CreateDelegate<Func<Runspace, EngineIntrinsics, CancellationToken, bool?, string>>();
            }
            catch (ArgumentException)
            {
                s_readLine = null;
            }
            return s_readLine is not null;
        }
    }

    /// <summary>
    /// Reads a line in the runspace, empty when cancelled. A cancelled read
    /// only returns once it reads a key, PSReadLine drops that key, and keeps
    /// the line it had and puts it back at its next read.
    /// </summary>
    public static string ReadLine(Runspace runspace, EngineIntrinsics engine, CancellationToken cancellationToken)
        => s_readLine!(runspace, engine, cancellationToken, null);

    /// <summary>Whether PSReadLine is reading a line further up the stack of this thread, it cannot read another one then.</summary>
    public static bool IsReading() => new StackTrace().GetFrames()
        .Any(f => f.GetMethod()?.DeclaringType?.FullName == "Microsoft.PowerShell.PSConsoleReadLine");

    /// <summary>The prompt function's output without the [DBG]: the debugger adds to the default prompt while stopped.</summary>
    public static string GetPrompt()
    {
        using PowerShell ps = PowerShell.Create(RunspaceMode.CurrentRunspace);
        string prompt;
        try
        {
            prompt = ps.AddCommand("prompt").Invoke<string>().FirstOrDefault() ?? "PS> ";
        }
        catch (RuntimeException)
        {
            prompt = "PS> ";
        }
        return prompt.StartsWith("[DBG]: ", StringComparison.Ordinal) ? prompt["[DBG]: ".Length..] : prompt;
    }
}
