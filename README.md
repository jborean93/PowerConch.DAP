# PowerConch.DAP

Debug PowerShell scripts from any editor that supports the [Debug Adapter Protocol](https://microsoft.github.io/debug-adapter-protocol/) (DAP), shipped as a small native debug adapter and a PowerShell module.

This is a preview and designed to be a POC, see [Not supported yet](#not-supported-yet) for what is missing.

## Features

- Line breakpoints, stepping, pausing and the call stack
- The variables of each stack frame, watches and running PowerShell in the stopped frame
- Scripts run in a real PowerShell terminal, with a working prompt while stopped at a breakpoint
- Code run in other runspaces, like `ForEach-Object -Parallel` and `Start-ThreadJob`, shows up as more threads
- PowerShell processes the script starts, like `Start-Job` and `pwsh { }`, are debugged too

## Installation

PowerShell 7.4 or newer is required.
There are two parts, currently neither is released anywhere so they will need to be manually [built](#building):

- `powerconch-dap`, the debug adapter the editor starts. It is a native binary for each platform that does not need PowerShell or .NET itself. On Linux and macOS run `chmod +x` on it after downloading it
- `PowerConch.DAP`, the module with the debugger. It is loaded in the PowerShell process being debugged

## How it works

The editor starts a debug adapter for each debug session, it exits when the session ends.
The adapter requests the editor to launch a PowerShell process that connects back to the adapter and runs the requested script:

```
+----------+   stdin/stdout   +-------------------------+
|  Editor  | <--------------> | powerconch-dap          |
|          |                  | the debug adapter       |
+----------+                  +-------------------------+
     |                                     ^
     | opens a terminal                    | local socket
     v                                     v
+-------------------------------------------------------+
| pwsh                                                  |
| runs your script with the debugger inside the process |
+-------------------------------------------------------+
```

With the `internalConsole` option there is no terminal, the adapter starts the PowerShell process hidden and the script's output goes to the editor's debug console.

A PowerShell process that is already open can also be debugged, the adapter then connects to it instead of starting one:

```
+----------+   stdin/stdout   +-------------------------+
|  Editor  | <--------------> | powerconch-dap          |
|          |                  | the debug adapter       |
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

There is no published editor extension yet, the editor must be set up to start the `powerconch-dap` binary without any arguments and talk to it over stdin and stdout.
The `PowerConch.DAP` module must be in the `PSModulePath` of the PowerShell that runs the script, or be set with `modulePath`.

The editor then sends a `launch` request with the script to run and any of the [launch options](#launch-options):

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
| `pwshPath` | `pwsh` | The PowerShell to run the script with, a name to find in the `PATH` or a path. A relative path is from `cwd`. |
| `modulePath` | `PowerConch.DAP` | The PowerConch.DAP module to debug with, a name to find in the `PSModulePath` or a path. A relative path is from `cwd`. |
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

Have the editor send an `attach` request with the id of the PowerShell process, `$PID` in that session:

```json
{
    "request": "attach",
    "processId": 1234
}
```

Nothing has to be run in the process first, the adapter starts a hidden PowerShell that connects to it like `Enter-PSHostProcess` and loads the module in it.
It must be PowerShell 7.4 or newer and run as the same user.
What it is running carries on and stops at the editor's breakpoints, also in a function or loop that started before the editor attached.

An editor can run `powerconch-dap processes` to get the processes that can be attached to as JSON:

```json
{
    "processes": [
        { "processId": 1234, "name": "pwsh", "commandLine": "pwsh -NoLogo", "parents": [1200, 1], "isJob": false }
    ],
    "selected": null
}
```

Add `--within` and a process id, like the one of a terminal's shell, for only that process and those started from it, the innermost first and `Start-Job` processes last.
`selected` is then the `processId` of the one that reads the terminal, the innermost when they are nested, or `null` when the user has to choose.

A session can also listen on a port or socket for the editor, it does so in the background so the session can still be used:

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

All the runspaces of the process are debugged, those already open and any opened later, each only stops at a breakpoint or when it is paused.
Disconnecting leaves the session and what it is running alone, and the editor can attach again later.

To debug a script from its start, or one that something else runs, add this to the top of it.
With `-Wait` the script only carries on once the editor has attached and set its breakpoints:

```powershell
Start-ConchDebugSession 5678 -Wait
```

`Wait-Debugger` in a script stops in the editor when one is attached, otherwise it opens PowerShell's own `[DBG]` prompt.

| Option | Default | Description |
| --- | --- | --- |
| `processId` | | The id of the process to attach to, a number or a string. For a process that is not PowerShell, like the bash of a terminal, it is the PowerShell run in it. One of `processId`, `port` or `unixSocketPath` is required. |
| `pwshPath` | `pwsh` | The PowerShell that connects to the `processId`, the same as the [launch option](#launch-options). |
| `modulePath` | `PowerConch.DAP` | The PowerConch.DAP module to load in the `processId`, the same as the [launch option](#launch-options). |
| `terminalPrompt` | `false` | Show a prompt in the terminal of the process while its console is stopped, see below. |
| `port` | | The port `Start-ConchDebugSession` listens on. |
| `address` | `127.0.0.1` | The IP address it listens on. |
| `unixSocketPath` | | The Unix domain socket it listens on, instead of a port. |
| `connectTimeout` | `30` | The seconds to wait to connect. |
| `subProcess` | `true` | Also debug any child PowerShell processes started while attached, not those already running. They are not debugged with an `address` of another computer. |
| `injectScriptBlockSource` | `true` | The same as the [launch option](#launch-options). |

With `terminalPrompt` the terminal has the same prompt as a launched script while what was run in it is stopped.
The prompt can only end once it reads a key, so the editor must handle the `powerconch/sendKeyPress` event by typing one in that terminal.
Without an editor that does, the script only resumes once a key is pressed there.
The other runspaces of the process never have a prompt, use the editor's debug console for them.

## Not supported yet

- Expanding objects, arrays and hashtables, they are shown as text
- Changing the value of a variable from the editor's variables view
- Conditional, hit count, log and exception breakpoints

## Known issues

- Breakpoints are not hit in a `ForEach-Object -Parallel` or `Start-ThreadJob` block that was already running when the editor attached, they are in the next one that starts
- A runspace that is already at a `[DBG]` prompt when the editor attaches must be continued there first, a message is shown in the debug console
- An active `Debug-Runspace` or `Debug-Job` no longer gets the stops of its runspace while an editor is attached
- Breakpoints are not hit in script blocks run by `ForEach-Object -Parallel`, `Start-ThreadJob`, `Start-Job` or `pwsh { }` when another block has exactly the same text. A message is shown in the debug console when this happens
- `Debug-Runspace` and `Debug-Job` cannot be used on a runspace or job that is already being debugged
- The terminal prompt while stopped is only for the script's own process, use the debug console for the PowerShell processes it starts
- `DOTNET_STARTUP_HOOKS` is set while a script runs, or in a process while it is attached to, so the PowerShell processes it starts can be debugged, set `subProcess` to `false` if that causes problems

## Building

```powershell
pwsh -File ./build.ps1 -Configuration Debug -Task Build
pwsh -File ./build.ps1 -Task Test
```

The debug adapter is compiled with Native AOT, which needs a C toolchain, see its [prerequisites](https://aka.ms/nativeaot-prerequisites).
It can only be built for the platform the build runs on.

The Linux binaries of a release are built in a container so they run on older distros, add `-AdapterLibc glibc` or `-AdapterLibc musl` to do the same with Podman, or Docker.

The module is in `output/PowerConch.DAP` and the debug adapter in `output/adapter`.
Use `-Task BuildModule` or `-Task BuildAdapter` to build only one of them.
