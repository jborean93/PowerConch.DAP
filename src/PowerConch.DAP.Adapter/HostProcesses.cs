using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;

namespace PowerConch.DAP;

/// <summary>A PowerShell process that can be attached to.</summary>
/// <param name="Id">The process id.</param>
/// <param name="Name">The name of the process, normally pwsh.</param>
/// <param name="CommandLine">How it was started, empty when that cannot be read.</param>
/// <param name="Parents">The ids of the processes it was started from, the closest first.</param>
internal sealed record HostProcess(int Id, string Name, string CommandLine, int[] Parents)
{
    /// <summary>Start-Job runs its process as a server, it never reads the terminal it was started in.</summary>
    public bool IsJob { get; } = CommandLine.Contains(" -s -NoLogo", StringComparison.OrdinalIgnoreCase);

    public JsonObject ToJson() => new()
    {
        ["processId"] = Id,
        ["name"] = Name,
        ["commandLine"] = CommandLine,
        ["parents"] = new JsonArray([.. Parents.Select(p => JsonValue.Create(p))]),
        ["isJob"] = IsJob,
    };
}

/// <summary>
/// Finds the PowerShell processes that can be attached to by the named pipe
/// each listens on for Enter-PSHostProcess, like Get-PSHostProcessInfo does.
/// </summary>
/// <remarks>
/// shortcut: the name of the pipe, PSHost.start time.process id.app domain.process
/// name, is not documented. It is used so a client can list the processes
/// without starting PowerShell, run Get-PSHostProcessInfo if it changes.
/// </remarks>
internal static class HostProcesses
{
    private const string PipePrefix = "PSHost.";

    /// <summary>All of them, Windows PowerShell is left out as the debugger needs PowerShell 7.4.</summary>
    public static List<HostProcess> Get()
    {
        // .NET has the named pipes of Linux and macOS as sockets in the temp directory.
        (string dir, string prefix) = OperatingSystem.IsWindows()
            ? (@"\\.\pipe\", PipePrefix)
            : (Path.GetTempPath(), "CoreFxPipe_" + PipePrefix);

        Dictionary<int, HostProcess> found = [];
        foreach (string pipe in Directory.GetFiles(dir, prefix + "*"))
        {
            string[] parts = Path.GetFileName(pipe)[prefix.Length..].Split('.', 4);
            if (parts.Length != 4
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int id)
                || parts[3].Equals("powershell", StringComparison.OrdinalIgnoreCase)
                || found.ContainsKey(id))
            {
                continue;
            }
            // One that was killed leaves its pipe on Linux and macOS, its id can be another process by now.
            if (GetName(id) == parts[3])
            {
                found[id] = new HostProcess(id, parts[3], ProcessInfo.GetCommandLine(id), GetParents(id));
            }
        }
        return [.. found.Values.OrderBy(p => p.Id)];
    }

    /// <summary>
    /// The ones that are the process or were started from it, like the shell
    /// of a terminal, the innermost first and jobs last.
    /// </summary>
    public static List<HostProcess> GetWithin(int processId) =>
    [
        .. Get()
            .Where(p => p.Id == processId || p.Parents.Contains(processId))
            .OrderBy(p => p.IsJob)
            .ThenByDescending(p => p.Parents.Length),
    ];

    /// <summary>
    /// The one of GetWithin that reads the terminal. With nested ones, pwsh
    /// run at the prompt of another, it is the innermost as the others wait
    /// for it to exit. Null when they are not all nested, like with one in the
    /// background, or there is only a job.
    /// </summary>
    public static HostProcess? Select(List<HostProcess> within)
    {
        List<HostProcess> shells = [.. within.Where(p => !p.IsJob)];
        return shells.Count > 0 && shells.Skip(1).All(outer => shells[0].Parents.Contains(outer.Id)) ? shells[0] : null;
    }

    private static string? GetName(int id)
    {
        try
        {
            using Process process = Process.GetProcessById(id);
            return process.ProcessName;
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static int[] GetParents(int id)
    {
        List<int> parents = [];
        int current = id;
        while (ProcessInfo.GetParentId(current) is int parent && parent > 0 && parent != id && !parents.Contains(parent))
        {
            parents.Add(parent);
            current = parent;
        }
        return [.. parents];
    }
}
