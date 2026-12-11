using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public sealed class FuzzHangAbortTests
{
    private const string InitializeResultJson =
        """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"raw","version":"1"}}""";

    private const string ToolsListResultJson =
        """{"tools":[{"name":"stuck","inputSchema":{"type":"object"}}]}""";

    [Fact]
    public async Task Fuzz_ServerNeverAnswers_StopsAfterThreeHangs()
    {
        await using var s = await McpServerUnderTest.StartAsync(RawServer(_ => null));
        var stopwatch = Stopwatch.StartNew();

        var report = await s.FuzzToolAsync(
            "stuck", 10, new FuzzOptions { CallTimeout = TimeSpan.FromMilliseconds(100), ThrowOnFailure = false });

        stopwatch.Stop();
        Assert.Equal(3, report.Results.Count);
        Assert.All(report.Results, r => Assert.Equal(FuzzOutcome.Hang, r.Outcome));
        Assert.NotNull(report.StoppedEarly);
        Assert.Contains("3 consecutive hangs", report.StoppedEarly, StringComparison.Ordinal);
        Assert.Contains("7 case(s) not run", report.StoppedEarly, StringComparison.Ordinal);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Fuzzing took {stopwatch.Elapsed}.");
        Assert.Contains("stopped early", report.Format(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Fuzz_LimitDisabled_RunsEveryCase()
    {
        await using var s = await McpServerUnderTest.StartAsync(RawServer(_ => null));

        var report = await s.FuzzToolAsync(
            "stuck", 4, new FuzzOptions { CallTimeout = TimeSpan.FromMilliseconds(100), MaxConsecutiveHangs = 0, ThrowOnFailure = false });

        Assert.Equal(4, report.Results.Count);
        Assert.All(report.Results, r => Assert.Equal(FuzzOutcome.Hang, r.Outcome));
        Assert.Null(report.StoppedEarly);
    }

    [Fact]
    public async Task Fuzz_IntermittentHangs_DoNotAbort()
    {
        var calls = 0;
        await using var s = await McpServerUnderTest.StartAsync(RawServer(_ =>
        {
            calls++;
            return calls % 3 == 0 ? new JsonObject { ["content"] = new JsonArray() } : null;
        }));

        var report = await s.FuzzToolAsync(
            "stuck", 6, new FuzzOptions { CallTimeout = TimeSpan.FromMilliseconds(100), ThrowOnFailure = false });

        Assert.Equal(6, report.Results.Count);
        Assert.Null(report.StoppedEarly);
    }

    [Fact]
    public async Task Fuzz_HealthyServer_StoppedEarlyIsNull()
    {
        await using var s = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync);

        var report = await s.FuzzToolAsync("search", 20, new FuzzOptions { Seed = 11 });

        Assert.Equal(20, report.Results.Count);
        Assert.Null(report.StoppedEarly);
        Assert.DoesNotContain("stopped early", report.Format(), StringComparison.Ordinal);
    }

    /// <summary>
    /// Builds a raw in-process server that answers <c>initialize</c> and <c>tools/list</c>. Each <c>tools/call</c>
    /// is passed to <paramref name="answerCall"/> with its 1-based number; returning null leaves the call unanswered.
    /// </summary>
    private static Func<Stream, Stream, CancellationToken, Task> RawServer(Func<int, JsonObject?> answerCall)
    {
        return async (input, output, cancellationToken) =>
        {
            using var reader = new StreamReader(input, new UTF8Encoding(false));
            var calls = 0;
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                if (JsonNode.Parse(line) is not JsonObject message || message["id"] is not { } id)
                {
                    continue;
                }

                var method = message["method"]?.GetValue<string>();
                JsonNode? result;
                switch (method)
                {
                    case "initialize":
                        result = JsonNode.Parse(InitializeResultJson);
                        break;
                    case "tools/list":
                        result = JsonNode.Parse(ToolsListResultJson);
                        break;
                    case "tools/call":
                        calls++;
                        result = answerCall(calls);
                        break;
                    default:
                        throw new InvalidOperationException($"Unexpected method '{method}'.");
                }

                if (result is null)
                {
                    continue;
                }

                var response = new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = id.DeepClone(),
                    ["result"] = result,
                };
                await output.WriteAsync(Encoding.UTF8.GetBytes(response.ToJsonString() + "\n"), cancellationToken);
                await output.FlushAsync(cancellationToken);
            }
        };
    }
}
