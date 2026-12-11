using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace McpToolContractTests;

/// <summary>Options for starting a <see cref="McpServerUnderTest"/>.</summary>
public sealed class McpServerOptions
{
    /// <summary>Gets or sets the default timeout for each request.</summary>
    public TimeSpan RequestTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Gets or sets the protocol version requested during initialize.</summary>
    public string ProtocolVersion { get; set; } = "2025-06-18";

    /// <summary>Gets or sets the client name sent during initialize.</summary>
    public string ClientName { get; set; } = "mcp-contract-tests";

    /// <summary>Gets or sets a value indicating whether to perform the initialize handshake on start.</summary>
    public bool Initialize { get; set; } = true;

    /// <summary>Gets or sets how long to wait for the server to stop gracefully on dispose.</summary>
    public TimeSpan ShutdownTimeout { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Gets or sets the maximum number of pages a single list call (<c>tools/list</c>, <c>prompts/list</c>,
    /// <c>resources/list</c>) may return while it still has a next cursor. Exceeding it throws
    /// <see cref="McpProtocolException"/>. Zero or a negative value disables the limit.
    /// </summary>
    public int MaxListPages { get; set; } = 1000;

    /// <summary>
    /// Gets or sets the longest line, in UTF-8 bytes excluding its terminating newline, that the client keeps from the
    /// server's output. A longer line is discarded up to its newline and recorded in
    /// <see cref="McpServerUnderTest.ProtocolViolations"/>, so a server that writes without newlines cannot exhaust memory.
    /// </summary>
    public int MaxMessageBytes { get; set; } = 16 * 1024 * 1024;
}

/// <summary>Options for <see cref="McpServerUnderTest.VerifySchemasAsync"/>.</summary>
public sealed class ContractVerificationOptions
{
    /// <summary>Gets or sets the snapshot file name inside the snapshot directory.</summary>
    public string FileName { get; set; } = ToolSchemaSnapshot.DefaultFileName;

    /// <summary>
    /// Gets or sets a value indicating whether to overwrite the snapshot with the current contract.
    /// Defaults to <c>true</c> when the <c>MCP_CONTRACT_UPDATE</c> environment variable is <c>1</c>, <c>true</c>, <c>yes</c> or <c>on</c>
    /// (surrounding whitespace is ignored and the comparison is case-insensitive).
    /// </summary>
    public bool UpdateSnapshot { get; set; } = IsTruthy(Environment.GetEnvironmentVariable("MCP_CONTRACT_UPDATE"));

    /// <summary>Gets or sets a value indicating whether breaking changes raise <see cref="ContractViolationException"/>.</summary>
    public bool ThrowOnBreakingChanges { get; set; } = true;

    /// <summary>Gets or sets an optional sink for warnings about additive changes.</summary>
    public Action<string>? Output { get; set; }

    internal static bool IsTruthy(string? value)
    {
        var trimmed = value?.Trim();
        return trimmed is not null && (
            trimmed.Equals("1", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("yes", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("on", StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// An MCP server started for testing, either in-process over in-memory pipes or as a child
/// process over piped stdio, with the client side of the protocol already initialized.
/// </summary>
public sealed class McpServerUnderTest : IAsyncDisposable
{
    private const int MaxStderrInMessage = 4 * 1024;
    private static readonly TimeSpan ExitObservationTimeout = TimeSpan.FromSeconds(1);

    private readonly Func<ValueTask> _shutdown;
    private readonly Func<string> _stderr;
    private readonly Func<Exception?> _fault;
    private readonly Func<TimeSpan, Task<int?>> _observeExit;
    private readonly Func<int?> _exitCode;
    private int _disposed;

    private McpServerUnderTest(
        McpSession session,
        McpServerOptions options,
        Func<ValueTask> shutdown,
        Func<string> stderr,
        Func<Exception?> fault,
        Func<TimeSpan, Task<int?>> observeExit,
        Func<int?> exitCode)
    {
        Session = session;
        Options = options;
        _shutdown = shutdown;
        _stderr = stderr;
        _fault = fault;
        _observeExit = observeExit;
        _exitCode = exitCode;
    }

    /// <summary>Gets the options the server was started with.</summary>
    public McpServerOptions Options { get; }

    /// <summary>Gets the <c>initialize</c> result, or <c>null</c> when the handshake was skipped.</summary>
    public JsonObject? InitializeResult { get; private set; }

    /// <summary>Gets the server name from <c>serverInfo</c>.</summary>
    public string? ServerName => Json.GetString(InitializeResult?["serverInfo"], "name");

    /// <summary>Gets the capabilities declared by the server.</summary>
    public JsonObject Capabilities => InitializeResult?["capabilities"] as JsonObject ?? [];

    /// <summary>Gets all notifications received from the server so far.</summary>
    public IReadOnlyList<JsonObject> Notifications => Session.Notifications;

    /// <summary>Gets protocol violations observed on the wire, such as non-JSON output lines.</summary>
    public IReadOnlyList<string> ProtocolViolations => Session.ProtocolViolations;

    /// <summary>
    /// Gets what a child process wrote to stderr: its first 16 KB and last 48 KB, with an omission marker
    /// between them when output was dropped. The tail may begin mid-line. Empty for in-process servers.
    /// </summary>
    public string StandardError => _stderr();

    /// <summary>Gets the exception that terminated an in-process server, if any.</summary>
    public Exception? ServerFault => _fault();

    /// <summary>
    /// Gets the exit code of a child process once it has exited, or <c>null</c> while it still runs
    /// and always for in-process servers.
    /// </summary>
    public int? ExitCode => _exitCode();

    /// <summary>Gets a value indicating whether the server has closed its output.</summary>
    public bool HasExited => Session.IsClosed;

    internal McpSession Session { get; }

    /// <summary>
    /// Starts an in-process server. The delegate receives the stream to read requests from,
    /// the stream to write responses to and a token that is cancelled on dispose.
    /// </summary>
    /// <param name="server">The server entry point.</param>
    /// <param name="options">Start options.</param>
    /// <param name="cancellationToken">Cancellation token for the handshake.</param>
    /// <returns>The started and initialized server.</returns>
    public static async Task<McpServerUnderTest> StartAsync(
        Func<Stream, Stream, CancellationToken, Task> server,
        McpServerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(server);
        options ??= new McpServerOptions();

        var clientToServer = new InMemoryPipe();
        var serverToClient = new InMemoryPipe();
        var stop = new CancellationTokenSource();
        Exception? fault = null;
        var serverTask = Task.Run(async () =>
        {
            try
            {
                await server(clientToServer, serverToClient, stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // Normal shutdown.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                fault = ex;
            }
            finally
            {
                serverToClient.Complete();
            }
        }, CancellationToken.None);

        var session = new McpSession(serverToClient, clientToServer, options.MaxMessageBytes);
        async ValueTask Shutdown()
        {
            await session.DisposeAsync().ConfigureAwait(false);
            clientToServer.Complete();
            if (!await WaitAsync(serverTask, options.ShutdownTimeout / 2).ConfigureAwait(false))
            {
                await stop.CancelAsync().ConfigureAwait(false);
                await WaitAsync(serverTask, options.ShutdownTimeout / 2).ConfigureAwait(false);
            }

            stop.Dispose();
        }

        var sut = new McpServerUnderTest(
            session, options, Shutdown, () => string.Empty, () => fault, _ => Task.FromResult<int?>(null), () => null);
        return await sut.InitializeOrDisposeAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Starts a server as a child process speaking MCP over stdin/stdout.</summary>
    /// <param name="command">Executable to run.</param>
    /// <param name="arguments">Command-line arguments.</param>
    /// <param name="options">Start options.</param>
    /// <param name="cancellationToken">Cancellation token for the handshake.</param>
    /// <returns>The started and initialized server.</returns>
    public static Task<McpServerUnderTest> StartAsync(
        string command,
        IEnumerable<string> arguments,
        McpServerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var argumentList = arguments.ToList();
        var resolved = CommandResolver.Resolve(
            command,
            argumentList,
            OperatingSystem.IsWindows(),
            Environment.GetEnvironmentVariable("PATH"),
            Environment.GetEnvironmentVariable("PATHEXT"),
            File.Exists);
        var startInfo = new ProcessStartInfo(resolved);
        foreach (var argument in argumentList)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return StartAsync(startInfo, options, cancellationToken);
    }

    /// <summary>Starts a server as a child process speaking MCP over stdin/stdout.</summary>
    /// <param name="startInfo">Process description. Redirection settings are overwritten.</param>
    /// <param name="options">Start options.</param>
    /// <param name="cancellationToken">Cancellation token for the handshake.</param>
    /// <returns>The started and initialized server.</returns>
    public static async Task<McpServerUnderTest> StartAsync(
        ProcessStartInfo startInfo,
        McpServerOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        options ??= new McpServerOptions();
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardInput = true;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;

        var process = new Process { StartInfo = startInfo };
        var stderr = new StderrCapture();
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                stderr.Append(e.Data);
            }
        };

        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            process.Dispose();
            throw new McpServerStartException($"Could not start '{startInfo.FileName}': {ex.Message}", ex);
        }

        process.BeginErrorReadLine();
        var session = new McpSession(process.StandardOutput.BaseStream, process.StandardInput.BaseStream, options.MaxMessageBytes);

        var exitGate = new object();
        int? exitCode = null;
        var processDisposed = false;

        int? ObserveExit()
        {
            lock (exitGate)
            {
                if (exitCode is null && !processDisposed && process.HasExited)
                {
                    exitCode = process.ExitCode;
                }

                return exitCode;
            }
        }

        async Task<int?> ObserveExitAsync(TimeSpan timeout)
        {
            using var wait = new CancellationTokenSource(timeout);
            try
            {
                await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Still running; the exit code stays unknown.
            }

            return ObserveExit();
        }

        async ValueTask Shutdown()
        {
            await session.DisposeAsync().ConfigureAwait(false);
            using var wait = new CancellationTokenSource(options.ShutdownTimeout);
            try
            {
                await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (InvalidOperationException)
                {
                    // Already exited.
                }
            }

            ObserveExit();
            lock (exitGate)
            {
                processDisposed = true;
                process.Dispose();
            }
        }

        var sut = new McpServerUnderTest(session, options, Shutdown, () => stderr.ToString(), () => null, ObserveExitAsync, ObserveExit);
        return await sut.InitializeOrDisposeAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Performs the <c>initialize</c> handshake followed by <c>notifications/initialized</c>.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The initialize result.</returns>
    public async Task<JsonObject> InitializeAsync(CancellationToken cancellationToken = default)
    {
        var response = await SendRequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = Options.ProtocolVersion,
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject { ["name"] = Options.ClientName, ["version"] = "0.1.0" },
        }, null, cancellationToken).ConfigureAwait(false);
        InitializeResult = response.EnsureSuccess("initialize") as JsonObject
            ?? throw new McpProtocolException("initialize result is not an object.");
        await SendNotificationAsync("notifications/initialized", null, cancellationToken).ConfigureAwait(false);
        return InitializeResult;
    }

    /// <summary>Sends a JSON-RPC request and waits for its response.</summary>
    /// <param name="method">Method name.</param>
    /// <param name="parameters">Parameters, or <c>null</c>.</param>
    /// <param name="timeout">Timeout; defaults to <see cref="McpServerOptions.RequestTimeout"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The response.</returns>
    public async Task<JsonRpcResponse> SendRequestAsync(
        string method, JsonNode? parameters = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await Session.RequestAsync(method, parameters, timeout ?? Options.RequestTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (McpTransportClosedException ex)
        {
            throw await DescribeClosureAsync(ex).ConfigureAwait(false);
        }
    }

    /// <summary>Sends a JSON-RPC notification.</summary>
    /// <param name="method">Method name.</param>
    /// <param name="parameters">Parameters, or <c>null</c>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the message is written.</returns>
    public async Task SendNotificationAsync(string method, JsonNode? parameters = null, CancellationToken cancellationToken = default)
    {
        try
        {
            await Session.NotifyAsync(method, parameters, cancellationToken, Options.RequestTimeout).ConfigureAwait(false);
        }
        catch (McpTransportClosedException ex)
        {
            throw await DescribeClosureAsync(ex).ConfigureAwait(false);
        }
    }

    /// <summary>Writes a raw line and waits for a response with the given id.</summary>
    /// <param name="line">The raw text to send; must not contain newlines.</param>
    /// <param name="expectedId">JSON text of the id the response will carry, e.g. <c>null</c> or <c>"abc"</c>.</param>
    /// <param name="timeout">Timeout; defaults to <see cref="McpServerOptions.RequestTimeout"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The response.</returns>
    public async Task<JsonRpcResponse> SendRawAsync(
        string line, string expectedId, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.Contains('\n', StringComparison.Ordinal))
        {
            throw new ArgumentException("Raw messages must be a single line.", nameof(line));
        }

        try
        {
            var pending = Session.Expect(expectedId, "raw message");
            await Session.WriteLineAsync(line, cancellationToken, timeout ?? Options.RequestTimeout).ConfigureAwait(false);
            return await Session.AwaitAsync(expectedId, "raw message", pending.Response, timeout ?? Options.RequestTimeout, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (McpTransportClosedException ex)
        {
            throw await DescribeClosureAsync(ex).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Sends several requests in one JSON array, as JSON-RPC batching allows, and waits for every response.
    /// </summary>
    /// <param name="requests">The method and parameters of each request, in the order they are sent. Must not be empty.</param>
    /// <param name="timeout">Time allowed for all responses together; defaults to <see cref="McpServerOptions.RequestTimeout"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The responses in request order, and whether the server answered with a single array.</returns>
    /// <exception cref="ArgumentException"><paramref name="requests"/> is empty.</exception>
    /// <exception cref="McpRequestTimeoutException">Not every response arrived within <paramref name="timeout"/>.</exception>
    public Task<BatchResponse> SendBatchAsync(
        IReadOnlyList<(string Method, JsonNode? Parameters)> requests, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requests);
        if (requests.Count == 0)
        {
            throw new ArgumentException("A batch needs at least one request.", nameof(requests));
        }

        return SendBatchCoreAsync(requests, timeout ?? Options.RequestTimeout, cancellationToken);
    }

    /// <summary>Lists every tool, following pagination cursors.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The raw tool definitions.</returns>
    public Task<IReadOnlyList<JsonObject>> ListToolsAsync(CancellationToken cancellationToken = default)
        => ListAllAsync("tools", "tools/list", cancellationToken);

    /// <summary>Lists every prompt, or nothing if the server does not declare the prompts capability.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The raw prompt definitions.</returns>
    public Task<IReadOnlyList<JsonObject>> ListPromptsAsync(CancellationToken cancellationToken = default)
        => ListAllAsync("prompts", "prompts/list", cancellationToken);

    /// <summary>Lists every resource, or nothing if the server does not declare the resources capability.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The raw resource definitions.</returns>
    public Task<IReadOnlyList<JsonObject>> ListResourcesAsync(CancellationToken cancellationToken = default)
        => ListAllAsync("resources", "resources/list", cancellationToken);

    /// <summary>Calls a tool and returns the raw response.</summary>
    /// <param name="name">Tool name.</param>
    /// <param name="arguments">Arguments, usually an object.</param>
    /// <param name="timeout">Timeout; defaults to <see cref="McpServerOptions.RequestTimeout"/>.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The response.</returns>
    public Task<JsonRpcResponse> CallToolAsync(
        string name, JsonNode? arguments = null, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
        => SendRequestAsync("tools/call", new JsonObject
        {
            ["name"] = name,
            ["arguments"] = arguments?.DeepClone() ?? new JsonObject(),
        }, timeout, cancellationToken);

    /// <summary>Captures the server's current contract.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The snapshot.</returns>
    public async Task<ToolSchemaSnapshot> CaptureSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var tools = await ListToolsAsync(cancellationToken).ConfigureAwait(false);
        var prompts = await ListPromptsAsync(cancellationToken).ConfigureAwait(false);
        var resources = await ListResourcesAsync(cancellationToken).ConfigureAwait(false);
        return ToolSchemaSnapshot.Create(ServerName, tools, prompts, resources);
    }

    /// <summary>
    /// Compares the server's contract with the snapshot stored in <paramref name="snapshotDirectory"/>.
    /// The first run (or a run with <see cref="ContractVerificationOptions.UpdateSnapshot"/>) writes the snapshot.
    /// Breaking changes throw <see cref="ContractViolationException"/>; additive changes are only reported.
    /// </summary>
    /// <param name="snapshotDirectory">Directory holding the snapshot file, usually checked into source control.</param>
    /// <param name="options">Verification options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The report.</returns>
    public async Task<ContractReport> VerifySchemasAsync(
        string snapshotDirectory, ContractVerificationOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(snapshotDirectory);
        options ??= new ContractVerificationOptions();
        var path = Path.Combine(snapshotDirectory, options.FileName);
        var current = await CaptureSnapshotAsync(cancellationToken).ConfigureAwait(false);

        if (!File.Exists(path))
        {
            await current.SaveAsync(path, cancellationToken).ConfigureAwait(false);
            options.Output?.Invoke($"Baseline snapshot written to {path}");
            return new ContractReport([], path, baselineWritten: true);
        }

        var baseline = await ToolSchemaSnapshot.LoadAsync(path, cancellationToken).ConfigureAwait(false);
        var compared = ContractVerifier.Compare(baseline, current);
        if (options.UpdateSnapshot)
        {
            await current.SaveAsync(path, cancellationToken).ConfigureAwait(false);
            options.Output?.Invoke($"Snapshot updated at {path}");
            return new ContractReport(compared.Changes, path, baselineWritten: true);
        }

        var report = new ContractReport(compared.Changes, path);
        foreach (var change in report.Changes.Where(c => c.Severity != ChangeSeverity.Breaking))
        {
            options.Output?.Invoke($"warning: [{change.Severity}] {change.Path}: {change.Message}");
        }

        if (report.HasBreakingChanges && options.ThrowOnBreakingChanges)
        {
            throw new ContractViolationException(report);
        }

        return report;
    }

    /// <summary>
    /// Sends valid and slightly invalid arguments to a tool and checks that every response is
    /// a structured result or error, never a crash, hang or malformed message.
    /// </summary>
    /// <param name="toolName">The tool to fuzz.</param>
    /// <param name="iterations">Number of calls.</param>
    /// <param name="options">Fuzz options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The report.</returns>
    public Task<FuzzReport> FuzzToolAsync(
        string toolName, int iterations = 50, FuzzOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(toolName);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(iterations);
        return ToolFuzzRunner.RunAsync(this, toolName, iterations, options ?? new FuzzOptions(), cancellationToken);
    }

    /// <summary>Runs the protocol conformance checklist.</summary>
    /// <param name="options">Checklist options.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The report.</returns>
    public Task<ConformanceReport> RunConformanceAsync(ConformanceOptions? options = null, CancellationToken cancellationToken = default)
        => ConformanceChecklist.RunAsync(this, options ?? new ConformanceOptions(), cancellationToken);

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            await _shutdown().ConfigureAwait(false);
        }
    }

    private async Task<BatchResponse> SendBatchCoreAsync(
        IReadOnlyList<(string Method, JsonNode? Parameters)> requests, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            return await Session.BatchRequestAsync(requests, timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (McpTransportClosedException ex)
        {
            throw await DescribeClosureAsync(ex).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Adds the child process's exit code and stderr tail to a transport failure. Waits briefly for the
    /// process to finish exiting, because the pipe can close a moment before the exit code is available.
    /// </summary>
    private async Task<McpTransportClosedException> DescribeClosureAsync(McpTransportClosedException closed)
    {
        var exitCode = await _observeExit(ExitObservationTimeout).ConfigureAwait(false);
        var tail = StandardError;
        if (exitCode is null && tail.Length == 0)
        {
            return closed;
        }

        var status = exitCode is null ? "the process had not exited yet" : $"exit code {exitCode}";
        var message = $"The server closed the connection during a request ({status}).";
        if (tail.Length > 0)
        {
            message += $"\nStderr tail:\n{tail}";
        }

        return new McpTransportClosedException(message, closed);
    }

    private static async Task<bool> WaitAsync(Task task, TimeSpan timeout)
    {
        try
        {
            await task.WaitAsync(timeout).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    private async Task<McpServerUnderTest> InitializeOrDisposeAsync(CancellationToken cancellationToken)
    {
        if (!Options.Initialize)
        {
            return this;
        }

        try
        {
            await InitializeAsync(cancellationToken).ConfigureAwait(false);
            return this;
        }
        catch (McpProtocolException ex)
        {
            // Dispose first: the stderr, fault and exit code are only complete once the server has stopped.
            await DisposeAsync().ConfigureAwait(false);
            var details = DescribeStartFailure();
            if (details is null)
            {
                throw;
            }

            throw WithDiagnostics(ex, details);
        }
        catch
        {
            await DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Lists what the server left behind (stderr, in-process fault, exit code), or <c>null</c> when there is none.</summary>
    private string? DescribeStartFailure()
    {
        var builder = new StringBuilder();
        var stderr = StandardError;
        if (stderr.Length > 0)
        {
            var tail = stderr.Length > MaxStderrInMessage ? stderr[^MaxStderrInMessage..] : stderr;
            builder.Append("\nServer stderr (last lines):\n").Append(tail.TrimEnd('\n'));
        }

        if (ServerFault is { } fault)
        {
            builder.Append("\nServer fault: ").Append(fault.GetType().Name).Append(": ").Append(fault.Message);
        }

        if (ExitCode is { } exitCode)
        {
            builder.Append("\nExit code: ").Append(exitCode);
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    private static McpProtocolException WithDiagnostics(McpProtocolException original, string details)
    {
        var message = original.Message + details;
        return original switch
        {
            McpTransportClosedException => new McpTransportClosedException(message, original),
            McpRequestTimeoutException => new McpRequestTimeoutException(message, original),
            _ => new McpProtocolException(message, original),
        };
    }

    private async Task<IReadOnlyList<JsonObject>> ListAllAsync(string capability, string method, CancellationToken cancellationToken)
    {
        var items = new List<JsonObject>();
        if (InitializeResult is not null && Capabilities[capability] is null)
        {
            return items;
        }

        string? cursor = null;
        var pages = 0;
        var seenCursors = new HashSet<string>(StringComparer.Ordinal);
        do
        {
            var parameters = cursor is null ? null : new JsonObject { ["cursor"] = cursor };
            var response = await SendRequestAsync(method, parameters, null, cancellationToken).ConfigureAwait(false);
            var result = response.EnsureSuccess(method);
            if (result[capability] is not JsonArray page)
            {
                throw new McpProtocolException($"{method} result has no '{capability}' array.");
            }

            items.AddRange(page.OfType<JsonObject>().Select(i => (JsonObject)i.DeepClone()));
            pages++;

            var nextCursor = result["nextCursor"];
            if (nextCursor is null)
            {
                cursor = null;
            }
            else if (nextCursor is JsonValue value && value.GetValueKind() == JsonValueKind.String)
            {
                cursor = value.GetValue<string>();
            }
            else
            {
                throw new McpProtocolException($"{method} returned a nextCursor that is not a string: {Json.Text(nextCursor)}.");
            }

            if (cursor is not null && !seenCursors.Add(cursor))
            {
                throw new McpProtocolException($"{method} returned the cursor '{cursor}' twice; pagination would loop forever.");
            }

            if (cursor is not null && Options.MaxListPages > 0 && pages >= Options.MaxListPages)
            {
                throw new McpProtocolException($"{method} returned more than {Options.MaxListPages} pages; pagination does not terminate.");
            }
        }
        while (cursor is not null);

        return items;
    }
}
