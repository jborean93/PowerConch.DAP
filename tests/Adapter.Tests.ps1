using module ../output/PowerConch.DAP
using namespace System.IO

BeforeAll { . ([Path]::Combine($PSScriptRoot, 'common.ps1')) }

Describe "Debug adapter" {
    BeforeAll {
        # Writes a profile and returns the XDG_CONFIG_HOME that has a pwsh use it.
        Function New-TestProfile {
            param ([string]$Content)

            $configHome = [Path]::Combine($TestDrive, 'config')
            $null = New-Item -Path ([Path]::Combine($configHome, 'powershell')) -ItemType Directory -Force
            Set-Content -LiteralPath ([Path]::Combine($configHome, 'powershell', 'profile.ps1')) -Value $Content
            $configHome
        }
    }

    BeforeEach {
        $session = Start-DapAdapter
    }

    AfterEach {
        if ($session) {
            $stderr = Stop-DapAdapter -Session $session
            $stderr | Should-Be ''
        }
    }

    It "Launches the script in a hidden process with the internalConsole" {
        $script = [Path]::Combine($TestDrive, 'internal.ps1')
        Set-Content -LiteralPath $script -Value @'
param ($Name)
"hello $Name"
"pid $PID"
$env:POWERCONCH_TEST
exit 4
'@

        $messages = Invoke-DapLaunch -Session $session -Arguments @{
            script = $script
            args = @('adapter')
            cwd = "$TestDrive"
            console = 'internalConsole'
            env = @{ POWERCONCH_TEST = 'from env' }
        }

        $stdout = $messages | Get-DapOutput
        $stdout | Should-BeLikeString "*hello adapter`n*"
        $stdout | Should-BeLikeString "*from env`n*"
        # The script ran in another process than the adapter.
        $stdout | Should-NotBeLikeString "*pid $($session.Process.Id)`n*"
        ($messages | Where-Object event -EQ exited).body.exitCode | Should-Be 4
        @($messages | Where-Object event -EQ terminated).Count | Should-Be 1

        # The seq of every message from the adapter increases, whichever process it came from.
        $seqs = @($messages.seq)
        for ($i = 1; $i -lt $seqs.Count; $i++) {
            $seqs[$i] | Should-BeGreaterThan $seqs[$i - 1]
        }

        $disconnect = Invoke-DapRequest -Session $session -Command disconnect
        $disconnect.success | Should-BeTrue
        $session.Process.WaitForExit(30000) | Should-BeTrue
    }

    It "Launches the script in a terminal with <Console>" -ForEach @(
        @{ Console = 'integratedTerminal'; Kind = 'integrated' }
        @{ Console = 'externalTerminal'; Kind = 'external' }
    ) {
        $script = [Path]::Combine($TestDrive, 'terminal.ps1')
        $outFile = [Path]::Combine($TestDrive, 'terminal.txt')
        Set-Content -LiteralPath $script -Value "`$PID | Set-Content -LiteralPath '$outFile'; exit 5"

        $null = Invoke-DapRequest -Session $session -Command initialize -Arguments @{
            adapterID = 'powerconch'
            supportsRunInTerminalRequest = $true
        }
        $seq = Send-DapRequest -Session $session -Command launch -Arguments @{
            script = $script
            cwd = "$TestDrive"
            console = $Console
            env = @{ POWERCONCH_TEST = 'x' }
        }

        $runInTerminal = Read-DapMessage -Session $session
        $runInTerminal.type | Should-Be request
        $runInTerminal.command | Should-Be runInTerminal
        $runInTerminal.arguments.kind | Should-Be $Kind
        $runInTerminal.arguments.cwd | Should-Be "$TestDrive"
        $runInTerminal.arguments.env.POWERCONCH_TEST | Should-Be 'x'
        if ($IsWindows) {
            # The default policy of Windows can block the module or the script.
            $runInTerminal.arguments.args -join ' ' | Should-BeLikeString '*-ExecutionPolicy Bypass*'
        }

        $proc = Start-RunInTerminal -Session $session -Request $runInTerminal
        Send-DapResponse -Session $session -Request $runInTerminal -Body @{ processId = $proc.Id }
        $launch = Read-DapMessageUntil -Session $session -RequestSeq $seq | Select-Object -Last 1
        $launch.success | Should-BeTrue

        $null = Send-DapRequest -Session $session -Command configurationDone
        $messages = Read-DapMessageUntil -Session $session -Event terminated

        ($messages | Where-Object event -EQ exited).body.exitCode | Should-Be 5
        [int](Get-Content -LiteralPath $outFile) | Should-Be $proc.Id

        $null = Invoke-DapRequest -Session $session -Command disconnect
        $proc.WaitForExit(30000) | Should-BeTrue
    }

    # The profile's location cannot be changed on Windows, the tests that need one are skipped there.
    It "<Expected> the profile with <Console> and loadProfile <LoadProfile>" -Skip:$IsWindows -ForEach @(
        @{ Console = 'integratedTerminal'; LoadProfile = $null; Expected = 'Loads' }
        @{ Console = 'integratedTerminal'; LoadProfile = $true; Expected = 'Loads' }
        @{ Console = 'integratedTerminal'; LoadProfile = $false; Expected = 'Skips' }
        @{ Console = 'internalConsole'; LoadProfile = $null; Expected = 'Loads' }
        @{ Console = 'internalConsole'; LoadProfile = $false; Expected = 'Skips' }
    ) {
        $configHome = New-TestProfile @'
$env:POWERCONCH_PROFILE = 'loaded'
Function Get-FromProfile { 'function' }
'@
        $outFile = [Path]::Combine($TestDrive, 'profile.txt')
        $script = [Path]::Combine($TestDrive, 'profile-script.ps1')
        Set-Content -LiteralPath $script -Value @"
"[`$env:POWERCONCH_PROFILE][`$(if (Get-Command Get-FromProfile -ErrorAction Ignore) { Get-FromProfile })]" |
    Set-Content -LiteralPath '$outFile'
"@

        $null = Invoke-DapLaunch -Session $session -Arguments @{
            script = $script
            console = $Console
            loadProfile = $LoadProfile
            env = @{ XDG_CONFIG_HOME = $configHome }
        }
        $null = Invoke-DapRequest -Session $session -Command disconnect

        Get-Content -LiteralPath $outFile | Should-Be ($Expected -eq 'Loads' ? '[loaded][function]' : '[][]')
    }

    It "Shows the output and error of a profile in the internalConsole and runs the script" -Skip:$IsWindows {
        $configHome = New-TestProfile "'from profile'; throw 'bad profile'"
        $script = [Path]::Combine($TestDrive, 'profile-error.ps1')
        Set-Content -LiteralPath $script -Value "'from script'"

        $messages = Invoke-DapLaunch -Session $session -Arguments @{
            script = $script
            console = 'internalConsole'
            loadProfile = $true
            env = @{ XDG_CONFIG_HOME = $configHome }
        }
        $null = Invoke-DapRequest -Session $session -Command disconnect

        ($messages | Where-Object event -EQ output).body.output -join '' |
            Should-BeLikeString '*from profile*bad profile*from script*'
        ($messages | Where-Object event -EQ exited).body.exitCode | Should-Be 0
    }

    It "Stops a profile that is still running when the client disconnects" -Skip:$IsWindows {
        $configHome = New-TestProfile "'started'; Start-Sleep -Seconds 60"
        $script = [Path]::Combine($TestDrive, 'profile-stop.ps1')
        $outFile = [Path]::Combine($TestDrive, 'profile-stop.txt')
        Set-Content -LiteralPath $script -Value "'ran' | Set-Content -LiteralPath '$outFile'"

        $null = Invoke-DapRequest -Session $session -Command initialize
        $null = Invoke-DapRequest -Session $session -Command launch -Arguments @{
            script = $script
            console = 'internalConsole'
            loadProfile = $true
            env = @{ XDG_CONFIG_HOME = $configHome }
        }
        $null = Send-DapRequest -Session $session -Command configurationDone
        $null = Read-DapMessageUntil -Session $session -Event output
        $sw = [System.Diagnostics.Stopwatch]::StartNew()
        (Invoke-DapRequest -Session $session -Command disconnect).success | Should-BeTrue

        # Less than the 5 seconds a script that does not stop is given.
        $sw.Elapsed.TotalSeconds | Should-BeLessThan 4
        Test-Path -LiteralPath $outFile | Should-BeFalse
    }

    It "Launches in the integratedTerminal by default" {
        $script = [Path]::Combine($TestDrive, 'default.ps1')
        Set-Content -LiteralPath $script -Value ''

        $null = Invoke-DapRequest -Session $session -Command initialize -Arguments @{ supportsRunInTerminalRequest = $true }
        $null = Send-DapRequest -Session $session -Command launch -Arguments @{ script = $script }

        $runInTerminal = Read-DapMessage -Session $session
        $runInTerminal.command | Should-Be runInTerminal
        $runInTerminal.arguments.kind | Should-Be integrated
        Send-DapResponse -Session $session -Request $runInTerminal -ErrorMessage 'not started'
    }

    It "Launches in the internalConsole by default when the client does not support runInTerminal" {
        $script = [Path]::Combine($TestDrive, 'fallback.ps1')
        Set-Content -LiteralPath $script -Value '"fallback"'

        $null = Invoke-DapRequest -Session $session -Command initialize -Arguments @{ adapterID = 'powerconch' }
        $launch = Invoke-DapRequest -Session $session -Command launch -Arguments @{ script = $script }
        $launch.success | Should-BeTrue
        $null = Send-DapRequest -Session $session -Command configurationDone
        $messages = Read-DapMessageUntil -Session $session -Event terminated

        # The debuggee was told to send the output too.
        $messages | Get-DapOutput | Should-Be "fallback`n"
    }

    It "Leaves the state of the script but not of the debugger at the prompt of the terminal" {
        $script = [Path]::Combine($TestDrive, 'state.ps1')
        Set-Content -LiteralPath $script -Value '$fromScript = "kept"; function Get-FromScript { "fn" }; $hooked = [bool]$env:DOTNET_STARTUP_HOOKS'

        $null = Invoke-DapRequest -Session $session -Command initialize -Arguments @{
            supportsRunInTerminalRequest = $true
            supportsStartDebuggingRequest = $true
        }
        $seq = Send-DapRequest -Session $session -Command launch -Arguments @{ script = $script }
        $runInTerminal = Read-DapMessage -Session $session
        $proc = Start-RunInTerminal -Session $session -Request $runInTerminal -KeepInput
        Send-DapResponse -Session $session -Request $runInTerminal -Body @{ processId = $proc.Id }
        $null = Read-DapMessageUntil -Session $session -RequestSeq $seq
        $null = Send-DapRequest -Session $session -Command configurationDone
        $null = Read-DapMessageUntil -Session $session -Event terminated
        $null = Invoke-DapRequest -Session $session -Command disconnect

        # DOTNET_STARTUP_HOOKS is how the processes the script starts are debugged, it is only for the script. Typed at the prompt the -NoExit pwsh shows once the session ended.
        $stdout = $proc.StandardOutput.ReadToEndAsync()
        $proc.StandardInput.WriteLine('"state=($fromScript) fn=($(Get-Command Get-FromScript -ErrorAction Ignore)) hooked=($hooked $env:DOTNET_STARTUP_HOOKS)"')
        $proc.StandardInput.Close()
        $proc.WaitForExit(30000) | Should-BeTrue
        $stdout.GetAwaiter().GetResult() | Should-BeLikeString '*state=(kept) fn=(Get-FromScript) hooked=(True )*'
    }

    It "Fails a terminal launch when the client does not support runInTerminal" {
        $null = Invoke-DapRequest -Session $session -Command initialize -Arguments @{ adapterID = 'powerconch' }

        $response = Invoke-DapRequest -Session $session -Command launch -Arguments @{ script = 'test.ps1'; console = 'integratedTerminal' }

        $response.success | Should-BeFalse
        $response.message | Should-BeLikeString "*needs a client that supports runInTerminal*"
    }

    It "Fails the launch when the client fails runInTerminal" {
        $null = Invoke-DapRequest -Session $session -Command initialize -Arguments @{ supportsRunInTerminalRequest = $true }
        $seq = Send-DapRequest -Session $session -Command launch -Arguments @{ script = 'test.ps1'; console = 'integratedTerminal' }
        $runInTerminal = Read-DapMessage -Session $session

        Send-DapResponse -Session $session -Request $runInTerminal -ErrorMessage 'no terminal'
        $response = Read-DapMessageUntil -Session $session -RequestSeq $seq | Select-Object -Last 1

        $response.success | Should-BeFalse
        $response.message | Should-Be 'The client failed to start the PowerConch terminal: no terminal'
    }

    It "Fails the launch when the terminal does not connect" {
        $null = Invoke-DapRequest -Session $session -Command initialize -Arguments @{ supportsRunInTerminalRequest = $true }
        $seq = Send-DapRequest -Session $session -Command launch -Arguments @{
            script = 'test.ps1'
            console = 'integratedTerminal'
            connectTimeout = 1
        }
        $runInTerminal = Read-DapMessage -Session $session

        # Says it started the terminal but never runs it.
        Send-DapResponse -Session $session -Request $runInTerminal -Body @{ processId = 1 }
        $response = Read-DapMessageUntil -Session $session -RequestSeq $seq | Select-Object -Last 1

        $response.success | Should-BeFalse
        $response.message | Should-BeLikeString "*did not connect to the debug adapter within 1 seconds*"
    }

    It "Uses the pwsh and module the terminal finds by default" {
        $null = Invoke-DapRequest -Session $session -Command initialize -Arguments @{ supportsRunInTerminalRequest = $true }
        $null = Send-DapRequest -Session $session -Command launch -Arguments @{
            script = 'test.ps1'
            pwshPath = $null
            modulePath = $null
        }
        $runInTerminal = Read-DapMessage -Session $session

        $runInTerminal.arguments.args[0] | Should-Be pwsh
        Get-Content -LiteralPath $runInTerminal.arguments.args[-1] -Raw |
            Should-BeLikeString "*Import-Module -Name 'PowerConch.DAP' *"
        Send-DapResponse -Session $session -Request $runInTerminal -ErrorMessage 'not started'
    }

    It "Resolves a relative pwshPath and modulePath from the cwd" {
        $null = Invoke-DapRequest -Session $session -Command initialize -Arguments @{ supportsRunInTerminalRequest = $true }
        $null = Send-DapRequest -Session $session -Command launch -Arguments @{
            script = 'test.ps1'
            cwd = [Path]::Combine($TestDrive, 'sub')
            pwshPath = '../bin/pwsh'
            modulePath = "./it's"
        }
        $runInTerminal = Read-DapMessage -Session $session

        $runInTerminal.arguments.args[0] | Should-Be ([Path]::Combine($TestDrive, 'bin', 'pwsh'))
        $module = [Path]::Combine($TestDrive, 'sub', "it''s")
        (Get-Content -LiteralPath $runInTerminal.arguments.args[-1] -Raw).Contains("Import-Module -Name '$module' ") | Should-BeTrue
        Send-DapResponse -Session $session -Request $runInTerminal -ErrorMessage 'not started'
    }

    It "Finds pwsh and the module in the PATH and PSModulePath of the launch with the internalConsole" {
        $script = [Path]::Combine($TestDrive, 'path.ps1')
        Set-Content -LiteralPath $script -Value '[Environment]::ProcessPath'
        # <output>/PowerConch.DAP/<version>
        $moduleRoot = Split-Path -Path (Split-Path -Path (Get-Module -Name PowerConch.DAP).ModuleBase)

        $messages = Invoke-DapLaunch -Session $session -Arguments @{
            script = $script
            console = 'internalConsole'
            pwshPath = $null
            modulePath = $null
            env = @{
                PATH = (Split-Path -Path ([Environment]::ProcessPath)) + [Path]::PathSeparator + $env:PATH
                PSModulePath = $moduleRoot
            }
        }

        $messages | Get-DapOutput | Should-Be "$([Environment]::ProcessPath)`n"
    }

    It "Fails an internalConsole launch when pwsh is not <Case>" -ForEach @(
        @{ Case = 'in the PATH'; PwshPath = 'pwsh-missing'; Message = "Failed to find 'pwsh-missing' in the PATH*'pwshPath'" }
        @{ Case = 'at the path'; PwshPath = './pwsh-missing'; Message = "Failed to start '*pwsh-missing'*" }
    ) {
        $null = Invoke-DapRequest -Session $session -Command initialize

        $response = Invoke-DapRequest -Session $session -Command launch -Arguments @{
            script = 'test.ps1'
            console = 'internalConsole'
            pwshPath = $PwshPath
        }

        $response.success | Should-BeFalse
        $response.message | Should-BeLikeString $Message
    }

    It "Fails the launch when the module is not found" {
        $null = Invoke-DapRequest -Session $session -Command initialize
        $seq = Send-DapRequest -Session $session -Command launch -Arguments @{
            script = 'test.ps1'
            console = 'internalConsole'
            modulePath = 'PowerConch.Missing'
        }
        $messages = @(Read-DapMessageUntil -Session $session -RequestSeq $seq)

        $messages[-1].success | Should-BeFalse
        $messages[-1].message | Should-BeLikeString 'PowerConch exited with 1 before it connected*'
    }

    It "Sends the capabilities of the debuggee before initialized" {
        $script = [Path]::Combine($TestDrive, 'capabilities.ps1')
        Set-Content -LiteralPath $script -Value ''
        $initialize = Invoke-DapRequest -Session $session -Command initialize
        $null = Send-DapRequest -Session $session -Command launch -Arguments @{ script = $script; console = 'internalConsole' }

        $messages = @(Read-DapMessageUntil -Session $session -Event initialized)

        $messages[-2].event | Should-Be capabilities
        # The adapter only knows what it needs itself, the rest is up to the module.
        $initialize.body | ConvertTo-Json -Compress | Should-Be '{"supportsConfigurationDoneRequest":true}'
        $messages[-2].body.capabilities.supportsConfigurationDoneRequest | Should-BeTrue
        $messages[-2].body.capabilities.supportsEvaluateForHovers | Should-BeTrue
        $null = Send-DapRequest -Session $session -Command configurationDone
        $null = Read-DapMessageUntil -Session $session -Event terminated
    }

    It "Outputs its version" {
        $manifest = Import-PowerShellDataFile -LiteralPath ([Path]::Combine((Get-Module -Name PowerConch.DAP).ModuleBase, 'PowerConch.DAP.psd1'))
        $prerelease = $manifest.PrivateData.PSData.Prerelease

        & $session.Process.StartInfo.FileName --version |
            Should-Be "$($manifest.ModuleVersion)$($prerelease ? "-$prerelease" : '')"
    }

    It "Relays the debuggee's launch error" {
        $null = Invoke-DapRequest -Session $session -Command initialize

        $response = Invoke-DapRequest -Session $session -Command launch -Arguments @{
            script = [Path]::Combine($TestDrive, 'missing.ps1')
            console = 'internalConsole'
        }

        $response.success | Should-BeFalse
        $response.message | Should-BeLikeString "*does not exist"
    }

    It "Fails <Command> before a launch" -ForEach @(
        @{ Command = 'threads'; Message = "The 'threads' request needs a launched script" }
        @{ Command = 'attach'; Message = 'The attach request must come after initialize' }
        @{ Command = 'launch'; Message = 'The launch request must come after initialize' }
    ) {
        $response = Invoke-DapRequest -Session $session -Command $Command -Arguments @{}

        $response.success | Should-BeFalse
        $response.message | Should-Be $Message
    }

    It "Fails a launch with an invalid <Name>" -ForEach @(
        @{ Name = 'console'; Arguments = @{ console = 'other' }; Message = "*'other' is not supported*" }
        @{ Name = 'connectTimeout'; Arguments = @{ connectTimeout = 0 }; Message = '*connectTimeout must be*' }
        @{ Name = 'loadProfile'; Arguments = @{ loadProfile = 'yes' }; Message = 'The launch loadProfile must be true or false' }
        @{ Name = 'pwshPath'; Arguments = @{ pwshPath = 1 }; Message = 'The launch pwshPath must be a string' }
        @{ Name = 'modulePath'; Arguments = @{ modulePath = @('a') }; Message = 'The launch modulePath must be a string' }
    ) {
        $null = Invoke-DapRequest -Session $session -Command initialize

        $response = Invoke-DapRequest -Session $session -Command launch -Arguments $Arguments

        $response.success | Should-BeFalse
        $response.message | Should-BeLikeString $Message
    }

    It "Fails an attach <Case>" -ForEach @(
        @{ Case = 'without a port'; Arguments = @{}; Message = "The attach request needs a 'processId', or the 'port' or 'unixSocketPath' Start-ConchDebugSession listens on" }
        @{ Case = 'to a host name'; Arguments = @{ port = 5678; address = 'localhost' }; Message = "The attach address 'localhost' is not an IP address" }
        @{ Case = 'to a port out of range'; Arguments = @{ port = 99999 }; Message = 'The attach port must be a number from 1 to 65535' }
        @{ Case = 'to a socket nothing listens on'; Arguments = @{ unixSocketPath = '/does/not/exist'; connectTimeout = 2 }; Message = '*' }
    ) {
        $null = Invoke-DapRequest -Session $session -Command initialize

        $response = Invoke-DapRequest -Session $session -Command attach -Arguments $Arguments

        $response.success | Should-BeFalse
        $response.message | Should-BeLikeString $Message
    }

    It "Ends an attach to a process that already exited" {
        # A subprocess that ended before its session attached.
        $exited = Start-Process -FilePath ([Environment]::ProcessPath) -ArgumentList '-NoProfile', '-Command', 'exit' -PassThru
        $exited.WaitForExit()
        $null = Invoke-DapRequest -Session $session -Command initialize

        $seq = Send-DapRequest -Session $session -Command attach -Arguments @{
            endpoint = 'unix:/does/not/exist'
            processId = $exited.Id
        }
        $messages = @(Read-DapMessageUntil -Session $session -Event terminated)

        ($messages | Where-Object request_seq -EQ $seq).success | Should-BeTrue
        $messages | Get-DapOutput -Category console | Should-BeLikeString "*process $($exited.Id) ended before the debugger attached*"
    }

    It "Answers disconnect before a launch and exits" {
        $response = Invoke-DapRequest -Session $session -Command disconnect

        $response.success | Should-BeTrue
        $session.Process.WaitForExit(30000) | Should-BeTrue
    }

    It "Stops a running script when the client goes away" {
        $script = [Path]::Combine($TestDrive, 'sleep.ps1')
        Set-Content -LiteralPath $script -Value '$PID; Start-Sleep -Seconds 60'
        $null = Start-DapDebugLaunch -Session $session -Arguments @{ script = $script; console = 'internalConsole' }
        $output = Read-DapMessageUntil -Session $session -Event output | Select-Object -Last 1
        $debuggee = Get-Process -Id ([int]$output.body.output)

        $session.Output.Dispose()

        $session.Process.WaitForExit(30000) | Should-BeTrue
        $debuggee.WaitForExit(10000) | Should-BeTrue
    }
}
