using module ../output/PowerConch.DAP
using namespace System.IO
using namespace System.Net.Sockets

BeforeAll {
    . ([Path]::Combine($PSScriptRoot, 'common.ps1'))

    # Runs a script in a new pwsh with the module imported, there is one listener per process. Its first line
    # of output is the message with the port or socket path it listens on.
    Function Start-AttachProcess {
        param ([string]$Name, [string]$Value)

        $script = [Path]::Combine($TestDrive, $Name)
        Set-Content -LiteralPath $script -Value $Value
        $modulePath = [Path]::Combine((Get-Module -Name PowerConch.DAP).ModuleBase, 'PowerConch.DAP.psd1')
        $psi = [System.Diagnostics.ProcessStartInfo]::new([Environment]::ProcessPath)
        foreach ($arg in '-NoLogo', '-NoProfile', '-NonInteractive', '-Command', "Import-Module '$modulePath'; & '$script'; exit `$LASTEXITCODE") {
            $psi.ArgumentList.Add($arg)
        }
        $psi.WorkingDirectory = $TestDrive
        $psi.RedirectStandardOutput = $true
        $psi.RedirectStandardError = $true
        $proc = [System.Diagnostics.Process]::Start($psi)
        $processes.Add($proc)
        [PSCustomObject]@{
            Process = $proc
            Script = $script
            Message = ($message = Read-Line $proc)
            EndPoint = $message -replace '^.* attach to (127\.0\.0\.1:)?'
        }
    }

    Function Read-Line {
        param ([System.Diagnostics.Process]$Process)

        $read = $Process.StandardOutput.ReadLineAsync()
        if (-not $read.Wait(30000)) {
            throw "Timed out waiting for the output of the process"
        }
        $read.Result
    }

    Function Connect-AttachProcess {
        param ([PSObject]$Target)

        $session = New-DapClient -Client ([TcpClient]::new('127.0.0.1', $Target.EndPoint))
        $clients.Add($session.Client)
        $session
    }

    $waitScript = @'
Start-ConchDebugSession -Wait
$a = 1
$b = $a + 1
"end $b"
exit 3
'@
}

Describe "Start-ConchDebugSession" {
    BeforeEach {
        $processes = [System.Collections.Generic.List[System.Diagnostics.Process]]::new()
        $clients = [System.Collections.Generic.List[IDisposable]]::new()
    }

    AfterEach {
        $clients | ForEach-Object Dispose
        foreach ($p in $processes) {
            if (-not $p.HasExited) {
                $p.Kill($true)
            }
            $p.Dispose()
        }
    }

    It "Waits for the client's breakpoints with -Wait and debugs the rest of the script" {
        $target = Start-AttachProcess wait.ps1 $waitScript
        $target.Message | Should-MatchString '^Waiting for a debugger to attach to 127\.0\.0\.1:\d+$'
        $session = Connect-AttachProcess $target

        $null = Invoke-DapRequest -Session $session -Command initialize
        (Invoke-DapRequest -Session $session -Command attach -Arguments @{}).success | Should-BeTrue
        $null = Invoke-DapRequest -Session $session -Command setBreakpoints -Arguments @{
            source = @{ path = $target.Script }
            breakpoints = @(@{ line = 3 })
        }
        # Attached but not configured, it still waits.
        $target.Process.WaitForExit(500) | Should-BeFalse
        $null = Invoke-DapRequest -Session $session -Command configurationDone

        (Wait-DapStopped -Session $session).body.reason | Should-Be breakpoint
        (Get-DapStackFrame -Session $session)[0].line | Should-Be 3
        $null = Invoke-DapRequest -Session $session -Command next -Arguments @{ threadId = $session.StoppedThread }
        (Wait-DapStopped -Session $session).body.reason | Should-Be step
        (Get-DapStackFrame -Session $session)[0].line | Should-Be 4

        $null = Send-DapRequest -Session $session -Command continue -Arguments @{ threadId = $session.StoppedThread }
        $messages = Read-DapMessageUntil -Session $session -Event terminated
        ($messages | Where-Object event -EQ exited).body.exitCode | Should-Be 3
        Read-Line $target.Process | Should-Be 'end 2'
    }

    It "Answers a client that disconnects once the process is exiting" {
        $target = Start-AttachProcess exit.ps1 $waitScript
        $session = Connect-AttachProcess $target
        Start-DapAttach -Session $session -Path $target.Script
        $null = Read-DapMessageUntil -Session $session -Event terminated

        # Without waiting for the client the process is long gone by now, on Windows also with the events not read yet.
        Start-Sleep -Milliseconds 300
        (Invoke-DapRequest -Session $session -Command disconnect).success | Should-BeTrue

        $target.Process.WaitForExit(30000) | Should-BeTrue
        $target.Process.ExitCode | Should-Be 3
    }

    It "Exits when the client does not disconnect" {
        $target = Start-AttachProcess exit.ps1 $waitScript
        $session = Connect-AttachProcess $target
        Start-DapAttach -Session $session -Path $target.Script
        $null = Read-DapMessageUntil -Session $session -Event terminated

        $target.Process.WaitForExit(10000) | Should-BeTrue
        $target.Process.ExitCode | Should-Be 3
        # Closed, not reset.
        Read-DapMessage -Session $session | Should-BeNull
    }

    It "Attaches through the adapter with <Case>" -ForEach @(
        @{ Case = 'a port'; Unix = $false }
        @{ Case = 'a Unix domain socket'; Unix = $true }
    ) {
        $socketPath = [Path]::Combine([Path]::GetTempPath(), "powerconch-$([Guid]::NewGuid().ToString('N')).sock")
        $target = Start-AttachProcess adapter.ps1 $(if ($Unix) {
                $waitScript.Replace('-Wait', "-UnixSocketPath '$socketPath' -Wait")
            }
            else {
                $waitScript
            })
        $session = Start-DapAdapter
        try {
            $arguments = $Unix ? @{ unixSocketPath = $target.EndPoint } : @{ port = [int]$target.EndPoint }
            Start-DapAttach -Session $session -Path $target.Script -Line 3 -Arguments $arguments

            $null = Wait-DapStopped -Session $session
            (Get-DapStackFrame -Session $session)[0].line | Should-Be 3
            # The process carries on without the debugger.
            (Invoke-DapRequest -Session $session -Command disconnect).success | Should-BeTrue
            $target.Process.WaitForExit(30000) | Should-BeTrue
            $target.Process.ExitCode | Should-Be 3
            Test-Path -LiteralPath $socketPath | Should-BeFalse
        }
        finally {
            Stop-DapAdapter -Session $session | Should-Be ''
        }
    }

    It "Attaches to a running script, again after a disconnect" {
        $target = Start-AttachProcess loop.ps1 @'
Start-ConchDebugSession
while ($true) {
    $i++
    Start-Sleep -Milliseconds 20
}
'@
        $target.Message | Should-MatchString '^A debugger can attach to 127\.0\.0\.1:\d+$'

        foreach ($attempt in 1..2) {
            $session = Connect-AttachProcess $target
            Start-DapAttach -Session $session -Path $target.Script -Line 3
            $null = Wait-DapStopped -Session $session
            (Get-DapStackFrame -Session $session)[0].line | Should-Be 3
            (Invoke-DapRequest -Session $session -Command disconnect).success | Should-BeTrue
            $session.Client.Dispose()
        }
        $target.Process.HasExited | Should-BeFalse
    }

    It "Waits again once the client it waited for disconnected" {
        $target = Start-AttachProcess again.ps1 @'
Start-ConchDebugSession -Wait
while (-not (Test-Path go.txt)) { Start-Sleep -Milliseconds 20 }
Start-ConchDebugSession -Wait
"second"
'@
        $first = Connect-AttachProcess $target
        Start-DapAttach -Session $first -Path $target.Script
        $null = Invoke-DapRequest -Session $first -Command disconnect
        # The end of the stream is after the listener forgot the session.
        Read-DapMessage -Session $first | Should-BeNull
        Set-Content -LiteralPath ([Path]::Combine($TestDrive, 'go.txt')) -Value ''

        Read-Line $target.Process | Should-Be $target.Message
        Start-DapAttach -Session (Connect-AttachProcess $target) -Path $target.Script
        Read-Line $target.Process | Should-Be 'second'
    }

    It "Stops in the client at Wait-Debugger and in runspaces opened later" {
        $target = Start-AttachProcess stops.ps1 @'
Start-ConchDebugSession -Wait
Wait-Debugger
$a = 1
1 | ForEach-Object -Parallel {
    $b = $_
}
'@
        $session = Connect-AttachProcess $target
        Start-DapAttach -Session $session -Path $target.Script -Line 5

        $null = Wait-DapStopped -Session $session
        $main = $session.StoppedThread
        (Get-DapStackFrame -Session $session)[0].line | Should-Be 2
        $null = Invoke-DapRequest -Session $session -Command continue -Arguments @{ threadId = $main }

        $null = Wait-DapStopped -Session $session
        $session.StoppedThread | Should-NotBe $main
        (Get-DapStackFrame -Session $session)[0].line | Should-Be 5
    }

    It "Fails a launch, a client that is not one does not end the listener" {
        $target = Start-AttachProcess launch.ps1 $waitScript
        $bad = [TcpClient]::new('127.0.0.1', $target.EndPoint)
        $bad.GetStream().Write([System.Text.Encoding]::ASCII.GetBytes("GET / HTTP/1.1`r`n`r`n"))
        $bad.Dispose()

        $session = Connect-AttachProcess $target
        $null = Invoke-DapRequest -Session $session -Command initialize
        $response = Invoke-DapRequest -Session $session -Command launch -Arguments @{ script = $target.Script }

        $response.success | Should-BeFalse
        $response.message | Should-Be 'This PowerShell process can only be attached to, use the attach request'
    }

    It "Keeps the listener when called again, fails for another endpoint" {
        $target = Start-AttachProcess twice.ps1 @'
$message = "$(Start-ConchDebugSession 6>&1)"
$message
Start-ConchDebugSession $message.Split(':')[-1]
Start-ConchDebugSession
try { Start-ConchDebugSession -UnixSocketPath other.sock } catch { $_.FullyQualifiedErrorId }
'@
        Read-Line $target.Process | Should-Be $target.Message
        Read-Line $target.Process | Should-Be $target.Message
        Read-Line $target.Process | Should-Be 'AlreadyDebugged,PowerConch.DAP.Commands.StartConchDebugSession'
    }

    It "Stops waiting on Ctrl+C" {
        $target = Start-AttachProcess stop.ps1 @'
$ps = [PowerShell]::Create()
$null = $ps.AddScript("Import-Module '$((Get-Module PowerConch.DAP).Path)'; Start-ConchDebugSession -Wait")
$async = $ps.BeginInvoke()
while ($ps.Streams.Information.Count -eq 0 -and -not $async.IsCompleted) { Start-Sleep -Milliseconds 20 }
$ps.Stop()
$ps.InvocationStateInfo.State
'@
        $target.EndPoint | Should-Be Stopped
    }

    It "Fails in a script that is already debugged" {
        $script = [Path]::Combine($TestDrive, 'debugged.ps1')
        Set-Content -LiteralPath $script -Value @"
Import-Module '$((Get-Module -Name PowerConch.DAP).Path)'
try { Start-ConchDebugSession -Wait } catch { "`$_" }
"@
        $session = Start-DapServer
        try {
            $messages = Invoke-DapLaunch -Session $session -Arguments @{ script = $script; console = 'internalConsole' }
            $messages | Get-DapOutput | Should-BeLikeString '*already being debugged*'
        }
        finally {
            Stop-DapServer -Session $session | Should-BeCollection @()
        }
    }

    It "Is ended by a session that launches a script, like one started in the profile" {
        $script = [Path]::Combine($TestDrive, 'launched.ps1')
        Set-Content -LiteralPath $script -Value "1 | ForEach-Object -Parallel {`n    `$b = 1`n}"
        $portFile = [Path]::Combine($TestDrive, 'port.txt')
        $session = Start-DapServer -Setup "`"`$(Start-ConchDebugSession 6>&1)`".Split(':')[-1] | Set-Content -LiteralPath '$portFile'"
        try {
            $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $script } -Breakpoint 2
            $null = Wait-DapStopped -Session $session

            { [TcpClient]::new('127.0.0.1', [int](Get-Content -LiteralPath $portFile)) } | Should-Throw
            $null = Invoke-DapRequest -Session $session -Command disconnect
        }
        finally {
            Stop-DapServer -Session $session | Should-BeCollection @()
        }
    }
}
