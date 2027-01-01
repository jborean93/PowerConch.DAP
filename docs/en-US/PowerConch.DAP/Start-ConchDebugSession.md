---
document type: cmdlet
external help file: PowerConch.DAP.dll-Help.xml
HelpUri: https://www.github.com/jborean93/PowerConch.DAP/blob/main/docs/en-US/PowerConch.DAP/Start-ConchDebugSession.md
Module Name: PowerConch.DAP
ms.date: ''
PlatyPS schema version: 2024-05-01
---

# Start-ConchDebugSession

## SYNOPSIS

Lets an editor attach to this PowerShell session and debug it.

## SYNTAX

### Tcp (Default)

```
Start-ConchDebugSession [[-Port] <int>] [-Wait] [-Address <ipaddress>] [<CommonParameters>]
```

### UnixSocket

```
Start-ConchDebugSession -UnixSocketPath <string> [-Wait] [<CommonParameters>]
```

## ALIASES

## DESCRIPTION

The `Start-ConchDebugSession` cmdlet listens for an editor to attach and debug what runs in this session.
It listens in the background until the process ends, so by default it returns straight away and the editor can attach at any time.
Use `-Wait` to only carry on once the editor has attached and set its breakpoints.

All the runspaces of the process can be debugged, the ones already open and any opened afterwards.
Disconnecting the editor leaves the session running and it can be attached to again.
Running the cmdlet again for the same port or socket keeps the current listener, so it can stay in a script that is run more than once.

It listens on a port only this computer can connect to by default.
See [Debugging an open PowerShell session](https://github.com/jborean93/PowerConch.DAP#debugging-an-open-powershell-session) for how to set up the editor.

## EXAMPLES

### Example 1: Debug what is run at the prompt

```powershell
Start-ConchDebugSession 5678
./script.ps1
```

Lets an editor attach to port 5678.
If it attached before the script is run, the script stops at its breakpoints.

### Example 2: Wait for the editor in a script

```powershell
Start-ConchDebugSession 5678 -Wait
```

At the top of a script this waits for the editor to attach, the rest of the script then stops at its breakpoints.

### Example 3: Listen on a Unix domain socket

```powershell
Start-ConchDebugSession -UnixSocketPath ./debug.sock
```

Lets an editor attach to the socket `debug.sock` in the current directory.

## PARAMETERS

### -Address

The IP address to listen on, a host name is not accepted.
Defaults to the loopback address `127.0.0.1`, which only this computer can connect to.
There is no authentication, anyone who can connect to the address can run any code as the current user. Only use an address other than a loopback one on a network that is trusted.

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

The TCP port to listen on.
The default `0` picks a free port, which is shown in the console.

```yaml
Type: System.Int32
DefaultValue: 0
SupportsWildcards: false
Aliases: []
ParameterSets:
- Name: Tcp
  Position: 0
  IsRequired: false
  ValueFromPipeline: false
  ValueFromPipelineByPropertyName: false
  ValueFromRemainingArguments: false
DontShow: false
AcceptedValues: []
HelpMessage: ''
```

### -UnixSocketPath

The path of the Unix domain socket to listen on, it is created and must not exist yet.
A relative path is from the current location.
The operating system limits the length of the full path to about 100 characters.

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

### -Wait

Waits until an editor has attached and set its breakpoints.
It returns straight away if one is already attached, press Ctrl+C to stop waiting.

```yaml
Type: System.Management.Automation.SwitchParameter
DefaultValue: ''
SupportsWildcards: false
Aliases: []
ParameterSets:
- Name: (All)
  Position: Named
  IsRequired: false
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

There is no authentication, anyone who can connect can run any code as the current user until the process ends.

## RELATED LINKS

- [Connect-ConchDebugSession](./Connect-ConchDebugSession.md)
- [Enable-ConchDebugProcess](./Enable-ConchDebugProcess.md)
- [Debug Adapter Protocol](https://microsoft.github.io/debug-adapter-protocol/)
