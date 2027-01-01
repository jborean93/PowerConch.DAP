using namespace System.IO
using namespace System.Management.Automation
using namespace System.Net.Sockets
using namespace System.Text

# Helpers shared by the Pester tests. Dot source it in a BeforeAll block, the
# module is imported by the "using module" statement of each test file.

$ErrorActionPreference = 'Stop'

# Starts Connect-ConchDebugSession in another runspace of this process and
# accepts its connection. Stop it with Stop-DapServer.
Function Start-DapServer {
    [CmdletBinding()]
    param (
        [Parameter()]
        [string]
        $Location = $TestDrive,

        # Run in the server runspace before the cmdlet.
        [Parameter()]
        [string]
        $Setup = ''
    )

    $listener = [TcpListener]::new([System.Net.IPAddress]::Loopback, 0)
    $listener.Start()

    $modulePath = [Path]::Combine((Get-Module -Name PowerConch.DAP).ModuleBase, 'PowerConch.DAP.psd1')
    $ps = [PowerShell]::Create()
    $null = $ps.AddScript({
            param ($ModulePath, $Location, $Port, $Setup)
            Import-Module -Name $ModulePath
            Set-Location -LiteralPath $Location
            . ([scriptblock]::Create($Setup))
            Connect-ConchDebugSession $Port
        }).AddArgument($modulePath).AddArgument($Location).AddArgument($listener.LocalEndpoint.Port).AddArgument($Setup)

    $async = $ps.BeginInvoke()
    try {
        $accept = $listener.AcceptTcpClientAsync()
        if (-not $accept.Wait(30000)) {
            throw "Connect-ConchDebugSession did not connect: $($ps.Streams.Error)"
        }
        $client = $accept.Result
    }
    catch {
        $ps.Dispose()
        throw
    }
    finally {
        $listener.Stop()
    }
    $session = New-DapClient -Client $client
    $session | Add-Member -NotePropertyMembers @{ PowerShell = $ps; Async = $async }
    $session
}

# The session of a connection to a process being debugged.
Function New-DapClient {
    param ([Parameter(Mandatory)][TcpClient]$Client)

    $stream = $Client.GetStream()
    [PSCustomObject]@{
        Client = $Client
        Input = $stream
        Output = $stream
        Seq = 0
        # The threadId of the last stopped event read, the id of a runspace of the debugged process.
        StoppedThread = 0
    }
}

# Starts the native debug adapter, the DAP messages go over its stdin and
# stdout. Stop it with Stop-DapAdapter.
Function Start-DapAdapter {
    [CmdletBinding()]
    param (
        [Parameter()]
        [string]
        $Location = $TestDrive
    )

    $adapterPath = [Path]::Combine($PSScriptRoot, '..', 'output', 'adapter', $IsWindows ? 'powerconch-dap.exe' : 'powerconch-dap')
    $psi = [System.Diagnostics.ProcessStartInfo]::new([Path]::GetFullPath($adapterPath))
    $psi.WorkingDirectory = $Location
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $proc = [System.Diagnostics.Process]::Start($psi)
    $stderr = $proc.StandardError.ReadToEndAsync()

    [PSCustomObject]@{
        Process = $proc
        Stderr = $stderr
        Input = $proc.StandardOutput.BaseStream
        Output = $proc.StandardInput.BaseStream
        Seq = 0
        # The threadId of the last stopped event read, the id of a runspace of the debugged process.
        StoppedThread = 0
        Started = [System.Collections.Generic.List[System.Diagnostics.Process]]::new()
    }
}

# Closes the adapter's stdin and waits for it to exit, along with any process
# started for its runInTerminal requests. Returns its stderr.
Function Stop-DapAdapter {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session
    )

    $Session.Output.Dispose()
    if (-not $Session.Process.WaitForExit(30000)) {
        $Session.Process.Kill($true)
    }
    foreach ($p in $Session.Started) {
        if (-not $p.WaitForExit(10000)) {
            $p.Kill($true)
        }
        $p.Dispose()
    }
    $Session.Stderr.GetAwaiter().GetResult()
    $Session.Process.Dispose()
}

# Runs the args of a runInTerminal request like a terminal would, with its
# input closed so the -NoExit prompt exits once the session ends. -KeepInput
# leaves it open to send commands to that prompt, they are read from stdin.
Function Start-RunInTerminal {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session,

        [Parameter(Mandatory)]
        [PSObject]
        $Request,

        [Parameter()]
        [switch]
        $KeepInput
    )

    $psi = [System.Diagnostics.ProcessStartInfo]::new($Request.arguments.args[0])
    foreach ($arg in $Request.arguments.args | Select-Object -Skip 1) {
        $psi.ArgumentList.Add($arg)
    }
    if ($Request.arguments.cwd) {
        $psi.WorkingDirectory = $Request.arguments.cwd
    }
    foreach ($var in $Request.arguments.env.PSObject.Properties) {
        $psi.Environment[$var.Name] = $var.Value
    }
    $psi.RedirectStandardInput = $true
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.UseShellExecute = $false
    $proc = [System.Diagnostics.Process]::Start($psi)
    if (-not $KeepInput) {
        $proc.StandardInput.Close()
    }
    $Session.Started.Add($proc)
    $proc
}

# Answers a reverse request from the server.
Function Send-DapResponse {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session,

        [Parameter(Mandatory)]
        [PSObject]
        $Request,

        [Parameter()]
        [System.Collections.IDictionary]
        $Body,

        [Parameter()]
        [string]
        $ErrorMessage
    )

    $Session.Seq++
    $msg = [ordered]@{
        seq = $Session.Seq
        type = 'response'
        request_seq = $Request.seq
        command = $Request.command
        success = -not $ErrorMessage
    }
    if ($ErrorMessage) {
        $msg.message = $ErrorMessage
    }
    if ($Body) {
        $msg.body = $Body
    }
    Write-DapMessage -Session $Session -Message $msg
}

Function Write-DapMessage {
    param ([PSObject]$Session, [System.Collections.IDictionary]$Message)

    $body = [Encoding]::UTF8.GetBytes((ConvertTo-Json -InputObject $Message -Depth 10 -Compress))
    $header = [Encoding]::ASCII.GetBytes("Content-Length: $($body.Length)`r`n`r`n")
    $Session.Output.Write($header, 0, $header.Length)
    $Session.Output.Write($body, 0, $body.Length)
    $Session.Output.Flush()
}

# Reads exactly Count bytes, nothing if the stream ended first. Fails rather
# than hangs when nothing comes for 30 seconds.
Function Read-DapBytes {
    param ([PSObject]$Session, [int]$Count)

    $buffer = [byte[]]::new($Count)
    $read = 0
    while ($read -lt $Count) {
        $task = $Session.Input.ReadAsync($buffer, $read, $Count - $read)
        if (-not $task.Wait(30000)) {
            throw "Timed out waiting for a DAP message"
        }
        if ($task.Result -eq 0) {
            return
        }
        $read += $task.Result
    }
    , $buffer
}

# Closes the client and waits for the server to finish. Returns the server
# runspace's errors.
Function Stop-DapServer {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session
    )

    $Session.Client.Dispose()
    if (-not $Session.Async.AsyncWaitHandle.WaitOne(30000)) {
        $Session.PowerShell.Stop()
    }
    @($Session.PowerShell.Streams.Error | ForEach-Object ToString)
    $Session.PowerShell.Dispose()
}

# Sends a DAP request and returns its seq.
Function Send-DapRequest {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session,

        [Parameter(Mandatory)]
        [string]
        $Command,

        [Parameter()]
        [System.Collections.IDictionary]
        $Arguments
    )

    $Session.Seq++
    $msg = [ordered]@{
        seq = $Session.Seq
        type = 'request'
        command = $Command
    }
    if ($Arguments) {
        $msg.arguments = $Arguments
    }
    if ($Command -eq 'launch' -and $Arguments) {
        # The profile of whoever runs the tests must not affect them and the
        # pwsh and module tested are the ones of this process. A test can set
        # its own, $null uses the adapter's default.
        $msg.arguments = @{
            loadProfile = $false
            pwshPath = [Environment]::ProcessPath
            modulePath = [Path]::Combine((Get-Module -Name PowerConch.DAP).ModuleBase, 'PowerConch.DAP.psd1')
        }
        foreach ($key in $Arguments.Keys) {
            $msg.arguments[$key] = $Arguments[$key]
        }
    }

    Write-DapMessage -Session $Session -Message $msg
    $Session.Seq
}

# Reads the next DAP message, nothing if the server closed the connection.
Function Read-DapMessage {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session
    )

    $header = [StringBuilder]::new()
    while (-not $header.ToString().EndsWith("`r`n`r`n")) {
        $b = Read-DapBytes -Session $Session -Count 1
        if (-not $b) {
            return
        }
        $null = $header.Append([char]$b[0])
    }

    $length = [int][regex]::Match($header.ToString(), 'Content-Length: (\d+)').Groups[1].Value
    $body = Read-DapBytes -Session $Session -Count $length
    $msg = [Encoding]::UTF8.GetString($body) | ConvertFrom-Json
    if ($msg.type -eq 'event' -and $msg.event -eq 'stopped') {
        $Session.StoppedThread = $msg.body.threadId
    }
    $msg
}

# Reads messages until the response to a request, the event or the request named,
# outputs every message read including that one.
Function Read-DapMessageUntil {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session,

        [Parameter(Mandatory, ParameterSetName = 'Response')]
        [int]
        $RequestSeq,

        [Parameter(Mandatory, ParameterSetName = 'Event')]
        [string]
        $Event,

        # A reverse request, like runInTerminal.
        [Parameter(Mandatory, ParameterSetName = 'Request')]
        [string]
        $Request
    )

    while ($msg = Read-DapMessage -Session $Session) {
        $msg
        if ($PSCmdlet.ParameterSetName -eq 'Response' -and $msg.type -eq 'response' -and $msg.request_seq -eq $RequestSeq) {
            return
        }
        if ($PSCmdlet.ParameterSetName -eq 'Event' -and $msg.type -eq 'event' -and $msg.event -eq $Event) {
            return
        }
        if ($PSCmdlet.ParameterSetName -eq 'Request' -and $msg.type -eq 'request' -and $msg.command -eq $Request) {
            return
        }
    }
    throw "The server closed the connection before the expected message"
}

# Sends a request and returns its response, other messages read before it
# are dropped.
Function Invoke-DapRequest {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session,

        [Parameter(Mandatory)]
        [string]
        $Command,

        [Parameter()]
        [System.Collections.IDictionary]
        $Arguments
    )

    $seq = Send-DapRequest @PSBoundParameters
    Read-DapMessageUntil -Session $Session -RequestSeq $seq | Select-Object -Last 1
}

# Runs a script and outputs every message until the terminated event.
Function Invoke-DapLaunch {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session,

        [Parameter(Mandatory)]
        [System.Collections.IDictionary]
        $Arguments
    )

    $null = Start-DapDebugLaunch -Session $Session -Arguments $Arguments
    Read-DapMessageUntil -Session $Session -Event terminated
}

# Joins the output events of a category.
Function Get-DapOutput {
    param (
        [Parameter(Mandatory, ValueFromPipeline)]
        [PSObject[]]
        $Message,

        [Parameter()]
        [string]
        $Category = 'stdout'
    )

    begin {
        $sb = [StringBuilder]::new()
    }
    process {
        foreach ($m in $Message) {
            if ($m.type -eq 'event' -and $m.event -eq 'output' -and $m.body.category -eq $Category) {
                $null = $sb.Append($m.body.output)
            }
        }
    }
    end {
        $sb.ToString() -replace "`r`n", "`n"
    }
}

# Starts a launch without waiting for it to end, the breakpoints are set
# before configurationDone like a client does. A runInTerminal request is
# answered by starting the process. Outputs the breakpoints.
Function Start-DapDebugLaunch {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session,

        [Parameter(Mandatory)]
        [System.Collections.IDictionary]
        $Arguments,

        [Parameter()]
        [int[]]
        $Breakpoint = @(),

        # The file of the breakpoints, defaults to the launched script.
        [Parameter()]
        [string]
        $BreakpointPath = $Arguments.script,

        # The client also starts child sessions for the processes the script starts.
        [Parameter()]
        [switch]
        $StartDebugging
    )

    $null = Invoke-DapRequest -Session $Session -Command initialize -Arguments @{
        adapterID = 'powerconch'
        supportsRunInTerminalRequest = $true
        supportsStartDebuggingRequest = [bool]$StartDebugging
    }
    $seq = Send-DapRequest -Session $Session -Command launch -Arguments $Arguments
    do {
        $msg = Read-DapMessage -Session $Session
        if (-not $msg) {
            throw "The server closed the connection before the launch response"
        }
        if ($msg.type -eq 'request' -and $msg.command -eq 'runInTerminal') {
            $proc = Start-RunInTerminal -Session $Session -Request $msg
            Send-DapResponse -Session $Session -Request $msg -Body @{ processId = $proc.Id }
        }
    } until ($msg.type -eq 'response' -and $msg.request_seq -eq $seq)
    if (-not $msg.success) {
        throw "Launch failed: $($msg.message)"
    }
    if ($Breakpoint) {
        $response = Invoke-DapRequest -Session $Session -Command setBreakpoints -Arguments @{
            source = @{ path = $BreakpointPath }
            breakpoints = @($Breakpoint | ForEach-Object { @{ line = $_ } })
        }
        $response.body.breakpoints
    }
    # Its response is left to read, the script can stop or write output before it.
    $null = Send-DapRequest -Session $Session -Command configurationDone
}

# Attaches like a client does, the breakpoints are set before configurationDone.
# Their responses are left to read as a script that is already running can stop
# before them.
Function Start-DapAttach {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session,

        [Parameter(Mandatory)]
        [string]
        $Path,

        [Parameter()]
        [int[]]
        $Line = @(),

        [Parameter()]
        [System.Collections.IDictionary]
        $Arguments = @{},

        [Parameter()]
        [string]
        $ClientId = 'test',

        # The client starts a child session for each pwsh the process starts.
        [Parameter()]
        [switch]
        $StartDebugging
    )

    $null = Invoke-DapRequest -Session $Session -Command initialize -Arguments @{
        adapterID = 'powerconch'
        clientID = $ClientId
        supportsStartDebuggingRequest = [bool]$StartDebugging
    }
    $attach = Invoke-DapRequest -Session $Session -Command attach -Arguments $Arguments
    if (-not $attach.success) {
        throw "Attach failed: $($attach.message)"
    }
    $null = Send-DapRequest -Session $Session -Command setBreakpoints -Arguments @{
        source = @{ path = $Path }
        breakpoints = @($Line | ForEach-Object { @{ line = $_ } })
    }
    $null = Send-DapRequest -Session $Session -Command configurationDone
}

# Waits for the script of the session to start a pwsh and attaches to it with
# another adapter, like the child session a client starts. Stop it with
# Stop-DapAdapter.
Function Start-DapChildSession {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Parent,

        [Parameter(Mandatory)]
        [string]
        $Path,

        [Parameter()]
        [int[]]
        $Line = @(),

        [Parameter()]
        [string]
        $ClientId = 'test'
    )

    $request = Read-DapMessageUntil -Session $Parent -Request startDebugging | Select-Object -Last 1
    Send-DapResponse -Session $Parent -Request $request
    $configuration = $request.arguments.configuration | ConvertTo-Json | ConvertFrom-Json -AsHashtable

    $child = Start-DapAdapter
    try {
        Start-DapAttach -Session $child -Path $Path -Line $Line -Arguments $configuration -ClientId $ClientId
    }
    catch {
        $null = Stop-DapAdapter -Session $child
        throw
    }
    $child
}

# The name of a thread of the threads response, Main for the launched script's runspace.
Function Get-DapThreadName {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session,

        [Parameter(Mandatory)]
        [int]
        $ThreadId
    )

    $response = Invoke-DapRequest -Session $Session -Command threads
    ($response.body.threads | Where-Object id -EQ $ThreadId).name
}

# Waits for the next stopped event, fails if the script ends first.
Function Wait-DapStopped {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session
    )

    while ($msg = Read-DapMessage -Session $Session) {
        if ($msg.type -eq 'event' -and $msg.event -eq 'stopped') {
            return $msg
        }
        if ($msg.type -eq 'event' -and $msg.event -eq 'terminated') {
            throw "The script ended before it stopped"
        }
    }
    throw "The server closed the connection before the script stopped"
}

# The stack frames of the stopped script.
Function Get-DapStackFrame {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session
    )

    $response = Invoke-DapRequest -Session $Session -Command stackTrace -Arguments @{ threadId = $Session.StoppedThread }
    if (-not $response.success) {
        throw "stackTrace failed: $($response.message)"
    }
    $response.body.stackFrames
}

# The variables of a frame of a stopped thread by name.
Function Get-DapVariable {
    [CmdletBinding()]
    param (
        [Parameter(Mandatory)]
        [PSObject]
        $Session,

        # Defaults to the frame the thread stopped in.
        [Parameter()]
        [int]
        $FrameId = @(Get-DapStackFrame -Session $Session)[0].id
    )

    $scopes = Invoke-DapRequest -Session $Session -Command scopes -Arguments @{ frameId = $FrameId }
    if (-not $scopes.success) {
        throw "scopes failed: $($scopes.message)"
    }
    $response = Invoke-DapRequest -Session $Session -Command variables -Arguments @{
        variablesReference = $scopes.body.scopes[0].variablesReference
    }
    if (-not $response.success) {
        throw "variables failed: $($response.message)"
    }
    $result = @{}
    foreach ($v in $response.body.variables) {
        $result[$v.name] = $v
    }
    $result
}

# Resumes the stopped thread.
Function Send-DapContinue {
    param ([PSObject]$Session)

    $null = Send-DapRequest -Session $Session -Command continue -Arguments @{ threadId = $Session.StoppedThread }
}

# Waits for a script to create the file.
Function Wait-Path {
    param ([string]$Path)

    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath $Path)) {
        if ($sw.Elapsed.TotalSeconds -gt 30) {
            throw "Timed out waiting for '$Path'"
        }
        Start-Sleep -Milliseconds 20
    }
}
