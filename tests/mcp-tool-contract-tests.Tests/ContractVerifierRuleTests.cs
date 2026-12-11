using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class ContractVerifierRuleTests
{
    private static ToolSchemaSnapshot Snap(params JsonObject[] tools) => ToolSchemaSnapshot.Create("s", tools, [], []);

    private static ToolSchemaSnapshot Schema(string inputSchema, string? outputSchema = null)
    {
        var tool = new JsonObject { ["name"] = "t", ["inputSchema"] = JsonNode.Parse(inputSchema) };
        if (outputSchema is not null)
        {
            tool["outputSchema"] = JsonNode.Parse(outputSchema);
        }

        return Snap(tool);
    }

    private static ContractReport Diff(string before, string after) => ContractVerifier.Compare(Schema(before), Schema(after));

    private static ToolSchemaSnapshot Prompts(string prompt)
        => ToolSchemaSnapshot.Create("s", [], [JsonNode.Parse(prompt)!.AsObject()], []);

    private static ToolSchemaSnapshot Resources(string resource)
        => ToolSchemaSnapshot.Create("s", [], [], [JsonNode.Parse(resource)!.AsObject()]);

    [Fact]
    public void PatternIntroduced_IsBreaking_Removed_IsAdditive()
    {
        const string plain = """{"type":"object","properties":{"s":{"type":"string"}}}""";
        const string patterned = """{"type":"object","properties":{"s":{"type":"string","pattern":"^a"}}}""";

        var introduced = Assert.Single(Diff(plain, patterned).Changes);
        Assert.Equal(ChangeSeverity.Breaking, introduced.Severity);
        Assert.Equal("tools/t/inputSchema/properties/s", introduced.Path);
        Assert.StartsWith("pattern changed from null to ", introduced.Message, StringComparison.Ordinal);

        var removed = Assert.Single(Diff(patterned, plain).Changes);
        Assert.Equal(ChangeSeverity.Additive, removed.Severity);
        Assert.Equal("pattern removed", removed.Message);
    }

    [Fact]
    public void FormatChanged_IsBreaking()
    {
        var change = Assert.Single(Diff(
            """{"type":"object","properties":{"d":{"type":"string","format":"date"}}}""",
            """{"type":"object","properties":{"d":{"type":"string","format":"date-time"}}}""").Changes);

        Assert.Equal(ChangeSeverity.Breaking, change.Severity);
        Assert.Equal("tools/t/inputSchema/properties/d", change.Path);
    }

    [Fact]
    public void MultipleOfIntroduced_IsBreaking()
    {
        var change = Assert.Single(Diff(
            """{"type":"object","properties":{"n":{"type":"integer"}}}""",
            """{"type":"object","properties":{"n":{"type":"integer","multipleOf":5}}}""").Changes);

        Assert.Equal(ChangeSeverity.Breaking, change.Severity);
        Assert.Equal("tools/t/inputSchema/properties/n", change.Path);
    }

    [Fact]
    public void ConstChanged_IsBreaking()
    {
        var change = Assert.Single(Diff(
            """{"type":"object","properties":{"k":{"const":"a"}}}""",
            """{"type":"object","properties":{"k":{"const":"b"}}}""").Changes);

        Assert.Equal(ChangeSeverity.Breaking, change.Severity);
        Assert.Equal("const value changed", change.Message);
    }

    [Fact]
    public void ItemsTypeNarrowed_ReportsItemsPath()
    {
        var report = Diff(
            """{"type":"object","properties":{"tags":{"type":"array","items":{"type":["string","null"]}}}}""",
            """{"type":"object","properties":{"tags":{"type":"array","items":{"type":"string"}}}}""");

        var change = Assert.Single(report.Breaking);
        Assert.EndsWith("/properties/tags/items", change.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void ItemsSchemaIntroduced_IsBreaking_Removed_IsAdditive()
    {
        const string bare = """{"type":"object","properties":{"tags":{"type":"array"}}}""";
        const string typed = """{"type":"object","properties":{"tags":{"type":"array","items":{"type":"string"}}}}""";

        var introduced = Assert.Single(Diff(bare, typed).Changes);
        Assert.Equal(ChangeSeverity.Breaking, introduced.Severity);
        Assert.Equal("schema was introduced", introduced.Message);

        var removed = Assert.Single(Diff(typed, bare).Changes);
        Assert.Equal(ChangeSeverity.Additive, removed.Severity);
        Assert.Equal("schema was removed", removed.Message);
    }

    [Fact]
    public void UndeclaredPropertyBecomingRequired_IsBreaking()
    {
        var change = Assert.Single(Diff("""{"type":"object"}""", """{"type":"object","required":["ghost"]}""").Changes);

        Assert.Equal(ChangeSeverity.Breaking, change.Severity);
        Assert.EndsWith("/required/ghost", change.Path, StringComparison.Ordinal);
    }

    [Fact]
    public void BooleanPropertySchemaChanged_IsBreaking()
    {
        var change = Assert.Single(Diff(
            """{"type":"object","properties":{"p":true}}""",
            """{"type":"object","properties":{"p":false}}""").Changes);

        Assert.Equal(ChangeSeverity.Breaking, change.Severity);
        Assert.StartsWith("schema changed from true to false", change.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExclusiveMinimumRaised_IsBreaking()
    {
        var change = Assert.Single(Diff(
            """{"type":"object","properties":{"n":{"type":"number","exclusiveMinimum":0}}}""",
            """{"type":"object","properties":{"n":{"type":"number","exclusiveMinimum":5}}}""").Changes);

        Assert.Equal(ChangeSeverity.Breaking, change.Severity);
    }

    [Fact]
    public void MaxItemsLowered_IsBreaking()
    {
        var change = Assert.Single(Diff(
            """{"type":"object","properties":{"tags":{"type":"array","maxItems":10}}}""",
            """{"type":"object","properties":{"tags":{"type":"array","maxItems":5}}}""").Changes);

        Assert.Equal(ChangeSeverity.Breaking, change.Severity);
    }

    [Fact]
    public void MinPropertiesLowered_IsAdditive()
    {
        var change = Assert.Single(Diff(
            """{"type":"object","minProperties":2}""",
            """{"type":"object","minProperties":1}""").Changes);

        Assert.Equal(ChangeSeverity.Additive, change.Severity);
    }

    [Fact]
    public void OutputSchemaRemoved_IsBreaking_Introduced_IsAdditive()
    {
        const string input = """{"type":"object"}""";
        const string output = """{"type":"object"}""";

        var removed = Assert.Single(ContractVerifier.Compare(Schema(input, output), Schema(input)).Changes);
        Assert.Equal(ChangeSeverity.Breaking, removed.Severity);
        Assert.Equal("tools/t/outputSchema", removed.Path);

        var introduced = Assert.Single(ContractVerifier.Compare(Schema(input), Schema(input, output)).Changes);
        Assert.Equal(ChangeSeverity.Additive, introduced.Severity);
        Assert.Equal("tools/t/outputSchema", introduced.Path);
    }

    [Fact]
    public void OutputSchema_NewProperty_IsAdditive_RemovedProperty_IsBreaking()
    {
        const string input = """{"type":"object"}""";
        const string withCount = """{"type":"object","properties":{"count":{"type":"integer"}}}""";
        const string withCountAndMore = """{"type":"object","properties":{"count":{"type":"integer"},"more":{"type":"string"}}}""";

        var added = Assert.Single(ContractVerifier.Compare(Schema(input, withCount), Schema(input, withCountAndMore)).Changes);
        Assert.Equal(ChangeSeverity.Additive, added.Severity);
        Assert.Equal("tools/t/outputSchema/properties/more", added.Path);

        var removed = Assert.Single(ContractVerifier.Compare(Schema(input, withCountAndMore), Schema(input, withCount)).Changes);
        Assert.Equal(ChangeSeverity.Breaking, removed.Severity);
        Assert.Equal("tools/t/outputSchema/properties/more", removed.Path);
    }

    [Fact]
    public void PromptArgumentRemoved_IsBreaking()
    {
        var change = Assert.Single(ContractVerifier.Compare(
            Prompts("""{"name":"p","arguments":[{"name":"a"}]}"""),
            Prompts("""{"name":"p","arguments":[]}""")).Changes);

        Assert.Equal(ChangeSeverity.Breaking, change.Severity);
        Assert.Equal("prompts/p/arguments/a", change.Path);
    }

    [Fact]
    public void PromptArgumentBecameRequired_IsBreaking()
    {
        var change = Assert.Single(ContractVerifier.Compare(
            Prompts("""{"name":"p","arguments":[{"name":"a"}]}"""),
            Prompts("""{"name":"p","arguments":[{"name":"a","required":true}]}""")).Changes);

        Assert.Equal(ChangeSeverity.Breaking, change.Severity);
        Assert.Equal("prompts/p/arguments/a", change.Path);
    }

    [Fact]
    public void PromptArgumentBecameOptional_IsAdditive()
    {
        var change = Assert.Single(ContractVerifier.Compare(
            Prompts("""{"name":"p","arguments":[{"name":"a","required":true}]}"""),
            Prompts("""{"name":"p","arguments":[{"name":"a"}]}""")).Changes);

        Assert.Equal(ChangeSeverity.Additive, change.Severity);
        Assert.Equal("prompts/p/arguments/a", change.Path);
    }

    [Fact]
    public void NewRequiredPromptArgument_IsBreaking()
    {
        var change = Assert.Single(ContractVerifier.Compare(
            Prompts("""{"name":"p","arguments":[]}"""),
            Prompts("""{"name":"p","arguments":[{"name":"b","required":true}]}""")).Changes);

        Assert.Equal(ChangeSeverity.Breaking, change.Severity);
        Assert.Equal("prompts/p/arguments/b", change.Path);
    }

    [Fact]
    public void NewOptionalPromptArgument_IsAdditive()
    {
        var change = Assert.Single(ContractVerifier.Compare(
            Prompts("""{"name":"p","arguments":[]}"""),
            Prompts("""{"name":"p","arguments":[{"name":"b"}]}""")).Changes);

        Assert.Equal(ChangeSeverity.Additive, change.Severity);
        Assert.Equal("prompts/p/arguments/b", change.Path);
    }

    [Fact]
    public void ResourceMimeTypeChanged_IsBreaking()
    {
        var change = Assert.Single(ContractVerifier.Compare(
            Resources("""{"uri":"mem://x","name":"x","mimeType":"text/plain"}"""),
            Resources("""{"uri":"mem://x","name":"x","mimeType":"text/markdown"}""")).Changes);

        Assert.Equal(ChangeSeverity.Breaking, change.Severity);
        Assert.Equal("resources/mem://x", change.Path);
    }

    [Fact]
    public void ResourceNameChanged_IsInfo()
    {
        var change = Assert.Single(ContractVerifier.Compare(
            Resources("""{"uri":"mem://x","name":"x"}"""),
            Resources("""{"uri":"mem://x","name":"renamed"}""")).Changes);

        Assert.Equal(ChangeSeverity.Info, change.Severity);
    }

    [Fact]
    public void ResourceRemoved_IsBreaking()
    {
        var change = Assert.Single(ContractVerifier.Compare(
            Resources("""{"uri":"mem://x","name":"x"}"""),
            ToolSchemaSnapshot.Create("s", [], [], [])).Changes);

        Assert.Equal(ChangeSeverity.Breaking, change.Severity);
        Assert.Equal("resources/mem://x", change.Path);
    }

    [Fact]
    public void Report_OrdersBreakingFirstThenByPath()
    {
        var report = new ContractReport(
        [
            new ContractChange(ChangeSeverity.Info, "tools/a", "info"),
            new ContractChange(ChangeSeverity.Breaking, "tools/z", "breaking z"),
            new ContractChange(ChangeSeverity.Additive, "tools/m", "additive"),
            new ContractChange(ChangeSeverity.Breaking, "tools/b", "breaking b"),
        ]);

        Assert.Collection(report.Changes,
            c => Assert.Equal("tools/b", c.Path),
            c => Assert.Equal("tools/z", c.Path),
            c => Assert.Equal("tools/m", c.Path),
            c => Assert.Equal("tools/a", c.Path));
    }

    [Fact]
    public void Report_Format_HeaderCountsEachSeverity()
    {
        var report = new ContractReport(
        [
            new ContractChange(ChangeSeverity.Breaking, "tools/a", "x"),
            new ContractChange(ChangeSeverity.Additive, "tools/b", "y"),
            new ContractChange(ChangeSeverity.Info, "tools/c", "z"),
        ]);

        var firstLine = report.Format().Split('\n')[0];

        Assert.Equal("1 breaking, 1 additive, 1 informational change(s)", firstLine);
    }

    [Fact]
    public void Report_Format_NoChanges()
    {
        Assert.Equal("No contract changes.\n", new ContractReport([]).Format());
    }

    [Fact]
    public void Compare_NullArguments_Throw()
    {
        var snapshot = Snap();

        Assert.Throws<ArgumentNullException>(() => ContractVerifier.Compare(null!, snapshot));
        Assert.Throws<ArgumentNullException>(() => ContractVerifier.Compare(snapshot, null!));
    }
}
