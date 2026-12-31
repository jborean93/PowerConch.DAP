using module ../output/PowerConch.DAP
using namespace System.IO

BeforeAll {
    . ([Path]::Combine($PSScriptRoot, 'common.ps1'))

    # The line numbers are used by the tests.
    $script:DebugScript = @'
$a = 1

function Get-Two {
    2
}
# comment
$b = Get-Two
"done $a $b"
'@
}

Describe "Breakpoint validation" {
    BeforeAll {
        $session = Start-DapServer
        $path = [Path]::Combine($TestDrive, 'validate.ps1')
        Set-Content -LiteralPath $path -Value $DebugScript
    }

    AfterAll {
        Stop-DapServer -Session $session | Should-BeCollection @()
    }

    It "Moves a breakpoint on line <Line> to <Expected>" -ForEach @(
        @{ Line = 1; Expected = 1 }
        @{ Line = 2; Expected = 3 }
        @{ Line = 4; Expected = 4 }
        @{ Line = 6; Expected = 7 }
    ) {
        $response = Invoke-DapRequest -Session $session -Command setBreakpoints -Arguments @{
            source = @{ path = $path }
            breakpoints = @(@{ line = $Line })
        }

        $response.success | Should-BeTrue
        $response.body.breakpoints[0].verified | Should-BeTrue
        $response.body.breakpoints[0].line | Should-Be $Expected
        $response.body.breakpoints[0].source.path | Should-Be $path
    }

    It "Does not verify a breakpoint after the last statement" {
        $response = Invoke-DapRequest -Session $session -Command setBreakpoints -Arguments @{
            source = @{ path = $path }
            breakpoints = @(@{ line = 1 }, @{ line = 20 })
        }

        $response.body.breakpoints[0].verified | Should-BeTrue
        $response.body.breakpoints[1].verified | Should-BeFalse
        $response.body.breakpoints[1].line | Should-Be 20
        $response.body.breakpoints[1].message | Should-Be 'There is no statement on or after this line'
    }

    It "Does not verify a breakpoint in a file that does not exist" {
        $missing = [Path]::Combine($TestDrive, 'missing.ps1')

        $response = Invoke-DapRequest -Session $session -Command setBreakpoints -Arguments @{
            source = @{ path = $missing }
            breakpoints = @(@{ line = 1 })
        }

        $response.body.breakpoints[0].verified | Should-BeFalse
        $response.body.breakpoints[0].message | Should-Be "The source '$missing' does not exist"
    }

    It "Fails stackTrace when the script is not stopped" {
        $response = Invoke-DapRequest -Session $session -Command stackTrace -Arguments @{ threadId = $session.StoppedThread }

        $response.success | Should-BeFalse
        $response.message | Should-Be 'The script is not stopped'
    }
}

Describe "Stepping with the <Console> console" -ForEach @(
    @{ Console = 'internalConsole' }
    @{ Console = 'integratedTerminal' }
) {
    BeforeEach {
        $session = Start-DapServer
        $script = [Path]::Combine($TestDrive, "step-$Console.ps1")
        Set-Content -LiteralPath $script -Value $DebugScript
        $launchArgs = @{ script = $script; console = $Console }
    }

    AfterEach {
        if ($session) {
            Stop-DapServer -Session $session | Should-BeCollection @()
        }
    }

    It "Stops at a breakpoint and continues to the end" {
        $null = Start-DapDebugLaunch -Session $session -Arguments $launchArgs -Breakpoint 7

        $stopped = Wait-DapStopped -Session $session
        $stopped.body.reason | Should-Be breakpoint
        # The launched script's runspace, its id is the thread's.
        Get-DapThreadName -Session $session -ThreadId $stopped.body.threadId | Should-Be Main
        # There is no prompt in a terminal, the client is told where to run PowerShell instead.
        $stopped.body.description | Should-Be "Paused on breakpoint, use the debugger's REPL (DAP evaluate)"

        $frames = @(Get-DapStackFrame -Session $session)
        # Only the launched script's frames, not the ones that run it.
        $frames.Count | Should-Be 1
        $frames[0].line | Should-Be 7
        $frames[0].source.path | Should-Be $script

        $continue = Invoke-DapRequest -Session $session -Command continue -Arguments @{ threadId = $session.StoppedThread }
        $continue.success | Should-BeTrue
        $messages = Read-DapMessageUntil -Session $session -Event terminated

        ($messages | Where-Object event -EQ exited).body.exitCode | Should-Be 0
        if ($Console -eq 'internalConsole') {
            $messages | Get-DapOutput | Should-Be "done 1 2`n"
        }
    }

    It "Steps into, out of and over statements" {
        $null = Start-DapDebugLaunch -Session $session -Arguments $launchArgs -Breakpoint 7
        $null = Wait-DapStopped -Session $session

        $null = Invoke-DapRequest -Session $session -Command stepIn -Arguments @{ threadId = $session.StoppedThread }
        $stopped = Wait-DapStopped -Session $session
        $stopped.body.reason | Should-Be step
        # Like the PowerShell debugger it stops on the opening brace of the function first.
        $frames = @(Get-DapStackFrame -Session $session)
        $frames.Count | Should-Be 2
        $frames[0].name | Should-Be 'Get-Two'
        $frames[0].line | Should-Be 3
        $frames[1].line | Should-Be 7

        $null = Invoke-DapRequest -Session $session -Command next -Arguments @{ threadId = $session.StoppedThread }
        $null = Wait-DapStopped -Session $session
        (Get-DapStackFrame -Session $session)[0].line | Should-Be 4

        # Out to the statement after the call.
        $null = Invoke-DapRequest -Session $session -Command stepOut -Arguments @{ threadId = $session.StoppedThread }
        $stopped = Wait-DapStopped -Session $session
        $stopped.body.reason | Should-Be step
        $frames = @(Get-DapStackFrame -Session $session)
        $frames.Count | Should-Be 1
        $frames[0].line | Should-Be 8

        # Stepping past the end runs to the end, it does not stop in the statements that run the script.
        $null = Invoke-DapRequest -Session $session -Command next -Arguments @{ threadId = $session.StoppedThread }
        $messages = Read-DapMessageUntil -Session $session -Event terminated
        @($messages | Where-Object event -EQ stopped) | Should-BeCollection @()
        ($messages | Where-Object event -EQ exited).body.exitCode | Should-Be 0
    }

    It "Steps over a function call" {
        $null = Start-DapDebugLaunch -Session $session -Arguments $launchArgs -Breakpoint 7
        $null = Wait-DapStopped -Session $session

        $null = Invoke-DapRequest -Session $session -Command next -Arguments @{ threadId = $session.StoppedThread }
        $stopped = Wait-DapStopped -Session $session

        $stopped.body.reason | Should-Be step
        (Get-DapStackFrame -Session $session)[0].line | Should-Be 8
        $null = Invoke-DapRequest -Session $session -Command continue -Arguments @{ threadId = $session.StoppedThread }
        $null = Read-DapMessageUntil -Session $session -Event terminated
    }

    It "Pauses a running script" {
        $started = [Path]::Combine($TestDrive, "started-$Console")
        # The first Start-Sleep imports its module, the pause could stop in that module's manifest.
        Set-Content -LiteralPath $script -Value "Start-Sleep -Milliseconds 1; `$null = New-Item '$started'; while (`$true) { Start-Sleep -Milliseconds 20 }"
        $null = Start-DapDebugLaunch -Session $session -Arguments $launchArgs
        Wait-Path $started

        # Nothing stopped yet, the client knows the thread from the threads request.
        $mainId = ((Invoke-DapRequest -Session $session -Command threads).body.threads | Where-Object name -EQ Main).id
        $pause = Invoke-DapRequest -Session $session -Command pause -Arguments @{ threadId = $mainId }
        $pause.success | Should-BeTrue
        $stopped = Wait-DapStopped -Session $session

        $stopped.body.reason | Should-Be pause
        (Get-DapStackFrame -Session $session)[0].source.path | Should-Be $script
    }

    It "Sets a breakpoint while the script runs" {
        $marker = [Path]::Combine($TestDrive, "marker-$Console")
        Set-Content -LiteralPath $script -Value @"
while (-not (Test-Path -LiteralPath '$marker')) { Start-Sleep -Milliseconds 20 }
'reached'
"@
        $null = Start-DapDebugLaunch -Session $session -Arguments $launchArgs

        $response = Invoke-DapRequest -Session $session -Command setBreakpoints -Arguments @{
            source = @{ path = $script }
            breakpoints = @(@{ line = 2 })
        }
        $response.body.breakpoints[0].verified | Should-BeTrue
        $null = New-Item -Path $marker -ItemType File

        $stopped = Wait-DapStopped -Session $session
        $stopped.body.reason | Should-Be breakpoint
        (Get-DapStackFrame -Session $session)[0].line | Should-Be 2
    }

    It "Stops the script on disconnect while it is stopped" {
        $null = Start-DapDebugLaunch -Session $session -Arguments $launchArgs -Breakpoint 1
        $null = Wait-DapStopped -Session $session

        $seq = Send-DapRequest -Session $session -Command disconnect
        $messages = Read-DapMessageUntil -Session $session -RequestSeq $seq

        $messages[-1].success | Should-BeTrue
        $session.Async.AsyncWaitHandle.WaitOne(10000) | Should-BeTrue
    }
}

Describe "The host's debugger" {
    It "Does not see the stops of the session and works again after it" {
        # The handler stands in for the [DBG] prompt of ConsoleHost.
        $session = Start-DapServer -Setup '$global:HostStops = 0; $Host.DebuggerEnabled = $true; [runspace]::DefaultRunspace.Debugger.add_DebuggerStop({ $global:HostStops++ })'
        try {
            $script = [Path]::Combine($TestDrive, 'host.ps1')
            Set-Content -LiteralPath $script -Value $DebugScript
            $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $script } -Breakpoint 1
            $null = Wait-DapStopped -Session $session
            Send-DapContinue -Session $session
            $null = Read-DapMessageUntil -Session $session -Event terminated
            $null = Invoke-DapRequest -Session $session -Command disconnect
            $session.Async.AsyncWaitHandle.WaitOne(10000) | Should-BeTrue

            $ps = [PowerShell]::Create()
            try {
                $ps.Runspace = $session.PowerShell.Runspace
                $async = $ps.AddScript({
                        $during = $global:HostStops
                        & { Wait-Debugger; $null = 1 }
                        [PSCustomObject]@{
                            During = $during
                            After = $global:HostStops
                            Breakpoints = @(Get-PSBreakpoint).Count
                            DebuggerEnabled = $Host.DebuggerEnabled
                        }
                    }).BeginInvoke()
                # Without a handler Wait-Debugger never returns.
                $async.AsyncWaitHandle.WaitOne(10000) | Should-BeTrue
                $actual = $ps.EndInvoke($async)[0]
            }
            finally {
                $ps.Stop()
                $ps.Dispose()
            }
            $actual.During | Should-Be 0
            $actual.After | Should-Be 1
            $actual.Breakpoints | Should-Be 0
            $actual.DebuggerEnabled | Should-BeTrue
        }
        finally {
            Stop-DapServer -Session $session | Should-BeCollection @()
        }
    }
}

Describe "Variables" {
    BeforeAll {
        # The line numbers are used by the tests.
        $script:VariableScript = @'
$outer = 'out'
function Test-Inner {
    param ($Arg)
    $inner = @(1, 2)
    $inner.Count
}
Test-Inner -Arg 'value'
'@
    }

    BeforeEach {
        $session = Start-DapServer
        $script = [Path]::Combine($TestDrive, 'vars.ps1')
        Set-Content -LiteralPath $script -Value $VariableScript
        # Only a test that runs with both has a $Console.
        $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $script; console = $Console ?? 'internalConsole' } -Breakpoint 5
        $null = Wait-DapStopped -Session $session
    }

    AfterEach {
        if ($session) {
            Stop-DapServer -Session $session | Should-BeCollection @()
        }
    }

    It "Lists what Get-Variable shows in the stopped frame with the <Console> console" -ForEach @(
        @{ Console = 'internalConsole' }
        @{ Console = 'integratedTerminal' }
    ) {
        $frames = @(Get-DapStackFrame -Session $session)
        $frames[0].name | Should-Be 'Test-Inner'

        $vars = Get-DapVariable -Session $session -FrameId 0

        $vars['$inner'].value | Should-Be '1 2'
        $vars['$inner'].type | Should-Be 'Object[]'
        $vars['$inner'].evaluateName | Should-Be '$inner'
        $vars['$inner'].variablesReference | Should-Be 0
        $vars['$Arg'].value | Should-Be '"value"'
        $vars['$Arg'].type | Should-Be 'String'
        # Inherited from the caller like Get-Variable shows it.
        $vars['$outer'].value | Should-Be '"out"'
        $vars['$true'].value | Should-Be '$true'
        $vars['$null'].value | Should-Be '$null'
    }

    It "Lists the variables of a caller frame" {
        $frames = @(Get-DapStackFrame -Session $session)
        $frames.Count | Should-Be 2

        $vars = Get-DapVariable -Session $session -FrameId 1

        $vars['$outer'].value | Should-Be '"out"'
        $vars.ContainsKey('$inner') | Should-BeFalse
        $vars.ContainsKey('$Arg') | Should-BeFalse
        # The global scope is included like Get-Variable shows it.
        $vars.ContainsKey('$PSVersionTable') | Should-BeTrue
    }

    It "Evaluates PowerShell in the stopped frame" {
        $response = Invoke-DapRequest -Session $session -Command evaluate -Arguments @{
            expression = 'Write-Host "host $Arg"; Write-Warning "warned"; $inner.Count * 10; $outer'
            frameId = 0
            context = 'repl'
        }

        $response.success | Should-BeTrue
        # Out-String uses the newline of the platform.
        $response.body.result | Should-Be ('host value', 'warned', '20', 'out' -join [Environment]::NewLine)
        $response.body.variablesReference | Should-Be 0
    }

    It "Fails evaluating PowerShell that does not parse or fails" {
        $parse = Invoke-DapRequest -Session $session -Command evaluate -Arguments @{ expression = '1 +'; frameId = 0; context = 'repl' }
        $parse.success | Should-BeFalse
        $parse.message | Should-BeLikeString "*You must provide a value expression*"

        $thrown = Invoke-DapRequest -Session $session -Command evaluate -Arguments @{ expression = 'throw "boom"'; frameId = 0; context = 'repl' }
        $thrown.success | Should-BeFalse
        $thrown.message | Should-Be 'boom'
    }

    It "Shows a variable or its property on hover" {
        $variable = Invoke-DapRequest -Session $session -Command evaluate -Arguments @{ expression = '$Arg'; frameId = 0; context = 'hover' }
        $variable.body.result | Should-Be '"value"'
        $variable.body.type | Should-Be 'String'

        $property = Invoke-DapRequest -Session $session -Command evaluate -Arguments @{ expression = '$Arg.Length'; frameId = 0; context = 'hover' }
        $property.body.result | Should-Be '5'

        # A command under the cursor is not run.
        $command = Invoke-DapRequest -Session $session -Command evaluate -Arguments @{ expression = 'Remove-Item'; frameId = 0; context = 'hover' }
        $command.success | Should-BeFalse
        $command.message | Should-Be 'Only a variable is shown on hover'
    }

    It "Reads a variable of a caller frame but runs commands only in the stopped one" {
        $outer = Invoke-DapRequest -Session $session -Command evaluate -Arguments @{ expression = '$outer'; frameId = 1; context = 'watch' }
        $outer.body.result | Should-Be '"out"'

        $inner = Invoke-DapRequest -Session $session -Command evaluate -Arguments @{ expression = '$inner'; frameId = 1; context = 'watch' }
        $inner.success | Should-BeFalse
        $inner.message | Should-Be 'The variable $inner does not exist in this frame'

        $command = Invoke-DapRequest -Session $session -Command evaluate -Arguments @{ expression = '1 + 1'; frameId = 1; context = 'repl' }
        $command.success | Should-BeFalse
        $command.message | Should-Be 'PowerShell can only run a command in the stopped frame, the top one'
    }

    It "Fails evaluate without a frame of a stopped thread" {
        $response = Invoke-DapRequest -Session $session -Command evaluate -Arguments @{ expression = '1'; context = 'repl' }

        $response.success | Should-BeFalse
        $response.message | Should-Be 'PowerShell can only be run while the script is stopped, in one of its frames'
    }

    It "Fails a frame or reference that does not exist" {
        $scopes = Invoke-DapRequest -Session $session -Command scopes -Arguments @{ frameId = 5 }
        $scopes.success | Should-BeFalse
        $scopes.message | Should-Be 'The frame 5 does not exist'

        $vars = Invoke-DapRequest -Session $session -Command variables -Arguments @{ variablesReference = 10 }
        $vars.success | Should-BeFalse
        $vars.message | Should-Be 'The variables reference 10 does not exist'
    }

    It "Invalidates the references once the script resumes" {
        $scopes = Invoke-DapRequest -Session $session -Command scopes -Arguments @{ frameId = 0 }
        $reference = $scopes.body.scopes[0].variablesReference

        $null = Invoke-DapRequest -Session $session -Command next -Arguments @{ threadId = $session.StoppedThread }
        $null = Wait-DapStopped -Session $session
        $vars = Invoke-DapRequest -Session $session -Command variables -Arguments @{ variablesReference = $reference }

        $vars.success | Should-BeFalse
        $vars.message | Should-Be "The variables reference $reference does not exist"
    }

    It "Fails variables once the script ended" {
        $null = Invoke-DapRequest -Session $session -Command continue -Arguments @{ threadId = $session.StoppedThread }
        $null = Read-DapMessageUntil -Session $session -Event terminated

        $vars = Invoke-DapRequest -Session $session -Command variables -Arguments @{ variablesReference = 1 }

        $vars.success | Should-BeFalse
        $vars.message | Should-Be 'The script is not stopped'
    }
}
