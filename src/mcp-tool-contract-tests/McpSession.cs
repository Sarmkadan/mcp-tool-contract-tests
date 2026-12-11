using System.Buffers;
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
    private readonly Stream _input;
    private readonly Stream _output;
    private readonly int _maxMessageBytes;
    private readonly byte[] _chunk = new byte[8 * 1024];
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, PendingRequest> _pending = new();
    private readonly List<JsonObject> _notifications = [];
    private readonly List<string> _violations = [];
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _readLoop;
    private long _nextId;
    private volatile bool _closed;
    private volatile bool _writeFaulted;
    private int _chunkStart;
    private int _chunkEnd;
    private bool _firstLine = true;

    public McpSession(Stream input, Stream output, int maxMessageBytes = 16 * 1024 * 1024)
    {
        _input = input;
        _output = output;
        _maxMessageBytes = maxMessageBytes;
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
        string method, JsonNode? parameters, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var id = Interlocked.Increment(ref _nextId);
        var pending = Expect(id.ToString(System.Globalization.CultureInfo.InvariantCulture), method);
        await WriteLineAsync(CreateRequest(id, method, parameters).ToJsonString(), cancellationToken, timeout).ConfigureAwait(false);
        return (id, pending.Response);
    }

    /// <summary>
    /// Sends several requests as one JSON array and waits until every response has arrived.
    /// </summary>
    /// <param name="requests">The method and parameters of each request, in send order.</param>
    /// <param name="timeout">Time allowed for all responses together.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The responses in request order, and whether they all arrived inside one array.</returns>
    public async Task<BatchResponse> BatchRequestAsync(
        IReadOnlyList<(string Method, JsonNode? Parameters)> requests, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var batch = new JsonArray();
        var pending = new List<PendingRequest>(requests.Count);
        try
        {
            foreach (var (method, parameters) in requests)
            {
                var id = Interlocked.Increment(ref _nextId);
                pending.Add(Expect(id.ToString(System.Globalization.CultureInfo.InvariantCulture), method));
                batch.Add(CreateRequest(id, method, parameters));
            }

            await WriteLineAsync(batch.ToJsonString(), cancellationToken).ConfigureAwait(false);
            await Task.WhenAll(pending.Select(p => p.Response)).WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            throw new McpRequestTimeoutException(
                $"No response to a batch of {requests.Count} requests within {timeout.TotalMilliseconds:0} ms.", ex);
        }
        finally
        {
            foreach (var p in pending)
            {
                _pending.TryRemove(new KeyValuePair<string, PendingRequest>(p.Key, p));
            }
        }

        var responses = pending.Select(p => p.Response.Result).ToList();
        return new BatchResponse(responses, pending.All(p => p.ReplyInArray));
    }

    public async Task<JsonRpcResponse> RequestAsync(
        string method, JsonNode? parameters, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var (id, response) = await BeginRequestAsync(method, parameters, cancellationToken, timeout).ConfigureAwait(false);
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
    /// <param name="key">The id as JSON text. Must not already be waiting for a response.</param>
    /// <param name="method">The method of the request, used in diagnostics.</param>
    /// <returns>The pending request.</returns>
    /// <exception cref="InvalidOperationException">Another request is already waiting under the same id.</exception>
    public PendingRequest Expect(string key, string method)
    {
        var pending = new PendingRequest(key, method);
        if (!_pending.TryAdd(key, pending))
        {
            throw new InvalidOperationException($"A request with id {key} is already waiting for a response; ids must be unique.");
        }

        if (_closed)
        {
            pending.Fail(new McpTransportClosedException());
        }

        return pending;
    }

    public void Forget(string key) => _pending.TryRemove(key, out _);

    public Task NotifyAsync(string method, JsonNode? parameters, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method };
        if (parameters is not null)
        {
            message["params"] = parameters.DeepClone();
        }

        return WriteLineAsync(message.ToJsonString(), cancellationToken, timeout);
    }

    /// <summary>Writes one newline-terminated line to the server's input.</summary>
    /// <param name="line">The message without its terminator.</param>
    /// <param name="cancellationToken">Cancellation token. Cancelling it does not mark the session as faulted.</param>
    /// <param name="timeout">Time allowed to acquire the write lock and to finish writing the line; <c>null</c> waits without limit.</param>
    /// <returns>A task that completes when the line is flushed.</returns>
    /// <exception cref="McpRequestTimeoutException">
    /// The write did not finish within <paramref name="timeout"/>, typically because the server does not read its input.
    /// A timeout during a write leaves the stream half-written, so every later write fails with this exception too.
    /// </exception>
    /// <exception cref="McpTransportClosedException">The session is closed or the server input is gone.</exception>
    public async Task WriteLineAsync(string line, CancellationToken cancellationToken, TimeSpan? timeout = null)
    {
        if (_closed)
        {
            throw new McpTransportClosedException();
        }

        if (_writeFaulted)
        {
            throw WriteFaulted();
        }

        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is not null)
        {
            deadline.CancelAfter(timeout.Value);
        }

        try
        {
            await _writeLock.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout is not null && !cancellationToken.IsCancellationRequested)
        {
            // Nothing was written yet, so the stream is still usable.
            throw WriteTimedOut(timeout.Value);
        }

        try
        {
            if (_writeFaulted)
            {
                throw WriteFaulted();
            }

            async Task WriteAndFlushAsync()
            {
                await _output.WriteAsync(bytes, deadline.Token).ConfigureAwait(false);
                await _output.FlushAsync(deadline.Token).ConfigureAwait(false);
            }

            // Waiting on the task, not only passing the token to the stream, bounds the wait even when the
            // stream ignores cancellation, as process pipes do while a write is blocked.
            await WriteAndFlushAsync().WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout is not null && !cancellationToken.IsCancellationRequested)
        {
            // Part of the line may have reached the server; another line would corrupt the stream.
            _writeFaulted = true;
            throw WriteTimedOut(timeout.Value);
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

        _input.Dispose();
        _cts.Dispose();
        _writeLock.Dispose();
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (true)
            {
                var line = await ReadBoundedLineAsync(_cts.Token).ConfigureAwait(false);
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
                        await DispatchAsync(item, inArray: true).ConfigureAwait(false);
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
                pending.Fail(new McpTransportClosedException());
            }
        }
    }

    /// <summary>
    /// Reads the next line of server output as UTF-8 without its terminator. A line longer than the limit is
    /// recorded as one protocol violation and skipped without being stored, so memory stays bounded by the limit.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The line, or <c>null</c> at the end of the stream.</returns>
    private async Task<string?> ReadBoundedLineAsync(CancellationToken cancellationToken)
    {
        var line = new ArrayBufferWriter<byte>();
        var oversized = false;
        while (true)
        {
            if (_chunkStart == _chunkEnd)
            {
                _chunkEnd = await _input.ReadAsync(_chunk, cancellationToken).ConfigureAwait(false);
                _chunkStart = 0;
                if (_chunkEnd == 0)
                {
                    // A partial last line is still delivered, unless it was discarded for being too long.
                    return oversized || line.WrittenCount == 0 ? null : DecodeLine(line.WrittenSpan);
                }
            }

            var pending = _chunk.AsSpan(_chunkStart, _chunkEnd - _chunkStart);
            var newline = pending.IndexOf((byte)'\n');
            var take = newline < 0 ? pending.Length : newline;
            if (!oversized)
            {
                if (line.WrittenCount + take > _maxMessageBytes)
                {
                    oversized = true;
                    line.Clear();
                    AddViolation($"Server wrote a line longer than {_maxMessageBytes} bytes; the output was discarded");
                }
                else
                {
                    line.Write(pending[..take]);
                }
            }

            if (newline < 0)
            {
                _chunkStart = _chunkEnd;
                continue;
            }

            _chunkStart += newline + 1;
            if (!oversized)
            {
                return DecodeLine(line.WrittenSpan);
            }

            oversized = false;
            line.Clear();
        }
    }

    private string DecodeLine(ReadOnlySpan<byte> bytes)
    {
        ReadOnlySpan<byte> utf8Bom = [0xEF, 0xBB, 0xBF];
        var content = bytes.EndsWith("\r"u8) ? bytes[..^1] : bytes;
        if (_firstLine)
        {
            _firstLine = false;
            if (content.StartsWith(utf8Bom))
            {
                content = content[utf8Bom.Length..];
            }
        }

        return Encoding.UTF8.GetString(content);
    }

    private async Task DispatchAsync(JsonNode? node, bool inArray = false)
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
        if (_pending.TryRemove(key, out var pending))
        {
            pending.ReplyInArray = inArray;
            pending.Complete(JsonRpcResponse.Parse(message));
            return;
        }

        var looseKey = LooseKey(key);
        foreach (var (pendingKey, candidate) in _pending)
        {
            if (LooseKey(pendingKey) != looseKey || !_pending.TryRemove(pendingKey, out _))
            {
                continue;
            }

            // The same number or string, written differently: the server changed the id it echoed.
            AddViolation($"Response to '{candidate.Method}' (request id {candidate.Key}) carries id {key}; " +
                "ids must be echoed unchanged, but this one changed its JSON type or form.");
            candidate.ReplyInArray = inArray;
            var parsed = JsonRpcResponse.Parse(message);
            candidate.Complete(parsed.Problem is null
                ? parsed with { Problem = $"the response id {key} does not match the request id {candidate.Key}" }
                : parsed);
            return;
        }

        AddViolation($"Response with unknown id {key}.");
    }

    /// <summary>
    /// Reduces an id's JSON text to the value it stands for, so that <c>5</c>, <c>5.0</c> and <c>"5"</c> compare equal.
    /// Ids of other kinds keep their JSON text.
    /// </summary>
    private static string LooseKey(string idJson)
    {
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(idJson);
        }
        catch (JsonException)
        {
            return idJson;
        }

        return node is JsonValue value
            ? value.GetValueKind() switch
            {
                JsonValueKind.Number => double.Parse(idJson, System.Globalization.CultureInfo.InvariantCulture)
                    .ToString("R", System.Globalization.CultureInfo.InvariantCulture),
                JsonValueKind.String => value.GetValue<string>(),
                _ => idJson,
            }
            : idJson;
    }

    private static JsonObject CreateRequest(long id, string method, JsonNode? parameters)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method };
        if (parameters is not null)
        {
            message["params"] = parameters.DeepClone();
        }

        return message;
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

    private static McpRequestTimeoutException WriteTimedOut(TimeSpan timeout) => new(
        $"Could not write the message to the server within {timeout.TotalMilliseconds:0} ms; the server is not reading its input.");

    private static McpRequestTimeoutException WriteFaulted() => new(
        "An earlier write to the server timed out part-way through a message, so the server input can no longer be used; " +
        "the server is not reading its input.");

    private void AddViolation(string text)
    {
        lock (_violations)
        {
            _violations.Add(text);
        }
    }

    private static string Truncate(string text) => text.Length <= 200 ? text : text[..200] + "...";
}

/// <summary>A request waiting for the response that carries the same id.</summary>
internal sealed class PendingRequest
{
    private readonly TaskCompletionSource<JsonRpcResponse> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public PendingRequest(string key, string method)
    {
        Key = key;
        Method = method;
    }

    public string Key { get; }

    public string Method { get; }

    public Task<JsonRpcResponse> Response => _completion.Task;

    /// <summary>Gets or sets a value indicating whether the response arrived inside a JSON array rather than as its own line.</summary>
    public bool ReplyInArray { get; set; }

    public void Complete(JsonRpcResponse response) => _completion.TrySetResult(response);

    public void Fail(Exception exception) => _completion.TrySetException(exception);
}
