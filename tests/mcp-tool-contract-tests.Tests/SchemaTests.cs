using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class SchemaTests
{
    [Fact]
    public void Normalize_SortsKeysRequiredAndEnum()
    {
        var schema = JsonNode.Parse("""{"required":["b","a","a"],"type":"object","$schema":"x","properties":{"z":{"enum":["y","x"]},"a":{"type":["string"]}}}""");

        var normalized = JsonSchemaNormalizer.Normalize(schema)!.ToJsonString();

        Assert.Equal("""{"properties":{"a":{"type":"string"},"z":{"enum":["x","y"]}},"required":["a","b"],"type":"object"}""", normalized);
    }

    [Fact]
    public void Normalize_EquivalentSchemas_ProduceIdenticalText()
    {
        var a = JsonNode.Parse("""{"type":["null","string"],"properties":{"x":{}}}""");
        var b = JsonNode.Parse("""{"properties":{"x":{}},"type":["string","null"]}""");

        Assert.Equal(JsonSchemaNormalizer.Normalize(a)!.ToJsonString(), JsonSchemaNormalizer.Normalize(b)!.ToJsonString());
    }

    [Fact]
    public void Normalize_PropertyNamedRequired_IsNotTreatedAsKeyword()
    {
        var schema = JsonNode.Parse("""{"properties":{"required":{"type":"boolean"}}}""");

        var normalized = JsonSchemaNormalizer.Normalize(schema)!;

        Assert.Equal("boolean", normalized["properties"]!["required"]!["type"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("""{"query":"abc"}""", true)]
    [InlineData("""{"query":"abc","limit":5,"mode":"fast"}""", true)]
    [InlineData("""{}""", false)]
    [InlineData("""{"query":""}""", false)]
    [InlineData("""{"query":"a","limit":0}""", false)]
    [InlineData("""{"query":"a","limit":2.5}""", false)]
    [InlineData("""{"query":"a","mode":"slow"}""", false)]
    [InlineData("""{"query":"a","extra":1}""", false)]
    [InlineData("""{"query":null}""", false)]
    public void Validator_SearchSchema(string args, bool expected)
    {
        var schema = FakeMcpServer.SearchTool()["inputSchema"];

        Assert.Equal(expected, JsonSchemaValidator.IsValid(JsonNode.Parse(args), schema));
    }

    [Fact]
    public void Validator_Combinators()
    {
        var schema = JsonNode.Parse("""{"anyOf":[{"type":"string"},{"type":"integer","minimum":10}],"not":{"const":"forbidden"}}""");

        Assert.True(JsonSchemaValidator.IsValid(JsonValue.Create("ok"), schema));
        Assert.True(JsonSchemaValidator.IsValid(JsonValue.Create(12), schema));
        Assert.False(JsonSchemaValidator.IsValid(JsonValue.Create(3), schema));
        Assert.False(JsonSchemaValidator.IsValid(JsonValue.Create("forbidden"), schema));
    }

    [Fact]
    public void Snapshot_RoundTripsThroughJson()
    {
        var snapshot = ToolSchemaSnapshot.Create(
            "srv",
            [FakeMcpServer.SearchTool(), FakeMcpServer.Tool("alpha", "{}")],
            [JsonNode.Parse("""{"name":"greet","arguments":[{"name":"who","required":true}]}""")!.AsObject()],
            [JsonNode.Parse("""{"uri":"file:///a.txt","name":"a","mimeType":"text/plain"}""")!.AsObject()]);

        var parsed = ToolSchemaSnapshot.Parse(snapshot.ToJson());

        Assert.Equal(snapshot.ToJson(), parsed.ToJson());
        Assert.Equal(["alpha", "search"], parsed.Tools.Keys);
        Assert.Equal("srv", parsed.ServerName);
        Assert.Empty(ContractVerifier.Compare(snapshot, parsed).Changes);
    }

    [Fact]
    public void Snapshot_DuplicateToolName_Throws()
    {
        Assert.Throws<McpProtocolException>(() => ToolSchemaSnapshot.Create(
            null, [FakeMcpServer.Tool("a", "{}"), FakeMcpServer.Tool("a", "{}")], [], []));
    }

    [Fact]
    public void Pattern_Digits_DoNotMatchUnicodeDigits()
    {
        var schema = JsonNode.Parse("""{"type":"string","pattern":"^\\d{4}$"}""");

        Assert.True(JsonSchemaValidator.IsValid(JsonValue.Create("2024"), schema));
        Assert.False(JsonSchemaValidator.IsValid(JsonValue.Create("٤٥٦٧"), schema));
    }

    [Fact]
    public void Pattern_Unanchored_MatchesSubstring()
    {
        var schema = JsonNode.Parse("""{"type":"string","pattern":"abc"}""");

        Assert.True(JsonSchemaValidator.IsValid(JsonValue.Create("xxabcxx"), schema));
    }

    [Fact]
    public void Pattern_WithLookbehind_FallsBackAndStillValidates()
    {
        var schema = JsonNode.Parse("""{"type":"string","pattern":"(?<=a)b"}""");

        Assert.True(JsonSchemaValidator.IsValid(JsonValue.Create("ab"), schema));
        Assert.False(JsonSchemaValidator.IsValid(JsonValue.Create("cb"), schema));
    }

    [Fact]
    public void Pattern_Invalid_IsIgnored()
    {
        var schema = JsonNode.Parse("""{"type":"string","pattern":"("}""");

        Assert.Empty(JsonSchemaValidator.Validate(JsonValue.Create("anything"), schema));
    }

    [Fact]
    public void Pattern_CacheIsReused()
    {
        const string pattern = "^[a-z]+[0-9]*$";
        var schema = JsonNode.Parse("""{"type":"string","pattern":"^[a-z]+[0-9]*$"}""");

        Assert.True(JsonSchemaValidator.IsValid(JsonValue.Create("abc1"), schema));
        Assert.True(JsonSchemaValidator.IsValid(JsonValue.Create("xyz"), schema));

        Assert.Same(PatternCache.Get(pattern), PatternCache.Get(pattern));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{"formatVersion":99}""")]
    public void Snapshot_InvalidText_ThrowsFormatException(string text)
    {
        Assert.Throws<FormatException>(() => ToolSchemaSnapshot.Parse(text));
    }

    [Theory]
    [InlineData("[1, 1.0]", false)]
    [InlineData("[0, -0.0]", false)]
    [InlineData("[1, 2]", true)]
    [InlineData("""[{"a":1,"b":2},{"b":2,"a":1}]""", false)]
    [InlineData("""[{"a":1,"b":2},{"a":1,"b":3}]""", true)]
    public void UniqueItems_UsesSemanticEquality(string instance, bool expected)
    {
        var schema = JsonNode.Parse("""{"type":"array","uniqueItems":true}""");

        Assert.Equal(expected, JsonSchemaValidator.IsValid(JsonNode.Parse(instance), schema));
    }

    [Theory]
    [InlineData("""["a",1]""", true)]
    [InlineData("""[1,"a"]""", false)]
    [InlineData("""["a",1,true]""", true)]
    public void PrefixItems_ValidatesPositions(string instance, bool expected)
    {
        var schema = JsonNode.Parse("""{"type":"array","prefixItems":[{"type":"string"},{"type":"integer"}]}""");

        Assert.Equal(expected, JsonSchemaValidator.IsValid(JsonNode.Parse(instance), schema));
    }

    [Theory]
    [InlineData("""["a",1]""", true)]
    [InlineData("""["a",1,2]""", false)]
    public void TupleItems_WithAdditionalItemsFalse(string instance, bool expected)
    {
        var schema = JsonNode.Parse("""{"type":"array","items":[{"type":"string"},{"type":"integer"}],"additionalItems":false}""");

        Assert.Equal(expected, JsonSchemaValidator.IsValid(JsonNode.Parse(instance), schema));
    }

    [Theory]
    [InlineData("""["a",1]""", false)]
    [InlineData("""[1,2]""", true)]
    [InlineData("""[1,2,3,4]""", false)]
    [InlineData("""["a"]""", false)]
    public void Contains_MinMax(string instance, bool expected)
    {
        var schema = JsonNode.Parse("""{"type":"array","contains":{"type":"integer"},"minContains":2,"maxContains":3}""");

        Assert.Equal(expected, JsonSchemaValidator.IsValid(JsonNode.Parse(instance), schema));
    }

    [Theory]
    [InlineData("""{"x-trace":"1"}""", true)]
    [InlineData("""{"x-trace":1}""", false)]
    [InlineData("""{"y":"1"}""", false)]
    public void PatternProperties_AreNotAdditional(string instance, bool expected)
    {
        var schema = JsonNode.Parse("""{"type":"object","patternProperties":{"^x-":{"type":"string"}},"additionalProperties":false}""");

        Assert.Equal(expected, JsonSchemaValidator.IsValid(JsonNode.Parse(instance), schema));
    }

    [Theory]
    [InlineData("""{"abc":1}""", true)]
    [InlineData("""{"ab-c":1}""", false)]
    public void PropertyNames_Pattern(string instance, bool expected)
    {
        var schema = JsonNode.Parse("""{"type":"object","propertyNames":{"pattern":"^[a-z]+$"}}""");

        Assert.Equal(expected, JsonSchemaValidator.IsValid(JsonNode.Parse(instance), schema));
    }

    [Theory]
    [InlineData("""{"a":1}""", false)]
    [InlineData("""{"a":1,"b":2}""", true)]
    [InlineData("""{"b":2}""", true)]
    public void DependentRequired(string instance, bool expected)
    {
        var schema = JsonNode.Parse("""{"type":"object","dependentRequired":{"a":["b"]}}""");

        Assert.Equal(expected, JsonSchemaValidator.IsValid(JsonNode.Parse(instance), schema));
    }

    [Theory]
    [InlineData("""{"kind":"a","x":1}""", true)]
    [InlineData("""{"kind":"a"}""", false)]
    [InlineData("""{"kind":"b","y":1}""", true)]
    [InlineData("""{"kind":"b"}""", false)]
    public void IfThenElse(string instance, bool expected)
    {
        var schema = JsonNode.Parse("""{"if":{"properties":{"kind":{"const":"a"}},"required":["kind"]},"then":{"required":["x"]},"else":{"required":["y"]}}""");

        Assert.Equal(expected, JsonSchemaValidator.IsValid(JsonNode.Parse(instance), schema));
    }

    [Fact]
    public void Fuzzer_PatternPropertiesSchema_ProducesValidCases()
    {
        var schema = JsonNode.Parse("""{"type":"object","patternProperties":{"^x-":{"type":"string"}},"additionalProperties":false}""")!.AsObject();

        var cases = new SchemaFuzzer(3).GenerateCases(schema, 20);

        Assert.All(cases.Where(c => c.ExpectValid), c => Assert.True(JsonSchemaValidator.IsValid(c.Arguments, schema)));
    }
}
