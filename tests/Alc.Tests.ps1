using module ../output/PowerConch.DAP
using namespace System.IO
using namespace System.Runtime.Loader

BeforeAll { . ([Path]::Combine($PSScriptRoot, 'common.ps1')) }

Describe "Module loading" {
    BeforeAll {
        $moduleBase = (Get-Module PowerConch.DAP).ModuleBase

        # Copies the built module to a new folder so a child process can change or import it without touching the
        # module this process loaded. Only one copy of the module can be loaded in a process.
        Function Copy-TestModule {
            param ([string]$Name)

            $destination = [Path]::Combine($TestDrive, $Name, 'PowerConch.DAP')
            $null = New-Item $destination -ItemType Directory -Force
            Copy-Item -Path ([Path]::Combine($moduleBase, '*')) -Destination $destination -Recurse
            $destination
        }

        # Runs a script in a new pwsh process and returns its output parsed from JSON.
        Function Invoke-ChildPwsh {
            param ([string]$Script)

            $out = & ([Environment]::ProcessPath) -NoProfile -NonInteractive -Command $Script 2>&1
            $LASTEXITCODE | Should-Be 0 -Because ($out -join "`n")
            ($out -join "`n") | ConvertFrom-Json
        }
    }

    It "Loads the module assembly in the PowerConch.DAP load context" {
        [AssemblyLoadContext]::GetLoadContext([PowerConch.DAP.Commands.StartConchDebugSession].Assembly).Name |
            Should-Be PowerConch.DAP
    }

    It "Only loads dependencies listed in PowerConch.DAP.deps.json" {
        # A file next to the module that is not a runtime asset in PowerConch.DAP.deps.json must not be loaded. The build
        # puts PowerShell's System.Management.Automation.dll there for the coverage instrumenter, this one is not a
        # valid assembly so loading it from the module folder would fail.
        $copy = Copy-TestModule decoy
        [File]::WriteAllText([Path]::Combine($copy, 'bin', 'net8.0', 'System.Management.Automation.dll'), 'not an assembly')

        $actual = Invoke-ChildPwsh @"
`$ErrorActionPreference = 'Stop'
Import-Module '$copy'
`$output = (Get-Command Start-ConchDebugSession).Name
`$sma = [PowerConch.DAP.Commands.StartConchDebugSession].BaseType.BaseType.Assembly
[PSCustomObject]@{
    Output = `$output
    SmaIsPwsh = [object]::ReferenceEquals(`$sma, [System.Management.Automation.PSObject].Assembly)
    SmaLocation = `$sma.Location
} | ConvertTo-Json
"@

        $actual.Output | Should-Be 'Start-ConchDebugSession'
        $actual.SmaIsPwsh | Should-BeTrue
        $actual.SmaLocation | Should-NotBeLikeString "$copy*"
    }

    It "Refuses to import a copy from another path in the same process" {
        $first = Copy-TestModule first
        $second = Copy-TestModule second

        $actual = Invoke-ChildPwsh @"
Import-Module '$first'
try {
    Import-Module '$second' -ErrorAction Stop
    `$errorId = `$null
}
catch {
    `$errorId = `$_.FullyQualifiedErrorId
}
[PSCustomObject]@{
    ErrorId = `$errorId
    Loaded = (Get-Module PowerConch.DAP).ModuleBase
} | ConvertTo-Json
"@

        $actual.ErrorId | Should-BeLikeString 'ModuleAlreadyLoadedFromDifferentPath*'
        $actual.Loaded | Should-BeLikeString "$first*"
    }
}
