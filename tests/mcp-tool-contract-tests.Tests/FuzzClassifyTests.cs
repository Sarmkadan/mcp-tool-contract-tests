using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

/// <summary>Decision table of <see cref="ToolFuzzRunner.Classify"/> and the derived members of <see cref="FuzzResult"/> and <see cref="FuzzReport"/>.</summary>
public sealed class FuzzClassifyTests
{
    private const string CountSchema = """{"type":"object","required":["count"],"properties":{"count":{"type":"integer"}}}""";

    public static TheoryData<bool, string, string?, FuzzOutcome, string?> ClassifyRows => new()
    {
        // JSON-RPC errors: rejection of valid input is a warning, rejection of invalid input is the desired behaviour.
        { true, """{"jsonrpc":"2.0","id":1,"error":{"code":-32602,"message":"bad"}}""", null, FuzzOutcome.RejectedValidInput, "JSON-RPC error -32602: bad" },
        { false, """{"jsonrpc":"2.0","id":1,"error":{"code":-32602,"message":"bad"}}""", null, FuzzOutcome.StructuredError, "JSON-RPC error -32602: bad" },

        // Tool errors: isError must be a JSON true; the detail is the first text block.
        { true, """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"bad input"}],"isError":true}}""", null, FuzzOutcome.RejectedValidInput, "bad input" },
        { false, """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"bad input"}],"isError":true}}""", null, FuzzOutcome.StructuredError, "bad input" },
        { true, """{"jsonrpc":"2.0","id":1,"result":{"content":[],"isError":true}}""", null, FuzzOutcome.RejectedValidInput, null },
        { false, """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"image","data":"x"}],"isError":true}}""", null, FuzzOutcome.StructuredError, null },

        // isError as the string "true" is not a boolean, so it is not an error: the response takes the success path.
        // Documented behaviour: a string flag is ignored, so invalid input that gets it is reported as accepted.
        { false, """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"ok"}],"isError":"true"}}""", null, FuzzOutcome.AcceptedInvalidInput, "successful result" },
        { true, """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"text","text":"ok"}],"isError":"true"}}""", null, FuzzOutcome.Success, null },

        // Malformed results.
        { true, """{"jsonrpc":"2.0","id":1,"result":[]}""", null, FuzzOutcome.MalformedResponse, "not an object" },
        { true, """{"jsonrpc":"2.0","id":1,"result":{"isError":false}}""", null, FuzzOutcome.MalformedResponse, "no 'content' array" },
        { true, """{"jsonrpc":"2.0","id":1,"result":{"content":{"type":"text"}}}""", null, FuzzOutcome.MalformedResponse, "no 'content' array" },
        { true, """{"jsonrpc":"2.0","id":1,"error":{"code":-32602,"message":"bad"},"result":{"content":[]}}""", null, FuzzOutcome.MalformedResponse, "both" },

        // Success without an output schema.
        { true, """{"jsonrpc":"2.0","id":1,"result":{"content":[]}}""", null, FuzzOutcome.Success, null },

        // Invalid input that succeeds: the output schema is not consulted, even when structuredContent violates it.
        { false, """{"jsonrpc":"2.0","id":1,"result":{"content":[],"structuredContent":{"count":"x"}}}""", CountSchema, FuzzOutcome.AcceptedInvalidInput, "successful result" },
        { false, """{"jsonrpc":"2.0","id":1,"result":{"content":[]}}""", CountSchema, FuzzOutcome.AcceptedInvalidInput, "successful result" },

        // Valid input with an output schema.
        { true, """{"jsonrpc":"2.0","id":1,"result":{"content":[]}}""", CountSchema, FuzzOutcome.OutputSchemaViolation, "structuredContent is missing" },

        // A JSON null is read as missing, because the lookup yields a null node.
        { true, """{"jsonrpc":"2.0","id":1,"result":{"content":[],"structuredContent":null}}""", CountSchema, FuzzOutcome.OutputSchemaViolation, "structuredContent is missing" },

        { true, """{"jsonrpc":"2.0","id":1,"result":{"content":[],"structuredContent":{}}}""", CountSchema, FuzzOutcome.OutputSchemaViolation, "missing required property" },
        { true, """{"jsonrpc":"2.0","id":1,"result":{"content":[],"structuredContent":{"count":"x"}}}""", CountSchema, FuzzOutcome.OutputSchemaViolation, "$.count" },
        { true, """{"jsonrpc":"2.0","id":1,"result":{"content":[],"structuredContent":{"count":1}}}""", CountSchema, FuzzOutcome.Success, null },
    };

    [Theory]
    [MemberData(nameof(ClassifyRows))]
    public void Classify_Table(bool expectValid, string responseJson, string? outputSchemaJson, FuzzOutcome expected, string? detailContains)
    {
        var result = Classify(expectValid, responseJson, outputSchemaJson);

        Assert.Equal(expected, result.Outcome);
        if (detailContains is null)
        {
            Assert.Null(result.Detail);
        }
        else
        {
            Assert.NotNull(result.Detail);
            Assert.Contains(detailContains, result.Detail, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Classify_IsErrorWithText_DetailIsExactlyTheFirstTextBlock()
    {
        var result = Classify(true, """{"jsonrpc":"2.0","id":1,"result":{"content":[{"type":"image","data":"x"},{"type":"text","text":"first"},{"type":"text","text":"second"}],"isError":true}}""", null);

        Assert.Equal(FuzzOutcome.RejectedValidInput, result.Outcome);
        Assert.Equal("first", result.Detail);
    }

    [Fact]
    public void Classify_ElapsedIsPassedThrough()
    {
        var response = Parse("""{"jsonrpc":"2.0","id":1,"result":{"content":[]}}""");

        var result = ToolFuzzRunner.Classify(new FuzzCase(new JsonObject(), true, "case"), response, null, TimeSpan.FromMilliseconds(7));

        Assert.Equal(TimeSpan.FromMilliseconds(7), result.Elapsed);
    }

    [Fact]
    public void IsFailure_And_IsWarning_PartitionOutcomes()
    {
        var failures = new List<FuzzOutcome>();
        var warnings = new List<FuzzOutcome>();
        foreach (var outcome in Enum.GetValues<FuzzOutcome>())
        {
            var result = new FuzzResult(new FuzzCase(null, true, "case"), outcome, null, TimeSpan.Zero);
            if (result.IsFailure)
            {
                failures.Add(outcome);
            }

            if (result.IsWarning)
            {
                warnings.Add(outcome);
            }
        }

        Assert.Equal(
            new[] { FuzzOutcome.MalformedResponse, FuzzOutcome.OutputSchemaViolation, FuzzOutcome.Hang, FuzzOutcome.Crash },
            failures);
        Assert.Equal(
            new[] { FuzzOutcome.AcceptedInvalidInput, FuzzOutcome.RejectedValidInput },
            warnings);
    }

    [Fact]
    public void FuzzReport_Passed_IgnoresWarnings()
    {
        var warningOnly = new FuzzReport("search", 1, [Result(FuzzOutcome.AcceptedInvalidInput), Result(FuzzOutcome.RejectedValidInput)]);
        var withFailure = new FuzzReport("search", 1, [Result(FuzzOutcome.AcceptedInvalidInput), Result(FuzzOutcome.Hang)]);

        Assert.True(warningOnly.Passed);
        Assert.Empty(warningOnly.Failures);
        Assert.Equal(2, warningOnly.Warnings.Count());
        Assert.False(withFailure.Passed);
    }

    [Fact]
    public void FuzzReport_Format_ListsOnlyFailuresAndWarnings_WithSeed()
    {
        var report = new FuzzReport("search", 42,
        [
            Result(FuzzOutcome.Success),
            Result(FuzzOutcome.AcceptedInvalidInput, "missing q", """{"q":1}""", "the server returned a successful result"),
            Result(FuzzOutcome.StructuredError),
            Result(FuzzOutcome.MalformedResponse, "bad result", """{"q":2}""", "tools/call result is not an object"),
        ]);

        var expected =
            "Fuzzed 'search' with 4 case(s), seed 42: 1 failure(s), 1 warning(s)\n" +
            "  [warn] AcceptedInvalidInput - missing q - arguments {\"q\":1} - the server returned a successful result\n" +
            "  [FAIL] MalformedResponse - bad result - arguments {\"q\":2} - tools/call result is not an object\n";
        Assert.Equal(expected, report.Format());
    }

    [Fact]
    public void FuzzFailureException_MessageIsTheFormattedReport()
    {
        var report = new FuzzReport("search", 7, [Result(FuzzOutcome.Crash)]);

        var ex = new FuzzFailureException(report);

        Assert.Equal(report.Format(), ex.Message);
        Assert.Same(report, ex.Report);
    }

    private static FuzzResult Result(FuzzOutcome outcome, string description = "case", string? arguments = null, string? detail = null)
        => new(new FuzzCase(arguments is null ? new JsonObject() : JsonNode.Parse(arguments), true, description), outcome, detail, TimeSpan.Zero);

    private static FuzzResult Classify(bool expectValid, string responseJson, string? outputSchemaJson)
    {
        var outputSchema = outputSchemaJson is null ? null : JsonNode.Parse(outputSchemaJson)!.AsObject();
        return ToolFuzzRunner.Classify(new FuzzCase(new JsonObject(), expectValid, "case"), Parse(responseJson), outputSchema, TimeSpan.Zero);
    }

    private static JsonRpcResponse Parse(string json) => JsonRpcResponse.Parse(JsonNode.Parse(json)!.AsObject());
}
