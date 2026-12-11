using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class ContractVerifierTests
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

    [Fact]
    public void RemovedTool_IsBreaking_AddedTool_IsAdditive()
    {
        var before = Snap(FakeMcpServer.Tool("a", "{}"), FakeMcpServer.Tool("b", "{}"));
        var after = Snap(FakeMcpServer.Tool("a", "{}"), FakeMcpServer.Tool("c", "{}"));

        var report = ContractVerifier.Compare(before, after);

        Assert.Contains(report.Breaking, c => c.Path == "tools/b" && c.Message.Contains("removed", StringComparison.Ordinal));
        Assert.Contains(report.Additive, c => c.Path == "tools/c");
    }

    [Fact]
    public void NewRequiredParameter_IsBreaking()
    {
        var report = Diff("""{"type":"object","properties":{"a":{"type":"string"}}}""",
                          """{"type":"object","properties":{"a":{"type":"string"},"b":{"type":"string"}},"required":["b"]}""");

        var change = Assert.Single(report.Changes);
        Assert.Equal(ChangeSeverity.Breaking, change.Severity);
        Assert.Equal("tools/t/inputSchema/properties/b", change.Path);
    }

    [Fact]
    public void NewOptionalParameter_IsAdditiveOnly()
    {
        var report = Diff("""{"type":"object","properties":{"a":{"type":"string"}}}""",
                          """{"type":"object","properties":{"a":{"type":"string"},"b":{"type":"integer"}}}""");

        Assert.False(report.HasBreakingChanges);
        Assert.Single(report.Additive);
    }

    [Fact]
    public void ExistingParameterBecomingRequired_IsBreaking_AndOptional_IsAdditive()
    {
        const string optional = """{"type":"object","properties":{"a":{"type":"string"}}}""";
        const string required = """{"type":"object","properties":{"a":{"type":"string"}},"required":["a"]}""";

        Assert.True(Diff(optional, required).HasBreakingChanges);
        Assert.False(Diff(required, optional).HasBreakingChanges);
    }

    [Theory]
    [InlineData("number", "integer", true)]
    [InlineData("integer", "number", false)]
    [InlineData("[\"string\",\"null\"]", "\"string\"", true)]
    public void TypeChanges_AreClassifiedByDirection(string before, string after, bool breaking)
    {
        static string Wrap(string t) => t.StartsWith('[') || t.StartsWith('"')
            ? "{\"type\":\"object\",\"properties\":{\"x\":{\"type\":" + t + "}}}"
            : "{\"type\":\"object\",\"properties\":{\"x\":{\"type\":\"" + t + "\"}}}";

        Assert.Equal(breaking, Diff(Wrap(before), Wrap(after)).HasBreakingChanges);
    }

    [Fact]
    public void EnumValueRemoved_IsBreaking_EnumValueAdded_IsAdditive()
    {
        const string ab = """{"type":"object","properties":{"m":{"enum":["a","b"]}}}""";
        const string abc = """{"type":"object","properties":{"m":{"enum":["a","b","c"]}}}""";

        Assert.False(Diff(ab, abc).HasBreakingChanges);
        Assert.True(Diff(abc, ab).HasBreakingChanges);
    }

    [Fact]
    public void TighterBounds_AreBreaking_LooserBounds_AreAdditive()
    {
        const string loose = """{"type":"object","properties":{"n":{"type":"integer","maximum":100},"s":{"type":"string"}}}""";
        const string tight = """{"type":"object","properties":{"n":{"type":"integer","maximum":10},"s":{"type":"string","minLength":3}}}""";

        var tightened = Diff(loose, tight);
        Assert.Equal(2, tightened.Breaking.Count());
        Assert.False(Diff(tight, loose).HasBreakingChanges);
    }

    [Fact]
    public void ClosingAdditionalProperties_IsBreaking()
    {
        Assert.True(Diff("""{"type":"object"}""", """{"type":"object","additionalProperties":false}""").HasBreakingChanges);
    }

    [Fact]
    public void AdditionalPropertiesSchemaIntroduced_IsBreaking()
    {
        var report = Diff("""{"type":"object"}""", """{"type":"object","additionalProperties":{"type":"string"}}""");

        var change = Assert.Single(report.Changes);
        Assert.Equal(ChangeSeverity.Breaking, change.Severity);
        Assert.Equal("additional properties are now restricted by a schema", change.Message);
    }

    [Fact]
    public void AdditionalPropertiesSchemaRemoved_IsAdditive()
    {
        var report = Diff("""{"type":"object","additionalProperties":{"type":"string"}}""", """{"type":"object"}""");

        Assert.False(report.HasBreakingChanges);
        Assert.Single(report.Additive);
    }

    [Fact]
    public void AdditionalPropertiesTrueToSchema_IsBreaking()
    {
        Assert.True(Diff("""{"type":"object","additionalProperties":true}""",
                         """{"type":"object","additionalProperties":{"type":"string"}}""").HasBreakingChanges);
    }

    [Fact]
    public void AdditionalPropertiesSchemaToFalse_IsBreaking()
    {
        Assert.True(Diff("""{"type":"object","additionalProperties":{"type":"string"}}""",
                         """{"type":"object","additionalProperties":false}""").HasBreakingChanges);
    }

    [Fact]
    public void AdditionalPropertiesFalseToSchema_IsAdditive()
    {
        var report = Diff("""{"type":"object","additionalProperties":false}""",
                          """{"type":"object","additionalProperties":{"type":"string"}}""");

        Assert.False(report.HasBreakingChanges);
        Assert.Single(report.Additive);
    }

    [Fact]
    public void OutputSchema_AdditionalPropertiesSchemaRemoved_IsBreaking()
    {
        const string input = """{"type":"object"}""";
        var before = Schema(input, """{"type":"object","additionalProperties":{"type":"string"}}""");
        var after = Schema(input, """{"type":"object"}""");

        Assert.True(ContractVerifier.Compare(before, after).HasBreakingChanges);
    }

    [Fact]
    public void AdditionalPropertiesSchemaNarrowed_RecursesAsBefore()
    {
        var report = Diff("""{"type":"object","additionalProperties":{"type":"string"}}""",
                          """{"type":"object","additionalProperties":{"type":"integer"}}""");

        Assert.All(report.Changes, c => Assert.Equal("tools/t/inputSchema/additionalProperties", c.Path));
        Assert.Contains(report.Breaking, c => c.Message == "type changed from string to integer (narrowed)");
    }

    [Fact]
    public void NestedPropertyRemoval_ReportsFullPath()
    {
        var report = Diff(
            """{"type":"object","properties":{"filter":{"type":"object","properties":{"tag":{"type":"string"}}}}}""",
            """{"type":"object","properties":{"filter":{"type":"object","properties":{}}}}""");

        Assert.Equal("tools/t/inputSchema/properties/filter/properties/tag", Assert.Single(report.Breaking).Path);
    }

    [Fact]
    public void OutputSchema_DirectionIsReversed()
    {
        const string input = """{"type":"object"}""";
        var before = Schema(input, """{"type":"object","properties":{"count":{"type":"integer"}},"required":["count"]}""");
        var droppedGuarantee = Schema(input, """{"type":"object","properties":{"count":{"type":"integer"}}}""");
        var addedField = Schema(input, """{"type":"object","properties":{"count":{"type":"integer"},"more":{"type":"string"}},"required":["count"]}""");

        Assert.True(ContractVerifier.Compare(before, droppedGuarantee).HasBreakingChanges);
        Assert.False(ContractVerifier.Compare(before, addedField).HasBreakingChanges);
    }

    [Fact]
    public void AddedAnyOfBranch_IsAdditiveForInput()
    {
        var report = Diff("""{"anyOf":[{"type":"string"},{"type":"integer"}]}""",
                          """{"anyOf":[{"type":"string"},{"type":"integer"},{"type":"boolean"}]}""");

        Assert.False(report.HasBreakingChanges);
        Assert.Equal("tools/t/inputSchema/anyOf/2", Assert.Single(report.Additive).Path);
    }

    [Fact]
    public void RemovedAnyOfBranch_IsBreakingForInput_AndAdditiveForOutput()
    {
        const string withBoolean = """{"anyOf":[{"type":"string"},{"type":"integer"},{"type":"boolean"}]}""";
        const string withoutBoolean = """{"anyOf":[{"type":"string"},{"type":"integer"}]}""";

        Assert.True(Diff(withBoolean, withoutBoolean).HasBreakingChanges);

        var output = ContractVerifier.Compare(
            Schema("""{"type":"object"}""", withBoolean),
            Schema("""{"type":"object"}""", withoutBoolean));
        Assert.False(output.HasBreakingChanges);
        Assert.Contains(output.Additive, c => c.Path == "tools/t/outputSchema/anyOf/2");
    }

    [Fact]
    public void ReorderedAnyOfBranches_AreNotAChange()
    {
        var report = Diff("""{"anyOf":[{"type":"string"},{"type":"integer"}]}""",
                          """{"anyOf":[{"type":"integer"},{"type":"string"}]}""");

        Assert.Empty(report.Changes);
    }

    [Fact]
    public void NullableTypeArray_IsEquivalentToAnyOfWithNullBranch()
    {
        const string typeArray = """{"type":"object","properties":{"x":{"type":["string","null"]}}}""";
        const string anyOf = """{"type":"object","properties":{"x":{"anyOf":[{"type":"string"},{"type":"null"}]}}}""";

        Assert.Empty(Diff(typeArray, anyOf).Changes);
        Assert.Empty(Diff(anyOf, typeArray).Changes);
    }

    [Fact]
    public void DescriptionChange_IsInformational()
    {
        var before = FakeMcpServer.Tool("a", "{}");
        var after = FakeMcpServer.Tool("a", "{}");
        after["description"] = "Something else";

        var change = Assert.Single(ContractVerifier.Compare(Snap(before), Snap(after)).Changes);

        Assert.Equal(ChangeSeverity.Info, change.Severity);
    }

    [Fact]
    public void PromptsAndResources_AreCompared()
    {
        var before = ToolSchemaSnapshot.Create("s", [],
            [JsonNode.Parse("""{"name":"p","arguments":[{"name":"a"}]}""")!.AsObject()],
            [JsonNode.Parse("""{"uri":"mem://x","name":"x","mimeType":"text/plain"}""")!.AsObject()]);
        var after = ToolSchemaSnapshot.Create("s", [],
            [JsonNode.Parse("""{"name":"p","arguments":[{"name":"a","required":true}]}""")!.AsObject()],
            [JsonNode.Parse("""{"uri":"mem://y","name":"y"}""")!.AsObject()]);

        var report = ContractVerifier.Compare(before, after);

        Assert.Contains(report.Breaking, c => c.Path == "prompts/p/arguments/a");
        Assert.Contains(report.Breaking, c => c.Path == "resources/mem://x");
        Assert.Contains(report.Additive, c => c.Path == "resources/mem://y");
        Assert.Contains("BREAKING", report.Format(), StringComparison.Ordinal);
    }
}
