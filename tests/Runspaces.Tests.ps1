using module ../output/PowerConch.DAP
using namespace System.IO

BeforeAll { . ([Path]::Combine($PSScriptRoot, 'common.ps1')) }

# The line numbers of the scripts are used by the tests.
Describe "Runspaces the script opens" {
    BeforeEach {
        $session = Start-DapServer
        $outer = [Path]::Combine($TestDrive, 'outer.ps1')
        $inner = [Path]::Combine($TestDrive, 'inner.ps1')
        Set-Content -LiteralPath $inner -Value @'
param ($Value)
$innerVar = "inner $Value"
$innerVar
'@
    }

    AfterEach {
        if ($session) {
            Stop-DapServer -Session $session | Should-BeCollection @()
        }
    }

    It "Debugs a runspace opened by the script as another thread with the <Console> console" -ForEach @(
        @{ Console = 'internalConsole' }
        @{ Console = 'integratedTerminal' }
    ) {
        Set-Content -LiteralPath $outer -Value @"
`$rs = [runspacefactory]::CreateRunspace()
`$rs.Open()
`$ps = [powershell]::Create(`$rs)
`$null = `$ps.AddCommand('$inner').AddArgument('arg')
`$result = `$ps.Invoke()
`$rs.Dispose()
"result `$result"
"@
        $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $outer; console = $Console } -Breakpoint 2 -BreakpointPath $inner

        $messages = @(Read-DapMessageUntil -Session $session -Event stopped)
        $threadId = $session.StoppedThread
        $messages[-1].body.reason | Should-Be breakpoint
        $messages[-1].body.allThreadsStopped | Should-BeFalse
        ($messages | Where-Object { $_.event -eq 'thread' -and $_.body.reason -eq 'started' }).body.threadId | Should-Be $threadId

        $threads = (Invoke-DapRequest -Session $session -Command threads).body.threads
        $mainId = ($threads | Where-Object name -EQ Main).id
        @($threads.id) | Should-BeCollection @($mainId, $threadId)
        # Only the runspace stopped, the script waits for it in Invoke.
        (Invoke-DapRequest -Session $session -Command stackTrace -Arguments @{ threadId = $mainId }).success | Should-BeFalse

        $frames = @(Get-DapStackFrame -Session $session)
        $frames[0].source.path | Should-Be $inner
        $frames[0].line | Should-Be 2

        $null = Invoke-DapRequest -Session $session -Command next -Arguments @{ threadId = $threadId }
        $stopped = Wait-DapStopped -Session $session
        $stopped.body.reason | Should-Be step
        $stopped.body.threadId | Should-Be $threadId
        @(Get-DapStackFrame -Session $session)[0].line | Should-Be 3
        $vars = Get-DapVariable -Session $session
        $vars['$innerVar'].value | Should-Be '"inner arg"'
        $vars['$Value'].value | Should-Be '"arg"'

        Send-DapContinue -Session $session
        $messages = @(Read-DapMessageUntil -Session $session -Event terminated)
        ($messages | Where-Object { $_.event -eq 'thread' -and $_.body.reason -eq 'exited' }).body.threadId | Should-Be $threadId
        ($messages | Where-Object event -EQ exited).body.exitCode | Should-Be 0
        $messages | Get-DapOutput | Should-Be ($Console -eq 'internalConsole' ? "result inner arg`n" : '')
    }

    It "Debugs a script run by ForEach-Object -Parallel" {
        Set-Content -LiteralPath $outer -Value @"
`$inner = '$inner'
`$result = 1 | ForEach-Object -Parallel { & `$using:inner 'par' }
"result `$result"
"@
        $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $outer; console = 'internalConsole' } -Breakpoint 3 -BreakpointPath $inner

        $null = Wait-DapStopped -Session $session
        Get-DapThreadName -Session $session -ThreadId $session.StoppedThread | Should-NotBe Main
        $frames = @(Get-DapStackFrame -Session $session)
        $frames[0].source.path | Should-Be $inner
        $frames[0].line | Should-Be 3

        Send-DapContinue -Session $session
        Read-DapMessageUntil -Session $session -Event terminated | Get-DapOutput | Should-Be "result inner par`n"
    }

    It "Debugs a ForEach-Object -Parallel block in the file it is written in" {
        Set-Content -LiteralPath $outer -Value @'
$prefix = 'p'
$result = 1 | ForEach-Object -Parallel {
    $inParallel = "$using:prefix $_"
    "$inParallel $PSCommandPath"
}
"result $result"
'@
        $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $outer; console = 'internalConsole' } -Breakpoint 3

        $null = Wait-DapStopped -Session $session
        $frames = @(Get-DapStackFrame -Session $session)
        $frames[0].source.path | Should-Be $outer
        $frames[0].line | Should-Be 3
        # The thread is the runspace the block runs in, its id is the one the code sees.
        $id = Invoke-DapRequest -Session $session -Command evaluate -Arguments @{
            expression = '[runspace]::DefaultRunspace.Id'
            frameId = $frames[0].id
            context = 'repl'
        }
        $id.body.result | Should-Be "$($session.StoppedThread)"

        Send-DapContinue -Session $session
        # $PSCommandPath is the file of the block rather than empty for a block parsed from its text.
        Read-DapMessageUntil -Session $session -Event terminated | Get-DapOutput | Should-Be "result p 1 $outer`n"
    }

    It "Runs a ForEach-Object -Parallel block from its text when injectScriptBlockSource is false" {
        Set-Content -LiteralPath $outer -Value @'
$result = 1 | ForEach-Object -Parallel {
    "in [$PSCommandPath]"
}
"result $result"
'@
        $null = Start-DapDebugLaunch -Session $session -Arguments @{
            script = $outer
            console = 'internalConsole'
            injectScriptBlockSource = $false
        } -Breakpoint 2

        # The breakpoint is in the file, the block runs from a copy parsed from its text.
        $messages = @(Read-DapMessageUntil -Session $session -Event terminated)
        @($messages | Where-Object event -EQ stopped) | Should-BeCollection @()
        $messages | Get-DapOutput | Should-Be "result in []`n"
    }

    It "Runs a ForEach-Object -Parallel block from its text when another block has the same text" {
        # Which block a task runs is not known so neither stops.
        Set-Content -LiteralPath $outer -Value @'
$r1 = 1 | ForEach-Object -Parallel {
    $v = "same $_"
    $v
}
$r2 = 2 | ForEach-Object -Parallel {
    $v = "same $_"
    $v
}
"result $r1 $r2"
'@
        $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $outer; console = 'internalConsole' } -Breakpoint 7

        $messages = @(Read-DapMessageUntil -Session $session -Event terminated)
        @($messages | Where-Object event -EQ stopped) | Should-BeCollection @()
        $messages | Get-DapOutput | Should-Be "result same 1 same 2`n"
        # Once for the text, it says why the breakpoint is not hit and where the blocks are.
        $warnings = @($messages | Where-Object { $_.event -eq 'output' -and $_.body.category -eq 'console' })
        $warnings.Count | Should-Be 1
        $warnings[0].body.output | Should-BeLikeString "*has the same text as the blocks at $($outer):1, $($outer):5*"
    }

    It "Stops once at a breakpoint on the line a ForEach-Object -Parallel block starts on" {
        # The breakpoint is for the statement, not the block's opening brace.
        Set-Content -LiteralPath $outer -Value @'
$result = 1 | ForEach-Object -Parallel {
    "in $_"
}
"result $result"
'@
        $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $outer; console = 'internalConsole' } -Breakpoint 1

        $null = Wait-DapStopped -Session $session
        Get-DapThreadName -Session $session -ThreadId $session.StoppedThread | Should-Be Main
        Send-DapContinue -Session $session
        $messages = @(Read-DapMessageUntil -Session $session -Event terminated)
        @($messages | Where-Object event -EQ stopped) | Should-BeCollection @()
        $messages | Get-DapOutput | Should-Be "result in 1`n"
    }

    It "Stops at a breakpoint set while a ForEach-Object -Parallel block runs" {
        $go = [Path]::Combine($TestDrive, 'go.flag')
        $started = [Path]::Combine($TestDrive, 'started.flag')
        Set-Content -LiteralPath $outer -Value @"
1 | ForEach-Object -Parallel {
    `$null = New-Item -Path '$started' -ItemType File
    while (-not (Test-Path -LiteralPath '$go')) { Start-Sleep -Milliseconds 20 }
    `$late = 'late'
    `$late
}
"@
        $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $outer; console = 'internalConsole' }

        Wait-Path $started
        $bp = Invoke-DapRequest -Session $session -Command setBreakpoints -Arguments @{
            source = @{ path = $outer }
            breakpoints = @(@{ line = 5 })
        }
        $bp.body.breakpoints[0].verified | Should-BeTrue
        $null = New-Item -Path $go -ItemType File

        $null = Wait-DapStopped -Session $session
        $frames = @(Get-DapStackFrame -Session $session)
        $frames[0].source.path | Should-Be $outer
        $frames[0].line | Should-Be 5
    }

    It "Debugs each run of a block in its file with <Case>" -ForEach @(
        @{
            Case = 'ForEach-Object -Parallel using its runspace again'
            Run = '$result = 1..3 | ForEach-Object -ThrottleLimit 1 -Parallel {'
            End = '}'
            Item = '"$using:prefix $_"'
            Expected = 'p 1', 'p 2', 'p 3'
        }
        @{
            Case = 'ForEach-Object -Parallel -AsJob'
            Run = '$result = 1..3 | ForEach-Object -ThrottleLimit 1 -AsJob -Parallel {'
            End = '} | Receive-Job -Wait -AutoRemoveJob'
            Item = '"$using:prefix $_"'
            Expected = 'p 1', 'p 2', 'p 3'
        }
        @{
            Case = 'Start-ThreadJob with input and arguments'
            Run = '$result = foreach ($i in 1..3) { Start-ThreadJob -InputObject $i -ArgumentList a -ScriptBlock {'
            End = '} | Receive-Job -Wait -AutoRemoveJob }'
            Item = '"$using:prefix $(@($input)) $($args[0])"'
            Expected = 'p 1 a', 'p 2 a', 'p 3 a'
        }
    ) {
        Set-Content -LiteralPath $outer -Value @"
`$prefix = 'p'
$Run
    `$item = $Item
    `$item
$End
"result `$(`$result -join ',')"
"@
        $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $outer; console = 'internalConsole' } -Breakpoint 4

        foreach ($want in $Expected) {
            $null = Wait-DapStopped -Session $session
            $frames = @(Get-DapStackFrame -Session $session)
            $frames[0].source.path | Should-Be $outer
            $frames[0].line | Should-Be 4
            # The statements that run the block in its file are not frames of the client.
            $frames | Where-Object { -not $_.source.path } | Should-BeCollection @()
            (Get-DapVariable -Session $session)['$item'].value | Should-Be "`"$want`""

            if ($want -eq $Expected[0]) {
                # A step to the end of the block stops in the file, not in the statements that run it.
                $null = Invoke-DapRequest -Session $session -Command next -Arguments @{ threadId = $session.StoppedThread }
                $null = Wait-DapStopped -Session $session
                $frames = @(Get-DapStackFrame -Session $session)
                $frames[0].source.path | Should-Be $outer
                $frames[0].line | Should-Be 5
            }
            Send-DapContinue -Session $session
        }

        Read-DapMessageUntil -Session $session -Event terminated | Get-DapOutput | Should-Be "result $($Expected -join ',')`n"
    }

    It "Runs a block from its text in a runspace in ConstrainedLanguage" {
        # The command that runs a block from its file calls methods, which ConstrainedLanguage does not allow.
        Set-Content -LiteralPath $outer -Value @'
$rs = [runspacefactory]::CreateRunspace()
$rs.Open()
$rs.SessionStateProxy.LanguageMode = 'ConstrainedLanguage'
$ps = [powershell]::Create($rs)
$null = $ps.AddScript({ "in $($ExecutionContext.SessionState.LanguageMode)" }.ToString())
"result $($ps.Invoke()) errors $($ps.Streams.Error.Count)"
$rs.Dispose()
'@
        $messages = Invoke-DapLaunch -Session $session -Arguments @{ script = $outer; console = 'internalConsole' }

        $messages | Get-DapOutput | Should-Be "result in ConstrainedLanguage errors 0`n"
    }

    It "Stops in a startup script of a runspace opened with <Method>" -ForEach @(
        @{ Method = 'Open' }
        @{ Method = 'OpenAsync' }
    ) {
        Set-Content -LiteralPath $outer -Value @"
`$iss = [initialsessionstate]::CreateDefault2()
`$null = `$iss.StartupScripts.Add('$inner')
`$rs = [runspacefactory]::CreateRunspace(`$iss)
`$rs.$Method()
while (`$rs.RunspaceAvailability -ne 'Available') { Start-Sleep -Milliseconds 20 }
`$rs.Dispose()
"@
        $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $outer; console = 'internalConsole' } -Breakpoint 2 -BreakpointPath $inner

        $stopped = Wait-DapStopped -Session $session
        $stopped.body.reason | Should-Be breakpoint
        $frames = @(Get-DapStackFrame -Session $session)
        $frames[0].source.path | Should-Be $inner
        $frames[0].line | Should-Be 2

        Send-DapContinue -Session $session
        $messages = @(Read-DapMessageUntil -Session $session -Event terminated)
        ($messages | Where-Object event -EQ exited).body.exitCode | Should-Be 0
    }

    It "Ends while a runspace the script opened is still opening" {
        $started = [Path]::Combine($TestDrive, 'opening-started')
        $slow = [Path]::Combine($TestDrive, 'slow.ps1')
        Set-Content -LiteralPath $slow -Value "`$null = New-Item '$started'; Start-Sleep -Seconds 1"
        Set-Content -LiteralPath $outer -Value @"
`$iss = [initialsessionstate]::CreateDefault2()
`$null = `$iss.StartupScripts.Add('$slow')
`$rs = [runspacefactory]::CreateRunspace(`$iss)
`$rs.OpenAsync()
while (-not (Test-Path -LiteralPath '$started')) { Start-Sleep -Milliseconds 20 }
"@
        $messages = Invoke-DapLaunch -Session $session -Arguments @{ script = $outer; console = 'internalConsole' }

        ($messages | Where-Object event -EQ exited).body.exitCode | Should-Be 0
    }

    It "Stops a runspace that is stopped on disconnect" {
        Set-Content -LiteralPath $outer -Value @"
`$ps = [powershell]::Create()
`$null = `$ps.AddCommand('$inner').AddArgument('arg')
`$ps.Invoke()
"@
        $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $outer; console = 'internalConsole' } -Breakpoint 2 -BreakpointPath $inner
        $null = Wait-DapStopped -Session $session

        (Invoke-DapRequest -Session $session -Command disconnect).success | Should-BeTrue
        $session.Async.AsyncWaitHandle.WaitOne(10000) | Should-BeTrue
    }
}
