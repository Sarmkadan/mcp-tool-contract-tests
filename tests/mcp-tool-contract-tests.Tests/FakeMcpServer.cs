using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using McpToolContractTests;

namespace McpToolContractTests.Tests;

internal sealed class FakeServerCrashException : Exception
{
    public FakeServerCrashException()
        : base("simulated crash")
    {
    }
}

internal sealed record FakeToolContext(Func<double, double?, Task> ReportProgress, CancellationToken CancellationToken);

internal sealed record FakeTool(JsonObject Definition, Func<JsonNode?, FakeToolContext, Task<JsonObject>> Handler);

/// <summary>A configurable in-process MCP server used to exercise the harness.</summary>
internal sealed class FakeMcpServer
{
    public List<FakeTool> Tools { get; } = [];

    public List<JsonObject>? Prompts { get; set; }

    public List<JsonObject>? Resources { get; set; }

    public bool ValidateArguments { get; set; } = true;

    public int PageSize { get; set; }

    public bool AnswerMalformedMessages { get; set; } = true;

    public bool ServeUndeclaredCapabilities { get; set; }

    public int UnknownToolErrorCode { get; set; } = JsonRpcErrorCodes.InvalidParams;

    public static FakeMcpServer Standard()
    {
        var server = new FakeMcpServer();
        server.Tools.Add(new FakeTool(SearchTool(), (args, _) =>
        {
            var limit = args?["limit"]?.GetValue<long>() ?? 10;
            return Task.FromResult(TextResult($"found {limit}", new JsonObject { ["count"] = limit }));
        }));
        server.Tools.Add(new FakeTool(Tool("slow", "{}"), async (_, ctx) =>
        {
            for (var i = 1; i <= 3; i++)
            {
                await ctx.ReportProgress(i, 3);
            }

            return TextResult("done");
        }));
        return server;
    }

    public static JsonObject SearchTool() => Tool("search", """
        {
          "type": "object",
          "properties": {
            "query": { "type": "string", "minLength": 1, "maxLength": 50 },
            "limit": { "type": "integer", "minimum": 1, "maximum": 100 },
            "mode": { "type": "string", "enum": ["fast", "full"] }
          },
          "required": ["query"],
          "additionalProperties": false
        }
        """, """{ "type": "object", "properties": { "count": { "type": "integer" } }, "required": ["count"] }""");

    public static JsonObject Tool(string name, string properties, string? outputSchema = null)
    {
        var schema = JsonNode.Parse(properties)!.AsObject();
        if (!schema.ContainsKey("type"))
        {
            schema = new JsonObject { ["type"] = "object", ["properties"] = schema };
        }

        var tool = new JsonObject { ["name"] = name, ["description"] = $"The {name} tool", ["inputSchema"] = schema };
        if (outputSchema is not null)
        {
            tool["outputSchema"] = JsonNode.Parse(outputSchema);
        }

        return tool;
    }

    public static JsonObject TextResult(string text, JsonObject? structured = null)
    {
        var result = new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
        };
        if (structured is not null)
        {
            result["structuredContent"] = structured;
        }

        return result;
    }

    public async Task RunAsync(Stream input, Stream output, CancellationToken cancellationToken)
    {
        var writeLock = new SemaphoreSlim(1, 1);
        var inflight = new ConcurrentDictionary<string, CancellationTokenSource>();
        var running = new ConcurrentDictionary<string, Task>();
        var crashed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var reader = new StreamReader(input, new UTF8Encoding(false));

        async Task Write(JsonNode message)
        {
            var bytes = Encoding.UTF8.GetBytes(message.ToJsonString() + "\n");
            await writeLock.WaitAsync(cancellationToken);
            try
            {
                await output.WriteAsync(bytes, cancellationToken);
            }
            finally
            {
                writeLock.Release();
            }
        }

        Task Reply(JsonNode? id, JsonNode result) => Write(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result });

        Task Error(JsonNode? id, int code, string message) => Write(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id?.DeepClone(),
            ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
        });

        // A batch is answered with one array. Only ping is supported inside a batch, which is all the conformance check sends.
        async Task AnswerBatch(string text)
        {
            JsonArray batch;
            try
            {
                batch = JsonNode.Parse(text)!.AsArray();
            }
            catch (JsonException)
            {
                await Error(null, JsonRpcErrorCodes.ParseError, "Parse error");
                return;
            }

            var replies = new JsonArray();
            foreach (var item in batch)
            {
                if (item is not JsonObject request || request["id"] is not { } requestId)
                {
                    continue;
                }

                replies.Add(Json.GetString(request, "method") == "ping"
                    ? new JsonObject { ["jsonrpc"] = "2.0", ["id"] = requestId.DeepClone(), ["result"] = new JsonObject() }
                    : new JsonObject
                    {
                        ["jsonrpc"] = "2.0",
                        ["id"] = requestId.DeepClone(),
                        ["error"] = new JsonObject { ["code"] = JsonRpcErrorCodes.MethodNotFound, ["message"] = "Not supported in a batch" },
                    });
            }

            if (replies.Count > 0)
            {
                await Write(replies);
            }
        }

        while (true)
        {
            var readTask = reader.ReadLineAsync(cancellationToken).AsTask();
            var finished = await Task.WhenAny(crashed.Task, readTask);
            if (finished == crashed.Task)
            {
                output.Dispose();
                throw new FakeServerCrashException();
            }

            var line = await readTask;
            if (line is null)
            {
                return;
            }

            if (line.TrimStart().StartsWith('['))
            {
                await AnswerBatch(line);
                continue;
            }

            JsonObject? message;
            try
            {
                message = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                if (AnswerMalformedMessages)
                {
                    await Error(null, JsonRpcErrorCodes.ParseError, "Parse error");
                }

                continue;
            }

            if (message is null)
            {
                continue;
            }

            var id = message["id"];
            if (message["method"] is not JsonValue methodValue || methodValue.GetValueKind() != JsonValueKind.String)
            {
                if (id is not null && AnswerMalformedMessages)
                {
                    await Error(id, JsonRpcErrorCodes.InvalidRequest, "Invalid request");
                }

                continue;
            }

            var method = methodValue.GetValue<string>();
            var parameters = message["params"] as JsonObject;
            if (id is null)
            {
                if (method == "notifications/cancelled")
                {
                    var cancelledKey = parameters?["requestId"]?.ToJsonString() ?? "";
                    if (inflight.TryRemove(cancelledKey, out var cts))
                    {
                        await cts.CancelAsync();
                        // Let the cancelled handler settle before the next message is read, so a crash it causes is seen first.
                        if (running.TryRemove(cancelledKey, out var handler))
                        {
                            await Task.WhenAny(handler);
                        }
                    }
                }

                continue;
            }

            switch (method)
            {
                case "initialize":
                    var capabilities = new JsonObject { ["tools"] = new JsonObject() };
                    if (Prompts is not null)
                    {
                        capabilities["prompts"] = new JsonObject();
                    }

                    if (Resources is not null)
                    {
                        capabilities["resources"] = new JsonObject();
                    }

                    await Reply(id, new JsonObject
                    {
                        ["protocolVersion"] = parameters?["protocolVersion"]?.DeepClone(),
                        ["capabilities"] = capabilities,
                        ["serverInfo"] = new JsonObject { ["name"] = "fake-server", ["version"] = "1.0.0" },
                    });
                    break;
                case "ping":
                    await Reply(id, new JsonObject());
                    break;
                case "tools/list":
                    await ReplyPage(id, parameters, "tools", Tools.Select(t => t.Definition).ToList(), Reply);
                    break;
                case "prompts/list" when Prompts is not null || ServeUndeclaredCapabilities:
                    await ReplyPage(id, parameters, "prompts", Prompts ?? [], Reply);
                    break;
                case "resources/list" when Resources is not null || ServeUndeclaredCapabilities:
                    await ReplyPage(id, parameters, "resources", Resources ?? [], Reply);
                    break;
                case "tools/call":
                    var name = parameters?["name"] is JsonValue n && n.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : null;
                    if (name is null)
                    {
                        await Error(id, JsonRpcErrorCodes.InvalidParams, "Missing tool name");
                        break;
                    }

                    var tool = Tools.FirstOrDefault(t => t.Definition["name"]!.GetValue<string>() == name);
                    if (tool is null)
                    {
                        await Error(id, UnknownToolErrorCode, $"Unknown tool {name}");
                        break;
                    }

                    var arguments = parameters!["arguments"];
                    if (arguments is not null and not JsonObject)
                    {
                        await Error(id, JsonRpcErrorCodes.InvalidParams, "arguments must be an object");
                        break;
                    }

                    if (ValidateArguments)
                    {
                        var errors = JsonSchemaValidator.Validate(arguments ?? new JsonObject(), tool.Definition["inputSchema"]);
                        if (errors.Count > 0)
                        {
                            var result = TextResult(string.Join("; ", errors));
                            result["isError"] = true;
                            await Reply(id, result);
                            break;
                        }
                    }

                    var key = id.ToJsonString();
                    var callCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    inflight[key] = callCts;
                    var token = parameters["_meta"]?["progressToken"]?.DeepClone();
                    var context = new FakeToolContext(
                        (progress, total) => token is null
                            ? Task.CompletedTask
                            : Write(new JsonObject
                            {
                                ["jsonrpc"] = "2.0",
                                ["method"] = "notifications/progress",
                                ["params"] = new JsonObject { ["progressToken"] = token.DeepClone(), ["progress"] = progress, ["total"] = total },
                            }),
                        callCts.Token);
                    var requestId = id.DeepClone();
                    running[key] = Task.Run(async () =>
                    {
                        try
                        {
                            var result = await tool.Handler(arguments, context);
                            if (result["__raw__"] is JsonValue raw)
                            {
                                var bytes = Encoding.UTF8.GetBytes(raw.GetValue<string>().Replace("$ID", requestId.ToJsonString(), StringComparison.Ordinal) + "\n");
                                await output.WriteAsync(bytes, CancellationToken.None);
                            }
                            else
                            {
                                await Reply(requestId, result);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            // Cancelled requests get no response.
                        }
                        catch (FakeServerCrashException)
                        {
                            crashed.TrySetResult();
                        }
                        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                        {
                            // Client went away.
                        }
                        finally
                        {
                            inflight.TryRemove(key, out _);
                            callCts.Dispose();
                        }
                    }, CancellationToken.None);
                    break;
                default:
                    await Error(id, JsonRpcErrorCodes.MethodNotFound, $"Method not found: {method}");
                    break;
            }
        }
    }

    private Task ReplyPage(JsonNode? id, JsonObject? parameters, string field, List<JsonObject> items, Func<JsonNode?, JsonNode, Task> reply)
    {
        var start = parameters?["cursor"] is JsonValue c ? int.Parse(c.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture) : 0;
        var size = PageSize > 0 ? PageSize : Math.Max(1, items.Count);
        var page = items.Skip(start).Take(size).Select(i => i.DeepClone()).ToArray();
        var result = new JsonObject { [field] = new JsonArray(page) };
        if (start + size < items.Count)
        {
            result["nextCursor"] = (start + size).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        return reply(id, result);
    }
}
