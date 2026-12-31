using System;
using System.Text.Json.Nodes;

namespace PowerConch.DAP;

/// <summary>Reads the arguments of a DAP request.</summary>
internal static class DapArguments
{
    /// <summary>
    /// Gets a bool argument or the default if it is not set, anything else
    /// is an error for the client that names the command it was sent with.
    /// </summary>
    public static bool GetBool(this JsonObject args, string command, string name, bool defaultValue) => args[name] switch
    {
        null => defaultValue,
        JsonValue v when v.TryGetValue(out bool b) => b,
        _ => throw new ArgumentException($"The {command} {name} must be true or false"),
    };
}
