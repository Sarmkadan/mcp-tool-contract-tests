using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class PromptArgumentTests
{
    [Fact]
    public void Create_DuplicatePromptArgument_ThrowsProtocolException()
    {
        var prompt = JsonNode.Parse("""{"name":"p","arguments":[{"name":"a"},{"name":"a","required":true}]}""")!.AsObject();

        var ex = Assert.Throws<McpProtocolException>(() =>
            ToolSchemaSnapshot.Create("s", [], [prompt], []));

        Assert.Contains("'p'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("'a'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Create_PromptArgumentWithoutName_ThrowsProtocolException()
    {
        var prompt = JsonNode.Parse("""{"name":"p","arguments":[{"description":"no name"}]}""")!.AsObject();

        var ex = Assert.Throws<McpProtocolException>(() =>
            ToolSchemaSnapshot.Create("s", [], [prompt], []));

        Assert.Contains("'p'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Compare_SnapshotFileWithDuplicateArguments_DoesNotThrow()
    {
        var baseline = ToolSchemaSnapshot.Parse(
            """{"formatVersion":1,"prompts":{"p":{"arguments":[{"name":"a","required":false},{"name":"a","required":true}]}}}""");
        var prompt = JsonNode.Parse("""{"name":"p","arguments":[{"name":"a"}]}""")!.AsObject();
        var current = ToolSchemaSnapshot.Create("s", [], [prompt], []);

        var report = ContractVerifier.Compare(baseline, current);

        Assert.Empty(report.Changes);
    }

    [Fact]
    public void Create_ValidArguments_AreSortedByName()
    {
        var prompt = JsonNode.Parse("""{"name":"p","arguments":[{"name":"b"},{"name":"a"}]}""")!.AsObject();

        var snapshot = ToolSchemaSnapshot.Create("s", [], [prompt], []);

        var arguments = snapshot.Prompts["p"]["arguments"]!.AsArray();
        Assert.Equal("a", arguments[0]!["name"]!.GetValue<string>());
        Assert.Equal("b", arguments[1]!["name"]!.GetValue<string>());
    }
}
