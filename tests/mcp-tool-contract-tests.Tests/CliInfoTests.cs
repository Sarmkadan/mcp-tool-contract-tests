using McpContract.Cli;

namespace McpToolContractTests.Tests;

public sealed class CliInfoTests
{
    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    [InlineData("help")]
    public void Help_FirstToken_PrintsUsageAndReturnsZero(string flag)
    {
        using var output = new StringWriter();

        var result = CliInfo.TryHandle([flag], output);

        Assert.Equal(0, result);
        Assert.Contains("Usage:", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Help_AfterCommand_ReturnsZero()
    {
        using var output = new StringWriter();

        var result = CliInfo.TryHandle(["verify", "--help"], output);

        Assert.Equal(0, result);
        Assert.Contains("Usage:", output.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("verify", "--", "node", "--help")]
    [InlineData("verify", "node", "--help")]
    public void Help_BelongingToServer_IsNotIntercepted(params string[] args)
    {
        using var output = new StringWriter();

        Assert.Null(CliInfo.TryHandle(args, output));
        Assert.Empty(output.ToString());
    }

    [Fact]
    public void Version_PrintsSemanticVersion()
    {
        using var output = new StringWriter();

        var result = CliInfo.TryHandle(["--version"], output);
        var text = output.ToString();

        Assert.Equal(0, result);
        Assert.Matches(@"^\d+\.\d+\.\d+", text);
        Assert.DoesNotContain("+", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Parse_EqualsSyntax_IsAccepted()
    {
        var args = CliArguments.Parse(
            ["verify", "--fuzz=5", "--snapshots=snaps", "--timeout=250", "--", "node"],
            out var error);

        Assert.Null(error);
        Assert.NotNull(args);
        Assert.Equal(5, args.FuzzIterations);
        Assert.Equal("snaps", args.SnapshotDirectory);
        Assert.Equal(TimeSpan.FromMilliseconds(250), args.Timeout);
    }

    [Fact]
    public void Parse_FlagWithValue_IsError()
    {
        Assert.Null(CliArguments.Parse(["verify", "--strict=true", "x"], out var error));
        Assert.Equal("Option '--strict' does not take a value.", error);
    }

    [Fact]
    public void Parse_EmptyInlineValue_IsError()
    {
        Assert.Null(CliArguments.Parse(["verify", "--snapshots=", "x"], out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public void Parse_EqualsInServerArguments_IsPassedThrough()
    {
        var args = CliArguments.Parse(["verify", "--", "node", "--fuzz=1"], out var error);

        Assert.Null(error);
        Assert.NotNull(args);
        Assert.Equal(["--fuzz=1"], args.ExecutableArguments);
    }
}
