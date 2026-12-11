using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class SchemaDiffKeywordTests
{
    private static ToolSchemaSnapshot Schema(string inputSchema, string? outputSchema = null)
    {
        var tool = new JsonObject { ["name"] = "t", ["inputSchema"] = JsonNode.Parse(inputSchema) };
        if (outputSchema is not null)
        {
            tool["outputSchema"] = JsonNode.Parse(outputSchema);
        }

        return ToolSchemaSnapshot.Create("s", [tool], [], []);
    }

    private static ContractReport Diff(string before, string after) => ContractVerifier.Compare(Schema(before), Schema(after));

    [Fact]
    public void UniqueItemsIntroduced_IsBreakingForInput_AdditiveForOutput()
    {
        const string withoutUnique = """{"type":"object","properties":{"tags":{"type":"array","items":{"type":"string"}}}}""";
        const string withUnique = """{"type":"object","properties":{"tags":{"type":"array","items":{"type":"string"},"uniqueItems":true}}}""";

        var input = Diff(withoutUnique, withUnique);
        Assert.Contains(input.Breaking, c => c.Path == "tools/t/inputSchema/properties/tags");

        const string plainInput = """{"type":"object"}""";
        const string plainOutput = """{"type":"array","items":{"type":"string"}}""";
        const string uniqueOutput = """{"type":"array","items":{"type":"string"},"uniqueItems":true}""";

        var output = ContractVerifier.Compare(Schema(plainInput, plainOutput), Schema(plainInput, uniqueOutput));
        Assert.False(output.HasBreakingChanges);
        Assert.Contains(output.Additive, c => c.Path == "tools/t/outputSchema");
    }

    [Fact]
    public void UniqueItemsRemoved_IsAdditiveForInput()
    {
        const string withUnique = """{"type":"object","properties":{"tags":{"type":"array","items":{"type":"string"},"uniqueItems":true}}}""";
        const string withoutUnique = """{"type":"object","properties":{"tags":{"type":"array","items":{"type":"string"}}}}""";

        var report = Diff(withUnique, withoutUnique);

        Assert.False(report.HasBreakingChanges);
        Assert.Contains(report.Additive, c => c.Path == "tools/t/inputSchema/properties/tags");
    }

    [Fact]
    public void NotKeywordAdded_IsBreaking()
    {
        const string before = """{"type":"object","properties":{"role":{"type":"string"}}}""";
        const string after = """{"type":"object","properties":{"role":{"type":"string","not":{"enum":["admin"]}}}}""";

        var report = Diff(before, after);

        Assert.Contains(report.Breaking, c => c.Path == "tools/t/inputSchema/properties/role/not");
    }

    [Fact]
    public void DependentRequiredChanged_IsBreaking()
    {
        const string before = """{"type":"object","properties":{"from":{"type":"string"},"to":{"type":"string"}},"dependentRequired":{"from":["to"]}}""";
        const string after = """{"type":"object","properties":{"from":{"type":"string"},"to":{"type":"string"},"extra":{"type":"string"}},"dependentRequired":{"from":["to","extra"]}}""";

        var report = Diff(before, after);

        Assert.Contains(report.Breaking, c => c.Path == "tools/t/inputSchema/dependentRequired");
    }

    [Fact]
    public void PatternPropertiesChanged_IsBreaking()
    {
        const string before = """{"type":"object","patternProperties":{"^x-":{"type":"string"}}}""";
        const string after = """{"type":"object","patternProperties":{"^x-":{"type":"integer"}}}""";

        var report = Diff(before, after);

        Assert.Contains(report.Breaking, c => c.Path == "tools/t/inputSchema/patternProperties");
    }

    [Fact]
    public void TitleDefaultExamplesChanged_AreInfoOnly()
    {
        const string before = """{"type":"object","properties":{"a":{"type":"string","title":"A","default":"x","examples":["x"]}}}""";
        const string after = """{"type":"object","properties":{"a":{"type":"string","title":"B","default":"y","examples":["y"]}}}""";

        var report = Diff(before, after);

        Assert.False(report.HasBreakingChanges);
        Assert.Equal(3, report.Changes.Count(c => c.Severity == ChangeSeverity.Info));
        Assert.Equal(3, report.Changes.Count);
    }

    [Fact]
    public void RefAndDefsChanges_AreNotReportedHere()
    {
        const string before = """{"type":"object","$defs":{"d":{"type":"string"}}}""";
        const string after = """{"type":"object","$defs":{"d":{"type":"integer"}}}""";

        var report = Diff(before, after);

        Assert.Empty(report.Changes);
    }

    [Fact]
    public void IdenticalSchemasWithUnknownKeyword_NoChange()
    {
        const string schema = """{"type":"object","x-vendor":{"owner":"team"}}""";

        var report = Diff(schema, schema);

        Assert.Empty(report.Changes);
    }
}
