using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class SnapshotParseSectionTests
{
    private static JsonObject Tool(string name) => new()
    {
        ["name"] = name,
        ["description"] = "d",
        ["inputSchema"] = new JsonObject { ["type"] = "object" },
    };

    [Theory]
    [InlineData("""{"formatVersion":1,"tools":[]}""", "tools")]
    [InlineData("""{"formatVersion":1,"tools":null}""", "tools")]
    [InlineData("""{"formatVersion":1,"prompts":"x"}""", "prompts")]
    [InlineData("""{"formatVersion":1,"resources":5}""", "resources")]
    public void Parse_SectionOfWrongKind_ThrowsFormatException(string json, string section)
    {
        var ex = Assert.Throws<FormatException>(() => ToolSchemaSnapshot.Parse(json));

        Assert.Contains(section, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_MissingSections_YieldEmptySnapshot()
    {
        var snapshot = ToolSchemaSnapshot.Parse("""{"formatVersion":1}""");

        Assert.Empty(snapshot.Tools);
        Assert.Empty(snapshot.Prompts);
        Assert.Empty(snapshot.Resources);
    }

    [Fact]
    public void Parse_EntryThatIsNotAnObject_StillThrowsFormatException()
    {
        var ex = Assert.Throws<FormatException>(() => ToolSchemaSnapshot.Parse("""{"formatVersion":1,"tools":{"a":1}}"""));

        Assert.Contains("tools/a", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_DuplicateEntryInSection_NeverThrowsArgumentException()
    {
        // Runtime behaviour for duplicate keys differs between .NET versions, so accept either outcome
        // as long as the failure is the documented FormatException.
        var ex = Record.Exception(() => ToolSchemaSnapshot.Parse("""{"formatVersion":1,"tools":{"a":{},"a":{}}}"""));

        Assert.True(ex is null or FormatException, $"Unexpected exception: {ex}");
    }

    [Fact]
    public void Parse_RandomlyTruncatedSnapshot_OnlyThrowsFormatException()
    {
        var json = ToolSchemaSnapshot.Create("srv", [Tool("alpha"), Tool("beta")], [], []).ToJson();

        for (var length = 0; length < json.Length; length += 7)
        {
            var ex = Record.Exception(() => ToolSchemaSnapshot.Parse(json[..length]));

            Assert.True(ex is null or FormatException, $"Prefix of length {length} threw {ex?.GetType()}.");
        }
    }
}
