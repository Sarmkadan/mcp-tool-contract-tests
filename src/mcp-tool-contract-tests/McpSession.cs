using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace McpToolContractTests;

/// <summary>
/// Client side of a newline-delimited JSON-RPC connection: correlates responses,
/// records notifications and answers the few requests a server may send to a client.
/// </summary>
internal sealed class McpSession : IAsyncDisposable
{
    private readonly StreamReader _reader;
    private readonly Stream _output;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonRpcResponse>> _pending = new();
    private readonly List<JsonObject> _notifications = [];
    private readonly List<string> _violations = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readLoop;
    private long _nextId;
    private volatile bool _closed;

    public McpSession(Stream input, Stream output)
    {
        _reader = new StreamReader(input, new UTF8Encoding(false));
        _output = output;
        _readLoop = Task.Run(ReadLoopAsync);
    }

    public bool IsClosed => _closed;

    public IReadOnlyList<JsonObject> Notifications
    {
        get
        {
            lock (_notifications)
            {
                return [.. _notifications];
            }
        }
    }

    public IReadOnlyList<string> ProtocolViolations
    {
        get
        {
            lock (_violations)
            {
                return [.. _violations];
            }
        }
    }

    public async Task<(long Id, Task<JsonRpcResponse> Response)> BeginRequestAsync(
        string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        var id = Interlocked.Increment(ref _nextId);
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null)
        {
            message["params"] = parameters.DeepClone();
        }

        var response = Expect(id.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await WriteLineAsync(message.ToJsonString(), cancellationToken).ConfigureAwait(false);
        return (id, response);
    }

    public async Task<JsonRpcResponse> RequestAsync(
        string method, JsonNode? parameters, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var (id, response) = await BeginRequestAsync(method, parameters, cancellationToken).ConfigureAwait(false);
        return await AwaitAsync(id.ToString(System.Globalization.CultureInfo.InvariantCulture), method, response, timeout, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<JsonRpcResponse> AwaitAsync(
        string key, string method, Task<JsonRpcResponse> response, TimeSpan timeout, CancellationToken cancellationToken)
    {
        try
        {
            return await response.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            Forget(key);
            throw new McpRequestTimeoutException($"No response to '{method}' within {timeout.TotalMilliseconds:0} ms.", ex);
        }
    }

    /// <summary>Registers interest in a response with the given id (its JSON text, e.g. <c>7</c> or <c>null</c>).</summary>
    public Task<JsonRpcResponse> Expect(string key)
    {
        var tcs = new TaskCompletionSource<JsonRpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[key] = tcs;
        if (_closed)
        {
            tcs.TrySetException(new McpTransportClosedException());
        }

        return tcs.Task;
    }

    public void Forget(string key) => _pending.TryRemove(key, out _);

    public Task NotifyAsync(string method, JsonNode? parameters, CancellationToken cancellationToken)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters is not null)
        {
            message["params"] = parameters.DeepClone();
        }

        return WriteLineAsync(message.ToJsonString(), cancellationToken);
    }

    public async Task WriteLineAsync(string line, CancellationToken cancellationToken)
    {
        if (_closed)
        {
            throw new McpTransportClosedException();
        }

        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await _output.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException ex)
        {
            throw new McpTransportClosedException("The server input is closed.", ex);
        }
        catch (ObjectDisposedException ex)
        {
            throw new McpTransportClosedException("The server input is closed.", ex);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _output.DisposeAsync().ConfigureAwait(false);
        }
        catch (IOException)
        {
            // The server may already be gone.
        }

        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await _readLoop.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            // The read loop is abandoned; the process or pipe is torn down by the owner.
        }

        _reader.Dispose();
        _cts.Dispose();
        _writeLock.Dispose();
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var line = await _reader.ReadLineAsync(_cts.Token).ConfigureAwait(false);
                if (line is null)
                {
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                JsonNode? node;
                try
                {
                    node = JsonNode.Parse(line);
                }
                catch (JsonException)
                {
                    AddViolation($"Server wrote a line that is not JSON: {Truncate(line)}");
                    continue;
                }

                if (node is JsonArray batch)
                {
                    foreach (var item in batch)
                    {
                        await DispatchAsync(item).ConfigureAwait(false);
                    }
                }
                else
                {
                    await DispatchAsync(node).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (IOException)
        {
            // Stream torn down.
        }
        catch (ObjectDisposedException)
        {
            // Stream torn down.
        }
        finally
        {
            _closed = true;
            foreach (var pending in _pending.Values)
            {
                pending.TrySetException(new McpTransportClosedException());
            }
        }
    }

    private async Task DispatchAsync(JsonNode? node)
    {
        if (node is not JsonObject message)
        {
            AddViolation($"Server sent a JSON value that is not an object: {Truncate(Json.Text(node))}");
            return;
        }

        if (Json.GetString(message, "jsonrpc") != "2.0")
        {
            AddViolation($"Message without \"jsonrpc\": \"2.0\": {Truncate(message.ToJsonString())}");
        }

        var method = Json.GetString(message, "method");
        if (method is not null)
        {
            if (message.ContainsKey("id"))
            {
                await AnswerServerRequestAsync(message, method).ConfigureAwait(false);
            }
            else
            {
                lock (_notifications)
                {
                    _notifications.Add((JsonObject)message.DeepClone());
                }
            }

            return;
        }

        if (!message.ContainsKey("id"))
        {
            AddViolation($"Message is neither a request, a notification nor a response: {Truncate(message.ToJsonString())}");
            return;
        }

        var key = Json.Text(message["id"]);
        if (_pending.TryRemove(key, out var tcs))
        {
            tcs.TrySetResult(JsonRpcResponse.Parse(message));
        }
        else
        {
            AddViolation($"Response with unknown id {key}.");
        }
    }

    private async Task AnswerServerRequestAsync(JsonObject request, string method)
    {
        var reply = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = request["id"]?.DeepClone() };
        if (method == "ping")
        {
            reply["result"] = new JsonObject();
        }
        else
        {
            reply["error"] = new JsonObject
            {
                ["code"] = JsonRpcErrorCodes.MethodNotFound,
                ["message"] = $"The contract test client does not support '{method}'.",
            };
        }

        try
        {
            await WriteLineAsync(reply.ToJsonString(), _cts.Token).ConfigureAwait(false);
        }
        catch (McpTransportClosedException)
        {
            // Nothing to answer to.
        }
    }

    private void AddViolation(string text)
    {
        lock (_violations)
        {
            _violations.Add(text);
        }
    }

    private static string Truncate(string text) => text.Length <= 200 ? text : text[..200] + "...";
}
