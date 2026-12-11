using System.Text;
using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

/// <summary>
/// How the client classifies and answers messages the server writes on its own: server requests, notifications,
/// malformed lines and closed transports. The server is a hand-written script, so each line it writes is known.
/// </summary>
public sealed class McpSessionDispatchTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ServerPing_IsAnsweredWithEmptyResult()
    {
        await using var s = await StartScriptedAsync(async (reader, output, ct) =>
        {
            await SendAsync(output, "{\"jsonrpc\":\"2.0\",\"id\":\"s1\",\"method\":\"ping\"}", ct);
            return await reader.ReadLineAsync(ct);
        });

        var reply = await s.Script.WaitAsync(Timeout);

        Assert.Equal("{\"jsonrpc\":\"2.0\",\"id\":\"s1\",\"result\":{}}", reply);
    }

    [Fact]
    public async Task UnsupportedServerRequest_GetsMethodNotFound()
    {
        await using var s = await StartScriptedAsync(async (reader, output, ct) =>
        {
            await SendAsync(output, "{\"jsonrpc\":\"2.0\",\"id\":\"s2\",\"method\":\"sampling/createMessage\",\"params\":{}}", ct);
            return await reader.ReadLineAsync(ct);
        });

        var line = await s.Script.WaitAsync(Timeout);
        Assert.NotNull(line);
        var reply = JsonNode.Parse(line)!.AsObject();

        Assert.Equal("s2", Json.GetString(reply, "id"));
        var error = Assert.IsType<JsonObject>(reply["error"]);
        Assert.Equal(-32601, error["code"]!.GetValue<int>());
        Assert.Contains("sampling/createMessage", Json.GetString(error, "message"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServerRequestWithNumericId_EchoesIdType()
    {
        await using var s = await StartScriptedAsync(async (reader, output, ct) =>
        {
            await SendAsync(output, "{\"jsonrpc\":\"2.0\",\"id\":42,\"method\":\"ping\"}", ct);
            return await reader.ReadLineAsync(ct);
        });

        var reply = await s.Script.WaitAsync(Timeout);

        Assert.Equal("{\"jsonrpc\":\"2.0\",\"id\":42,\"result\":{}}", reply);
    }

    [Fact]
    public async Task MissingJsonRpcVersion_IsAViolation()
    {
        await using var s = await StartScriptedAsync(async (reader, output, ct) =>
        {
            await SendAsync(output, "{\"method\":\"notifications/message\",\"params\":{}}", ct);
            return await SyncAsync(reader, output, ct);
        });
        await s.Script.WaitAsync(Timeout);

        var violation = Assert.Single(s.Server.ProtocolViolations);
        Assert.Equal(
            "Message without \"jsonrpc\": \"2.0\": {\"method\":\"notifications/message\",\"params\":{}}",
            violation);
    }

    [Fact]
    public async Task JsonArrayOfPrimitives_IsAViolationPerElement()
    {
        await using var s = await StartScriptedAsync(async (reader, output, ct) =>
        {
            await SendAsync(output, "[1,2]", ct);
            return await SyncAsync(reader, output, ct);
        });
        await s.Script.WaitAsync(Timeout);

        // Current batch behaviour: each element is dispatched on its own, so each non-object is one violation.
        Assert.Equal(
            ["Server sent a JSON value that is not an object: 1", "Server sent a JSON value that is not an object: 2"],
            s.Server.ProtocolViolations);
    }

    [Fact]
    public async Task MessageWithoutMethodOrId_IsAViolation()
    {
        await using var s = await StartScriptedAsync(async (reader, output, ct) =>
        {
            await SendAsync(output, "{\"jsonrpc\":\"2.0\",\"result\":{}}", ct);
            return await SyncAsync(reader, output, ct);
        });
        await s.Script.WaitAsync(Timeout);

        var violation = Assert.Single(s.Server.ProtocolViolations);
        Assert.StartsWith("Message is neither a request, a notification nor a response: ", violation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NotificationIsStoredWithParams()
    {
        await using var s = await StartScriptedAsync(async (reader, output, ct) =>
        {
            await SendAsync(output, "{\"jsonrpc\":\"2.0\",\"method\":\"notifications/progress\",\"params\":{\"progress\":1}}", ct);
            return await SyncAsync(reader, output, ct);
        });
        await s.Script.WaitAsync(Timeout);

        var notification = Assert.Single(s.Server.Notifications);
        Assert.Equal("notifications/progress", Json.GetString(notification, "method"));
        Assert.Equal("{\"progress\":1}", notification["params"]!.ToJsonString());
        Assert.Empty(s.Server.ProtocolViolations);
    }

    [Fact]
    public async Task ViolationText_IsTruncatedTo200Chars()
    {
        var junk = new string('x', 1000);
        await using var s = await StartScriptedAsync(async (reader, output, ct) =>
        {
            await SendAsync(output, junk, ct);
            return await SyncAsync(reader, output, ct);
        });
        await s.Script.WaitAsync(Timeout);

        var violation = Assert.Single(s.Server.ProtocolViolations);
        Assert.Equal("Server wrote a line that is not JSON: " + new string('x', 200) + "...", violation);
        Assert.EndsWith("...", violation, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClosedStream_FailsPendingRequestWithTransportClosed()
    {
        await using var s = await StartScriptedAsync(async (reader, _, ct) =>
        {
            // Read the request, then return: the server's output ends while the request is outstanding.
            return await reader.ReadLineAsync(ct);
        });

        await Assert.ThrowsAsync<McpTransportClosedException>(() => s.Server.SendRequestAsync("tools/list", timeout: Timeout));
    }

    [Fact]
    public async Task WriteAfterClose_ThrowsTransportClosed()
    {
        await using var s = await StartScriptedAsync((_, _, _) => Task.FromResult<string?>(null));

        await WaitUntilClosedAsync(s.Server);

        await Assert.ThrowsAsync<McpTransportClosedException>(() => s.Server.SendNotificationAsync("notifications/cancelled"));
    }

    /// <summary>
    /// Starts an in-process server that runs <paramref name="script"/> instead of answering the handshake, so the test
    /// controls every line the server writes. The script's return value is exposed as <see cref="ScriptedServer.Script"/>.
    /// </summary>
    private static async Task<ScriptedServer> StartScriptedAsync(Func<StreamReader, Stream, CancellationToken, Task<string?>> script)
    {
        var result = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var server = await McpServerUnderTest.StartAsync(
            async (input, output, ct) =>
            {
                using var reader = new StreamReader(input, new UTF8Encoding(false), leaveOpen: true);
                result.TrySetResult(await script(reader, output, ct).ConfigureAwait(false));
            },
            new McpServerOptions { Initialize = false, RequestTimeout = Timeout });
        return new ScriptedServer(server, result.Task);
    }

    /// <summary>
    /// Sends a request from the server and returns the line the client writes back. The client handles lines in
    /// order, so every line the server wrote earlier has been dispatched by the time the reply arrives.
    /// </summary>
    private static async Task<string?> SyncAsync(StreamReader reader, Stream output, CancellationToken ct)
    {
        await SendAsync(output, "{\"jsonrpc\":\"2.0\",\"id\":\"sync\",\"method\":\"ping\"}", ct);
        return await reader.ReadLineAsync(ct);
    }

    private static async Task SendAsync(Stream output, string line, CancellationToken ct)
    {
        await output.WriteAsync(Encoding.UTF8.GetBytes(line + "\n"), ct);
        await output.FlushAsync(ct);
    }

    private static async Task WaitUntilClosedAsync(McpServerUnderTest server)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!server.HasExited)
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("The client did not observe the server closing its output.");
            }

            await Task.Delay(10);
        }
    }

    private sealed class ScriptedServer(McpServerUnderTest server, Task<string?> script) : IAsyncDisposable
    {
        public McpServerUnderTest Server { get; } = server;

        /// <summary>Completes with the script's return value; faults or times out if the script does not finish.</summary>
        public Task<string?> Script { get; } = script;

        public ValueTask DisposeAsync() => Server.DisposeAsync();
    }
}
