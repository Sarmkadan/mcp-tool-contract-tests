using System.Diagnostics;
using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class SchemaFuzzerTests
{
    private static JsonObject SearchSchema => FakeMcpServer.SearchTool()["inputSchema"]!.AsObject();

    [Fact]
    public void GenerateCases_ExpectValidMatchesValidator()
    {
        var cases = new SchemaFuzzer(7).GenerateCases(SearchSchema, 60);

        Assert.Equal(60, cases.Count);
        Assert.All(cases, c => Assert.Equal(c.ExpectValid, JsonSchemaValidator.IsValid(c.Arguments, SearchSchema)));
        Assert.Contains(cases, c => c.ExpectValid);
        Assert.Contains(cases, c => !c.ExpectValid);
    }

    [Fact]
    public void GenerateCases_SameSeed_IsDeterministic()
    {
        var a = new SchemaFuzzer(42).GenerateCases(SearchSchema, 20).Select(c => c.Arguments?.ToJsonString());
        var b = new SchemaFuzzer(42).GenerateCases(SearchSchema, 20).Select(c => c.Arguments?.ToJsonString());

        Assert.Equal(a, b);
    }

    [Fact]
    public void GenerateCases_CoversSeveralMutationKinds()
    {
        var descriptions = new SchemaFuzzer(1).GenerateCases(SearchSchema, 200)
            .Where(c => !c.ExpectValid)
            .Select(c => c.Description.Split(' ')[0])
            .ToHashSet();

        Assert.True(descriptions.Count >= 5, string.Join(", ", descriptions));
    }

    [Fact]
    public void GenerateValid_RespectsNestedConstraints()
    {
        var schema = JsonNode.Parse("""
            {
              "type": "object",
              "required": ["items", "when", "ratio", "page"],
              "properties": {
                "items": { "type": "array", "minItems": 2, "maxItems": 4, "uniqueItems": true, "items": { "type": "integer", "minimum": 0, "maximum": 1000 } },
                "when": { "type": "string", "format": "date-time" },
                "ratio": { "type": "number", "exclusiveMinimum": 0, "exclusiveMaximum": 1 },
                "page": { "type": "integer", "minimum": 3, "maximum": 40, "multipleOf": 5 }
              }
            }
            """)!.AsObject();
        var fuzzer = new SchemaFuzzer(3);

        for (var i = 0; i < 50; i++)
        {
            var value = fuzzer.GenerateValid(schema);
            Assert.True(JsonSchemaValidator.IsValid(value, schema), value?.ToJsonString());
        }
    }

    [Fact]
    public void GenerateCases_OpenSchemaWithoutConstraints_StillProducesNonObjectInvalidCases()
    {
        var cases = new SchemaFuzzer(5).GenerateCases(new JsonObject { ["type"] = "object" }, 10);

        Assert.Equal(10, cases.Count);
        Assert.All(cases.Where(c => !c.ExpectValid), c => Assert.IsNotType<JsonObject>(c.Arguments));
    }

    [Fact]
    public void GenerateValid_IntegerAtInt64Max_DoesNotThrow()
    {
        var schema = JsonNode.Parse("""{ "type": "integer", "maximum": 9223372036854775807 }""")!.AsObject();
        var fuzzer = new SchemaFuzzer(11);

        for (var i = 0; i < 50; i++)
        {
            var value = fuzzer.GenerateValid(schema);

            Assert.True(value!.GetValue<long>() <= 1L << 53);
        }
    }

    [Fact]
    public void GenerateValid_NumberFullDoubleRange_IsFinite()
    {
        var schema = JsonNode.Parse("""{ "type": "number", "minimum": -1.7e308, "maximum": 1.7e308 }""")!.AsObject();
        var fuzzer = new SchemaFuzzer(12);

        for (var i = 0; i < 200; i++)
        {
            var value = fuzzer.GenerateValid(schema)!.GetValue<double>();

            Assert.True(double.IsFinite(value));
            Assert.InRange(value, -1.7e308, 1.7e308);
        }
    }

    [Fact]
    public void GenerateValid_HugeMinLength_IsCapped()
    {
        var schema = JsonNode.Parse("""{ "type": "string", "minLength": 2000000000 }""")!.AsObject();

        var value = new SchemaFuzzer(13).GenerateValid(schema)!.GetValue<string>();

        Assert.True(value.Length <= 4096);
    }

    [Fact]
    public void GenerateValid_HugeMinItems_ReturnsQuickly()
    {
        var schema = JsonNode.Parse("""{ "type": "array", "minItems": 1000000000 }""")!.AsObject();
        var stopwatch = Stopwatch.StartNew();

        var value = new SchemaFuzzer(14).GenerateValid(schema);
        stopwatch.Stop();

        var array = Assert.IsType<JsonArray>(value);
        Assert.True(array.Count <= 4096);
        Assert.True(stopwatch.ElapsedMilliseconds < 2000);
    }
}
