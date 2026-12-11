using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class SnapshotEncodingTests
{
    private static JsonObject Tool(string description, JsonObject? inputSchema = null) => new()
    {
        ["name"] = "search",
        ["description"] = description,
        ["inputSchema"] = inputSchema ?? new JsonObject { ["type"] = "object" },
    };

    private static ToolSchemaSnapshot Snap(params JsonObject[] tools) => ToolSchemaSnapshot.Create("srv", tools, [], []);

    private static string SnapshotText(string escapedDescription) =>
        """{"formatVersion":1,"server":"srv","tools":{"search":{"description":"DESC","inputSchema":{"type":"object"}}},"prompts":{},"resources":{}}"""
            .Replace("DESC", escapedDescription, StringComparison.Ordinal);

    [Fact]
    public void ToJson_KeepsNonAsciiDescriptionsLiteral()
    {
        var json = Snap(Tool("Поиск заказов 检索")).ToJson();

        Assert.Contains("Поиск заказов 检索", json, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\u04", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ToJson_KeepsApostropheAndHtmlCharactersLiteral()
    {
        var json = Snap(Tool("it's <b>fast</b> & simple")).ToJson();

        Assert.Contains("it's <b>fast</b> & simple", json, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\u0027", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\u003C", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(@"\u0026", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ToJson_KeepsPlusInPattern()
    {
        var schema = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["phone"] = new JsonObject { ["type"] = "string", ["pattern"] = @"^\+?[0-9]+$" },
            },
        };

        var json = Snap(Tool("call", schema)).ToJson();

        Assert.Contains(@"^\\+?[0-9]+$", json, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\u002B", json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ToJson_StillEscapesQuotesAndControlCharacters()
    {
        const string description = "say \"hi\"\tthere";

        var json = Snap(Tool(description)).ToJson();

        Assert.Contains(@"say \""hi\""\tthere", json, StringComparison.Ordinal);
        var parsed = JsonNode.Parse(json);
        Assert.NotNull(parsed);
        Assert.Equal(description, parsed["tools"]!["search"]!["description"]!.GetValue<string>());
    }

    [Fact]
    public void Parse_RoundTripsNonAscii()
    {
        const string description = "Поиск заказов 检索";
        var original = Snap(Tool(description));

        var reparsed = ToolSchemaSnapshot.Parse(original.ToJson());

        Assert.Equal(description, reparsed.Tools["search"]["description"]!.GetValue<string>());
        Assert.Empty(ContractVerifier.Compare(original, reparsed).Changes);
    }

    [Fact]
    public void Parse_AcceptsOldEscapedForm()
    {
        // "Поиск заказов" written with the \u escapes the default encoder used to produce.
        const string escaped = @"\u041F\u043E\u0438\u0441\u043A \u0437\u0430\u043A\u0430\u0437\u043E\u0432";
        var literal = Snap(Tool("Поиск заказов"));

        var fromOldForm = ToolSchemaSnapshot.Parse(SnapshotText(escaped));

        Assert.Equal(literal.ToJson(), fromOldForm.ToJson());
        Assert.Empty(ContractVerifier.Compare(fromOldForm, literal).Changes);
    }
}
