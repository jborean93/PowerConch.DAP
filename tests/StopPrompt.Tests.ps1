using module ../output/PowerConch.DAP
using namespace System.IO

BeforeDiscovery {
    $script:NoPty = $IsWindows -or -not (Get-Command -Name python3 -ErrorAction Ignore)
}

BeforeAll {
    . ([Path]::Combine($PSScriptRoot, 'common.ps1'))

    # Reads messages until one matches, typing the key the client is asked
    # for like the VSCode extension does.
    Function Read-UntilMessage {
        param ([PSObject]$Session, [scriptblock]$Until)

        while ($msg = Read-DapMessage -Session $Session) {
            if ($msg.type -eq 'event' -and $msg.event -eq 'powerconch/sendKeyPress') {
                Send-TerminalText -Text 'p'
            }
            $msg
            if (& $Until $msg) {
                return
            }
        }
        throw "The adapter closed the connection"
    }

    Function Send-TerminalText {
        param ([string]$Text)

        foreach ($c in $Text.ToCharArray()) {
            $script:Terminal.StandardInput.Write($c)
            $script:Terminal.StandardInput.Flush()
            Start-Sleep -Milliseconds 20
        }
    }

    # Launches the script in a pty like the client's terminal, with breakpoints on the lines, and waits for its
    # first stop.
    Function Start-TerminalLaunch {
        param ([PSObject]$Session, [string]$Script, [int[]]$Breakpoint, [switch]$NoWait)

        $null = Invoke-DapRequest -Session $Session -Command initialize -Arguments @{
            clientID = 'vscode'
            supportsRunInTerminalRequest = $true
            supportsStartDebuggingRequest = $true
        }
        $seq = Send-DapRequest -Session $Session -Command launch -Arguments @{ script = $Script }
        $runInTerminal = Read-DapMessage -Session $Session
        $runInTerminal.command | Should-Be runInTerminal

        $psi = [System.Diagnostics.ProcessStartInfo]::new('python3')
        $psi.ArgumentList.Add([Path]::Combine($PSScriptRoot, 'data', 'ptyrelay.py'))
        $psi.ArgumentList.Add($script:TerminalLog)
        foreach ($arg in $runInTerminal.arguments.args) {
            $psi.ArgumentList.Add($arg)
        }
        $psi.WorkingDirectory = $runInTerminal.arguments.cwd
        # Keeps the typed lines out of the user's PSReadLine history.
        $psi.Environment['XDG_DATA_HOME'] = "$TestDrive"
        $psi.RedirectStandardInput = $true
        $psi.UseShellExecute = $false
        $script:Terminal = [System.Diagnostics.Process]::Start($psi)
        Send-DapResponse -Session $Session -Request $runInTerminal -Body @{ processId = $script:Terminal.Id }
        $null = Read-DapMessageUntil -Session $Session -RequestSeq $seq
        $null = Invoke-DapRequest -Session $Session -Command setBreakpoints -Arguments @{
            source = @{ path = $Script }
            breakpoints = @($Breakpoint | ForEach-Object { @{ line = $_ } })
        }
        $null = Send-DapRequest -Session $Session -Command configurationDone
        if (-not $NoWait) {
            Read-UntilMessage -Session $Session -Until { $args[0].event -eq 'stopped' } | Select-Object -Last 1
        }
    }

    # Waits for the terminal to show the text, the output has escape sequences around what PSReadLine renders.
    Function Wait-TerminalText {
        param (
            [string]$Text,
            # Text the terminal shows before it.
            [string]$After = ''
        )

        $pattern = "*$([WildcardPattern]::Escape($After))*$([WildcardPattern]::Escape($Text))*"
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        while ($sw.Elapsed.TotalSeconds -lt 30) {
            if ((Get-Content -LiteralPath $script:TerminalLog -Raw -ErrorAction Ignore) -like $pattern) {
                return
            }
            Start-Sleep -Milliseconds 100
        }
        # The test results are XML, which cannot have control characters like the escape in it.
        $shown = (Get-Content -LiteralPath $script:TerminalLog -Raw) -replace '[\x00-\x08\x0B\x0C\x0E-\x1F]', '?'
        throw "The terminal did not show '$Text': $shown"
    }
}

Describe "Prompt while stopped in the terminal" -Skip:$NoPty {
    BeforeEach {
        $session = Start-DapAdapter
        $script:TerminalLog = [Path]::Combine($TestDrive, "terminal-$([Guid]::NewGuid().ToString('N')).log")
        $script:Terminal = $null
    }

    AfterEach {
        if ($script:Terminal -and -not $script:Terminal.HasExited) {
            $script:Terminal.Kill($true)
        }
        if ($session) {
            Stop-DapAdapter -Session $session | Should-Be ''
        }
    }

    It "Runs PowerShell in the stopped frame and keeps a half typed line" {
        # The line numbers are used by the test.
        $script = [Path]::Combine($TestDrive, 'prompt.ps1')
        Set-Content -LiteralPath $script -Value @'
$a = 'first'
"line two $a"
$a = 'second'
"line four $a"
'@
        $stopped = Start-TerminalLaunch -Session $session -Script $script -Breakpoint 2, 4
        # The prompt is in the terminal, the client shows its own description of the stop.
        $stopped.body.PSObject.Properties['description'] | Should-BeNull

        # The normal prompt rather than [DBG]:, typed PowerShell runs in the stopped frame.
        Wait-TerminalText -Text 'PS '
        Get-Content -LiteralPath $script:TerminalLog -Raw | Should-NotBeLikeString '*`[DBG`]*'
        Send-TerminalText -Text "`"at stop [`$a]`"`r"
        Wait-TerminalText -Text 'at stop [first]'

        # The client is answered while the prompt waits for a key.
        $stack = Invoke-DapRequest -Session $session -Command stackTrace -Arguments @{ threadId = $session.StoppedThread }
        $stack.body.stackFrames[0].line | Should-Be 2

        # A half typed line is there again at the next stop.
        Send-TerminalText -Text '"half'
        Wait-TerminalText -Text '"half'
        $null = Send-DapRequest -Session $session -Command continue -Arguments @{ threadId = $session.StoppedThread }
        $null = Read-UntilMessage -Session $session -Until { $args[0].event -eq 'stopped' }
        Wait-TerminalText -Text '"half' -After 'line two first'
        Send-TerminalText -Text " line [`$a]`"`r"
        Wait-TerminalText -Text 'half line [second]'

        $null = Send-DapRequest -Session $session -Command continue -Arguments @{ threadId = $session.StoppedThread }
        $messages = @(Read-UntilMessage -Session $session -Until { $args[0].event -eq 'terminated' })
        ($messages | Where-Object event -EQ exited).body.exitCode | Should-Be 0
        Wait-TerminalText -Text 'line four second'
        $null = Invoke-DapRequest -Session $session -Command disconnect
    }

    It "Prompts for a thread that is not the console's with its frame's completion" {
        # The line numbers are used by the test, the block's runspace is not the console's.
        $script = [Path]::Combine($TestDrive, 'parallel.ps1')
        Set-Content -LiteralPath $script -Value @'
1 | ForEach-Object -Parallel {
    $parallelOnly = "only in the task"
    "in parallel $_"
}
'@
        $stopped = Start-TerminalLaunch -Session $session -Script $script -Breakpoint 3
        $threadId = $stopped.body.threadId
        Get-DapThreadName -Session $session -ThreadId $threadId | Should-NotBe Main

        Wait-TerminalText -Text "[runspace $threadId] PS "
        Send-TerminalText -Text "`"typed in task [`$_]`"`r"
        Wait-TerminalText -Text 'typed in task [1]'
        # The variable only exists in the stopped frame, the prompt's own runspace does not have it.
        Send-TerminalText -Text "`$parallelOn`t"
        Wait-TerminalText -Text '$parallelOnly'
        Send-TerminalText -Text "`r"
        Wait-TerminalText -Text 'only in the task'

        $null = Send-DapRequest -Session $session -Command continue -Arguments @{ threadId = $threadId }
        $null = Read-UntilMessage -Session $session -Until { $args[0].event -eq 'terminated' }
        Wait-TerminalText -Text 'in parallel 1'
        $null = Invoke-DapRequest -Session $session -Command disconnect
    }

    It "Moves the prompt to the thread still stopped when the last one resumes" {
        # The line numbers are used by the test, both tasks stop at the same line and wait for the other.
        $script = [Path]::Combine($TestDrive, 'parallel-two.ps1')
        $flag = [Path]::Combine($TestDrive, "both-$([Guid]::NewGuid().ToString('N'))")
        Set-Content -LiteralPath $script -Value @"
1, 2 | ForEach-Object -ThrottleLimit 2 -Parallel {
    `$null = New-Item -Path "$flag-`$_" -ItemType File
    while (@(Get-Item -Path "$flag-*").Count -lt 2) { Start-Sleep -Milliseconds 50 }
    "task `$_ done"
}
"@
        $first = Start-TerminalLaunch -Session $session -Script $script -Breakpoint 4
        $second = Read-UntilMessage -Session $session -Until { $args[0].event -eq 'stopped' } | Select-Object -Last 1
        $first.body.threadId -ne $second.body.threadId | Should-BeTrue
        # When the first one's prompt was already reading the key that ends it is asked for after the stop. The stopped
        # thread answers this after it asked, so the key was typed.
        $seq = Send-DapRequest -Session $session -Command stackTrace -Arguments @{ threadId = $second.body.threadId }
        $null = Read-UntilMessage -Session $session -Until { $args[0].type -eq 'response' -and $args[0].request_seq -eq $seq }

        # The last one to stop has the prompt, once it resumes the other one does.
        Wait-TerminalText -Text "[runspace $($second.body.threadId)] PS "
        $null = Send-DapRequest -Session $session -Command continue -Arguments @{ threadId = $second.body.threadId }
        # The client types the key that ends the read, like the VSCode extension does.
        $null = Read-UntilMessage -Session $session -Until { $args[0].event -eq 'powerconch/sendKeyPress' }
        Wait-TerminalText -Text "[runspace $($first.body.threadId)] PS "
        Send-TerminalText -Text "`"still stopped [`$_]`"`r"
        Wait-TerminalText -Text 'still stopped ['

        $null = Send-DapRequest -Session $session -Command continue -Arguments @{ threadId = $first.body.threadId }
        $null = Read-UntilMessage -Session $session -Until { $args[0].event -eq 'terminated' }
        Wait-TerminalText -Text 'task 1 done'
        Wait-TerminalText -Text 'task 2 done'
        $null = Invoke-DapRequest -Session $session -Command disconnect
    }

    It "Shows no prompt in a pwsh the script starts, <Case>" -ForEach @(
        # Its stdout is the CLIXML it sends the script, the banner is written to the terminal it shares.
        @{ Case = 'a minishell with its output captured'; Run = '$r = pwsh -NoProfile {'; End = '} ; "got [$r]"'; Banner = $true; Output = 'got [minishell said [from minishell]]' }
        # Its stdout is the terminal.
        @{ Case = 'a minishell with its output shown'; Run = 'pwsh -NoProfile {'; End = '}'; Banner = $true; Output = 'minishell said [from minishell]' }
        # Its stdout is its connection to the script's process, the banner is written to the terminal it shares.
        @{ Case = 'a job'; Run = '$r = Start-Job -ScriptBlock {'; End = '} | Receive-Job -Wait -AutoRemoveJob ; "got [$r]"'; Banner = $true; Output = 'got [minishell said [from minishell]]' }
        # The terminal the script says it runs in is not the job's, like a job on Windows whose console has no window.
        @{ Case = 'a job in another terminal'; Run = '$env:POWERCONCH_DAP_TERMINAL = ''tty:1''; $r = Start-Job -ScriptBlock {'; End = '} | Receive-Job -Wait -AutoRemoveJob ; "got [$r]"'; Banner = $false; Output = 'got [minishell said [from minishell]]' }
    ) {
        # The line numbers are used by the test, a pwsh the script starts never prompts.
        $script = [Path]::Combine($TestDrive, 'minishell.ps1')
        Set-Content -LiteralPath $script -Value @"
$Run
    Import-Module PSReadLine
    `$v = 'from minishell'
    "minishell said [`$v]"
$End
"@
        Start-TerminalLaunch -Session $session -Script $script -Breakpoint 4 -NoWait
        $child = Start-DapChildSession -Parent $session -Path $script -Line 4 -ClientId vscode
        try {
            $stopped = Read-UntilMessage -Session $child -Until { $args[0].event -eq 'stopped' } | Select-Object -Last 1
            $stopped.body.description | Should-Be 'Paused on breakpoint, use the Debug Console'
            if ($Banner) {
                # Its stdout is the terminal, it says to use the Debug Console instead.
                Wait-TerminalText -Text 'stopped at minishell.ps1:4 without a prompt here, run PowerShell in it from the Debug Console'
            }

            $null = Send-DapRequest -Session $child -Command continue -Arguments @{ threadId = $stopped.body.threadId }
            $childMessages = @(Read-UntilMessage -Session $child -Until { $args[0].event -eq 'terminated' })
            # A prompt would wait for a key the client is asked to type.
            @($childMessages | Where-Object event -EQ 'powerconch/sendKeyPress') | Should-BeCollection @()
            $null = Invoke-DapRequest -Session $child -Command disconnect
        }
        finally {
            Stop-DapAdapter -Session $child | Should-Be ''
        }

        $null = Read-UntilMessage -Session $session -Until { $args[0].event -eq 'terminated' }
        Wait-TerminalText -Text $Output
        if (-not $Banner) {
            Get-Content -LiteralPath $script:TerminalLog -Raw | Should-NotBeLikeString '*without a prompt here*'
        }
        $null = Invoke-DapRequest -Session $session -Command disconnect
    }
}
