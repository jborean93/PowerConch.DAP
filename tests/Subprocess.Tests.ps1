using module ../output/PowerConch.DAP
using namespace System.IO

BeforeAll { . ([Path]::Combine($PSScriptRoot, 'common.ps1')) }

# The line numbers of the scripts are used by the tests.
Describe "Subprocesses of a launched script" {
    BeforeEach {
        $child = [Path]::Combine($TestDrive, 'child.ps1')
        Set-Content -LiteralPath $child -Value @'
$childVar = "in child"
"child ran"
exit 3
'@
        $outer = [Path]::Combine($TestDrive, 'outer.ps1')
        Set-Content -LiteralPath $outer -Value @"
& ([Environment]::ProcessPath) -NoProfile -NonInteractive -File '$child'
"outer got `$LASTEXITCODE"
"@
        $parent = Start-DapAdapter
        $childSession = $null
    }

    AfterEach {
        foreach ($session in $childSession, $parent) {
            if ($session) {
                Stop-DapAdapter -Session $session | Should-Be ''
            }
        }
    }

    It "Debugs a pwsh started by the script in a child session" {
        $null = Start-DapDebugLaunch -Session $parent -Arguments @{ script = $outer; console = 'internalConsole' } -StartDebugging
        $childSession = Start-DapChildSession -Parent $parent -Path $child -Line 2

        # The child waited for the breakpoint before it ran its script.
        (Wait-DapStopped -Session $childSession).body.reason | Should-Be breakpoint
        $frames = @(Get-DapStackFrame -Session $childSession)
        $frames.Count | Should-Be 1
        $frames[0].source.path | Should-Be $child
        $frames[0].line | Should-Be 2
        (Get-DapVariable -Session $childSession)['$childVar'].value | Should-Be '"in child"'

        Send-DapContinue -Session $childSession
        $childMessages = @(Read-DapMessageUntil -Session $childSession -Event terminated)
        ($childMessages | Where-Object event -EQ exited).body.exitCode | Should-Be 3

        # The child's console ran without its [DBG] prompt, the child session handled the stop.
        Read-DapMessageUntil -Session $parent -Event terminated | Get-DapOutput |
            Should-MatchString '^child ran\s+outer got 3\s+$'
    }

    It "Debugs a block the script runs in a pwsh from its text with <Case>" -ForEach @(
        @{ Case = 'pwsh { }'; Console = 'internalConsole'; Run = "`$result = & ([Environment]::ProcessPath) -NoProfile -NonInteractive { param (`$a)"; End = '} -args x' }
        @{ Case = 'Start-Job'; Console = 'internalConsole'; Run = '$result = Start-Job -ArgumentList x -ScriptBlock { param ($a)'; End = '} | Receive-Job -Wait -AutoRemoveJob' }
        # A job started from the console's runspace gets the debug mode RemoteScript, its server debugger then waits at
        # each stop for Receive-Job to debug it.
        @{ Case = 'Start-Job in the integratedTerminal'; Console = 'integratedTerminal'; Run = '$result = Start-Job -ArgumentList x -ScriptBlock { param ($a)'; End = '} | Receive-Job -Wait -AutoRemoveJob' }
    ) {
        $outFile = [Path]::Combine($TestDrive, 'result.txt')
        Set-Content -LiteralPath $outer -Value @"
$Run
    `$inChild = "child `$a"
    `$inChild
$End
Set-Content -LiteralPath '$outFile' -Value "outer got `$result"
"@
        $null = Start-DapDebugLaunch -Session $parent -Arguments @{ script = $outer; console = $Console } -StartDebugging
        # The block is in the parent's script, the child runs its text.
        $childSession = Start-DapChildSession -Parent $parent -Path $outer -Line 3

        (Wait-DapStopped -Session $childSession).body.reason | Should-Be breakpoint
        $frames = @(Get-DapStackFrame -Session $childSession)
        $frames[0].source.path | Should-Be $outer
        $frames[0].line | Should-Be 3
        (Get-DapVariable -Session $childSession)['$inChild'].value | Should-Be '"child x"'

        # A step past the end of the block goes through the statements that run it rather than stop in them.
        $null = Invoke-DapRequest -Session $childSession -Command next -Arguments @{ threadId = $childSession.StoppedThread }
        $null = Wait-DapStopped -Session $childSession
        $frames = @(Get-DapStackFrame -Session $childSession)
        $frames[0].source.path | Should-Be $outer
        $frames[0].line | Should-Be 4
        $null = Send-DapRequest -Session $childSession -Command next -Arguments @{ threadId = $childSession.StoppedThread }
        $childMessages = @(Read-DapMessageUntil -Session $childSession -Event terminated)
        @($childMessages | Where-Object event -EQ stopped) | Should-BeCollection @()

        $null = Read-DapMessageUntil -Session $parent -Event terminated
        Get-Content -LiteralPath $outFile | Should-Be 'outer got child x'
    }

    It "Does not debug subprocesses <Case>" -ForEach @(
        @{ Case = 'with subProcess false'; StartDebugging = $true; Launch = @{ subProcess = $false } }
        @{ Case = 'without a client that supports startDebugging'; StartDebugging = $false; Launch = @{} }
    ) {
        $launchArgs = @{ script = $outer; console = 'internalConsole' } + $Launch
        $null = Start-DapDebugLaunch -Session $parent -Arguments $launchArgs -StartDebugging:$StartDebugging

        $messages = @(Read-DapMessageUntil -Session $parent -Event terminated)
        @($messages | Where-Object command -EQ startDebugging) | Should-BeCollection @()
        $messages | Get-DapOutput | Should-MatchString '^child ran\s+outer got 3\s+$'
    }

    It "Runs a block a pwsh runs from its text when another block has the same text" {
        # Which block a pwsh runs is not known so neither stops.
        Set-Content -LiteralPath $outer -Value @'
$r1 = Start-Job {
    $v = 'same'
    $v
} | Receive-Job -Wait -AutoRemoveJob
$r2 = & ([Environment]::ProcessPath) -NoProfile -NonInteractive {
    $v = 'same'
    $v
}
"outer got $r1 $r2"
'@
        $null = Start-DapDebugLaunch -Session $parent -Arguments @{ script = $outer; console = 'internalConsole' } -StartDebugging

        foreach ($i in 1, 2) {
            $childSession = Start-DapChildSession -Parent $parent -Path $outer -Line 7
            $childMessages = @(Read-DapMessageUntil -Session $childSession -Event terminated)
            @($childMessages | Where-Object event -EQ stopped) | Should-BeCollection @()
            $childMessages | Get-DapOutput -Category console | Should-BeLikeString "*has the same text as the blocks at $($outer):1, $($outer):5*"
            Stop-DapAdapter -Session $childSession | Should-Be ''
            $childSession = $null
        }

        Read-DapMessageUntil -Session $parent -Event terminated | Get-DapOutput | Should-BeLikeString '*outer got same same*'
    }

    It "Gives the child session the injectScriptBlockSource of the launch" {
        $null = Start-DapDebugLaunch -Session $parent -Arguments @{
            script = $outer
            console = 'internalConsole'
            injectScriptBlockSource = $false
        } -StartDebugging

        $request = Read-DapMessageUntil -Session $parent -Request startDebugging | Select-Object -Last 1
        $request.arguments.configuration.injectScriptBlockSource | Should-BeFalse
        # Lets the subprocess run rather than wait for a debugger.
        Send-DapResponse -Session $parent -Request $request -ErrorMessage 'no child sessions'
        $null = Read-DapMessageUntil -Session $parent -Event terminated
    }

    It "Runs the subprocess without waiting when the client fails startDebugging" {
        $null = Start-DapDebugLaunch -Session $parent -Arguments @{ script = $outer; console = 'internalConsole' } -StartDebugging
        $request = Read-DapMessageUntil -Session $parent -Request startDebugging | Select-Object -Last 1

        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        Send-DapResponse -Session $parent -Request $request -ErrorMessage 'no child sessions'
        $messages = @(Read-DapMessageUntil -Session $parent -Event terminated)

        # Well short of the 30 seconds it waits for a debugger.
        $sw.Elapsed.TotalSeconds | Should-BeLessThan 15
        $messages | Get-DapOutput | Should-BeLikeString '*outer got 3*'
    }
}
