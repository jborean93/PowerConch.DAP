# AGENTS.md

What is not obvious from [README.md](README.md), the code and its comments.

## Building and testing

```powershell
pwsh -File ./build.ps1 -Configuration Release -Task Build
pwsh -File ./build.ps1 -Configuration Release -Task Test
```

- Run both, in that order, before calling a change done. `Test` does not build.
- Use `Release`, IDE rule warnings are only errors there and in CI. `dotnet format <project> --severity warn` fixes most of them.
- The tests run the native adapter in `output/adapter`, it is not part of the coverage.
- `Test` instruments the built module for coverage, do not run it while another process has `output/PowerConch.DAP` imported.
- A binary module cannot be unloaded, use a new `pwsh` after each build. To run one test file:

```powershell
pwsh -NoProfile -Command {
    Import-Module ./output/Modules/Pester
    Invoke-Pester -Path ./tests/Debugging.Tests.ps1 -Output Detailed
}
```

## Design rules

- `src/PowerConch.DAP.Adapter` is the debug adapter, a Native AOT binary. It must not reference the module or PowerShell, or use reflection based JSON serialization. Everything that needs PowerShell belongs in the process being debugged, `src/PowerConch.DAP/Dap/DapSession*.cs`.
- `src/Shared` is compiled into both. They are released separately, so either side can be another version than the other, keep changes to `DapContract.cs` and the messages between them compatible.
- Every use of a PowerShell internal or a MonoMod detour has a `shortcut:` comment with why and what would replace it.
- A script that is already running when a client attaches can send `stopped` before the `configurationDone` response, do not assume an order.
- The module's dependencies are in a private `AssemblyLoadContext` that PowerShell cannot resolve types from. Cmdlet parameters, output and public properties can only use types from .NET, PowerShell or `PowerConch.DAP.dll`.
- A `PackageReference` for a dependency to ship must not have `PrivateAssets="all"`, it is then left out of the module.
- `PowerConch.DAP.StartupHook` is loaded into any .NET process a debugged script starts. It must stay `netstandard2.0` without dependencies and never throw.
- Unix domain socket paths are limited to about 100 characters. Put sockets directly under the temp directory, not in `$TestDrive`.

## Changing things

- A new or changed cmdlet needs `CmdletsToExport` in `module/PowerConch.DAP.psd1` and its page in `docs/en-US/PowerConch.DAP/`. After building run `pwsh -File ./tools/UpdateDocs.ps1` and fill in any `{{ ... }}` it adds. Each page needs a `HelpUri` and a related link.
- Launch and attach options are documented in `README.md`, and in the `package.json` of the separate `PowerConch.VSCode` extension.
- Add a line to `CHANGELOG.md` for anything a user would notice.
- Keep `.ps1` files ASCII without a BOM.
- Pin GitHub Actions to a commit SHA with the version as a comment.
- The images in `tools/docker` set the oldest libc the Linux adapter runs on. Only move to a newer distro once the current one is out of support, and update the versions in `README.md`.

## Releasing

`ModuleVersion` and `Prerelease` in `module/PowerConch.DAP.psd1` are the only place the version is set.

1. `pwsh -File ./tools/TagRelease.ps1` pushes the tag, CI then creates a draft release with the nupkg and the debug adapter binary for each platform.
2. A person publishes the draft on GitHub, which runs `publish.yml`. The push to the PowerShell Gallery in it is commented out for now.

Until the draft is published a failure is fixed by deleting the draft and tag and tagging again. A published release cannot be changed, fix it with a new version.
