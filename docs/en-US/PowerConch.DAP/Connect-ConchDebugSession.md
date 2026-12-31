---
document type: cmdlet
external help file: PowerConch.DAP.dll-Help.xml
HelpUri: https://www.github.com/jborean93/PowerConch.DAP/blob/main/docs/en-US/PowerConch.DAP/Connect-ConchDebugSession.md
Module Name: PowerConch.DAP
ms.date: ''
PlatyPS schema version: 2024-05-01
---

# Connect-ConchDebugSession

## SYNOPSIS

Connects to a waiting editor to debug a script in this PowerShell session.

## SYNTAX

### Tcp (Default)

```
Connect-ConchDebugSession [-Port] <int> [-Address <ipaddress>] [<CommonParameters>]
```

### UnixSocket

```
Connect-ConchDebugSession -UnixSocketPath <string> [<CommonParameters>]
```

## ALIASES

## DESCRIPTION

The `Connect-ConchDebugSession` cmdlet connects to an editor that is waiting for a connection, then runs and debugs the script the editor requests.
It returns once the editor disconnects, a script that is still running is stopped.

The debug adapter uses this cmdlet in the PowerShell process it starts for a script, it is not normally run by hand.
Use `Start-ConchDebugSession` to create a listener for an editor to "attach" to the existing session.

## EXAMPLES

### Example 1: Connect to a port

```powershell
Connect-ConchDebugSession 5678
```

Connects to an editor waiting on port 5678 of this computer.

### Example 2: Connect to a Unix domain socket

```powershell
Connect-ConchDebugSession -UnixSocketPath ./debug.sock
```

Connects to an editor waiting on the socket `debug.sock` in the current directory.

## PARAMETERS

### -Address

The IP address of the waiting editor, a host name is not accepted.
Defaults to the loopback address `127.0.0.1`.
The editor can run any script as the current user, only connect to one that is trusted.

```yaml
Type: System.Net.IPAddress
DefaultValue: 127.0.0.1
SupportsWildcards: false
Aliases: []
ParameterSets:
- Name: Tcp
  Position: Named
  IsRequired: false
  ValueFromPipeline: false
  ValueFromPipelineByPropertyName: false
  ValueFromRemainingArguments: false
DontShow: false
AcceptedValues: []
HelpMessage: ''
```

### -Port

The TCP port the editor waits on.

```yaml
Type: System.Int32
DefaultValue: 0
SupportsWildcards: false
Aliases: []
ParameterSets:
- Name: Tcp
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

The path of the Unix domain socket the editor waits on.
A relative path is from the current location.

```yaml
Type: System.String
DefaultValue: ''
SupportsWildcards: false
Aliases: []
ParameterSets:
- Name: UnixSocket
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

## NOTES

The editor can run any script as the current user, only connect to one that is trusted.

## RELATED LINKS

- [Start-ConchDebugSession](./Start-ConchDebugSession.md)
- [Start-ConchDebugAdapter](./Start-ConchDebugAdapter.md)
- [Debug Adapter Protocol](https://microsoft.github.io/debug-adapter-protocol/)
