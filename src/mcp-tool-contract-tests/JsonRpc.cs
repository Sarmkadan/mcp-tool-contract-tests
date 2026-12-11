using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace McpToolContractTests;

/// <summary>
/// JSON-RPC 2.0 error codes that MCP servers are expected to use.
/// </summary>
public static class JsonRpcErrorCodes
{
    /// <summary>Invalid JSON was received.</summary>
    public const int ParseError = -32700;

    /// <summary>The JSON sent is not a valid request object.</summary>
    public const int InvalidRequest = -32600;

    /// <summary>The method does not exist or is not available.</summary>
    public const int MethodNotFound = -32601;

    /// <summary>Invalid method parameters.</summary>
    public const int InvalidParams = -32602;

    /// <summary>Internal JSON-RPC error.</summary>
    public const int InternalError = -32603;
}

/// <summary>
/// The <c>error</c> member of a JSON-RPC response.
/// </summary>
/// <param name="Code">Integer error code.</param>
/// <param name="Message">Short human readable description.</param>
/// <param name="Data">Optional additional data.</param>
public sealed record JsonRpcError(int Code, string Message, JsonNode? Data);

/// <summary>
/// A JSON-RPC response as received from the server under test.
/// </summary>
/// <param name="Id">The id echoed back by the server.</param>
/// <param name="Result">The <c>result</c> member, if any.</param>
/// <param name="Error">The <c>error</c> member, if it was well-formed.</param>
/// <param name="Problem">A description of what is wrong with the response, or <c>null</c> when it is well-formed.</param>
public sealed record JsonRpcResponse(JsonNode? Id, JsonNode? Result, JsonRpcError? Error, string? Problem)
{
    /// <summary>Gets a value indicating whether the response is a well-formed success response.</summary>
    public bool IsSuccess => Problem is null && Error is null;

    /// <summary>
    /// Throws <see cref="McpProtocolException"/> unless the response is a well-formed success.
    /// </summary>
    /// <param name="method">The method name used in the exception message.</param>
    /// <returns>The result node.</returns>
    public JsonNode EnsureSuccess(string method)
    {
        if (Problem is not null)
        {
            throw new McpProtocolException($"Malformed response to '{method}': {Problem}");
        }

        if (Error is not null)
        {
            throw new McpProtocolException($"'{method}' failed with JSON-RPC error {Error.Code}: {Error.Message}");
        }

        return Result ?? throw new McpProtocolException($"'{method}' returned a null result.");
    }

    internal static JsonRpcResponse Parse(JsonObject message)
    {
        var id = message["id"]?.DeepClone();
        var hasResult = message.ContainsKey("result");
        var result = message["result"]?.DeepClone();

        if (message.ContainsKey("error"))
        {
            if (message["error"] is not JsonObject error)
            {
                return new JsonRpcResponse(id, result, null, "'error' is not an object");
            }

            if (!Json.TryGetInt(error["code"], out var code))
            {
                return new JsonRpcResponse(id, result, null, "'error.code' is missing or not an integer");
            }

            var text = Json.GetString(error, "message");
            if (text is null)
            {
                return new JsonRpcResponse(id, result, null, "'error.message' is missing or not a string");
            }

            var rpcError = new JsonRpcError(code, text, error["data"]?.DeepClone());
            return hasResult
                ? new JsonRpcResponse(id, result, rpcError, "response contains both 'result' and 'error'")
                : new JsonRpcResponse(id, null, rpcError, null);
        }

        return hasResult
            ? new JsonRpcResponse(id, result, null, null)
            : new JsonRpcResponse(id, null, null, "response contains neither 'result' nor 'error'");
    }
}

/// <summary>
/// The outcome of <see cref="McpServerUnderTest.SendBatchAsync"/>.
/// </summary>
/// <param name="Responses">One response per request, in the order the requests were sent.</param>
/// <param name="AnsweredAsBatch"><c>true</c> when every response arrived inside a single JSON array; <c>false</c> when any came as its own line.</param>
public sealed record BatchResponse(IReadOnlyList<JsonRpcResponse> Responses, bool AnsweredAsBatch);

/// <summary>
/// Raised when the server violates the MCP or JSON-RPC protocol.
/// </summary>
public class McpProtocolException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="McpProtocolException"/> class.</summary>
    public McpProtocolException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="McpProtocolException"/> class.</summary>
    /// <param name="message">The error message.</param>
    public McpProtocolException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="McpProtocolException"/> class.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The cause.</param>
    public McpProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when the server closed its output (crashed or exited) while a request was outstanding.
/// </summary>
public sealed class McpTransportClosedException : McpProtocolException
{
    /// <summary>Initializes a new instance of the <see cref="McpTransportClosedException"/> class.</summary>
    public McpTransportClosedException()
        : base("The server closed the connection.")
    {
    }

    /// <summary>Initializes a new instance of the <see cref="McpTransportClosedException"/> class.</summary>
    /// <param name="message">The error message.</param>
    public McpTransportClosedException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="McpTransportClosedException"/> class.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The cause.</param>
    public McpTransportClosedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when the server did not answer a request within the configured timeout.
/// </summary>
public sealed class McpRequestTimeoutException : McpProtocolException
{
    /// <summary>Initializes a new instance of the <see cref="McpRequestTimeoutException"/> class.</summary>
    public McpRequestTimeoutException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="McpRequestTimeoutException"/> class.</summary>
    /// <param name="message">The error message.</param>
    public McpRequestTimeoutException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="McpRequestTimeoutException"/> class.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The cause.</param>
    public McpRequestTimeoutException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// Raised when the server's child process cannot be started, for example because the executable does not exist.
/// </summary>
/// <remarks>The operating system error is available as <see cref="Exception.InnerException"/>.</remarks>
public sealed class McpServerStartException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="McpServerStartException"/> class.</summary>
    public McpServerStartException()
    {
    }

    /// <summary>Initializes a new instance of the <see cref="McpServerStartException"/> class.</summary>
    /// <param name="message">The error message.</param>
    public McpServerStartException(string message)
        : base(message)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="McpServerStartException"/> class.</summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The cause.</param>
    public McpServerStartException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

internal static class Json
{
    // Snapshots are read by people in pull-request diffs and are never embedded in HTML, so the relaxed encoder
    // keeps non-ASCII text and characters such as ' + < > & readable. Quotes, backslashes and control characters
    // are still escaped, and parsing accepts both forms.
    public static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string? GetString(JsonNode? node, string key)
        => node is JsonObject obj && obj[key] is JsonValue value && value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>()
            : null;

    public static bool GetBool(JsonNode? node, string key)
        => node is JsonObject obj && obj[key] is JsonValue value && value.GetValueKind() == JsonValueKind.True;

    public static bool TryGetNumber(JsonNode? node, out double number)
    {
        number = 0;
        return node is JsonValue value
            && value.GetValueKind() == JsonValueKind.Number
            && double.TryParse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out number);
    }

    public static bool TryGetInt(JsonNode? node, out int number)
    {
        number = 0;
        if (!TryGetNumber(node, out var d) || d != Math.Floor(d) || d < int.MinValue || d > int.MaxValue)
        {
            return false;
        }

        number = (int)d;
        return true;
    }

    public static string Kind(JsonNode? node) => node switch
    {
        null => "null",
        JsonObject => "object",
        JsonArray => "array",
        JsonValue v => v.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.Number => TryGetNumber(v, out var d) && d == Math.Floor(d) && !double.IsInfinity(d) ? "integer" : "number",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            _ => "null",
        },
        _ => "unknown",
    };

    public static string Text(JsonNode? node) => node?.ToJsonString() ?? "null";

    /// <summary>
    /// Formats a number with the invariant culture using the shortest form that parses back to the same value, so
    /// <c>1.5</c> stays <c>1.5</c> in every locale (for example <c>1E+21</c> or <c>1E-07</c> for very large or small
    /// magnitudes). NaN and infinities use the invariant symbols <c>NaN</c>, <c>Infinity</c> and <c>-Infinity</c>.
    /// </summary>
    public static string Num(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>
    /// Serializes a node for a log line. Text longer than <paramref name="maxChars"/> is cut at that many UTF-16 code
    /// units (one fewer when that would split a surrogate pair) and followed by the full length, for example
    /// <c>... (5002 chars)</c>. A negative limit is treated as zero.
    /// </summary>
    internal static string Preview(JsonNode? node, int maxChars = 300)
    {
        var text = Text(node);
        if (text.Length <= maxChars)
        {
            return text;
        }

        var keep = Math.Max(maxChars, 0);
        if (keep > 0 && char.IsHighSurrogate(text[keep - 1]))
        {
            keep--;
        }

        return string.Concat(text.AsSpan(0, keep), "... (", text.Length.ToString(CultureInfo.InvariantCulture), " chars)");
    }

    /// <summary>
    /// Compares two JSON values the way JSON Schema defines equality for <c>uniqueItems</c>: numbers are equal
    /// when their double values are equal (<c>1</c> equals <c>1.0</c>), objects are equal when they have the same
    /// members regardless of key order, arrays are equal element by element, and other values compare by value.
    /// </summary>
    internal static bool SemanticEquals(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null)
        {
            return a is null && b is null;
        }

        if (TryGetNumber(a, out var x) && TryGetNumber(b, out var y))
        {
            return x == y;
        }

        if (a is JsonObject objA && b is JsonObject objB)
        {
            return objA.Count == objB.Count
                && objA.All(p => objB.TryGetPropertyValue(p.Key, out var other) && SemanticEquals(p.Value, other));
        }

        if (a is JsonArray arrA && b is JsonArray arrB)
        {
            if (arrA.Count != arrB.Count)
            {
                return false;
            }

            for (var i = 0; i < arrA.Count; i++)
            {
                if (!SemanticEquals(arrA[i], arrB[i]))
                {
                    return false;
                }
            }

            return true;
        }

        return JsonNode.DeepEquals(a, b);
    }

    /// <summary>
    /// Returns true when two items of <paramref name="array"/> are equal under <see cref="SemanticEquals"/>.
    /// Items are first bucketed by a canonical text, so only items with the same canonical text are compared.
    /// </summary>
    internal static bool HasSemanticDuplicate(JsonArray array)
    {
        var buckets = new Dictionary<string, List<JsonNode?>>(StringComparer.Ordinal);
        foreach (var item in array)
        {
            var key = CanonicalText(item);
            if (!buckets.TryGetValue(key, out var bucket))
            {
                buckets[key] = [item];
            }
            else if (bucket.Any(seen => SemanticEquals(seen, item)))
            {
                return true;
            }
            else
            {
                bucket.Add(item);
            }
        }

        return false;
    }

    // Canonical text is equal for semantically equal values: numbers use their double value and object keys are sorted.
    private static string CanonicalText(JsonNode? node)
    {
        switch (node)
        {
            case null:
                return "null";
            case JsonObject obj:
                return "{" + string.Join(",", obj
                    .OrderBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => JsonSerializer.Serialize(p.Key) + ":" + CanonicalText(p.Value))) + "}";
            case JsonArray arr:
                return "[" + string.Join(",", arr.Select(item => CanonicalText(item))) + "]";
            default:
                if (TryGetNumber(node, out var d))
                {
                    // Negative zero compares equal to zero, so both must produce the same text.
                    if (d == 0)
                    {
                        d = 0;
                    }

                    return d.ToString("R", CultureInfo.InvariantCulture);
                }

                return node.ToJsonString();
        }
    }

    /// <summary>
    /// Yields the raw value of every string item of <paramref name="array"/>. Non-string items and
    /// non-array nodes contribute nothing.
    /// </summary>
    public static IEnumerable<string> StringItems(JsonNode? array)
    {
        if (array is not JsonArray items)
        {
            yield break;
        }

        foreach (var item in items)
        {
            if (item is JsonValue value && value.GetValueKind() == JsonValueKind.String)
            {
                yield return value.GetValue<string>();
            }
        }
    }
}
