using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace PowerConch.DAP;

/// <summary>
/// The debug adapter between a DAP client and the pwsh that runs the script,
/// the debuggee. It answers initialize itself and on launch starts the
/// debuggee, with the client's runInTerminal request for the terminals or as
/// a hidden process for the internalConsole, which connects back to it over a
/// Unix domain socket. The initialize and launch requests are then replayed to
/// the debuggee and every message after that is relayed between the two.
/// </summary>
/// <remarks>
/// The pwsh and module of the debuggee are part of the launch request, by
/// default whichever the PATH and PSModulePath find.
/// </remarks>
internal sealed class DapAdapter
{
    private const double DefaultConnectTimeoutSeconds = 30;
    private const UnixFileMode ExecuteModes = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    private readonly DapStream _client;
    private readonly CancellationTokenSource _cancel = new();
    private readonly object _stateLock = new();

    private JsonObject? _initializeRequest;
    private bool _launching;
    private TaskCompletionSource<JsonObject>? _runInTerminal;
    private int _runInTerminalSeq = -1;
    private string? _socketDir;
    private Process? _process;
    private Stream? _debuggeeStream;
    private DapStream? _debuggee;
    private Task? _debuggeeReader;
    private bool _debuggeeEnded;
    private volatile bool _terminatedSent;
    // 1 once the client has its disconnect response, from the debuggee or the adapter.
    private int _disconnectAnswered;
    private Socket? _subprocessListener;
    // The endpoint of each subprocess the client was asked to debug by the seq of the startDebugging request.
    private readonly Dictionary<int, string> _startDebugging = [];
    // The launch's injectScriptBlockSource, given to the child sessions so they run blocks like the launched script does.
    private JsonNode? _injectScriptBlockSource;

    public DapAdapter(Stream input, Stream output) => _client = new DapStream(input, output);

    /// <summary>Serves the client until it disconnects or closes its input.</summary>
    public void Run()
    {
        try
        {
            while (_client.Read() is JsonObject message)
            {
                string? type = (string?)message["type"];
                if (type == "request" && !HandleRequest(message))
                {
                    return;
                }
                else if (type == "response")
                {
                    HandleResponse(message);
                }
            }
        }
        finally
        {
            Cleanup();
        }
    }

    /// <summary>Handles a client request, returns false once the client disconnected.</summary>
    private bool HandleRequest(JsonObject request)
    {
        string command = (string?)request["command"] ?? "";

        DapStream? debuggee;
        bool ended;
        lock (_stateLock)
        {
            debuggee = _debuggee;
            ended = _debuggeeEnded;
        }

        if (debuggee is not null && !ended)
        {
            try
            {
                debuggee.Write(request, assignSeq: false);
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
                // It ended while this was sent, handled below like it already had.
                debuggee = null;
            }

            if (debuggee is not null)
            {
                if (command == "disconnect")
                {
                    // The debuggee answers and closes, the reader relays the response. A debuggee whose process
                    // exited after terminated may close before it reads the request, the client still needs one.
                    _debuggeeReader?.Wait(TimeSpan.FromSeconds(10));
                    if (Interlocked.Exchange(ref _disconnectAnswered, 1) == 0)
                    {
                        Respond(request);
                    }
                    return false;
                }
                return true;
            }
        }

        try
        {
            switch (command)
            {
                case "initialize":
                    _initializeRequest = request;
                    // There is no debuggee to ask yet, its capabilities follow in an event. This one is always needed
                    // as the debuggee waits for configurationDone, a client can ignore the event.
                    Respond(request, new JsonObject { ["supportsConfigurationDoneRequest"] = true });
                    break;

                case "launch":
                    if (_initializeRequest is null || _launching)
                    {
                        throw new InvalidOperationException(_launching
                            ? "The session has already been launched"
                            : "The launch request must come after initialize");
                    }
                    StartLaunch(request);
                    break;

                case "disconnect":
                    Respond(request);
                    return false;

                case "attach":
                    if (_initializeRequest is null || _launching)
                    {
                        throw new InvalidOperationException(_launching
                            ? "The session has already been attached"
                            : "The attach request must come after initialize");
                    }
                    StartAttach(request);
                    break;

                default:
                    throw new InvalidOperationException(_debuggeeEnded
                        ? $"The '{command}' request cannot be sent once the script has ended"
                        : $"The '{command}' request needs a launched script");
            }
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException or SocketException)
        {
            Respond(request, error: e.Message);
        }

        return true;
    }

    private void HandleResponse(JsonObject response)
    {
        if (response["request_seq"]?.GetValue<int>() is not int seq)
        {
            return;
        }
        if (seq == _runInTerminalSeq)
        {
            _runInTerminal?.TrySetResult(response);
            return;
        }

        string? endpoint;
        lock (_stateLock)
        {
            _startDebugging.Remove(seq, out endpoint);
        }
        if (endpoint is not null && response["success"]?.GetValue<bool>() != true)
        {
            // The subprocess waits for a debugger, connecting and closing tells it none is coming.
            Task.Run(() => NotifySubprocess(endpoint));
        }
    }

    private void StartLaunch(JsonObject request)
    {
        if (request["arguments"] is not JsonObject args)
        {
            request["arguments"] = args = [];
        }
        bool clientRunsTerminals = _initializeRequest?["arguments"]?["supportsRunInTerminalRequest"]?.GetValue<bool>() == true;
        // The terminal is a real PowerShell console, a client that cannot start one gets the Debug Console.
        string console = (string?)args["console"] ?? (clientRunsTerminals ? "integratedTerminal" : "internalConsole");
        // The debuggee runs the script to match.
        args["console"] = console;
        string? terminalKind = console switch
        {
            "internalConsole" => null,
            "integratedTerminal" => "integrated",
            "externalTerminal" => "external",
            _ => throw new ArgumentException(
                $"The launch console '{console}' is not supported, use internalConsole, integratedTerminal or externalTerminal"),
        };
        if (terminalKind is not null && !clientRunsTerminals)
        {
            throw new ArgumentException($"The launch console '{console}' needs a client that supports runInTerminal, use internalConsole");
        }

        double timeoutSeconds = GetConnectTimeout(args, "launch");
        bool subprocesses = args.GetBool("launch", "subProcess", defaultValue: true);
        bool loadProfile = args.GetBool("launch", "loadProfile", defaultValue: true);
        string? cwd = (string?)args["cwd"];
        JsonObject? env = args["env"] as JsonObject;
        string pwshPath = GetNameOrPath(args, "pwshPath", "pwsh", cwd);
        string modulePath = GetNameOrPath(args, "modulePath", "PowerConch.DAP", cwd);
        _injectScriptBlockSource = args["injectScriptBlockSource"]?.DeepClone();

        _socketDir = DapSocket.CreatePrivateDirectory();
        string socketPath = Path.Combine(_socketDir, "dap.sock");
        Socket listener = DapSocket.Listen(new UnixDomainSocketEndPoint(socketPath));

        // The pwsh processes the script starts tell this socket they wait for a debugger, the client is asked to start
        // a child session that attaches to each.
        if (subprocesses && _initializeRequest?["arguments"]?["supportsStartDebuggingRequest"]?.GetValue<bool>() == true)
        {
            string subprocessPath = Path.Combine(_socketDir, "sub.sock");
            _subprocessListener = DapSocket.Listen(new UnixDomainSocketEndPoint(subprocessPath));
            args[DapContract.SubprocessEndpointArgument] = DapSocket.UnixPrefix + subprocessPath;
            Socket subprocessListener = _subprocessListener;
            Task.Run(() => AcceptSubprocesses(subprocessListener));
        }

        // A script rather than -Command so the terminal shows a short command and only the client escapes it,
        // as each arg, for its shell. -NoExit -File runs it in the global scope so a dot-sourced script's state
        // is left at the prompt.
        string launchScript = Path.Combine(_socketDir, "launch.ps1");
        File.WriteAllText(launchScript, $"""
            # Started by PowerConch.DAP to run the script being debugged, it connects back to the debug adapter.
            Import-Module -Name {Quote(modulePath)} -ErrorAction Stop
            Connect-ConchDebugSession -UnixSocketPath {Quote(socketPath)}

            """);

        _launching = true;
        if (terminalKind is not null)
        {
            _runInTerminal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            JsonObject runInTerminal = new()
            {
                ["kind"] = terminalKind,
                ["title"] = "PowerConch",
                // The terminal stays at a prompt once the session ends so the dot-sourced state can be inspected.
                ["args"] = new JsonArray([.. PwshArgs("-NoExit", loadProfile, launchScript).Prepend(pwshPath).Select(a => JsonValue.Create(a))]),
            };
            if (cwd is not null)
            {
                runInTerminal["cwd"] = cwd;
            }
            if (env is not null)
            {
                runInTerminal["env"] = env.DeepClone();
            }
            _runInTerminalSeq = _client.Write(new JsonObject
            {
                ["type"] = "request",
                ["command"] = "runInTerminal",
                ["arguments"] = runInTerminal,
            });
        }
        else
        {
            _process = StartProcess(pwshPath, launchScript, cwd, env);
        }

        Task.Run(() => CompleteLaunch(request, listener, terminalKind is not null, timeoutSeconds));
    }

    private Process StartProcess(string pwshPath, string launchScript, string? cwd, JsonObject? env)
    {
        ProcessStartInfo psi = new()
        {
            // Its stdin would otherwise be this process' stdin, the DAP stream from the client.
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        // The debuggee loads the profile in the runspace of the script, pwsh would load it in its own.
        foreach (string arg in PwshArgs("-NonInteractive", loadProfile: false, launchScript))
        {
            psi.ArgumentList.Add(arg);
        }
        if (cwd is not null && Directory.Exists(cwd))
        {
            psi.WorkingDirectory = cwd;
        }
        foreach ((string key, JsonNode? value) in env ?? [])
        {
            if (value is null)
            {
                psi.Environment.Remove(key);
            }
            else
            {
                psi.Environment[key] = value.ToString();
            }
        }
        psi.FileName = FindExecutable(pwshPath, psi.Environment.TryGetValue("PATH", out string? path) ? path : null);

        Process process = new() { StartInfo = psi, EnableRaisingEvents = true };
        // Anything written straight to the process' console, the script's output is sent by the debuggee.
        process.OutputDataReceived += (_, e) => ForwardProcessOutput("stdout", e.Data);
        process.ErrorDataReceived += (_, e) => ForwardProcessOutput("stderr", e.Data);
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            process.Dispose();
            throw new InvalidOperationException($"Failed to start '{psi.FileName}': {e.Message}", e);
        }
        process.StandardInput.Close();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private void CompleteLaunch(JsonObject request, Socket listener, bool inTerminal, double timeoutSeconds)
    {
        try
        {
            Socket socket;
            using (listener)
            using (CancellationTokenSource connect = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token))
            {
                // The process can exit once the source is disposed, it must not throw then.
                object connectLock = new();
                bool connectDone = false;
                void CancelConnect(object? sender, EventArgs e)
                {
                    lock (connectLock)
                    {
                        if (!connectDone)
                        {
                            connect.Cancel();
                        }
                    }
                }

                if (inTerminal)
                {
                    JsonObject response = _runInTerminal!.Task.WaitAsync(_cancel.Token).GetAwaiter().GetResult();
                    if (response["success"]?.GetValue<bool>() != true)
                    {
                        throw new InvalidOperationException(
                            $"The client failed to start the PowerConch terminal: {(string?)response["message"]}");
                    }
                }
                else
                {
                    _process!.Exited += CancelConnect;
                    // It may have exited before the handler was added.
                    if (_process.HasExited)
                    {
                        CancelConnect(null, EventArgs.Empty);
                    }
                }

                connect.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                try
                {
                    socket = listener.AcceptAsync(connect.Token).AsTask().GetAwaiter().GetResult();
                }
                catch (OperationCanceledException) when (!_cancel.IsCancellationRequested)
                {
                    if (_process?.HasExited == true)
                    {
                        throw new InvalidOperationException(
                            $"PowerConch exited with {_process.ExitCode} before it connected to the debug adapter, " +
                            "see the debug output for its errors");
                    }
                    throw new InvalidOperationException(
                        $"PowerConch did not connect to the debug adapter within {timeoutSeconds} seconds" +
                        (inTerminal ? ", check the terminal for errors" : ""));
                }
                finally
                {
                    lock (connectLock)
                    {
                        connectDone = true;
                    }
                    if (_process is not null)
                    {
                        _process.Exited -= CancelConnect;
                    }
                }
            }

            ConnectDebuggee(request, socket);
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or SocketException)
        {
            Respond(request, error: e.Message);
        }
        catch (OperationCanceledException)
        {
            // The client disconnected during the launch.
        }
    }

    /// <summary>
    /// Replays initialize and the launch or attach request to the debuggee
    /// connected on the socket and relays every message after that.
    /// </summary>
    private void ConnectDebuggee(JsonObject request, Socket socket)
    {
        Stream stream = DapSocket.GetStream(socket);
        DapStream debuggee = new(stream);
        JsonObject initialize = (JsonObject)_initializeRequest!.DeepClone();
        int initializeSeq = initialize["seq"]?.GetValue<int>() ?? 0;
        debuggee.Write(initialize, assignSeq: false);
        // Its response is the client's response to the request.
        debuggee.Write((JsonObject)request.DeepClone(), assignSeq: false);

        lock (_stateLock)
        {
            if (_cancel.IsCancellationRequested)
            {
                stream.Dispose();
                return;
            }
            _debuggeeStream = stream;
            _debuggee = debuggee;
            // Started once published so a request sent after the initialized event is relayed.
            _debuggeeReader = Task.Run(() => ReadDebuggee(debuggee, initializeSeq));
        }
    }

    /// <summary>Attaches to the PowerShell process listening on the endpoint, like a subprocess of a debugged script.</summary>
    private void StartAttach(JsonObject request)
    {
        JsonObject args = request["arguments"] as JsonObject ?? [];
        EndPoint target = GetAttachEndPoint(args);
        double timeoutSeconds = GetConnectTimeout(args, "attach");

        _launching = true;
        Task.Run(() =>
        {
            try
            {
                Socket socket;
                using (CancellationTokenSource connect = CancellationTokenSource.CreateLinkedTokenSource(_cancel.Token))
                {
                    connect.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
                    try
                    {
                        socket = DapSocket.Connect(target, connect.Token);
                    }
                    catch (OperationCanceledException) when (!_cancel.IsCancellationRequested)
                    {
                        throw new InvalidOperationException(
                            $"Failed to connect to the PowerShell process at '{target}' within {timeoutSeconds} seconds");
                    }
                }
                ConnectDebuggee(request, socket);
            }
            catch (Exception e) when (e is InvalidOperationException or IOException or SocketException)
            {
                // A short lived subprocess can end before its session attaches, that ends the session rather than
                // being an error for the client to show.
                if (args["processId"]?.GetValue<int>() is int processId && HasExited(processId))
                {
                    Respond(request);
                    SendToClient(new JsonObject
                    {
                        ["type"] = "event",
                        ["event"] = "output",
                        ["body"] = new JsonObject
                        {
                            ["category"] = "console",
                            ["output"] = $"PowerConch: process {processId} ended before the debugger attached\n",
                        },
                    });
                    SendToClient(new JsonObject { ["type"] = "event", ["event"] = "terminated" });
                    return;
                }
                Respond(request, error: e.Message);
            }
            catch (OperationCanceledException)
            {
                // The client disconnected during the attach.
            }
        });
    }

    private static EndPoint GetAttachEndPoint(JsonObject args)
    {
        // The one StartSubprocessSession gives the child session of a subprocess.
        if (args["endpoint"] is JsonNode endpoint)
        {
            return DapSocket.Parse(endpoint.ToString());
        }
        if (args["unixSocketPath"] is JsonNode path)
        {
            return new UnixDomainSocketEndPoint(path.ToString());
        }
        if (args["port"] is not JsonNode port)
        {
            throw new ArgumentException("The attach request needs the 'port' or 'unixSocketPath' Start-ConchDebugSession listens on");
        }
        string address = args["address"]?.ToString() ?? "127.0.0.1";
        if (!IPAddress.TryParse(address, out IPAddress? ip))
        {
            throw new ArgumentException($"The attach address '{address}' is not an IP address");
        }
        if (port is not JsonValue value || !value.TryGetValue(out int number) || number is < 1 or > IPEndPoint.MaxPort)
        {
            throw new ArgumentException($"The attach port must be a number from 1 to {IPEndPoint.MaxPort}");
        }
        return new IPEndPoint(ip, number);
    }

    // Waits a little as the process can still be exiting when its socket refuses the connection.
    private static bool HasExited(int processId)
    {
        try
        {
            using Process process = Process.GetProcessById(processId);
            return process.WaitForExit(TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException)
        {
            return true;
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// A launch argument that is a name to search for or a path. A relative
    /// path is from the cwd of the launch, like the script.
    /// </summary>
    private static string GetNameOrPath(JsonObject args, string name, string defaultName, string? cwd)
    {
        string? value = args[name] switch
        {
            null => null,
            JsonValue v when v.TryGetValue(out string? s) => s,
            _ => throw new ArgumentException($"The launch {name} must be a string"),
        };
        if (string.IsNullOrEmpty(value))
        {
            return defaultName;
        }
        return IsPath(value) ? Path.GetFullPath(value, Path.GetFullPath(cwd ?? ".")) : value;
    }

    private static bool IsPath(string value) =>
        value.Contains(Path.DirectorySeparatorChar) || value.Contains(Path.AltDirectorySeparatorChar);

    /// <summary>
    /// Finds the executable like the terminal of a runInTerminal request does,
    /// in the PATH of the launch. Process.Start would use the PATH of the
    /// adapter and look in its current directory first.
    /// </summary>
    private static string FindExecutable(string name, string? searchPath)
    {
        if (IsPath(name))
        {
            return name;
        }
        string fileName = OperatingSystem.IsWindows() && !Path.HasExtension(name) ? name + ".exe" : name;
        foreach (string dir in (searchPath ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            string candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate) && (OperatingSystem.IsWindows() || (File.GetUnixFileMode(candidate) & ExecuteModes) != 0))
            {
                return candidate;
            }
        }
        throw new InvalidOperationException(
            $"Failed to find '{name}' in the PATH, install PowerShell or set the launch option 'pwshPath'");
    }

    private static double GetConnectTimeout(JsonObject args, string command) => args["connectTimeout"] switch
    {
        null => DefaultConnectTimeoutSeconds,
        JsonValue v when v.TryGetValue(out double d) && d > 0 => d,
        _ => throw new ArgumentException($"The {command} connectTimeout must be a number of seconds greater than 0"),
    };

    private void AcceptSubprocesses(Socket listener)
    {
        try
        {
            while (true)
            {
                Socket socket = listener.AcceptAsync(_cancel.Token).AsTask().GetAwaiter().GetResult();
                Task.Run(() => StartSubprocessSession(socket));
            }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException)
        {
            // The session ended.
        }
    }

    /// <summary>Asks the client to start a child session that attaches to the subprocess that connected.</summary>
    private void StartSubprocessSession(Socket socket)
    {
        JsonObject? info;
        try
        {
            using Stream stream = DapSocket.GetStream(socket);
            using StreamReader reader = new(stream);
            // A single line the subprocess sends and closes, a stuck one is dropped.
            Task<string?> read = reader.ReadLineAsync(_cancel.Token).AsTask();
            info = read.Wait(TimeSpan.FromSeconds(10)) && read.Result is string line ? JsonNode.Parse(line) as JsonObject : null;
        }
        catch (Exception e) when (e is IOException or JsonException or AggregateException or ObjectDisposedException)
        {
            return;
        }
        if (info?["endpoint"]?.GetValue<string>() is not string endpoint)
        {
            return;
        }

        int processId = info["processId"]?.GetValue<int>() ?? 0;
        JsonObject configuration = new()
        {
            ["type"] = "powerconch",
            ["request"] = "attach",
            ["name"] = $"pwsh {processId}",
            ["endpoint"] = endpoint,
            ["processId"] = processId,
        };
        if (_injectScriptBlockSource is not null)
        {
            configuration["injectScriptBlockSource"] = _injectScriptBlockSource.DeepClone();
        }
        JsonObject request = new()
        {
            ["type"] = "request",
            ["command"] = "startDebugging",
            ["arguments"] = new JsonObject
            {
                ["request"] = "attach",
                ["configuration"] = configuration,
            },
        };
        lock (_stateLock)
        {
            // Under the lock so the response cannot be handled before the endpoint is known.
            try
            {
                _startDebugging[_client.Write(request)] = endpoint;
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException)
            {
            }
        }
    }

    private static void NotifySubprocess(string endpoint)
    {
        try
        {
            using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(5));
            DapSocket.Connect(DapSocket.Parse(endpoint), timeout.Token).Dispose();
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException or ArgumentException)
        {
        }
    }

    private void ReadDebuggee(DapStream debuggee, int initializeSeq)
    {
        try
        {
            while (debuggee.Read() is JsonObject message)
            {
                string? type = (string?)message["type"];
                if (type == "response" && (string?)message["command"] == "initialize"
                    && message["request_seq"]?.GetValue<int>() == initializeSeq)
                {
                    // The client already has the adapter's response, what the module supports is only known now.
                    if (message["body"] is JsonObject capabilities)
                    {
                        SendToClient(new JsonObject
                        {
                            ["type"] = "event",
                            ["event"] = "capabilities",
                            ["body"] = new JsonObject { ["capabilities"] = capabilities.DeepClone() },
                        });
                    }
                    continue;
                }
                if (type == "request")
                {
                    // shortcut: the debuggee sends no reverse requests, relay them with their seq mapped if it does.
                    continue;
                }
                if (type == "event" && (string?)message["event"] == "terminated")
                {
                    _terminatedSent = true;
                }
                if (type == "response" && (string?)message["command"] == "disconnect"
                    && Interlocked.Exchange(ref _disconnectAnswered, 1) == 1)
                {
                    // The adapter already answered it.
                    continue;
                }
                SendToClient(message);
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidDataException or JsonException)
        {
        }
        finally
        {
            lock (_stateLock)
            {
                _debuggeeEnded = true;
            }
            // A debuggee that died without saying so would leave the client waiting.
            if (!_terminatedSent)
            {
                SendToClient(new JsonObject { ["type"] = "event", ["event"] = "terminated" });
            }
        }
    }

    private void ForwardProcessOutput(string category, string? line)
    {
        if (line is not null)
        {
            SendToClient(new JsonObject
            {
                ["type"] = "event",
                ["event"] = "output",
                ["body"] = new JsonObject { ["category"] = category, ["output"] = line + "\n" },
            });
        }
    }

    private void Respond(JsonObject request, JsonObject? body = null, string? error = null)
    {
        JsonObject response = new()
        {
            ["type"] = "response",
            ["request_seq"] = request["seq"]?.GetValue<int>() ?? 0,
            ["success"] = error is null,
            ["command"] = (string?)request["command"],
        };
        if (error is not null)
        {
            response["message"] = error;
        }
        if (body is not null)
        {
            response["body"] = body;
        }
        SendToClient(response);
    }

    private void SendToClient(JsonObject message)
    {
        try
        {
            _client.Write(message);
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException)
        {
            // The client is gone, Run ends once its input closes.
        }
    }

    private void Cleanup()
    {
        Stream? stream;
        lock (_stateLock)
        {
            _cancel.Cancel();
            stream = _debuggeeStream;
            _subprocessListener?.Dispose();
        }
        // The debuggee stops its script once the connection closes.
        stream?.Dispose();
        _debuggeeReader?.Wait(TimeSpan.FromSeconds(5));

        if (_process is not null)
        {
            if (!_process.WaitForExit(TimeSpan.FromSeconds(5)))
            {
                _process.Kill(entireProcessTree: true);
            }
            _process.Dispose();
        }

        if (_socketDir is not null)
        {
            DapSocket.DeleteDirectory(_socketDir);
        }
    }

    private static string[] PwshArgs(string mode, bool loadProfile, string launchScript)
    {
        List<string> args = ["-NoLogo"];
        if (!loadProfile)
        {
            args.Add("-NoProfile");
        }
        args.Add(mode);
        // The execution policy only applies on Windows, AllSigned would block the unsigned launch script.
        if (OperatingSystem.IsWindows())
        {
            args.AddRange(["-ExecutionPolicy", "Bypass"]);
        }
        args.AddRange(["-File", launchScript]);
        return [.. args];
    }

    private static string Quote(string value) => $"'{value.Replace("'", "''")}'";
}
