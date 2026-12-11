using System.Diagnostics;
using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class SchemaFuzzerPropertyTests
{
    private const int SeedCount = 300;
    private const int CasesPerSchema = 20;
    private const int ValuesPerSchema = 5;
    private static readonly TimeSpan PerSchemaLimit = TimeSpan.FromSeconds(1);

    [Fact]
    public void RandomSchemas_GenerateCases_ExpectValidAgreesWithValidator()
    {
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var schema = RandomSchemaGenerator.Generate(seed);

            foreach (var fuzzCase in new SchemaFuzzer(seed).GenerateCases(schema, CasesPerSchema))
            {
                var valid = JsonSchemaValidator.IsValid(fuzzCase.Arguments, schema);
                Assert.True(fuzzCase.ExpectValid == valid,
                    $"seed {seed}: case '{fuzzCase.Description}' has ExpectValid={fuzzCase.ExpectValid} but the validator says {valid}");
            }
        }
    }

    [Fact]
    public void RandomSchemas_GenerateCases_FinishesWithinPerSchemaLimit()
    {
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var schema = RandomSchemaGenerator.Generate(seed);
            var stopwatch = Stopwatch.StartNew();

            _ = new SchemaFuzzer(seed).GenerateCases(schema, CasesPerSchema);

            stopwatch.Stop();
            Assert.True(stopwatch.Elapsed < PerSchemaLimit, $"seed {seed} took {stopwatch.ElapsedMilliseconds} ms");
        }
    }

    [Fact]
    public void RandomSchemas_GenerateValid_NeverThrows()
    {
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var schema = RandomSchemaGenerator.Generate(seed);
            var fuzzer = new SchemaFuzzer(seed);

            for (var i = 0; i < ValuesPerSchema; i++)
            {
                var exception = Record.Exception(() => fuzzer.GenerateValid(schema));
                Assert.True(exception is null, $"seed {seed}, value {i}: {exception?.GetType().Name}: {exception?.Message}");
            }
        }
    }

    [Theory]
    [InlineData("""{ "type": "number", "exclusiveMinimum": 0.5, "exclusiveMaximum": 0.500001 }""")]
    [InlineData("""{ "type": "number", "exclusiveMinimum": 0, "exclusiveMaximum": 5e-7 }""")]
    [InlineData("""{ "type": "integer", "minimum": 9007199254740994 }""")]
    [InlineData("""{ "type": "integer", "maximum": -9007199254740996 }""")]
    [InlineData("""{ "type": "integer", "minimum": 9223372036854775000, "multipleOf": 3 }""")]
    [InlineData("""{ "type": "string", "format": "date-time", "minLength": 30 }""")]
    public void GenerateValid_BoundaryWindows_ProduceValidValues(string json)
    {
        var schema = JsonNode.Parse(json)!.AsObject();
        var fuzzer = new SchemaFuzzer(31);

        for (var i = 0; i < 50; i++)
        {
            var value = fuzzer.GenerateValid(schema);

            Assert.True(JsonSchemaValidator.IsValid(value, schema), $"{json} -> {value?.ToJsonString()}");
        }
    }

    [Fact]
    public void GenerateCases_MaxLengthAtIntMax_DoesNotThrowOrAllocateHugeStrings()
    {
        var schema = JsonNode.Parse("""{ "type": "object", "required": ["a"], "properties": { "a": { "type": "string", "maxLength": 2147483647 } } }""")!.AsObject();

        var exception = Record.Exception(() => new SchemaFuzzer(32).GenerateCases(schema, CasesPerSchema));

        Assert.Null(exception);
    }

    [Fact]
    public void GenerateCases_EmptyTypeArray_DoesNotThrow()
    {
        var schema = JsonNode.Parse("""{ "type": "object", "required": ["a"], "properties": { "a": { "type": [] } } }""")!.AsObject();

        for (var seed = 0; seed < 20; seed++)
        {
            var exception = Record.Exception(() => new SchemaFuzzer(seed).GenerateCases(schema, CasesPerSchema));

            Assert.Null(exception);
        }
    }
}
