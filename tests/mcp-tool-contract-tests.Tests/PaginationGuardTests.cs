using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public sealed class PaginationGuardTests
{
    private const string InitializeResultJson =
        """{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"raw","version":"1"}}""";

    [Fact]
    public async Task ListTools_NumericCursor_Throws()
    {
        var server = RawServer(_ => ToolsPage(JsonValue.Create(2), "only"));

        await using var s = await McpServerUnderTest.StartAsync(server);
        var ex = await Assert.ThrowsAsync<McpProtocolException>(() => s.ListToolsAsync());

        Assert.Contains("not a string", ex.Message);
    }

    [Fact]
    public async Task ListTools_NullCursor_EndsNormally()
    {
        var server = RawServer(_ => ToolsPage(null, "only"));

        await using var s = await McpServerUnderTest.StartAsync(server);
        var tools = await s.ListToolsAsync();

        Assert.Equal(["only"], tools.Select(t => t["name"]!.GetValue<string>()));
    }

    [Fact]
    public async Task ListTools_EndlessFreshCursors_StopsAtMaxListPages()
    {
        var requests = new ConcurrentQueue<string?>();
        var server = RawServer(cursor =>
        {
            requests.Enqueue(cursor);
            var n = requests.Count;
            return ToolsPage(JsonValue.Create($"c{n}"), $"t{n}");
        });

        await using var s = await McpServerUnderTest.StartAsync(server, new McpServerOptions { MaxListPages = 5 });
        var ex = await Assert.ThrowsAsync<McpProtocolException>(() => s.ListToolsAsync());

        Assert.Contains("more than 5 pages", ex.Message);
        Assert.Equal(5, requests.Count);
    }

    [Fact]
    public async Task ListTools_LimitDisabled_FollowsAllPages()
    {
        var requests = new ConcurrentQueue<string?>();
        var server = RawServer(cursor =>
        {
            requests.Enqueue(cursor);
            var n = requests.Count;
            return ToolsPage(n < 8 ? JsonValue.Create($"c{n}") : null, $"t{n}");
        });

        await using var s = await McpServerUnderTest.StartAsync(server, new McpServerOptions { MaxListPages = 0 });
        var tools = await s.ListToolsAsync();

        Assert.Equal(8, tools.Count);
        Assert.Equal(8, requests.Count);
    }

    /// <summary>
    /// Builds a raw in-process server that answers <c>initialize</c>, ignores notifications and
    /// answers <c>tools/list</c> with whatever <paramref name="toolsList"/> returns for the cursor sent.
    /// </summary>
    private static Func<Stream, Stream, CancellationToken, Task> RawServer(Func<string?, JsonObject> toolsList)
    {
        return async (input, output, cancellationToken) =>
        {
            using var reader = new StreamReader(input, new UTF8Encoding(false));
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
            {
                if (JsonNode.Parse(line) is not JsonObject message || message["id"] is not { } id)
                {
                    continue;
                }

                var method = message["method"]?.GetValue<string>();
                JsonNode result = method switch
                {
                    "initialize" => JsonNode.Parse(InitializeResultJson)!,
                    "tools/list" => toolsList(message["params"]?["cursor"]?.GetValue<string>()),
                    _ => throw new InvalidOperationException($"Unexpected method '{method}'."),
                };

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

    private static JsonObject ToolsPage(JsonNode? nextCursor, params string[] names)
    {
        var tools = new JsonArray();
        foreach (var name in names)
        {
            tools.Add(new JsonObject { ["name"] = name, ["inputSchema"] = new JsonObject { ["type"] = "object" } });
        }

        return new JsonObject
        {
            ["tools"] = tools,
            ["nextCursor"] = nextCursor,
        };
    }
}
