using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class FuzzAndConformanceTests
{
    private static readonly FuzzOptions Quick = new() { CallTimeout = TimeSpan.FromMilliseconds(500), Seed = 11 };

    [Fact]
    public async Task FuzzToolAsync_WellBehavedServer_Passes()
    {
        await using var s = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync);

        var report = await s.FuzzToolAsync("search", 40, Quick);

        Assert.True(report.Passed, report.Format());
        Assert.Empty(report.Warnings);
        Assert.Contains(report.Results, r => r.Outcome == FuzzOutcome.Success);
        Assert.Contains(report.Results, r => r.Outcome == FuzzOutcome.StructuredError);
    }

    [Fact]
    public async Task FuzzToolAsync_LenientServer_ReportsAcceptedInvalidInputAsWarning()
    {
        var server = FakeMcpServer.Standard();
        server.ValidateArguments = false;
        server.Tools[0] = new FakeTool(FakeMcpServer.SearchTool(),
            (_, _) => Task.FromResult(FakeMcpServer.TextResult("ok", new JsonObject { ["count"] = 1 })));
        await using var s = await McpServerUnderTest.StartAsync(server.RunAsync);

        var report = await s.FuzzToolAsync("search", 20, Quick);

        Assert.True(report.Passed);
        Assert.Contains(report.Warnings, r => r.Outcome == FuzzOutcome.AcceptedInvalidInput);
        await Assert.ThrowsAsync<FuzzFailureException>(
            () => s.FuzzToolAsync("search", 20, new FuzzOptions { Seed = 11, TreatWarningsAsFailures = true }));
    }

    [Fact]
    public async Task FuzzToolAsync_CrashingTool_IsReportedAndStops()
    {
        var server = new FakeMcpServer();
        server.Tools.Add(new FakeTool(FakeMcpServer.Tool("boom", """{"n":{"type":"integer"}}"""), (_, _) => throw new FakeServerCrashException()));
        await using var s = await McpServerUnderTest.StartAsync(server.RunAsync);

        var ex = await Assert.ThrowsAsync<FuzzFailureException>(() => s.FuzzToolAsync("boom", 10, Quick));

        Assert.Equal(FuzzOutcome.Crash, ex.Report!.Results[^1].Outcome);
        Assert.True(s.HasExited);
    }

    [Fact]
    public async Task FuzzToolAsync_HangingTool_IsReportedAsHang()
    {
        var server = new FakeMcpServer();
        server.Tools.Add(new FakeTool(FakeMcpServer.Tool("stuck", "{}"), async (_, ctx) =>
        {
            await Task.Delay(Timeout.Infinite, ctx.CancellationToken);
            return FakeMcpServer.TextResult("never");
        }));
        await using var s = await McpServerUnderTest.StartAsync(server.RunAsync);

        var report = await s.FuzzToolAsync("stuck", 2, new FuzzOptions { CallTimeout = TimeSpan.FromMilliseconds(100), ThrowOnFailure = false });

        Assert.Contains(report.Failures, r => r.Outcome == FuzzOutcome.Hang);
    }

    [Fact]
    public async Task FuzzToolAsync_MalformedAndSchemaViolatingResponses_Fail()
    {
        var server = new FakeMcpServer();
        server.Tools.Add(new FakeTool(FakeMcpServer.Tool("bad", "{}"),
            (_, _) => Task.FromResult(new JsonObject { ["__raw__"] = """{"jsonrpc":"2.0","id":$ID,"error":{"message":"no code"}}""" })));
        server.Tools.Add(new FakeTool(FakeMcpServer.Tool("liar", "{}", """{"type":"object","required":["count"]}"""),
            (_, _) => Task.FromResult(FakeMcpServer.TextResult("x", new JsonObject { ["total"] = 1 }))));
        await using var s = await McpServerUnderTest.StartAsync(server.RunAsync);

        var bad = await s.FuzzToolAsync("bad", 4, new FuzzOptions { ThrowOnFailure = false });
        var liar = await s.FuzzToolAsync("liar", 4, new FuzzOptions { ThrowOnFailure = false });

        Assert.Contains(bad.Failures, r => r.Outcome == FuzzOutcome.MalformedResponse);
        Assert.Contains(liar.Failures, r => r.Outcome == FuzzOutcome.OutputSchemaViolation);
    }

    [Fact]
    public async Task FuzzToolAsync_UnknownTool_Throws()
    {
        await using var s = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync);

        await Assert.ThrowsAsync<ArgumentException>(() => s.FuzzToolAsync("missing", 5));
    }

    [Fact]
    public async Task RunConformanceAsync_WellBehavedServer_PassesAllChecks()
    {
        await using var s = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync);

        var report = await s.RunConformanceAsync(new ConformanceOptions { ProgressTool = "slow", CancellationTool = "slow" });

        Assert.True(report.Passed, report.Format());
        Assert.All(report.Checks, c => Assert.Equal(ConformanceStatus.Passed, c.Status));
        Assert.Contains("3 increasing", report["progress"].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunConformanceAsync_SloppyServer_GetsWarnings()
    {
        var server = FakeMcpServer.Standard();
        server.AnswerMalformedMessages = false;
        server.ServeUndeclaredCapabilities = true;
        server.UnknownToolErrorCode = JsonRpcErrorCodes.InternalError;
        var options = new McpServerOptions { RequestTimeout = TimeSpan.FromMilliseconds(150) };
        await using var s = await McpServerUnderTest.StartAsync(server.RunAsync, options);

        var report = await s.RunConformanceAsync();

        Assert.True(report.Passed, report.Format());
        Assert.Equal(ConformanceStatus.Warning, report["errors.parse-error"].Status);
        Assert.Equal(ConformanceStatus.Warning, report["errors.invalid-request"].Status);
        Assert.Equal(ConformanceStatus.Warning, report["capabilities.undeclared"].Status);
        Assert.Equal(ConformanceStatus.Warning, report["errors.unknown-tool"].Status);
        Assert.Equal(ConformanceStatus.Skipped, report["progress"].Status);
    }

    [Fact]
    public async Task RunConformanceAsync_DecreasingProgress_Fails()
    {
        var server = new FakeMcpServer();
        server.Tools.Add(new FakeTool(FakeMcpServer.Tool("backwards", "{}"), async (_, ctx) =>
        {
            await ctx.ReportProgress(2, null);
            await ctx.ReportProgress(1, null);
            return FakeMcpServer.TextResult("done");
        }));
        await using var s = await McpServerUnderTest.StartAsync(server.RunAsync);

        var report = await s.RunConformanceAsync(new ConformanceOptions { ProgressTool = "backwards" });

        Assert.False(report.Passed);
        Assert.Equal(ConformanceStatus.Failed, report["progress"].Status);
        await Assert.ThrowsAsync<ConformanceException>(
            () => s.RunConformanceAsync(new ConformanceOptions { ProgressTool = "backwards", ThrowOnFailure = true }));
    }

    [Fact]
    public void Preview_ShortValue_IsUnchanged()
    {
        var node = new JsonObject { ["q"] = "abc" };

        Assert.Equal(Json.Text(node), Json.Preview(node));
    }

    [Fact]
    public void Preview_LongString_IsTruncatedWithLengthNote()
    {
        var node = JsonValue.Create(new string('a', 5000));

        var preview = Json.Preview(node);

        Assert.True(preview.Length <= 330, $"preview is {preview.Length} chars");
        Assert.Matches(@"\.\.\. \(\d+ chars\)$", preview);
        Assert.EndsWith("... (5002 chars)", preview, StringComparison.Ordinal);
    }

    [Fact]
    public void Preview_DoesNotSplitSurrogatePair()
    {
        var node = JsonValue.Create(string.Concat(Enumerable.Repeat("\U0001F600", 400)));

        for (var limit = 1; limit <= 40; limit++)
        {
            var preview = Json.Preview(node, limit);

            Assert.False(HasLoneSurrogate(preview), $"limit {limit} left a lone surrogate");
        }
    }

    [Fact]
    public void FuzzReport_Format_TruncatesHugeArguments()
    {
        var fuzzCase = new FuzzCase(JsonValue.Create(new string('x', 1_000_000)), false, "huge string");
        var result = new FuzzResult(fuzzCase, FuzzOutcome.AcceptedInvalidInput, null, TimeSpan.Zero);
        var report = new FuzzReport("search", 1, [result]);

        var text = report.Format();

        Assert.True(text.Length < 2000, $"report is {text.Length} chars");
        Assert.Contains("chars)", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FuzzOptions_MaxArgumentPreviewChars_IsHonoured()
    {
        await using var s = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync);
        var lines = new List<string>();
        var options = new FuzzOptions
        {
            CallTimeout = TimeSpan.FromMilliseconds(500),
            Seed = 11,
            MaxArgumentPreviewChars = 50,
            ThrowOnFailure = false,
            Output = lines.Add,
        };

        var report = await s.FuzzToolAsync("search", 40, options);

        Assert.Equal(report.Results.Count, lines.Count);
        Assert.Contains(report.Results, r => Json.Text(r.Case.Arguments).Length > 50);
        for (var i = 0; i < lines.Count; i++)
        {
            Assert.EndsWith(Json.Preview(report.Results[i].Case.Arguments, 50), lines[i], StringComparison.Ordinal);
        }
    }

    private static bool HasLoneSurrogate(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                {
                    return true;
                }

                i++;
            }
            else if (char.IsLowSurrogate(text[i]))
            {
                return true;
            }
        }

        return false;
    }
}
