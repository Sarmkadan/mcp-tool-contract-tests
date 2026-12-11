using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace McpToolContractTests;

/// <summary>Outcome of a single conformance check.</summary>
public enum ConformanceStatus
{
    /// <summary>The server behaved as the specification requires.</summary>
    Passed,

    /// <summary>The server deviates from a SHOULD-level recommendation.</summary>
    Warning,

    /// <summary>The server violates a MUST-level requirement, crashed or hung.</summary>
    Failed,

    /// <summary>The check could not run, usually because it needs configuration.</summary>
    Skipped,
}

/// <summary>Result of one conformance check.</summary>
/// <param name="Id">Stable identifier, for example <c>errors.method-not-found</c>.</param>
/// <param name="Status">The outcome.</param>
/// <param name="Detail">Explanation.</param>
public sealed record ConformanceCheck(string Id, ConformanceStatus Status, string Detail);

/// <summary>Options for <see cref="McpServerUnderTest.RunConformanceAsync"/>.</summary>
public sealed class ConformanceOptions
{
    /// <summary>Gets or sets a tool that emits progress notifications when called with a progress token.</summary>
    public string? ProgressTool { get; set; }

    /// <summary>Gets or sets the arguments used to call <see cref="ProgressTool"/>.</summary>
    public JsonObject? ProgressArguments { get; set; }

    /// <summary>Gets or sets a tool to start and then cancel. Defaults to cancelling a <c>ping</c> request.</summary>
    public string? CancellationTool { get; set; }

    /// <summary>Gets or sets the arguments used to call <see cref="CancellationTool"/>.</summary>
    public JsonObject? CancellationArguments { get; set; }

    /// <summary>Gets or sets the per-request timeout. Defaults to the server options' request timeout.</summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary>Gets or sets a value indicating whether a failed check raises <see cref="ConformanceException"/>.</summary>
    public bool ThrowOnFailure { get; set; }
}

/// <summary>Results of a conformance run.</summary>
/// <param name="Checks">The individual checks in execution order.</param>
public sealed record ConformanceReport(IReadOnlyList<ConformanceCheck> Checks)
{
    /// <summary>Gets a value indicating whether no check failed.</summary>
    public bool Passed => Checks.All(c => c.Status != ConformanceStatus.Failed);

    /// <summary>Gets the check with the given id.</summary>
    /// <param name="id">Check id.</param>
    /// <returns>The check.</returns>
    public ConformanceCheck this[string id] => Checks.First(c => c.Id == id);

    /// <summary>Renders the report as plain text.</summary>
    /// <returns>The formatted report.</returns>
    public string Format()
    {
        var sb = new StringBuilder();
        foreach (var check in Checks)
        {
            sb.Append("  [").Append(check.Status.ToString().ToUpperInvariant()).Append("] ")
              .Append(check.Id).Append(": ").Append(check.Detail).Append('\n');
        }

        return sb.ToString();
    }
}

/// <summary>Thrown when a conformance check fails and <see cref="ConformanceOptions.ThrowOnFailure"/> is set.</summary>
public sealed class ConformanceException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="ConformanceException"/> class.</summary>
    public ConformanceException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ConformanceException"/> class.</summary>
    /// <param name="message">The error message.</param>
    public ConformanceException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ConformanceException"/> class.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The cause.</param>
    public ConformanceException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="ConformanceException"/> class.</summary>
    /// <param name="report">The failing report.</param>
    public ConformanceException(ConformanceReport report)
        : base("MCP protocol conformance failed:\n" + report?.Format())
    {
        Report = report;
    }

    /// <summary>Gets the failing report.</summary>
    public ConformanceReport? Report { get; }
}

/// <summary>
/// Protocol checklist: initialize handshake, capability negotiation, ping, JSON-RPC error codes,
/// cancellation and progress notifications.
/// </summary>
internal static class ConformanceChecklist
{
    public static async Task<ConformanceReport> RunAsync(
        McpServerUnderTest server, ConformanceOptions options, CancellationToken cancellationToken)
    {
        var timeout = options.Timeout ?? server.Options.RequestTimeout;
        var checks = new List<ConformanceCheck>();

        async Task Run(string id, Func<Task<ConformanceCheck>> check)
        {
            try
            {
                checks.Add(await check().ConfigureAwait(false));
            }
            catch (McpTransportClosedException)
            {
                checks.Add(new ConformanceCheck(id, ConformanceStatus.Failed, "the server closed the connection"));
            }
            catch (McpRequestTimeoutException ex)
            {
                checks.Add(new ConformanceCheck(id, ConformanceStatus.Failed, ex.Message));
            }
            catch (McpProtocolException ex)
            {
                checks.Add(new ConformanceCheck(id, ConformanceStatus.Failed, ex.Message));
            }
        }

        CheckInitialize(server, checks);
        await Run("capabilities.tools", () => CheckToolsAsync(server, timeout, cancellationToken)).ConfigureAwait(false);
        await Run("capabilities.undeclared", () => CheckUndeclaredAsync(server, timeout, cancellationToken)).ConfigureAwait(false);
        await Run("ping", async () =>
        {
            var response = await server.SendRequestAsync("ping", null, timeout, cancellationToken).ConfigureAwait(false);
            return response.IsSuccess && response.Result is JsonObject
                ? Pass("ping", "ping returned an empty result")
                : Fail("ping", $"ping did not return an object result ({Describe(response)})");
        }).ConfigureAwait(false);
        await Run("errors.method-not-found", () => ExpectErrorAsync(
            "errors.method-not-found", JsonRpcErrorCodes.MethodNotFound,
            () => server.SendRequestAsync("mcp-contract/does-not-exist", null, timeout, cancellationToken))).ConfigureAwait(false);
        await Run("errors.invalid-params", () => ExpectErrorAsync(
            "errors.invalid-params", JsonRpcErrorCodes.InvalidParams,
            () => server.SendRequestAsync("tools/call", new JsonObject(), timeout, cancellationToken))).ConfigureAwait(false);
        await Run("errors.unknown-tool", () => CheckUnknownToolAsync(server, timeout, cancellationToken)).ConfigureAwait(false);
        await Run("errors.parse-error", () => ExpectRawErrorAsync(
            server, "errors.parse-error", JsonRpcErrorCodes.ParseError, "{\"jsonrpc\": \"2.0\", \"method\": ", "null", timeout, cancellationToken)).ConfigureAwait(false);
        await Run("errors.invalid-request", () => ExpectRawErrorAsync(
            server, "errors.invalid-request", JsonRpcErrorCodes.InvalidRequest, "{\"jsonrpc\":\"2.0\",\"id\":\"mcp-contract-invalid\",\"method\":42}",
            "\"mcp-contract-invalid\"", timeout, cancellationToken)).ConfigureAwait(false);
        await Run("jsonrpc.batch", () => CheckBatchAsync(server, timeout, cancellationToken)).ConfigureAwait(false);
        await Run("cancellation", () => CheckCancellationAsync(server, options, timeout, cancellationToken)).ConfigureAwait(false);
        await Run("progress", () => CheckProgressAsync(server, options, timeout, cancellationToken)).ConfigureAwait(false);
        await Run("alive", async () =>
        {
            var response = await server.SendRequestAsync("ping", null, timeout, cancellationToken).ConfigureAwait(false);
            return response.IsSuccess ? Pass("alive", "server still answers after all checks") : Fail("alive", Describe(response));
        }).ConfigureAwait(false);

        var report = new ConformanceReport(checks);
        if (!report.Passed && options.ThrowOnFailure)
        {
            throw new ConformanceException(report);
        }

        return report;
    }

    private static void CheckInitialize(McpServerUnderTest server, List<ConformanceCheck> checks)
    {
        var result = server.InitializeResult;
        if (result is null)
        {
            checks.Add(Fail("initialize", "the server was not initialized"));
            return;
        }

        var version = Json.GetString(result, "protocolVersion");
        checks.Add(version is null
            ? Fail("initialize.protocol-version", "initialize result has no protocolVersion string")
            : version == server.Options.ProtocolVersion
                ? Pass("initialize.protocol-version", $"negotiated {version}")
                : new ConformanceCheck("initialize.protocol-version", ConformanceStatus.Warning,
                    $"server answered {version} to a {server.Options.ProtocolVersion} request; the client must support it or disconnect"));
        checks.Add(Json.GetString(result["serverInfo"], "name") is { } name
            ? Pass("initialize.server-info", $"serverInfo.name = {name}")
            : Fail("initialize.server-info", "initialize result has no serverInfo.name"));
        checks.Add(result["capabilities"] is JsonObject
            ? Pass("initialize.capabilities", "capabilities object present")
            : Fail("initialize.capabilities", "initialize result has no capabilities object"));
    }

    private static async Task<ConformanceCheck> CheckToolsAsync(McpServerUnderTest server, TimeSpan timeout, CancellationToken ct)
    {
        const string id = "capabilities.tools";
        if (server.Capabilities["tools"] is null)
        {
            return new ConformanceCheck(id, ConformanceStatus.Skipped, "server does not declare the tools capability");
        }

        var response = await server.SendRequestAsync("tools/list", null, timeout, ct).ConfigureAwait(false);
        if (!response.IsSuccess || response.Result?["tools"] is not JsonArray tools)
        {
            return Fail(id, $"tools/list did not return a tools array ({Describe(response)})");
        }

        var problems = new List<string>();
        foreach (var tool in tools)
        {
            var name = Json.GetString(tool, "name");
            if (name is null)
            {
                problems.Add("a tool has no name");
            }
            else if (tool?["inputSchema"] is not JsonObject schema || Json.GetString(schema, "type") != "object")
            {
                problems.Add($"tool '{name}' has no inputSchema of type object");
            }
        }

        return problems.Count == 0
            ? Pass(id, $"{tools.Count} tool(s) listed with object input schemas")
            : Fail(id, string.Join("; ", problems));
    }

    private static async Task<ConformanceCheck> CheckUndeclaredAsync(McpServerUnderTest server, TimeSpan timeout, CancellationToken ct)
    {
        const string id = "capabilities.undeclared";
        var notes = new List<string>();
        foreach (var (capability, method) in new[] { ("prompts", "prompts/list"), ("resources", "resources/list") })
        {
            if (server.Capabilities[capability] is not null)
            {
                continue;
            }

            var response = await server.SendRequestAsync(method, null, timeout, ct).ConfigureAwait(false);
            if (response.Problem is not null)
            {
                return Fail(id, $"{method}: {response.Problem}");
            }

            if (response.Error?.Code != JsonRpcErrorCodes.MethodNotFound)
            {
                notes.Add($"{method} is served although '{capability}' was not declared ({Describe(response)})");
            }
        }

        return notes.Count == 0
            ? Pass(id, "undeclared capabilities are rejected with -32601")
            : new ConformanceCheck(id, ConformanceStatus.Warning, string.Join("; ", notes));
    }

    private static async Task<ConformanceCheck> CheckUnknownToolAsync(McpServerUnderTest server, TimeSpan timeout, CancellationToken ct)
    {
        const string id = "errors.unknown-tool";
        var response = await server.CallToolAsync("mcp-contract-unknown-tool", new JsonObject(), timeout, ct).ConfigureAwait(false);
        if (response.Problem is not null)
        {
            return Fail(id, response.Problem);
        }

        if (response.Error is not null)
        {
            return response.Error.Code == JsonRpcErrorCodes.InvalidParams
                ? Pass(id, "unknown tool rejected with -32602")
                : new ConformanceCheck(id, ConformanceStatus.Warning, $"unknown tool rejected with {response.Error.Code}, expected -32602");
        }

        return Json.GetBool(response.Result, "isError")
            ? new ConformanceCheck(id, ConformanceStatus.Warning, "unknown tool reported as a tool error; the specification expects -32602")
            : Fail(id, "calling an unknown tool succeeded");
    }

    private static async Task<ConformanceCheck> ExpectErrorAsync(string id, int expectedCode, Func<Task<JsonRpcResponse>> send)
    {
        var response = await send().ConfigureAwait(false);
        if (response.Problem is not null)
        {
            return Fail(id, response.Problem);
        }

        if (response.Error is null)
        {
            return Fail(id, $"expected error {expectedCode} but the request succeeded");
        }

        return response.Error.Code == expectedCode
            ? Pass(id, $"returned {expectedCode}")
            : new ConformanceCheck(id, ConformanceStatus.Warning, $"returned {response.Error.Code}, expected {expectedCode}");
    }

    private static async Task<ConformanceCheck> ExpectRawErrorAsync(
        McpServerUnderTest server, string id, int expectedCode, string line, string expectedId, TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            var response = await server.SendRawAsync(line, expectedId, timeout, ct).ConfigureAwait(false);
            return await ExpectErrorAsync(id, expectedCode, () => Task.FromResult(response)).ConfigureAwait(false);
        }
        catch (McpRequestTimeoutException)
        {
            var ping = await server.SendRequestAsync("ping", null, timeout, ct).ConfigureAwait(false);
            return ping.IsSuccess
                ? new ConformanceCheck(id, ConformanceStatus.Warning, $"no error response; expected {expectedCode}")
                : Fail(id, "server stopped answering after the malformed message");
        }
    }

    private static async Task<ConformanceCheck> CheckBatchAsync(McpServerUnderTest server, TimeSpan timeout, CancellationToken ct)
    {
        const string id = "jsonrpc.batch";
        BatchResponse batch;
        try
        {
            batch = await server.SendBatchAsync([("ping", null), ("ping", null)], timeout, ct).ConfigureAwait(false);
        }
        catch (McpRequestTimeoutException)
        {
            return new ConformanceCheck(id, ConformanceStatus.Warning, "no response to a batch of two requests; batching is not supported or ignored");
        }

        if (!batch.AnsweredAsBatch)
        {
            return new ConformanceCheck(id, ConformanceStatus.Warning,
                "answered a batch of two requests with separate lines; JSON-RPC expects the replies in one array");
        }

        var failed = batch.Responses.Where(r => !r.IsSuccess).Select(Describe).ToList();
        return failed.Count == 0
            ? Pass(id, "answered a batch of two requests with one array")
            : new ConformanceCheck(id, ConformanceStatus.Warning, $"batch reply contained a bad response: {string.Join("; ", failed)}");
    }

    private static async Task<ConformanceCheck> CheckCancellationAsync(
        McpServerUnderTest server, ConformanceOptions options, TimeSpan timeout, CancellationToken ct)
    {
        const string id = "cancellation";
        var (method, parameters) = options.CancellationTool is null
            ? ("ping", (JsonNode?)null)
            : ("tools/call", new JsonObject
            {
                ["name"] = options.CancellationTool,
                ["arguments"] = options.CancellationArguments?.DeepClone() ?? new JsonObject(),
            });
        var (requestId, pending) = await server.Session.BeginRequestAsync(method, parameters, ct).ConfigureAwait(false);
        await server.SendNotificationAsync("notifications/cancelled", new JsonObject
        {
            ["requestId"] = requestId,
            ["reason"] = "contract test cancellation check",
        }, ct).ConfigureAwait(false);

        var ping = await server.SendRequestAsync("ping", null, timeout, ct).ConfigureAwait(false);
        server.Session.Forget(requestId.ToString(CultureInfo.InvariantCulture));
        _ = pending.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        return ping.IsSuccess
            ? Pass(id, $"server keeps working after cancelling a '{method}' request")
            : Fail(id, $"ping after cancellation failed ({Describe(ping)})");
    }

    private static async Task<ConformanceCheck> CheckProgressAsync(
        McpServerUnderTest server, ConformanceOptions options, TimeSpan timeout, CancellationToken ct)
    {
        const string id = "progress";
        if (options.ProgressTool is null)
        {
            return new ConformanceCheck(id, ConformanceStatus.Skipped, "set ConformanceOptions.ProgressTool to check progress notifications");
        }

        var token = "mcp-contract-progress-" + Guid.NewGuid().ToString("N");
        var before = server.Notifications.Count;
        var response = await server.SendRequestAsync("tools/call", new JsonObject
        {
            ["name"] = options.ProgressTool,
            ["arguments"] = options.ProgressArguments?.DeepClone() ?? new JsonObject(),
            ["_meta"] = new JsonObject { ["progressToken"] = token },
        }, timeout, ct).ConfigureAwait(false);
        if (!response.IsSuccess)
        {
            return Fail(id, $"progress tool call failed ({Describe(response)})");
        }

        var updates = server.Notifications.Skip(before)
            .Where(n => Json.GetString(n, "method") == "notifications/progress" && Json.GetString(n["params"], "progressToken") == token)
            .Select(n => n["params"]!)
            .ToList();
        if (updates.Count == 0)
        {
            return new ConformanceCheck(id, ConformanceStatus.Warning, "no progress notifications were sent for the progress token");
        }

        var last = double.NegativeInfinity;
        foreach (var update in updates)
        {
            if (!Json.TryGetNumber(update["progress"], out var progress))
            {
                return Fail(id, "a progress notification has no numeric 'progress'");
            }

            if (progress <= last)
            {
                return Fail(id, $"progress must increase, got {Json.Num(progress)} after {Json.Num(last)}");
            }

            if (Json.TryGetNumber(update["total"], out var total) && progress > total)
            {
                return Fail(id, $"progress {Json.Num(progress)} exceeds total {Json.Num(total)}");
            }

            last = progress;
        }

        return Pass(id, $"{updates.Count} increasing progress notification(s)");
    }

    private static ConformanceCheck Pass(string id, string detail) => new(id, ConformanceStatus.Passed, detail);

    private static ConformanceCheck Fail(string id, string detail) => new(id, ConformanceStatus.Failed, detail);

    private static string Describe(JsonRpcResponse response)
        => response.Problem ?? (response.Error is { } e ? $"error {e.Code}: {e.Message}" : $"result {Json.Text(response.Result)}");
}
