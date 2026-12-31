using System;
using System.IO;
using System.Reflection;
using System.Text.Json;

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
}
