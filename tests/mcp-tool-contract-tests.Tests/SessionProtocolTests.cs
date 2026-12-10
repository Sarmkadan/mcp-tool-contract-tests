using System.Text;
using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

/// <summary>Id matching, duplicate ids and JSON-RPC batches, driven by raw in-process servers.</summary>
public sealed class SessionProtocolTests
{
    private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(500);

    [Theory]
    [InlineData("number")]
    [InlineData("string")]
    public async Task ResponseWithChangedId_IsRecordedAgainstItsRequest(string form)
    {
        await using var s = await RawServer.StartAsync(line => EchoIdAs(line, form), new McpServerOptions { RequestTimeout = ShortTimeout });

        var response = await s.SendRequestAsync("ping");

        Assert.NotNull(response.Problem);
        var violation = Assert.Single(s.ProtocolViolations);
        Assert.Contains("'ping'", violation, StringComparison.Ordinal);
        Assert.Contains("(request id 2)", violation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RawRequestWithIdAlreadyWaiting_IsRejected_AndTheFirstStillTimesOut()
    {
        await using var s = await RawServer.StartAsync(_ => [], new McpServerOptions { RequestTimeout = ShortTimeout });
        const string line = "{\"jsonrpc\":\"2.0\",\"id\":\"dup\",\"method\":\"ping\"}";

        var first = s.SendRawAsync(line, "\"dup\"", TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAsync<InvalidOperationException>(() => s.SendRawAsync(line, "\"dup\"", TimeSpan.FromMilliseconds(300)));
        await Assert.ThrowsAsync<McpRequestTimeoutException>(() => first);
    }

    [Fact]
    public async Task SendBatchAsync_ServerAnswersWithOneArray_ReportsBatchReply()
    {
        await using var s = await RawServer.StartAsync(line => ReplyTo(line, "array"), new McpServerOptions { RequestTimeout = ShortTimeout });

        var batch = await s.SendBatchAsync([("ping", (JsonNode?)null), ("ping", null)]);

        Assert.True(batch.AnsweredAsBatch);
        Assert.Equal(2, batch.Responses.Count);
        Assert.All(batch.Responses, r => Assert.True(r.IsSuccess));
        Assert.Empty(s.ProtocolViolations);
    }

    [Fact]
    public async Task SendBatchAsync_ServerAnswersWithSeparateLines_ReportsNotBatched()
    {
        await using var s = await RawServer.StartAsync(line => ReplyTo(line, "lines"), new McpServerOptions { RequestTimeout = ShortTimeout });

        var batch = await s.SendBatchAsync([("ping", (JsonNode?)null), ("ping", null)]);

        Assert.False(batch.AnsweredAsBatch);
        Assert.All(batch.Responses, r => Assert.True(r.IsSuccess));
    }

    [Fact]
    public async Task SendBatchAsync_FakeServer_ReturnsResponsesInRequestOrder()
    {
        await using var s = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync);

        var batch = await s.SendBatchAsync([("ping", (JsonNode?)null), ("mcp-contract/does-not-exist", null)]);

        Assert.True(batch.AnsweredAsBatch);
        Assert.True(batch.Responses[0].IsSuccess);
        Assert.Equal(JsonRpcErrorCodes.MethodNotFound, batch.Responses[1].Error!.Code);
    }

    [Fact]
    public async Task SendBatchAsync_NoReply_TimesOut()
    {
        await using var s = await RawServer.StartAsync(_ => [], new McpServerOptions { RequestTimeout = ShortTimeout });

        await Assert.ThrowsAsync<McpRequestTimeoutException>(() => s.SendBatchAsync([("ping", (JsonNode?)null)]));
    }

    [Fact]
    public async Task SendBatchAsync_EmptyBatch_Throws()
    {
        await using var s = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync);

        await Assert.ThrowsAsync<ArgumentException>(() => s.SendBatchAsync([]));
    }

    [Theory]
    [InlineData("array", ConformanceStatus.Passed)]
    [InlineData("lines", ConformanceStatus.Warning)]
    [InlineData("ignored", ConformanceStatus.Warning)]
    public async Task ConformanceBatchCheck_WarnsUnlessTheBatchIsAnsweredWithOneArray(string mode, ConformanceStatus expected)
    {
        await using var s = await RawServer.StartAsync(line => ReplyTo(line, mode), new McpServerOptions { RequestTimeout = ShortTimeout });

        var report = await s.RunConformanceAsync(new ConformanceOptions { Timeout = ShortTimeout });

        Assert.Equal(expected, report["jsonrpc.batch"].Status);
    }

    /// <summary>Answers a request whose id is echoed with a changed form: <c>2</c> becomes <c>2.0</c>, or <c>"2"</c>.</summary>
    private static List<string> EchoIdAs(string line, string form)
    {
        if (Parse(line)?["id"] is not { } requestId)
        {
            return [];
        }

        var id = requestId.ToJsonString();
        var echoed = form == "number" ? id + ".0" : $"\"{id}\"";
        return [$"{{\"jsonrpc\":\"2.0\",\"id\":{echoed},\"result\":{{}}}}"];
    }

    /// <summary>
    /// Answers every request with an empty result. A batch gets one array reply, one line per request, or no reply,
    /// depending on <paramref name="batchMode"/>.
    /// </summary>
    private static List<string> ReplyTo(string line, string batchMode)
    {
        var node = Parse(line);
        if (node is JsonArray batch)
        {
            var replies = batch.OfType<JsonObject>().Where(r => r["id"] is not null).Select(r => Result(r["id"])).ToList();
            if (batchMode == "lines")
            {
                return replies;
            }

            if (batchMode == "array" && replies.Count > 0)
            {
                return [$"[{string.Join(",", replies)}]"];
            }

            return [];
        }

        return node is JsonObject request && request["id"] is not null ? [Result(request["id"])] : [];
    }

    private static string Result(JsonNode? id) => new JsonObject
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = new JsonObject(),
    }.ToJsonString();

    private static JsonNode? Parse(string line)
    {
        try
        {
            return JsonNode.Parse(line);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>An in-process server that answers <c>initialize</c> itself and passes every other input line to a delegate.</summary>
    private static class RawServer
    {
        public static Task<McpServerUnderTest> StartAsync(Func<string, List<string>> respond, McpServerOptions? options = null)
            => McpServerUnderTest.StartAsync(async (input, output, ct) =>
            {
                using var reader = new StreamReader(input, new UTF8Encoding(false));
                while (await reader.ReadLineAsync(ct) is { } line)
                {
                    List<string> replies = Parse(line) is JsonObject { } request && Json.GetString(request, "method") == "initialize"
                        ? [Initialized(request)]
                        : respond(line);
                    foreach (var reply in replies)
                    {
                        await output.WriteAsync(Encoding.UTF8.GetBytes(reply + "\n"), ct);
                        await output.FlushAsync(ct);
                    }
                }
            }, options);

        private static string Initialized(JsonObject request) => new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = request["id"]?.DeepClone(),
            ["result"] = new JsonObject
            {
                ["protocolVersion"] = request["params"]?["protocolVersion"]?.DeepClone(),
                ["capabilities"] = new JsonObject(),
                ["serverInfo"] = new JsonObject { ["name"] = "raw-server", ["version"] = "1.0.0" },
            },
        }.ToJsonString();
    }
}
