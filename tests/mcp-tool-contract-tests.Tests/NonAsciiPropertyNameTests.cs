using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class NonAsciiPropertyNameTests
{
    private static JsonObject CyrillicSchema => (JsonObject)JsonNode.Parse("""{"type":"object","properties":{"имя":{"type":"string"}},"required":["имя"]}""")!;

    [Fact]
    public void Validator_RequiredCyrillicName_IsSatisfied()
    {
        var valid = JsonNode.Parse("""{"имя":"x"}""");
        var missing = JsonNode.Parse("{}");

        Assert.Empty(JsonSchemaValidator.Validate(valid, CyrillicSchema));

        var errors = JsonSchemaValidator.Validate(missing, CyrillicSchema);
        Assert.Single(errors);
        Assert.Contains("имя", errors[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Validator_RequiredNameWithQuoteAndPlus()
    {
        var schema = JsonNode.Parse("""{"type":"object","properties":{"a\"b+c":{"type":"string"}},"required":["a\"b+c"]}""");
        var valid = JsonNode.Parse("""{"a\"b+c":"x"}""");
        var missing = JsonNode.Parse("{}");

        Assert.Empty(JsonSchemaValidator.Validate(valid, schema));

        var errors = JsonSchemaValidator.Validate(missing, schema);
        Assert.Single(errors);
        Assert.Contains("a\"b+c", errors[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Fuzzer_GeneratesValidCasesForNonAsciiRequired()
    {
        var cases = new SchemaFuzzer(1).GenerateCases(CyrillicSchema, 20);

        var valid = cases.Where(c => c.ExpectValid).ToList();
        Assert.True(valid.Count >= 5, $"expected at least 5 valid cases, got {valid.Count}");
        Assert.All(valid, c => Assert.DoesNotContain(c.Arguments!.AsObject(), kv => kv.Key.StartsWith("\\u", StringComparison.Ordinal)));
    }

    [Fact]
    public void Diff_NonAsciiPropertyBecomingRequired_IsBreaking()
    {
        var before = Snap("""{"type":"object","properties":{"имя":{"type":"string"}}}""");
        var after = Snap("""{"type":"object","properties":{"имя":{"type":"string"}},"required":["имя"]}""");

        var report = ContractVerifier.Compare(before, after);

        var change = Assert.Single(report.Breaking);
        Assert.Equal("property became required", change.Message);
        Assert.EndsWith("/properties/имя", change.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void TypeSet_IgnoresNonStringItems()
    {
        var schema = (JsonObject)JsonNode.Parse("""{"type":["string",5]}""")!;

        var types = JsonSchemaValidator.TypeSet(schema);

        Assert.NotNull(types);
        Assert.Equal("string", Assert.Single(types));
    }

    private static ToolSchemaSnapshot Snap(string inputSchema)
    {
        var tool = new JsonObject { ["name"] = "t", ["inputSchema"] = JsonNode.Parse(inputSchema) };
        return ToolSchemaSnapshot.Create("s", [tool], [], []);
    }
}
