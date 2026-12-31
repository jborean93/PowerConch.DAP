# PowerConch.DAP

Debug PowerShell scripts from any editor that supports the [Debug Adapter Protocol](https://microsoft.github.io/debug-adapter-protocol/) (DAP), shipped as a PowerShell module.

This is a preview and designed to be a POC, see [Not supported yet](#not-supported-yet) for what is missing.

## Features

- Line breakpoints, stepping, pausing and the call stack
- The variables of each stack frame, watches and running PowerShell in the stopped frame
- Scripts run in a real PowerShell terminal, with a working prompt while stopped at a breakpoint
- Code run in other runspaces, like `ForEach-Object -Parallel` and `Start-ThreadJob`, shows up as more threads
- PowerShell processes the script starts, like `Start-Job` and `pwsh { }`, are debugged too

## Installation

PowerShell 7.4 or newer is required.
Currently the module is not released anywhere so will need to be manually built.

## How it works

The editor starts a debug adapter, which can then request the editor to launch a second PowerShell process that is attached to the debug adapter and runs the requested script in:

```
+----------+   stdin/stdout   +-------------------------+
|  Editor  | <--------------> | pwsh                    |
|          |                  | Start-ConchDebugAdapter |
+----------+                  +-------------------------+
     |                                     ^
     | opens a terminal                    | local socket
     v                                     v
+-------------------------------------------------------+
| pwsh                                                  |
| runs your script with the debugger inside the process |
+-------------------------------------------------------+
```

With the `internalConsole` option there is no terminal, the adapter starts the second process hidden and the script's output goes to the editor's debug console.

A PowerShell process that is already open can also be debugged, the adapter then connects to it instead of starting one:

```
+----------+   stdin/stdout   +-------------------------+
|  Editor  | <--------------> | pwsh                    |
|          |                  | Start-ConchDebugAdapter |
+----------+                  +-------------------------+
                                           |
                                           | port or Unix socket
                                           v
                              +-------------------------+
                              | pwsh                    |
                              | Start-ConchDebugSession |
                              +-------------------------+
```

## Editor setup

There is no published editor extension yet, the editor must be set up to start the debug adapter with this command:

```powershell
pwsh -NoLogo -NoProfile -NonInteractive -Command 'Import-Module PowerConch.DAP; Start-ConchDebugAdapter'
```

It then sends a `launch` request with the script to run and any of the [launch options](#launch-options):

```json
{
    "request": "launch",
    "script": "/path/to/script.ps1",
    "args": ["first", "second"],
    "cwd": "/path/to"
}
```

## Launch options

| Option | Default | Description |
| --- | --- | --- |
| `script` | Required | The script to run, a relative path is from `cwd`. |
| `args` | `[]` | The arguments to pass to the script. |
| `cwd` | The adapter's directory | The working directory of the script. |
| `console` | `integratedTerminal` | Where the script runs, see [Consoles](#consoles). |
| `dotSource` | `true` | Dot-source the script so its variables and functions are still there once it ends. `false` runs it in its own scope. |
| `env` | `{}` | Environment variables to set for the script, set a value to `null` to remove the entry if it exists. |
| `connectTimeout` | `30` | The seconds to wait for the new PowerShell process to be ready. |
| `loadProfile` | `true` | Load your PowerShell profile before running the script. |
| `subProcess` | `true` | Also debug any child PowerShell processes the script starts. |
| `injectScriptBlockSource` | `true` | Allow breakpoints in script blocks run by `ForEach-Object -Parallel`, `Start-ThreadJob`, `Start-Job` and `pwsh { }`. These blocks then see the script's path in `$PSCommandPath` and `$PSScriptRoot`, which are normally empty. `false` leaves them as they are without the debugger. |

### Consoles

| Value | Script output | Can read input | After the script ends |
| --- | --- | --- | --- |
| `integratedTerminal` | A terminal in the editor | Yes | The terminal stays open at a prompt |
| `externalTerminal` | A terminal window | Yes | The terminal stays open at a prompt |
| `internalConsole` | The editor's debug console | No | The process ends |

An editor that cannot open terminals uses `internalConsole` by default.

## Debugging an open PowerShell session

Run `Start-ConchDebugSession` in the PowerShell session to debug, it listens in the background so the session can still be used:

```powershell
Start-ConchDebugSession 5678
```

Then have the editor send an `attach` request with the same port:

```json
{
    "request": "attach",
    "port": 5678
}
```

Anything run in that session from then on stops at the editor's breakpoints.
Disconnecting leaves the session and what it is running alone, and the editor can attach again later.

To debug a script from its start, or one that something else runs, add this to the top of it.
With `-Wait` the script only carries on once the editor has attached and set its breakpoints:

```powershell
Start-ConchDebugSession 5678 -Wait
```

`Wait-Debugger` in a script stops in the editor when one is attached, otherwise it opens PowerShell's own `[DBG]` prompt.

| Option | Default | Description |
| --- | --- | --- |
| `port` | Required unless `unixSocketPath` is set | The port `Start-ConchDebugSession` listens on. |
| `address` | `127.0.0.1` | The IP address it listens on. |
| `unixSocketPath` | | The Unix domain socket it listens on, instead of a port. |
| `connectTimeout` | `30` | The seconds to wait to connect. |
| `injectScriptBlockSource` | `true` | The same as the [launch option](#launch-options). |

## Not supported yet

- Expanding objects, arrays and hashtables, they are shown as text
- Changing the value of a variable from the editor's variables view
- Conditional, hit count, log and exception breakpoints
- Attaching to a PowerShell process that has not run `Start-ConchDebugSession`
- Debugging the PowerShell processes, like `Start-Job`, started by a session that was attached to
- Runspaces that were already open when `Start-ConchDebugSession` was run, other than the one it was run in

## Known issues

- Loading another module that bundles MonoMod, like PSWSMan, in a script being debugged or your profile can crash the process. A warning is shown in the debug console when this happens
- Breakpoints are not hit in script blocks run by `ForEach-Object -Parallel`, `Start-ThreadJob`, `Start-Job` or `pwsh { }` when another block has exactly the same text. A message is shown in the debug console when this happens
- `Debug-Runspace` and `Debug-Job` cannot be used on a runspace or job that is already being debugged
- The terminal prompt while stopped is only for the script's own process, use the debug console for the PowerShell processes it starts
- `DOTNET_STARTUP_HOOKS` is set while a script runs so the PowerShell processes it starts can be debugged, set `subProcess` to `false` if that causes problems

## Building

```powershell
pwsh -File ./build.ps1 -Configuration Debug -Task Build
pwsh -File ./build.ps1 -Task Test
```
