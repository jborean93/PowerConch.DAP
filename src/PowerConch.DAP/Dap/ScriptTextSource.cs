using System;
using System.Collections.Generic;
using System.Management.Automation;
using System.Management.Automation.Language;
using System.Management.Automation.Runspaces;
using System.Reflection;

namespace PowerConch.DAP;

/// <summary>
/// Runs a script block that PowerShell runs from its text, like
/// ForEach-Object -Parallel, Start-ThreadJob, Start-Job and pwsh { } do,
/// from the block literal with that text, so its breakpoints hit and its
/// frames are the file's. Running from the file changes what the block sees,
/// like $PSCommandPath, from what it would without the debugger, the
/// injectScriptBlockSource launch argument false turns it off.
/// </summary>
/// <remarks>
/// shortcut: a script command is parsed from its text on the pipeline's
/// thread after the runspace raised AvailabilityChanged Busy on that thread.
/// The handler reads the running pipeline through the internal
/// Runspace.GetCurrentlyRunningPipeline and replaces the text of a command
/// whose text is a known block with a wrapper that runs that block, through
/// the private backing field of Command.CommandText. Matched by text, the
/// text of more than one block runs from its text, which of them it is is
/// not known. Remove once PowerShell keeps the Ast of the blocks it runs from
/// text.
/// </remarks>
internal static class ScriptTextSource
{
    /// <summary>In the wrapper's text, frames of a script with it are left out of the call stack.</summary>
    internal const string Marker = "__PowerConchBlock";

    private static readonly MethodInfo? s_runningPipeline = typeof(Runspace).GetMethod(
        "GetCurrentlyRunningPipeline",
        BindingFlags.NonPublic | BindingFlags.Instance,
        Type.EmptyTypes);

    private static readonly FieldInfo? s_commandText = typeof(Command).GetField(
        "<CommandText>k__BackingField",
        BindingFlags.NonPublic | BindingFlags.Instance);

    /// <summary>A block literal, its lines and the key the wrapper gets it with.</summary>
    internal sealed record Block(string Path, int StartLine, int EndLine, string Key);

    /// <summary>Why blocks cannot be run from their file in this PowerShell version, null when they can.</summary>
    public static string? Unavailable => s_runningPipeline?.ReturnType != typeof(Pipeline)
        ? "Runspace.GetCurrentlyRunningPipeline was not found in this PowerShell version"
        : s_commandText?.FieldType != typeof(string)
            ? "Command.CommandText has no backing field in this PowerShell version"
            : null;

    /// <summary>The block literals of the files by their text, ToString() of the block.</summary>
    public static Dictionary<string, List<Block>> Index(IEnumerable<KeyValuePair<string, Ast>> files)
    {
        Dictionary<string, List<Block>> index = new(StringComparer.Ordinal);
        foreach ((string path, Ast source) in files)
        {
            foreach (Ast found in source.FindAll(a => a is ScriptBlockExpressionAst, searchNestedScriptBlocks: true))
            {
                IScriptExtent extent = ((ScriptBlockExpressionAst)found).ScriptBlock.Extent;
                if (extent.Text.Length < 2)
                {
                    continue;
                }

                // The same key for the same block so a parse of the file again does not add more. The block
                // stays reachable by a command already changed, a PowerShell can be invoked again.
                string key = $"{Marker}:{path}:{extent.StartOffset}";
                AppContext.SetData(key, ((ScriptBlockExpressionAst)found).ScriptBlock);
                string text = extent.Text[1..^1];
                if (!index.TryGetValue(text, out List<Block>? blocks))
                {
                    index[text] = blocks = [];
                }
                blocks.Add(new Block(path, extent.StartLineNumber, extent.EndLineNumber, key));
            }
        }
        return index;
    }

    /// <summary>
    /// Changes the script commands of the runspace's running pipeline whose
    /// text is that of one block in the index. sameText is called with the
    /// text and the blocks when more than one has it, the command is left.
    /// </summary>
    public static void Replace(Runspace runspace, Dictionary<string, List<Block>> index, Action<string, List<Block>> sameText)
    {
        if (index.Count == 0 || s_runningPipeline?.Invoke(runspace, null) is not Pipeline pipeline)
        {
            return;
        }
        foreach (Command command in pipeline.Commands)
        {
            if (command.IsScript && index.TryGetValue(command.CommandText, out List<Block>? blocks))
            {
                if (blocks.Count == 1)
                {
                    s_commandText!.SetValue(command, GetWrapper(blocks[0].Key));
                }
                else
                {
                    sameText(command.CommandText, blocks);
                }
            }
        }
    }

    /// <summary>
    /// A frame in the wrapper, by the full text of its script as a step can
    /// stop at a position without the marker, like the closing brace of its
    /// end block.
    /// </summary>
    public static bool IsWrapperFrame(CallStackFrame frame)
        => frame.ScriptName is null
            && frame.Position?.StartScriptPosition.GetFullScript()?.Contains(Marker, StringComparison.Ordinal) == true;

    /// <summary>
    /// Runs the block with the command's arguments and streams its input to
    /// it, like the command would have. The block is dot-sourced, its
    /// variables are in the scope the command runs in, which has $_ for
    /// ForEach-Object -Parallel, and a new block is made each time so it is
    /// bound to that runspace like a parse of the text would be.
    /// </summary>
    private static string GetWrapper(string key)
    {
        string block = $"[System.AppContext]::GetData('{CodeGeneration.EscapeSingleQuotedStringContent(key)}').GetScriptBlock()";
        return $"begin {{ ${Marker} = {{ . ({block}) @args }}.GetSteppablePipeline([System.Management.Automation.CommandOrigin]::Internal, $args); " +
            $"${Marker}.Begin($MyInvocation.ExpectingInput) }} " +
            $"process {{ if ($MyInvocation.ExpectingInput) {{ ${Marker}.Process($_) }} else {{ ${Marker}.Process() }} }} " +
            $"end {{ ${Marker}.End() }}";
    }
}
