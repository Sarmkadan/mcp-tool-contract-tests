using McpContract.Cli;

namespace McpToolContractTests.Tests;

public sealed class CliTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mcp-contract-cli-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public void Parse_OptionsAndCommand()
    {
        var args = CliArguments.Parse(
            ["verify", "--snapshots", "snaps", "--fuzz", "5", "--seed", "9", "--timeout", "250", "--strict", "--", "node", "server.js", "--port", "1"],
            out var error);

        Assert.Null(error);
        Assert.NotNull(args);
        Assert.Equal("node", args.Executable);
        Assert.Equal(["server.js", "--port", "1"], args.ExecutableArguments);
        Assert.Equal("snaps", args.SnapshotDirectory);
        Assert.Equal(5, args.FuzzIterations);
        Assert.Equal(9, args.Seed);
        Assert.Equal(TimeSpan.FromMilliseconds(250), args.Timeout);
        Assert.True(args.Strict);
    }

    [Theory]
    [InlineData("")]
    [InlineData("explode x")]
    [InlineData("verify")]
    [InlineData("verify --fuzz -1 x")]
    [InlineData("snapshot --update x")]
    public void Parse_InvalidInput_ReturnsError(string input)
    {
        Assert.Null(CliArguments.Parse(input.Split(' ', StringSplitOptions.RemoveEmptyEntries), out var error));
        Assert.False(string.IsNullOrEmpty(error));
    }

    [Fact]
    public async Task Verify_ShellServer_PassesThenDetectsBreakingChange()
    {
        if (!ShellServer.Available)
        {
            return;
        }

        string[] Args(string script) => ["verify", "--snapshots", _dir, "--fuzz", "6", "--timeout", "1000", "--", "/bin/sh", "-c", script];
        using var firstOut = new StringWriter();
        using var secondOut = new StringWriter();

        var first = await ContractCommand.RunAsync(Args(ShellServer.Script()), firstOut, TextWriter.Null, CancellationToken.None);
        var narrowed = ShellServer.EchoTools.Replace("\"required\":[\"text\"]", "\"required\":[\"text\",\"lang\"]", StringComparison.Ordinal)
            .Replace("\"text\":{\"type\":\"string\"}", "\"text\":{\"type\":\"string\"},\"lang\":{\"type\":\"string\"}", StringComparison.Ordinal);
        var second = await ContractCommand.RunAsync(Args(ShellServer.Script(narrowed)), secondOut, TextWriter.Null, CancellationToken.None);

        Assert.Equal(ContractCommand.Success, first);
        Assert.Contains("RESULT: PASS", firstOut.ToString(), StringComparison.Ordinal);
        Assert.Equal(ContractCommand.ContractFailure, second);
        Assert.Contains("new required property", secondOut.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_ServerThatCrashesOnStart_PrintsStderrReason()
    {
        if (!ShellServer.Available)
        {
            return;
        }

        using var err = new StringWriter();

        var code = await ContractCommand.RunAsync(
            ["snapshot", "--", "/bin/sh", "-c", "echo \"Error: Cannot find module 'zod'\" >&2; exit 1"],
            TextWriter.Null, err, CancellationToken.None);

        Assert.Equal(ContractCommand.StartFailure, code);
        Assert.Contains("Cannot find module 'zod'", err.ToString(), StringComparison.Ordinal);
        Assert.Contains("Exit code: 1", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_MissingExecutable_ReturnsStartFailure()
    {
        using var err = new StringWriter();

        var code = await ContractCommand.RunAsync(["snapshot", "/nonexistent/mcp-server-binary"], TextWriter.Null, err, CancellationToken.None);

        Assert.Equal(ContractCommand.StartFailure, code);
        Assert.Contains("Could not start", err.ToString(), StringComparison.Ordinal);
    }
}
