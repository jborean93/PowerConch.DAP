---
document type: cmdlet
external help file: PowerConch.DAP.dll-Help.xml
HelpUri: https://www.github.com/jborean93/PowerConch.DAP/blob/main/docs/en-US/PowerConch.DAP/Enable-ConchDebugProcess.md
Module Name: PowerConch.DAP
ms.date: ''
PlatyPS schema version: 2024-05-01
---

# Enable-ConchDebugProcess

## SYNOPSIS

Makes another PowerShell process listen for an editor to attach.

## SYNTAX

### __AllParameterSets

```
Enable-ConchDebugProcess [-Id] <int> -UnixSocketPath <string> [<CommonParameters>]
```

## ALIASES

## DESCRIPTION

The `Enable-ConchDebugProcess` cmdlet connects to a PowerShell process that is already running, like `Enter-PSHostProcess` does, and starts a listener in it for an editor to attach to.
Nothing has to be run in that process first and what it is running carries on.

The debug adapter runs this for an `attach` request with a `processId`, it is only needed by itself for a client that connects to the socket without the adapter.
Use [Start-ConchDebugSession](./Start-ConchDebugSession.md) to listen in the current session.

All the runspaces of the process can be debugged, the ones already open and any opened afterwards.
The listener is for one client. It ends when that client disconnects, or after 30 seconds if none connects.
If the process already listens because of `Start-ConchDebugSession`, that listener is used and is left listening.


## DESCRIPTION

The `Enable-ConchDebugProcess` cmdlet connects to a PowerShell process that is already running, like `Enter-PSHostProcess` does, and starts a listener in it for an editor to attach to.
Nothing has to be run in that process first and what it is running carries on.

The debug adapter runs this for an `attach` request with a `processId`, it is only needed by itself for a client that connects to the socket without the adapter.
Use [Start-ConchDebugSession](./Start-ConchDebugSession.md) to listen in the current session.

All the runspaces of the process can be debugged, the ones already open and any opened afterwards.
The listener is for one client. It ends when that client disconnects, or after 30 seconds if none connects.
If the process already listens because of `Start-ConchDebugSession`, that listener is used and is left listening.

## EXAMPLES

### Example 1: Listen in another process

```powershell
Enable-ConchDebugProcess -Id 1234 -UnixSocketPath /tmp/debug.sock
```

Makes the PowerShell process `1234` listen on the socket `/tmp/debug.sock` and outputs the endpoint to connect to.

## PARAMETERS

### -Id

The id of the PowerShell process to debug.
It must be PowerShell 7.4 or newer and run as the same user.

```yaml
Type: System.Int32
DefaultValue: ''
SupportsWildcards: false
Aliases: []
ParameterSets:
- Name: (All)
  Position: 0
  IsRequired: true
  ValueFromPipeline: false
  ValueFromPipelineByPropertyName: false
  ValueFromRemainingArguments: false
DontShow: false
AcceptedValues: []
HelpMessage: ''
```

### -UnixSocketPath

The path of the Unix domain socket the process listens on, it is created and must not exist yet.
A relative path is from the current location.
The operating system limits the length of the full path to about 100 characters.
It is not used when the process already listens, see `Endpoint` of the output.

```yaml
Type: System.String
DefaultValue: ''
SupportsWildcards: false
Aliases: []
ParameterSets:
- Name: (All)
  Position: Named
  IsRequired: true
  ValueFromPipeline: false
  ValueFromPipelineByPropertyName: false
  ValueFromRemainingArguments: false
DontShow: false
AcceptedValues: []
HelpMessage: ''
```

### CommonParameters

This cmdlet supports the common parameters: -Debug, -ErrorAction, -ErrorVariable,
-InformationAction, -InformationVariable, -OutBuffer, -OutVariable, -PipelineVariable,
-ProgressAction, -Verbose, -WarningAction, and -WarningVariable. For more information, see
[about_CommonParameters](https://go.microsoft.com/fwlink/?LinkID=113216).

## INPUTS

## OUTPUTS

### PowerConch.DAP.Commands.ConchDebugProcess

The `ProcessId` of the process and the `Endpoint` it listens on, `unix:` and the path of the socket or an IP address and port.

## NOTES

The `PowerConch.DAP` module is loaded in the process and stays loaded until it ends.
A process started with the environment variable `POWERSHELL_DIAGNOSTICS_OPTOUT` set cannot be connected to.

## RELATED LINKS

- [Start-ConchDebugSession](./Start-ConchDebugSession.md)
- [Debug Adapter Protocol](https://microsoft.github.io/debug-adapter-protocol/)
