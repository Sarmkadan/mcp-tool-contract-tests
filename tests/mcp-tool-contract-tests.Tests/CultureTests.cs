using System.Globalization;
using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

// CurrentCulture is process-wide state seen by every test on the thread that sets it, so these tests run alone
// in their collection and restore the previous culture in finally.
[Collection("CurrentCulture")]
public sealed class CultureTests
{
    [Fact]
    public void Validator_Messages_UseInvariantDecimalSeparator_InDeDE()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal(",", CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator);

            var schema = JsonNode.Parse("""{"minimum":0.5,"maximum":0.1,"exclusiveMinimum":0.75,"exclusiveMaximum":0.2,"multipleOf":0.5}""");
            var errors = JsonSchemaValidator.Validate(JsonValue.Create(0.25), schema);

            Assert.Contains("$: 0.25 is less than minimum 0.5", errors);
            Assert.Contains("$: 0.25 is greater than maximum 0.1", errors);
            Assert.Contains("$: 0.25 must be greater than 0.75", errors);
            Assert.Contains("$: 0.25 must be less than 0.2", errors);
            Assert.Contains("$: 0.25 is not a multiple of 0.5", errors);
            Assert.All(errors, e => Assert.DoesNotContain(',', e));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void ContractVerifier_BoundChange_Message_UsesInvariantCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var before = Snapshot("""{"type":"object","properties":{"a":{"type":"number","minimum":0.5}}}""");
            var after = Snapshot("""{"type":"object","properties":{"a":{"type":"number","minimum":1.5}}}""");

            var report = ContractVerifier.Compare(before, after);

            Assert.Contains(report.Changes, c => c.Message == "minimum changed from 0.5 to 1.5");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public async Task Conformance_ProgressMessage_UsesInvariantCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var server = new FakeMcpServer();
            server.Tools.Add(new FakeTool(FakeMcpServer.Tool("fractional", "{}"), async (_, ctx) =>
            {
                await ctx.ReportProgress(1.5, null);
                await ctx.ReportProgress(0.5, null);
                return FakeMcpServer.TextResult("done");
            }));
            await using var s = await McpServerUnderTest.StartAsync(server.RunAsync);

            var report = await s.RunConformanceAsync(new ConformanceOptions { ProgressTool = "fractional" });

            Assert.Equal(ConformanceStatus.Failed, report["progress"].Status);
            Assert.Equal("progress must increase, got 0.5 after 1.5", report["progress"].Detail);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Json_Num_IgnoresCurrentCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("fr-FR");
            Assert.Equal(",", CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator);

            Assert.Equal("1.5", Json.Num(1.5));
            Assert.Equal("-3.25", Json.Num(-3.25));
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Theory]
    [InlineData(1e-7)]
    [InlineData(1e21)]
    [InlineData(-3.25)]
    public void Json_Num_RoundTrips(double value)
    {
        var text = Json.Num(value);

        Assert.Equal(value, double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture));
    }

    private static ToolSchemaSnapshot Snapshot(string inputSchema)
    {
        var tool = new JsonObject { ["name"] = "t", ["inputSchema"] = JsonNode.Parse(inputSchema) };
        return ToolSchemaSnapshot.Create("s", [tool], [], []);
    }
}
