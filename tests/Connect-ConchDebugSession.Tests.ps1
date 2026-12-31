using module ../output/PowerConch.DAP
using namespace System.IO

BeforeAll { . ([Path]::Combine($PSScriptRoot, 'common.ps1')) }

Describe "Connect-ConchDebugSession" {
    BeforeEach {
        $session = Start-DapServer
    }

    AfterEach {
        if ($session) {
            $errors = Stop-DapServer -Session $session
            $errors | Should-BeCollection @()
        }
    }

    It "Responds to initialize with its capabilities and the initialized event" {
        $seq = Send-DapRequest -Session $session -Command initialize -Arguments @{ adapterID = 'powerconch' }

        $response = Read-DapMessage -Session $session
        $response.type | Should-Be response
        $response.request_seq | Should-Be $seq
        $response.command | Should-Be initialize
        $response.success | Should-BeTrue
        $response.body.supportsConfigurationDoneRequest | Should-BeTrue

        $initialized = Read-DapMessage -Session $session
        $initialized.type | Should-Be event
        $initialized.event | Should-Be initialized
        $initialized.seq | Should-BeGreaterThan $response.seq
    }

    It "Runs the launch script and sends its output" {
        $script = [Path]::Combine($TestDrive, 'script.ps1')
        $dir = [Path]::Combine($TestDrive, 'cwd')
        $null = New-Item -Path $dir -ItemType Directory
        Set-Content -LiteralPath $script -Value @'
param ($First, $Second)
"output $First $Second"
Write-Host "host"
Write-Warning "warn"
Write-Error "oops"
"cwd $PWD"
'@

        $messages = Invoke-DapLaunch -Session $session -Arguments @{
            script = $script
            console = 'internalConsole'
            args = @('a', 'b c')
            cwd = $dir
        }

        $stdout = $messages | Get-DapOutput
        $stdout | Should-BeLikeString "*output a b c`n*"
        $stdout | Should-BeLikeString "*host`n*"
        $stdout | Should-BeLikeString "*WARNING: warn`n*"
        $stdout | Should-BeLikeString "*cwd $dir`n*"
        $stderr = $messages | Get-DapOutput -Category stderr
        $stderr | Should-BeLikeString "*oops*"
        # The position is the script's, not the code that runs it.
        $stderr | Should-NotBeLikeString "*Out-Default*"

        $exited = $messages | Where-Object event -EQ exited
        $exited.body.exitCode | Should-Be 0
        $messages[-1].event | Should-Be terminated

        $disconnect = Invoke-DapRequest -Session $session -Command disconnect
        $disconnect.success | Should-BeTrue
        $session.Async.AsyncWaitHandle.WaitOne(10000) | Should-BeTrue
    }

    It "Resolves a relative script against the cwd" {
        Set-Content -LiteralPath ([Path]::Combine($TestDrive, 'relative.ps1')) -Value '"relative"'

        $messages = Invoke-DapLaunch -Session $session -Arguments @{ script = 'relative.ps1'; cwd = "$TestDrive"; console = 'internalConsole' }

        $messages | Get-DapOutput | Should-Be "relative`n"
    }

    It "Reports the exit code of the script" {
        $script = [Path]::Combine($TestDrive, 'exit.ps1')
        Set-Content -LiteralPath $script -Value 'exit 3'

        $messages = Invoke-DapLaunch -Session $session -Arguments @{ script = $script }

        ($messages | Where-Object event -EQ exited).body.exitCode | Should-Be 3
    }

    It "Reports a terminating error of the script" {
        $script = [Path]::Combine($TestDrive, 'throw.ps1')
        Set-Content -LiteralPath $script -Value 'throw "failure"'

        $messages = Invoke-DapLaunch -Session $session -Arguments @{ script = $script; console = 'internalConsole' }

        $stderr = $messages | Get-DapOutput -Category stderr
        $stderr | Should-BeLikeString "*failure*"
        $stderr | Should-BeLikeString "*throw.ps1*"
        @($messages | Where-Object { $_.body.category -eq 'stdout' }) | Should-BeCollection @()
        ($messages | Where-Object event -EQ exited).body.exitCode | Should-Be 1
    }

    It "Fails a launch <Case>" -ForEach @(
        @{ Case = 'without a script'; Launch = @{ script = $null }; Message = "The launch request needs the 'script' to run" }
        @{ Case = 'with a script that does not exist'; Launch = @{ script = 'missing.ps1' }; Message = "The launch script '*missing.ps1' does not exist" }
        @{ Case = 'with a cwd that does not exist'; Launch = @{ cwd = 'missing' }; Message = "The launch cwd '*missing' does not exist" }
        @{ Case = 'with an unknown console'; Launch = @{ console = 'other' }; Message = "*'other' is not supported*" }
        @{ Case = 'with an invalid dotSource'; Launch = @{ dotSource = 'yes' }; Message = 'The launch dotSource must be true or false' }
        @{ Case = 'with an invalid injectScriptBlockSource'; Launch = @{ injectScriptBlockSource = 'yes' }; Message = 'The launch injectScriptBlockSource must be true or false' }
    ) {
        Set-Content -LiteralPath ([Path]::Combine($TestDrive, 'valid.ps1')) -Value ''
        $arguments = @{ script = 'valid.ps1' }
        $Launch.GetEnumerator() | ForEach-Object { $arguments[$_.Key] = $_.Value }

        $response = Invoke-DapRequest -Session $session -Command launch -Arguments $arguments

        $response.success | Should-BeFalse
        $response.message | Should-BeLikeString $Message
    }

    It "Returns the thread" {
        $response = Invoke-DapRequest -Session $session -Command threads

        $response.body.threads.Count | Should-Be 1
        $response.body.threads[0].id | Should-Be 1
    }

    It "Fails attach as it launches a script" {
        $response = Invoke-DapRequest -Session $session -Command attach -Arguments @{}

        $response.success | Should-BeFalse
        $response.message | Should-Be 'This PowerShell process can only launch a script, use Start-ConchDebugSession in the one to attach to'
    }

    It "Fails an unknown command" {
        $response = Invoke-DapRequest -Session $session -Command fake

        $response.success | Should-BeFalse
        $response.message | Should-Be "Unsupported command 'fake'"
    }

    It "Stops a running script on disconnect" {
        $script = [Path]::Combine($TestDrive, 'sleep.ps1')
        Set-Content -LiteralPath $script -Value '"started"; Start-Sleep -Seconds 60'

        $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $script; console = 'internalConsole' }
        $null = Read-DapMessageUntil -Session $session -Event output

        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $seq = Send-DapRequest -Session $session -Command disconnect
        $messages = Read-DapMessageUntil -Session $session -RequestSeq $seq

        $messages[-1].success | Should-BeTrue
        ($messages | Where-Object event -EQ terminated) | Should-NotBeNull
        $session.Async.AsyncWaitHandle.WaitOne(10000) | Should-BeTrue
        $sw.Elapsed.TotalSeconds | Should-BeLessThan 30
    }

    It "Runs the script in the server runspace by default" {
        $script = [Path]::Combine($TestDrive, 'runspace.ps1')
        $idFile = [Path]::Combine($TestDrive, 'runspace.txt')
        Set-Content -LiteralPath $script -Value "[runspace]::DefaultRunspace.Id | Set-Content -LiteralPath '$idFile'; exit 2"

        $messages = Invoke-DapLaunch -Session $session -Arguments @{ script = $script }

        # The output goes to the host of the server, there are no output events.
        @($messages | Where-Object event -EQ output) | Should-BeCollection @()
        ($messages | Where-Object event -EQ exited).body.exitCode | Should-Be 2
        [int](Get-Content -LiteralPath $idFile) | Should-Be $session.PowerShell.Runspace.Id
    }

    It "Leaves the state of the script in the server runspace with dotSource <DotSource>" -ForEach @(
        @{ DotSource = $null; Expected = $true }
        @{ DotSource = $true; Expected = $true }
        @{ DotSource = $false; Expected = $false }
    ) {
        $script = [Path]::Combine($TestDrive, 'state.ps1')
        Set-Content -LiteralPath $script -Value '$fromScript = "set"; function Get-FromScript { "fn" }'
        $launchArgs = @{ script = $script; console = 'integratedTerminal' }
        if ($null -ne $DotSource) {
            $launchArgs.dotSource = $DotSource
        }

        $null = Invoke-DapLaunch -Session $session -Arguments $launchArgs
        $null = Invoke-DapRequest -Session $session -Command disconnect
        $session.Async.AsyncWaitHandle.WaitOne(10000) | Should-BeTrue

        $ps = [PowerShell]::Create()
        try {
            $ps.Runspace = $session.PowerShell.Runspace
            $actual = $ps.AddScript('[PSCustomObject]@{ Var = $fromScript; Fn = [bool](Get-Command Get-FromScript -ErrorAction Ignore) }').Invoke()[0]
        }
        finally {
            $ps.Dispose()
        }
        $actual.Var -eq 'set' | Should-Be $Expected
        $actual.Fn | Should-Be $Expected
    }

    It "Runs the script in a new runspace with the internalConsole console" {
        $script = [Path]::Combine($TestDrive, 'runspace.ps1')
        Set-Content -LiteralPath $script -Value '[runspace]::DefaultRunspace.Id'

        $messages = Invoke-DapLaunch -Session $session -Arguments @{ script = $script; console = 'internalConsole' }

        [int]($messages | Get-DapOutput) | Should-NotBe $session.PowerShell.Runspace.Id
    }

    It "Stops a script running in the server runspace on disconnect" {
        $script = [Path]::Combine($TestDrive, 'sleep.ps1')
        $startedFile = [Path]::Combine($TestDrive, 'started.txt')
        Set-Content -LiteralPath $script -Value "Set-Content -LiteralPath '$startedFile' -Value 1; Start-Sleep -Seconds 60"

        $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $script; console = 'integratedTerminal' }
        Wait-Path $startedFile

        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        $seq = Send-DapRequest -Session $session -Command disconnect
        $messages = Read-DapMessageUntil -Session $session -RequestSeq $seq

        $messages[-1].success | Should-BeTrue
        $session.Async.AsyncWaitHandle.WaitOne(10000) | Should-BeTrue
        $sw.Elapsed.TotalSeconds | Should-BeLessThan 30
    }

    It "Returns when the client closes the connection" {
        $session.Client.Dispose()

        $session.Async.AsyncWaitHandle.WaitOne(10000) | Should-BeTrue
    }
}

Describe "Connect-ConchDebugSession connection" {
    It "Fails when nothing listens on the endpoint" {
        # A port that was just free is very likely still free.
        $listener = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
        $listener.Start()
        $port = $listener.LocalEndpoint.Port
        $listener.Stop()

        { Connect-ConchDebugSession $port } | Should-Throw -ExceptionType ([System.Net.Sockets.SocketException])
    }
}

Describe "Unix domain sockets" {
    It "Connects to a socket" {
        # The path is relative to the PowerShell location, which is not the process' working directory.
        # The names are short, the temp path on macOS is about half of the 104 characters a socket path can have.
        $dir = [Path]::Combine([Path]::GetTempPath(), "powerconch-$([Guid]::NewGuid().ToString('N'))")
        $null = New-Item -Path $dir -ItemType Directory
        $listener = [System.Net.Sockets.Socket]::new('Unix', 'Stream', 'Unspecified')
        $ps = [PowerShell]::Create()
        $stream = $null
        try {
            $listener.Bind([System.Net.Sockets.UnixDomainSocketEndPoint]::new([Path]::Combine($dir, 'c.sock')))
            $listener.Listen(1)
            $accept = $listener.AcceptAsync()
            $async = $ps.AddScript({
                    param ($ModulePath, $Location)
                    Import-Module -Name $ModulePath
                    Set-Location -LiteralPath $Location
                    Connect-ConchDebugSession -UnixSocketPath c.sock
                }).AddArgument((Get-Module -Name PowerConch.DAP).Path).AddArgument($dir).BeginInvoke()

            $accept.Wait(30000) | Should-BeTrue
            $stream = [System.Net.Sockets.NetworkStream]::new($accept.Result, $true)
            $session = [PSCustomObject]@{ Input = $stream; Output = $stream; Seq = 0 }
            (Invoke-DapRequest -Session $session -Command initialize).success | Should-BeTrue
            (Invoke-DapRequest -Session $session -Command disconnect).success | Should-BeTrue
            $async.AsyncWaitHandle.WaitOne(10000) | Should-BeTrue
        }
        finally {
            ${stream}?.Dispose()
            $ps.Dispose()
            $listener.Dispose()
            Remove-Item -LiteralPath $dir -Recurse -Force
        }
    }

    It "Fails with a path too long for a socket" {
        { Connect-ConchDebugSession -UnixSocketPath ('a' * 200) } |
            Should-Throw -FullyQualifiedErrorId 'InvalidEndpoint,PowerConch.DAP.Commands.ConnectConchDebugSession'
    }
}

Describe "Session parameters" {
    It "Fails with <Case>" -ForEach @(
        @{ Case = 'a host name'; Params = @{ Port = 5678; Address = 'localhost' } }
        @{ Case = 'a port out of range'; Params = @{ Port = 99999 } }
        @{ Case = 'a port and a socket path'; Params = @{ Port = 5678; UnixSocketPath = 'a.sock' } }
    ) {
        { Start-ConchDebugSession @Params } | Should-Throw -ExceptionType ([System.Management.Automation.ParameterBindingException])
        { Connect-ConchDebugSession @Params } | Should-Throw -ExceptionType ([System.Management.Automation.ParameterBindingException])
    }

    It "Cannot connect to port 0" {
        { Connect-ConchDebugSession 0 } | Should-Throw -ExceptionType ([System.Management.Automation.ParameterBindingException])
    }
}
