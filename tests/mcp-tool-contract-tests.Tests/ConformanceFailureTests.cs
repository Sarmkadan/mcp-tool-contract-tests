using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class ConformanceFailureTests
{
    private const string ReportLinePattern = @"^  \[(PASSED|WARNING|FAILED|SKIPPED)\] [a-z.\-]+: .+$";

    [Fact]
    public async Task ToolWithNonObjectInputSchema_FailsToolsCheck()
    {
        var server = FakeMcpServer.Standard();
        server.Tools.Add(RawSchemaTool());
        await using var s = await McpServerUnderTest.StartAsync(server.RunAsync);

        var report = await s.RunConformanceAsync();

        Assert.False(report.Passed);
        Assert.Equal(ConformanceStatus.Failed, report["capabilities.tools"].Status);
        Assert.Contains("tool 'raw' has no inputSchema of type object", report["capabilities.tools"].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProgressExceedingTotal_Fails()
    {
        var server = new FakeMcpServer();
        server.Tools.Add(new FakeTool(FakeMcpServer.Tool("overrun", "{}"), async (_, ctx) =>
        {
            await ctx.ReportProgress(5, 3);
            return FakeMcpServer.TextResult("done");
        }));
        await using var s = await McpServerUnderTest.StartAsync(server.RunAsync);

        var report = await s.RunConformanceAsync(new ConformanceOptions { ProgressTool = "overrun" });

        Assert.Equal(ConformanceStatus.Failed, report["progress"].Status);
        Assert.Contains("exceeds total", report["progress"].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProgressToolWithoutNotifications_Warns()
    {
        await using var s = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync);

        var report = await s.RunConformanceAsync(new ConformanceOptions
        {
            ProgressTool = "search",
            ProgressArguments = new JsonObject { ["query"] = "x" },
        });

        Assert.Equal(ConformanceStatus.Warning, report["progress"].Status);
        Assert.Contains("no progress notifications", report["progress"].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ProgressToolThatErrors_Fails()
    {
        await using var s = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync);

        var report = await s.RunConformanceAsync(new ConformanceOptions { ProgressTool = "does-not-exist" });

        Assert.Equal(ConformanceStatus.Failed, report["progress"].Status);
        Assert.StartsWith("progress tool call failed", report["progress"].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServerCrashDuringCancellationTool_FailsRemainingChecks()
    {
        var server = FakeMcpServer.Standard();
        server.Tools.Add(new FakeTool(FakeMcpServer.Tool("crash", "{}"), (_, _) => throw new FakeServerCrashException()));
        await using var s = await McpServerUnderTest.StartAsync(server.RunAsync);

        var report = await s.RunConformanceAsync(new ConformanceOptions { CancellationTool = "crash" });

        Assert.False(report.Passed);
        Assert.Equal(ConformanceStatus.Failed, report["alive"].Status);
        Assert.Equal("the server closed the connection", report["alive"].Detail);
    }

    [Fact]
    public async Task ThrowOnFailure_ThrowsWithReport()
    {
        var server = FakeMcpServer.Standard();
        server.Tools.Add(RawSchemaTool());
        await using var s = await McpServerUnderTest.StartAsync(server.RunAsync);

        var ex = await Assert.ThrowsAsync<ConformanceException>(
            () => s.RunConformanceAsync(new ConformanceOptions { ThrowOnFailure = true }));

        Assert.NotNull(ex.Report);
        Assert.Contains("[FAILED] capabilities.tools", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UninitializedServer_ReportsSingleInitializeFailure()
    {
        await using var s = await McpServerUnderTest.StartAsync(
            FakeMcpServer.Standard().RunAsync, new McpServerOptions { Initialize = false });

        var report = await s.RunConformanceAsync();

        Assert.Equal(ConformanceStatus.Failed, report["initialize"].Status);
        Assert.Contains("the server was not initialized", report["initialize"].Detail, StringComparison.Ordinal);
        Assert.DoesNotContain(report.Checks, c => c.Id.StartsWith("initialize.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ServerAnsweringOtherProtocolVersion_Warns()
    {
        var options = new McpServerOptions { ProtocolVersion = "2024-11-05", RequestTimeout = TimeSpan.FromMilliseconds(100) };
        await using var s = await McpServerUnderTest.StartAsync(AnswerWithProtocolVersion2025, options);

        var report = await s.RunConformanceAsync();

        Assert.Equal(ConformanceStatus.Warning, report["initialize.protocol-version"].Status);
        Assert.Contains("answered 2025-06-18", report["initialize.protocol-version"].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Format_PrintsOneLinePerCheckWithUpperCaseStatus()
    {
        var sloppy = FakeMcpServer.Standard();
        sloppy.AnswerMalformedMessages = false;
        sloppy.ServeUndeclaredCapabilities = true;
        sloppy.UnknownToolErrorCode = JsonRpcErrorCodes.InternalError;
        await using var warned = await McpServerUnderTest.StartAsync(sloppy.RunAsync,
            new McpServerOptions { RequestTimeout = TimeSpan.FromMilliseconds(150) });
        var warnedReport = await warned.RunConformanceAsync();

        var failing = FakeMcpServer.Standard();
        failing.Tools.Add(RawSchemaTool());
        await using var failed = await McpServerUnderTest.StartAsync(failing.RunAsync);
        var failedReport = await failed.RunConformanceAsync();

        var lines = (warnedReport.Format() + failedReport.Format()).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal(warnedReport.Checks.Count + failedReport.Checks.Count, lines.Length);
        foreach (var line in lines)
        {
            Assert.Matches(ReportLinePattern, line);
        }
    }

    [Fact]
    public void Indexer_UnknownId_Throws()
    {
        var report = new ConformanceReport([new ConformanceCheck("ping", ConformanceStatus.Passed, "ok")]);

        Assert.Throws<InvalidOperationException>(() => report["missing"]);
    }

    [Fact]
    public async Task Timeout_OptionOverridesRequestTimeout()
    {
        var server = FakeMcpServer.Standard();
        server.AnswerMalformedMessages = false;
        server.ServeUndeclaredCapabilities = true;
        server.UnknownToolErrorCode = JsonRpcErrorCodes.InternalError;
        await using var s = await McpServerUnderTest.StartAsync(server.RunAsync);
        var clock = Stopwatch.StartNew();

        var report = await s.RunConformanceAsync(new ConformanceOptions { Timeout = TimeSpan.FromMilliseconds(100) });

        clock.Stop();
        Assert.NotEmpty(report.Checks);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(3), $"conformance run took {clock.Elapsed.TotalSeconds:F1} s");
    }

    private static FakeTool RawSchemaTool() => new(
        new JsonObject { ["name"] = "raw", ["inputSchema"] = new JsonObject { ["type"] = "string" } },
        (_, _) => Task.FromResult(FakeMcpServer.TextResult("raw")));

    /// <summary>Answers initialize with protocol 2025-06-18 whatever the client asked for; every other request gets an empty result.</summary>
    private static async Task AnswerWithProtocolVersion2025(Stream input, Stream output, CancellationToken ct)
    {
        using var reader = new StreamReader(input, new UTF8Encoding(false));
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (TryParseObject(line) is not { } request || request["id"] is not { } id)
            {
                continue;
            }

            var result = Json.GetString(request, "method") == "initialize"
                ? new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["capabilities"] = new JsonObject(),
                    ["serverInfo"] = new JsonObject { ["name"] = "other-version-server" },
                }
                : new JsonObject();
            var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
            await output.WriteAsync(Encoding.UTF8.GetBytes(reply.ToJsonString() + "\n"), ct);
            await output.FlushAsync(ct);
        }
    }

    private static JsonObject? TryParseObject(string line)
    {
        try
        {
            return JsonNode.Parse(line) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
