---
document type: cmdlet
external help file: PowerConch.DAP.dll-Help.xml
HelpUri: https://www.github.com/jborean93/PowerConch.DAP/blob/main/docs/en-US/PowerConch.DAP/Start-ConchDebugAdapter.md
Locale: en-US
Module Name: PowerConch.DAP
ms.date: ''
PlatyPS schema version: 2024-05-01
title: Start-ConchDebugAdapter
---

# Start-ConchDebugAdapter

## SYNOPSIS

Runs the debug adapter an editor uses to debug PowerShell scripts.

## SYNTAX

### __AllParameterSets

```
Start-ConchDebugAdapter [<CommonParameters>]
```

## ALIASES

## DESCRIPTION

The `Start-ConchDebugAdapter` cmdlet is the debug adapter a DAP client, like VSCode, starts and talks to over the stdin and stdout of the process.
It is designed to be the only thing a process runs and will block PowerShell until the client disconnects or closes stdin.

When the editor launches a script, the adapter will start a new PowerShell process to run the requested script in.
This new process uses the same PowerShell executable and copy of this module as the adapter.

See [Launch options](https://github.com/jborean93/PowerConch.DAP#launch-options) for the options an editor can set.

## EXAMPLES

### Example 1: Start the debug adapter from an editor

```powershell
pwsh -NoLogo -NoProfile -NonInteractive -Command 'Import-Module PowerConch.DAP; Start-ConchDebugAdapter'
```

The command to set in the editor to start the debug adapter.

## PARAMETERS

### CommonParameters

This cmdlet supports the common parameters: -Debug, -ErrorAction, -ErrorVariable,
-InformationAction, -InformationVariable, -OutBuffer, -OutVariable, -PipelineVariable,
-ProgressAction, -Verbose, -WarningAction, and -WarningVariable. For more information, see
[about_CommonParameters](https://go.microsoft.com/fwlink/?LinkID=113216).

## INPUTS

## OUTPUTS

## NOTES

## RELATED LINKS

- [Connect-ConchDebugSession](./Connect-ConchDebugSession.md)
- [Start-ConchDebugSession](./Start-ConchDebugSession.md)
- [Debug Adapter Protocol](https://microsoft.github.io/debug-adapter-protocol/)
