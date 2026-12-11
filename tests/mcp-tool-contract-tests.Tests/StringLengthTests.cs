using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class StringLengthTests
{
    private const string FamilyEmoji = "\U0001F468\u200D\U0001F469\u200D\U0001F467";

    [Theory]
    [InlineData("abc", "maxLength", 3, true)]
    [InlineData("abcd", "maxLength", 3, false)]
    [InlineData(FamilyEmoji, "maxLength", 3, false)]
    [InlineData(FamilyEmoji, "maxLength", 5, true)]
    [InlineData("e\u0301", "minLength", 2, true)]
    [InlineData("\U0001F600", "maxLength", 1, true)]
    [InlineData("\U0001F600", "minLength", 2, false)]
    [InlineData("", "minLength", 1, false)]
    public void Validator_LengthCountsCodePoints(string value, string keyword, int limit, bool expectedValid)
    {
        var schema = new JsonObject { ["type"] = "string", [keyword] = limit };

        Assert.Equal(expectedValid, JsonSchemaValidator.IsValid(JsonValue.Create(value), schema));
    }
}
