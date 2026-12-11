using System.Diagnostics;
using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class JsonSchemaValidatorTests
{
    private static bool Valid(string instanceJson, string schemaJson) =>
        JsonSchemaValidator.IsValid(JsonNode.Parse(instanceJson), JsonNode.Parse(schemaJson));

    [Theory]
    [InlineData("1.0", """{"type":"integer"}""", true)]
    [InlineData("1.5", """{"type":"integer"}""", false)]
    [InlineData("3", """{"type":"number"}""", true)]
    [InlineData("null", """{"type":["string","null"]}""", true)]
    [InlineData("\"x\"", """{"type":["integer","null"]}""", false)]
    [InlineData("{}", """{"type":"array"}""", false)]
    public void Types(string instanceJson, string schemaJson, bool expected)
    {
        Assert.Equal(expected, Valid(instanceJson, schemaJson));
    }

    [Theory]
    [InlineData("5", """{"minimum":5}""", true)]
    [InlineData("4.99", """{"minimum":5}""", false)]
    [InlineData("5", """{"exclusiveMinimum":5}""", false)]
    [InlineData("5.01", """{"exclusiveMinimum":5}""", true)]
    [InlineData("5", """{"maximum":5}""", true)]
    [InlineData("5.01", """{"maximum":5}""", false)]
    [InlineData("5", """{"exclusiveMaximum":5}""", false)]
    [InlineData("4.99", """{"exclusiveMaximum":5}""", true)]
    public void NumericBounds(string instanceJson, string schemaJson, bool expected)
    {
        Assert.Equal(expected, Valid(instanceJson, schemaJson));
    }

    [Theory]
    [InlineData("0.3", """{"multipleOf":0.1}""", true)]
    [InlineData("12", """{"multipleOf":5}""", false)]
    [InlineData("15", """{"multipleOf":5}""", true)]
    [InlineData("12", """{"multipleOf":0}""", true)]
    public void MultipleOf(string instanceJson, string schemaJson, bool expected)
    {
        Assert.Equal(expected, Valid(instanceJson, schemaJson));
    }

    [Theory]
    [InlineData("[1]", """{"minItems":2}""", false)]
    [InlineData("[1,2]", """{"minItems":2}""", true)]
    [InlineData("[1,2]", """{"maxItems":1}""", false)]
    [InlineData("[1]", """{"maxItems":1}""", true)]
    [InlineData("[1,1]", """{"uniqueItems":true}""", false)]
    [InlineData("[1,\"1\"]", """{"uniqueItems":true}""", true)]
    [InlineData("[1,\"x\"]", """{"items":{"type":"integer"}}""", false)]
    [InlineData("[1,2]", """{"items":{"type":"integer"}}""", true)]
    public void Arrays(string instanceJson, string schemaJson, bool expected)
    {
        Assert.Equal(expected, Valid(instanceJson, schemaJson));
    }

    [Theory]
    [InlineData("{}", """{"minProperties":1}""", false)]
    [InlineData("{\"a\":1}", """{"minProperties":1}""", true)]
    [InlineData("{\"a\":1,\"b\":2}", """{"maxProperties":1}""", false)]
    [InlineData("{\"a\":1}", """{"maxProperties":1}""", true)]
    [InlineData("{\"a\":1,\"z\":2}", """{"properties":{"a":{}},"additionalProperties":false}""", false)]
    [InlineData("{\"a\":1}", """{"properties":{"a":{}},"additionalProperties":false}""", true)]
    [InlineData("{\"a\":1,\"z\":\"x\"}", """{"properties":{"a":{}},"additionalProperties":{"type":"integer"}}""", false)]
    [InlineData("{\"a\":1,\"z\":2}", """{"properties":{"a":{}},"additionalProperties":{"type":"integer"}}""", true)]
    [InlineData("{}", """{"required":["a"]}""", false)]
    [InlineData("{\"a\":null}", """{"required":["a"]}""", true)]
    public void Objects(string instanceJson, string schemaJson, bool expected)
    {
        Assert.Equal(expected, Valid(instanceJson, schemaJson));
    }

    [Fact]
    public void ConstAndEnum_UseDeepEquality()
    {
        const string schema = """{"const":{"a":[1,2]}}""";

        Assert.True(Valid("""{"a":[1,2]}""", schema));
        Assert.False(Valid("""{"a":[2,1]}""", schema));
        Assert.True(Valid("null", """{"enum":[1,"a",null]}"""));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("\"text\"")]
    [InlineData("{\"any\":[1]}")]
    public void BooleanSchemas_FalseRejectsEverything(string instanceJson)
    {
        Assert.False(Valid(instanceJson, "false"));
    }

    [Theory]
    [InlineData("1")]
    [InlineData("\"text\"")]
    [InlineData("{\"any\":[1]}")]
    public void BooleanSchemas_TrueAcceptsEverything(string instanceJson)
    {
        Assert.True(Valid(instanceJson, "true"));
    }

    [Fact]
    public void BooleanPropertySchemas_ApplyPerProperty()
    {
        Assert.False(Valid("""{"p":1}""", """{"properties":{"p":false}}"""));
        Assert.True(Valid("""{"p":1}""", """{"properties":{"p":true}}"""));
    }

    [Theory]
    [InlineData("\"abc\"", """{"not":{"type":"string"}}""", false)]
    [InlineData("1", """{"not":{"type":"string"}}""", true)]
    [InlineData("\"x\"", """{"not":{"const":"x"}}""", false)]
    public void Not_RejectsMatchingValues(string instanceJson, string schemaJson, bool expected)
    {
        Assert.Equal(expected, Valid(instanceJson, schemaJson));
    }

    [Theory]
    [InlineData("\"anything\"")]
    [InlineData("\"\"")]
    public void InvalidPattern_IsIgnored(string instanceJson)
    {
        Assert.True(Valid(instanceJson, """{"pattern":"("}"""));
    }

    [Fact]
    public void CatastrophicPattern_TimesOutAndIsTreatedAsValid()
    {
        var value = new string('a', 40) + "!";
        var instance = JsonValue.Create(value);
        var schema = JsonNode.Parse("""{"pattern":"^(a+)+$"}""");

        var stopwatch = Stopwatch.StartNew();
        var valid = JsonSchemaValidator.IsValid(instance, schema);
        stopwatch.Stop();

        Assert.True(valid);
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2), $"Validation took {stopwatch.Elapsed}.");
    }

    [Fact]
    public void TypeMismatch_ReportsSingleErrorAndStops()
    {
        var errors = JsonSchemaValidator.Validate(JsonValue.Create(5), JsonNode.Parse("""{"type":"string","minLength":3}"""));

        var error = Assert.Single(errors);
        Assert.Contains("expected string but got integer", error);
    }

    [Fact]
    public void ErrorPaths_PointToNestedLocation()
    {
        var instance = JsonNode.Parse("""{"filters":{"tags":["a",2]}}""");
        var schema = JsonNode.Parse("""{"type":"object","properties":{"filters":{"type":"object","properties":{"tags":{"type":"array","items":{"type":"string"}}}}}}""");

        var errors = JsonSchemaValidator.Validate(instance, schema);

        var error = Assert.Single(errors);
        Assert.StartsWith("$.filters.tags[1]:", error);
    }

    [Fact]
    public void MultipleErrors_AreAllCollected()
    {
        var instance = JsonNode.Parse("""{"n":11}""");
        var schema = JsonNode.Parse("""{"type":"object","required":["a"],"properties":{"n":{"maximum":10}}}""");

        var errors = JsonSchemaValidator.Validate(instance, schema);

        Assert.Equal(2, errors.Count);
    }
}
