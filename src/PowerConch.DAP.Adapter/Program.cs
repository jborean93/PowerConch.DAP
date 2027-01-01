using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace PowerConch.DAP;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args is ["--version"])
        {
            Console.WriteLine(typeof(Program).Assembly
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);
            return 0;
        }
        if (args is ["processes", .. string[] options])
        {
            return ListProcesses(options);
        }
        if (args.Length > 0)
        {
            Console.Error.WriteLine($"Unknown argument '{args[0]}', the debug adapter is started without any and uses stdin and stdout");
            return 2;
        }

        using Stream input = Console.OpenStandardInput();
        using Stream output = Console.OpenStandardOutput();
        try
        {
            new DapAdapter(input, output).Run();
            return 0;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException)
        {
            Console.Error.WriteLine($"The debug adapter failed to read the client's messages: {e.Message}");
            return 1;
        }
    }

    /// <summary>
    /// Writes the processes an attach can have the processId of as JSON, for a
    /// client to choose from before it starts a session.
    /// </summary>
    private static int ListProcesses(string[] options)
    {
        int within = 0;
        if (options.Length > 0
            && (options is not ["--within", string id]
                || !int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out within)
                || within == 0))
        {
            Console.Error.WriteLine("The processes command only has the option --within with the id of a process");
            return 2;
        }

        List<HostProcess> processes = within == 0 ? HostProcesses.Get() : HostProcesses.GetWithin(within);
        JsonObject result = new()
        {
            ["processes"] = new JsonArray([.. processes.Select(p => p.ToJson())]),
            // The one to attach to without asking.
            ["selected"] = within == 0 ? null : HostProcesses.Select(processes)?.Id,
        };
        using Stream output = Console.OpenStandardOutput();
        // Not the encoding of the console, on Windows that is not UTF-8.
        output.Write(Encoding.UTF8.GetBytes(result.ToJsonString() + "\n"));
        return 0;
    }
}
