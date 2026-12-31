using namespace System.IO

#Requires -Version 7.2

# Tags the current commit with the version in the module manifest, like
# v0.1.0-preview1, and pushes the tag which starts the release in ci.yml.

$ErrorActionPreference = 'Stop'

$repo = [Path]::GetFullPath([Path]::Combine($PSScriptRoot, '..'))
$manifest = Import-PowerShellDataFile -LiteralPath ([Path]::Combine($repo, 'module', 'PowerConch.DAP.psd1'))

$tag = "v$($manifest.ModuleVersion)"
if ($manifest.PrivateData.PSData.Prerelease) {
    $tag += "-$($manifest.PrivateData.PSData.Prerelease)"
}

git -C $repo tag -a $tag -m $tag && git -C $repo push origin $tag
exit $LASTEXITCODE
