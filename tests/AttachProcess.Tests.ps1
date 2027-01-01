using module ../output/PowerConch.DAP
using namespace System.IO

BeforeDiscovery {
    $script:NoPty = $IsWindows -or -not (Get-Command -Name python3 -ErrorAction Ignore)
}

BeforeAll {
    . ([Path]::Combine($PSScriptRoot, 'common.ps1'))

    $modulePath = [Path]::Combine((Get-Module -Name PowerConch.DAP).ModuleBase, 'PowerConch.DAP.psd1')

    $adapterPath = [Path]::GetFullPath([Path]::Combine(
            $PSScriptRoot, '..', 'output', 'adapter', $IsWindows ? 'powerconch-dap.exe' : 'powerconch-dap'))

    # Runs a script in a new pwsh that does not have the module and waits for the first line it writes.
    Function Start-Target {
        param ([string]$Name, [string]$Value)

        $script = [Path]::Combine($TestDrive, $Name)
        Set-Content -LiteralPath $script -Value $Value
        $psi = [System.Diagnostics.ProcessStartInfo]::new([Environment]::ProcessPath)
        foreach ($arg in '-NoLogo', '-NoProfile', '-NonInteractive', '-File', $script) {
            $psi.ArgumentList.Add($arg)
        }
        $psi.WorkingDirectory = $TestDrive
        $psi.RedirectStandardInput = $true
        $psi.RedirectStandardOutput = $true
        $proc = [System.Diagnostics.Process]::Start($psi)
        $processes.Add($proc)
        $read = $proc.StandardOutput.ReadLineAsync()
        if (-not $read.Wait(30000)) {
            throw "Timed out waiting for the output of the process"
        }
        [PSCustomObject]@{ Process = $proc; Script = $script; Line = $read.Result }
    }

    Function Start-Adapter {
        $session = Start-DapAdapter
        $adapters.Add($session)
        $session
    }

    Function Get-AttachArgument {
        param ([int]$Id, [switch]$TerminalPrompt)

        @{
            processId = $Id
            pwshPath = [Environment]::ProcessPath
            modulePath = $modulePath
            terminalPrompt = [bool]$TerminalPrompt
        }
    }
}

Describe "Attach to a process id" {
    BeforeEach {
        $processes = [System.Collections.Generic.List[System.Diagnostics.Process]]::new()
        $adapters = [System.Collections.Generic.List[PSObject]]::new()
    }

    AfterEach {
        foreach ($p in $processes) {
            if (-not $p.HasExited) {
                $p.Kill($true)
            }
            $p.Dispose()
        }
        foreach ($adapter in $adapters) {
            Stop-DapAdapter -Session $adapter | Should-Be ''
        }
    }

    It "Stops in a function that is already running, again after a disconnect" {
        $target = Start-Target loop.ps1 @'
function Loop {
    while ($true) {
        $i++
        Start-Sleep -Milliseconds 20
    }
}
'ready'
Loop
'@
        foreach ($attempt in 1..2) {
            $session = Start-Adapter
            # Like the variables of a VSCode configuration the id can be a string.
            $arguments = Get-AttachArgument $target.Process.Id
            $arguments.processId = "$($arguments.processId)"
            Start-DapAttach -Session $session -Path $target.Script -Line 3 -Arguments $arguments

            $null = Wait-DapStopped -Session $session
            $frame = (Get-DapStackFrame -Session $session)[0]
            $frame.name | Should-Be Loop
            $frame.line | Should-Be 3
            # The runspace that connected to the process is not one of them.
            $threads = (Invoke-DapRequest -Session $session -Command threads).body.threads
            @($threads.id) | Should-BeCollection @(1)
            (Invoke-DapRequest -Session $session -Command disconnect).success | Should-BeTrue
        }
        $target.Process.HasExited | Should-BeFalse
    }

    It "Stops in a runspace that is already running and leaves the others running" {
        $worker = [Path]::Combine($TestDrive, 'worker.ps1')
        Set-Content -LiteralPath $worker -Value "while (`$true) {`n    `$n++`n    Start-Sleep -Milliseconds 20`n}"
        $countFile = [Path]::Combine($TestDrive, 'count.txt')
        $target = Start-Target main.ps1 @"
`$ps = [PowerShell]::Create()
`$null = `$ps.AddCommand('$worker').BeginInvoke()
'ready'
while (`$true) { `$c++; Set-Content -LiteralPath '$countFile' -Value `$c; Start-Sleep -Milliseconds 20 }
"@
        $session = Start-Adapter
        Start-DapAttach -Session $session -Path $worker -Line 2 -Arguments (Get-AttachArgument $target.Process.Id)

        $null = Wait-DapStopped -Session $session
        $session.StoppedThread | Should-Be 2
        $frame = (Get-DapStackFrame -Session $session)[0]
        $frame.source.path | Should-Be $worker
        $frame.line | Should-Be 2
        $before = (Get-Item -LiteralPath $countFile).LastWriteTimeUtc
        Start-Sleep -Milliseconds 300
        (Get-Item -LiteralPath $countFile).LastWriteTimeUtc | Should-BeGreaterThan $before
        $null = Invoke-DapRequest -Session $session -Command disconnect
    }

    It "Stops in the next iteration of a ForEach-Object -Parallel that is already running" {
        $target = Start-Target parallel.ps1 @'
'ready'
1..10000 | ForEach-Object -ThrottleLimit 2 -Parallel {
    $a = $_
    Start-Sleep -Milliseconds 50
}
'@
        $session = Start-Adapter
        Start-DapAttach -Session $session -Path $target.Script -Line 3 -Arguments (Get-AttachArgument $target.Process.Id)

        $null = Wait-DapStopped -Session $session
        $frame = (Get-DapStackFrame -Session $session)[0]
        $frame.source.path | Should-Be $target.Script
        $frame.line | Should-Be 3
        $null = Invoke-DapRequest -Session $session -Command disconnect
    }

    It "Stops and resumes a job that is already running" {
        $worker = [Path]::Combine($TestDrive, 'jobworker.ps1')
        Set-Content -LiteralPath $worker -Value "while (`$true) {`n    `$n++`n    Start-Sleep -Milliseconds 20`n}"
        $target = Start-Target job.ps1 @"
`$job = Start-Job { `$PID; & '$worker' }
while (-not (`$id = Receive-Job `$job)) { Start-Sleep -Milliseconds 20 }
`$id
Start-Sleep -Seconds 300
"@
        $session = Start-Adapter
        Start-DapAttach -Session $session -Path $worker -Line 2 -Arguments (Get-AttachArgument $target.Line)

        foreach ($attempt in 1..2) {
            $null = Wait-DapStopped -Session $session
            (Get-DapStackFrame -Session $session)[0].line | Should-Be 2
            $null = Send-DapRequest -Session $session -Command continue -Arguments @{ threadId = $session.StoppedThread }
        }
        $null = Invoke-DapRequest -Session $session -Command disconnect
    }

    It "Uses the listener the process already has and leaves it listening" {
        $target = Start-Target listening.ps1 @"
Import-Module '$modulePath'
"`$(Start-ConchDebugSession 6>&1)"
while (`$true) {
    `$i++
    Start-Sleep -Milliseconds 20
}
"@
        $session = Start-Adapter
        Start-DapAttach -Session $session -Path $target.Script -Line 4 -Arguments (Get-AttachArgument $target.Process.Id)
        $null = Wait-DapStopped -Session $session
        $null = Invoke-DapRequest -Session $session -Command disconnect

        $second = Start-Adapter
        Start-DapAttach -Session $second -Path $target.Script -Line 4 -Arguments @{ port = [int]$target.Line.Split(':')[-1] }
        $null = Wait-DapStopped -Session $second

        $third = Start-Adapter
        $null = Invoke-DapRequest -Session $third -Command initialize
        $response = Invoke-DapRequest -Session $third -Command attach -Arguments (Get-AttachArgument $target.Process.Id)
        $response.success | Should-BeFalse
        $response.message | Should-BeLikeString '*already being debugged*'
        $null = Invoke-DapRequest -Session $second -Command disconnect
    }

    It "Debugs the processes started while attached with <Case>" -ForEach @(
        @{ Case = 'pwsh -File'; Run = "& ([Environment]::ProcessPath) -NoProfile -NonInteractive -File '{0}'" }
        @{ Case = 'Start-Job'; Run = "Start-Job {{ & '{0}' }} | Receive-Job -Wait -AutoRemoveJob" }
    ) {
        $child = [Path]::Combine($TestDrive, 'attachchild.ps1')
        Set-Content -LiteralPath $child -Value "`$a = 'child'`n`"`$a ran`""
        $go = [Path]::Combine($TestDrive, "go-$([Guid]::NewGuid()).txt")
        $envFile = "$go.env"
        $target = Start-Target parent.ps1 @"
`$env:DOTNET_STARTUP_HOOKS = ''
'ready'
while (-not (Test-Path -LiteralPath '$go')) { Start-Sleep -Milliseconds 20 }
`$null = $($Run -f $child)
while (Test-Path -LiteralPath '$go') { Start-Sleep -Milliseconds 20 }
Set-Content -LiteralPath '$envFile' -Value "hooks=`$env:DOTNET_STARTUP_HOOKS endpoint=`$env:POWERCONCH_DAP_SUBPROCESS"
"@
        $session = Start-Adapter
        Start-DapAttach -Session $session -Path $child -Arguments (Get-AttachArgument $target.Process.Id) -StartDebugging
        # Configured once this is answered.
        $null = Invoke-DapRequest -Session $session -Command threads
        Set-Content -LiteralPath $go -Value ''

        $childSession = Start-DapChildSession -Parent $session -Path $child -Line 2
        $adapters.Add($childSession)
        $null = Wait-DapStopped -Session $childSession
        $frame = (Get-DapStackFrame -Session $childSession)[0]
        $frame.source.path | Should-Be $child
        $frame.line | Should-Be 2
        $null = Send-DapRequest -Session $childSession -Command continue -Arguments @{ threadId = $childSession.StoppedThread }
        $null = Read-DapMessageUntil -Session $childSession -Event terminated

        # Its environment is like it was once detached, the adapter exits after the process let go of it.
        $null = Invoke-DapRequest -Session $session -Command disconnect
        $session.Process.WaitForExit(10000) | Should-BeTrue
        Remove-Item -LiteralPath $go
        $target.Process.WaitForExit(30000) | Should-BeTrue
        Get-Content -LiteralPath $envFile | Should-Be 'hooks= endpoint='
    }

    It "Leaves the environment alone with subProcess false" {
        $target = Start-Target alone.ps1 @"
'ready'
while (`$true) { `$hooks = "hooks=`$env:DOTNET_STARTUP_HOOKS"; Start-Sleep -Milliseconds 20 }
"@
        $session = Start-Adapter
        $arguments = Get-AttachArgument $target.Process.Id
        $arguments.subProcess = $false
        Start-DapAttach -Session $session -Path $target.Script -Line 2 -Arguments $arguments -StartDebugging
        $null = Wait-DapStopped -Session $session
        $frame = (Get-DapStackFrame -Session $session)[0]
        $result = Invoke-DapRequest -Session $session -Command evaluate -Arguments @{
            expression = '"hooks=$env:DOTNET_STARTUP_HOOKS endpoint=$env:POWERCONCH_DAP_SUBPROCESS"'
            frameId = $frame.id
            context = 'watch'
        }
        $result.body.result | Should-BeLikeString '*hooks= endpoint=*'
        $null = Invoke-DapRequest -Session $session -Command disconnect
    }

    It "Says a runspace is already stopped in another debugger" {
        $target = Start-Target stopped.ps1 @'
$rs = [RunspaceFactory]::CreateRunspace()
$rs.Name = 'held'
$rs.Open()
$rs.Debugger.SetDebugMode('LocalScript')
$hold = [System.Threading.ManualResetEventSlim]::new()
Add-Type -TypeDefinition @"
using System;
using System.Management.Automation;
public static class Holder {
    public static void Hold(Debugger debugger) {
        debugger.DebuggerStop += (s, e) => { Console.WriteLine("stopped"); System.Threading.Thread.Sleep(60000); };
    }
}
"@
[Holder]::Hold($rs.Debugger)
$ps = [PowerShell]::Create($rs)
$null = $ps.AddScript('Wait-Debugger').BeginInvoke()
Start-Sleep -Seconds 300
'@
        $target.Line | Should-Be stopped
        $session = Start-Adapter
        $null = Invoke-DapRequest -Session $session -Command initialize
        $seq = Send-DapRequest -Session $session -Command attach -Arguments (Get-AttachArgument $target.Process.Id)
        $messages = Read-DapMessageUntil -Session $session -RequestSeq $seq
        $messages | Get-DapOutput -Category console | Should-BeLikeString "*'held' is already stopped in another debugger*"
        $null = Invoke-DapRequest -Session $session -Command disconnect
    }

    It "Fails for <Case>" -ForEach @(
        @{ Case = 'a process that does not exist'; Id = { 2147483000 }; Message = 'Process 2147483000 does not exist' }
        @{ Case = 'a process that is not PowerShell'; Id = { $adapters[0].Process.Id }; Message = "Process * 'powerconch-dap' is not a PowerShell process *" }
        @{ Case = 'an id that is not a number'; Id = { 'pwsh' }; Message = "The attach processId 'pwsh' is not the id of a process" }
    ) {
        $session = Start-Adapter
        $null = Invoke-DapRequest -Session $session -Command initialize
        $arguments = Get-AttachArgument 1
        $arguments.processId = & $Id
        $response = Invoke-DapRequest -Session $session -Command attach -Arguments $arguments
        $response.success | Should-BeFalse
        $response.message | Should-BeLikeString $Message
    }

    It "Lists the processes that can be attached to like PowerShell does" {
        $target = Start-Target listed.ps1 "'ready'; Start-Sleep -Seconds 300"
        $result = & $adapterPath processes | ConvertFrom-Json
        $result.selected | Should-BeNull

        $actual = $result.processes | Where-Object processId -EQ $target.Process.Id
        $expected = Get-Process -Id $target.Process.Id
        $actual.name | Should-Be $expected.ProcessName
        # Get-Process has no command line on macOS.
        $commandLine = $IsMacOS ? (ps -ww -o args= -p $target.Process.Id) : $expected.CommandLine
        $actual.commandLine | Should-Be $commandLine
        $actual.isJob | Should-BeFalse
        # This process started it.
        $actual.parents[0] | Should-Be $PID
        $actual.parents[1] | Should-Be (Get-Process -Id $PID).Parent.Id
        # Others can start or end in between, this process and the target are there for both.
        $known = @(Get-PSHostProcessInfo | Where-Object ProcessId -In $PID, $target.Process.Id | ForEach-Object ProcessId | Sort-Object)
        $known.Count | Should-Be 2
        @($result.processes.processId | Where-Object { $_ -in $known } | Sort-Object) | Should-BeCollection $known
    }

    It "Selects the innermost of nested processes and not a job" {
        $inner = [Path]::Combine($TestDrive, 'nestedinner.ps1')
        Set-Content -LiteralPath $inner -Value @'
$job = Start-Job { $PID; Start-Sleep -Seconds 300 }
while (-not ($id = Receive-Job $job)) { Start-Sleep -Milliseconds 20 }
"$PID $id"
Start-Sleep -Seconds 300
'@
        $target = Start-Target nested.ps1 "& '$([Environment]::ProcessPath)' -NoProfile -NonInteractive -File '$inner'"
        $innerId, $jobId = [int[]]$target.Line.Split(' ')

        $result = & $adapterPath processes --within $target.Process.Id | ConvertFrom-Json
        $result.selected | Should-Be $innerId
        $result.processes.processId | Should-BeCollection @($innerId, $target.Process.Id, $jobId)
        $result.processes.isJob | Should-BeCollection @($false, $false, $true)
    }

    It "Attaches to the PowerShell in a shell, fails when there is more than one" -Skip:$IsWindows {
        $script = [Path]::Combine($TestDrive, 'inshell.ps1')
        Set-Content -LiteralPath $script -Value "while (`$true) {`n    `$i++`n    Start-Sleep -Milliseconds 20`n}"
        $run = "'$([Environment]::ProcessPath)' -NoProfile -NonInteractive -File '$script' & "
        foreach ($count in 1, 2) {
            $psi = [System.Diagnostics.ProcessStartInfo]::new('sh')
            $psi.ArgumentList.Add('-c')
            $psi.ArgumentList.Add("$($run * $count) wait")
            $shell = [System.Diagnostics.Process]::Start($psi)
            $processes.Add($shell)
            $sw = [System.Diagnostics.Stopwatch]::StartNew()
            while (@((& $adapterPath processes --within $shell.Id | ConvertFrom-Json).processes).Count -ne $count) {
                $sw.Elapsed.TotalSeconds | Should-BeLessThan 30
                Start-Sleep -Milliseconds 100
            }

            $session = Start-Adapter
            if ($count -eq 1) {
                Start-DapAttach -Session $session -Path $script -Line 2 -Arguments (Get-AttachArgument $shell.Id)
                $null = Wait-DapStopped -Session $session
                $null = Invoke-DapRequest -Session $session -Command disconnect
            }
            else {
                $null = Invoke-DapRequest -Session $session -Command initialize
                $response = Invoke-DapRequest -Session $session -Command attach -Arguments (Get-AttachArgument $shell.Id)
                $response.success | Should-BeFalse
                $response.message | Should-BeLikeString "Process $($shell.Id) has more than one PowerShell process, *inshell.ps1*inshell.ps1*"
            }
        }
    }

    It "Fails to list processes with <Options>" -ForEach @(
        @{ Options = @('--within') }
        @{ Options = '--within', 'pwsh' }
        @{ Options = '--other', '1' }
    ) {
        $output = & $adapterPath processes @Options 2>&1
        $LASTEXITCODE | Should-Be 2
        "$output" | Should-Be 'The processes command only has the option --within with the id of a process'
    }

    It "Fails with both a process id and a port" {
        $session = Start-Adapter
        $null = Invoke-DapRequest -Session $session -Command initialize
        $response = Invoke-DapRequest -Session $session -Command attach -Arguments @{ processId = 1; port = 5678 }
        $response.success | Should-BeFalse
        $response.message | Should-Be "The attach request can only have one of 'processId', 'port' and 'unixSocketPath'"
    }

    Context "An open terminal" -Skip:$NoPty {
        BeforeAll {
            Function Send-TerminalText {
                param ([string]$Text)

                foreach ($c in $Text.ToCharArray()) {
                    $terminal.StandardInput.Write($c)
                    $terminal.StandardInput.Flush()
                    Start-Sleep -Milliseconds 20
                }
            }

            # Types the key the client is asked for like the VSCode extension does.
            Function Read-UntilMessage {
                param ([PSObject]$Session, [scriptblock]$Until)

                while ($msg = Read-DapMessage -Session $Session) {
                    if ($msg.type -eq 'event' -and $msg.event -eq 'powerconch/sendKeyPress') {
                        Send-TerminalText 'p'
                    }
                    $msg
                    if (& $Until $msg) {
                        return
                    }
                }
                throw "The adapter closed the connection"
            }

            # Waits for the terminal to show the text after the position, returns where the log ends.
            Function Wait-TerminalText {
                param ([string]$Text, [int]$After = 0)

                $sw = [System.Diagnostics.Stopwatch]::StartNew()
                while ($sw.Elapsed.TotalSeconds -lt 20) {
                    $log = "$(Get-Content -LiteralPath $terminalLog -Raw -ErrorAction Ignore)"
                    if ($log.Length -gt $After -and $log.Substring($After).Contains($Text)) {
                        return $log.Length
                    }
                    Start-Sleep -Milliseconds 100
                }
                throw "The terminal did not show '$Text':`n$log"
            }
        }

        BeforeEach {
            $terminalLog = [Path]::Combine($TestDrive, "terminal-$([Guid]::NewGuid().ToString('N')).log")
            $pidFile = "$terminalLog.pid"
            $psi = [System.Diagnostics.ProcessStartInfo]::new('python3')
            $init = "function prompt { 'IDLE> ' }; Set-Content -LiteralPath '$pidFile' -Value `$PID"
            foreach ($arg in [Path]::Combine($PSScriptRoot, 'data', 'ptyrelay.py'), $terminalLog, [Environment]::ProcessPath, '-NoLogo', '-NoProfile', '-NoExit', '-Command', $init) {
                $psi.ArgumentList.Add($arg)
            }
            $psi.WorkingDirectory = $TestDrive
            # Keeps the typed lines out of the user's PSReadLine history.
            $psi.Environment['XDG_DATA_HOME'] = "$TestDrive"
            $psi.RedirectStandardInput = $true
            $terminal = [System.Diagnostics.Process]::Start($psi)
            $processes.Add($terminal)
            $null = Wait-TerminalText 'IDLE> '
            $targetId = [int](Get-Content -LiteralPath $pidFile)

            $script = [Path]::Combine($TestDrive, 'typed.ps1')
            Set-Content -LiteralPath $script -Value "`$a = 'one'`n`$a = 'two'`n`"end `$a`""
            $session = Start-Adapter
        }

        It "Prompts in the stopped frame with terminalPrompt and gives the terminal back" {
            Start-DapAttach -Session $session -Path $script -Line 2, 3 -Arguments (Get-AttachArgument $targetId -TerminalPrompt)
            Send-TerminalText "./typed.ps1`r"
            $stopped = Read-UntilMessage $session { $args[0].event -eq 'stopped' } | Select-Object -Last 1
            $stopped.body.PSObject.Properties['description'] | Should-BeNull
            Send-TerminalText "`"at [`$a]`"`r"
            $null = Wait-TerminalText 'at [one]'

            # Resumes once the key is typed.
            $null = Send-DapRequest -Session $session -Command continue -Arguments @{ threadId = $session.StoppedThread }
            $null = Read-UntilMessage $session { $args[0].event -eq 'stopped' }
            (Get-DapStackFrame -Session $session)[0].line | Should-Be 3
            Send-TerminalText "`"then [`$a]`"`r"
            $position = Wait-TerminalText 'then [two]'

            # Disconnecting while it prompts asks for the key before the response.
            $seq = Send-DapRequest -Session $session -Command disconnect
            $messages = @(Read-UntilMessage $session { $args[0].request_seq -eq $seq })
            @($messages | Where-Object event -EQ 'powerconch/sendKeyPress').Count | Should-Be 1
            $position = Wait-TerminalText 'end two' -After $position
            Send-TerminalText "'typed' + 'after'`r"
            $null = Wait-TerminalText 'typedafter' -After $position
        }

        It "Leaves the line being typed alone when another runspace stops" {
            $worker = [Path]::Combine($TestDrive, 'idleworker.ps1')
            Set-Content -LiteralPath $worker -Value "while (`$true) {`n    `$n++`n    Start-Sleep -Milliseconds 20`n}"
            Send-TerminalText "`$ps = [PowerShell]::Create(); `$null = `$ps.AddCommand('$worker').BeginInvoke(); 'star' + 'ted'`r"
            $null = Wait-TerminalText 'started'
            Send-TerminalText "'half' +"
            Start-Sleep -Milliseconds 300
            $before = (Get-Item -LiteralPath $terminalLog).Length

            Start-DapAttach -Session $session -Path $worker -Line 2 -Arguments (Get-AttachArgument $targetId -TerminalPrompt)
            $stopped = Read-UntilMessage $session { $args[0].event -eq 'stopped' } | Select-Object -Last 1
            $stopped.body.threadId | Should-NotBe 1
            $stopped.body.description | Should-BeLikeString 'Paused on breakpoint, use *'
            Start-Sleep -Milliseconds 300
            (Get-Item -LiteralPath $terminalLog).Length | Should-Be $before
            Send-TerminalText " 'typed'`r"
            $null = Wait-TerminalText 'halftyped'
            $null = Invoke-DapRequest -Session $session -Command disconnect
        }

        It "Leaves the terminal to the programs run in it" {
            # Connecting to a process makes PowerShell redirect them, see Enable-ConchDebugProcess.
            Start-DapAttach -Session $session -Path $script -Arguments (Get-AttachArgument $targetId)
            $null = Invoke-DapRequest -Session $session -Command threads
            Send-TerminalText "sh -c 'test -t 0 && test -t 1 && echo has`"`"terminal'`r"
            $position = Wait-TerminalText 'hasterminal'
            $null = Invoke-DapRequest -Session $session -Command disconnect
            Send-TerminalText "sh -c 'test -t 0 && test -t 1 && echo still`"`"terminal'`r"
            $null = Wait-TerminalText 'stillterminal' -After $position
        }

        It "Debugs a pwsh run at the prompt, which then has its own prompt" {
            Start-DapAttach -Session $session -Path $script -Arguments (Get-AttachArgument $targetId -TerminalPrompt) -StartDebugging
            $null = Invoke-DapRequest -Session $session -Command threads
            Send-TerminalText "& '$([Environment]::ProcessPath)' -NoLogo -NoProfile -NoExit -Command `"function prompt { 'INNER' + '> ' }`"`r"
            $childSession = Start-DapChildSession -Parent $session -Path $script -Line 2
            $adapters.Add($childSession)
            $position = Wait-TerminalText 'INNER> '

            Send-TerminalText "./typed.ps1`r"
            $null = Wait-DapStopped -Session $childSession
            (Get-DapStackFrame -Session $childSession)[0].line | Should-Be 2
            $null = Send-DapRequest -Session $childSession -Command continue -Arguments @{ threadId = $childSession.StoppedThread }
            $position = Wait-TerminalText 'end two' -After $position
            Send-TerminalText "exit`r"
            $null = Read-DapMessageUntil -Session $childSession -Event terminated
            $null = Wait-TerminalText 'IDLE> ' -After $position
            $null = Invoke-DapRequest -Session $session -Command disconnect
        }

        It "Shows the banner without terminalPrompt" {
            Start-DapAttach -Session $session -Path $script -Line 2 -Arguments (Get-AttachArgument $targetId)
            Send-TerminalText "./typed.ps1`r"
            $null = Wait-DapStopped -Session $session
            $position = Wait-TerminalText 'without a prompt here'
            $null = Invoke-DapRequest -Session $session -Command disconnect
            $null = Wait-TerminalText 'end two' -After $position
        }
    }
}
