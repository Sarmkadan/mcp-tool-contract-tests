using System.Diagnostics;
using McpContract.Cli;

namespace McpToolContractTests.Tests;

public sealed class CliErrorHandlingTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mcp-contract-cli-errors-" + Guid.NewGuid().ToString("N"));

    public CliErrorHandlingTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task Verify_CorruptSnapshot_ReturnsUsageError()
    {
        if (!ShellServer.Available)
        {
            return;
        }

        await File.WriteAllTextAsync(Path.Combine(_dir, "mcp-contract.snapshot.json"), "not json");
        using var err = new StringWriter();

        var code = await ContractCommand.RunAsync(
            ["verify", "--snapshots", _dir, "--fuzz", "0", "--no-conformance", "--", "/bin/sh", "-c", ShellServer.Script()],
            TextWriter.Null, err, CancellationToken.None);

        Assert.Equal(ContractCommand.UsageError, code);
        Assert.StartsWith("Snapshot error:", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Verify_SnapshotFromNewerVersion_ReturnsUsageError()
    {
        if (!ShellServer.Available)
        {
            return;
        }

        await File.WriteAllTextAsync(Path.Combine(_dir, "mcp-contract.snapshot.json"), """{"formatVersion":99}""");
        using var err = new StringWriter();

        var code = await ContractCommand.RunAsync(
            ["verify", "--snapshots", _dir, "--fuzz", "0", "--no-conformance", "--", "/bin/sh", "-c", ShellServer.Script()],
            TextWriter.Null, err, CancellationToken.None);

        Assert.Equal(ContractCommand.UsageError, code);
        Assert.StartsWith("Snapshot error:", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Snapshot_OutPathIsDirectory_ReturnsUsageError()
    {
        if (!ShellServer.Available)
        {
            return;
        }

        using var err = new StringWriter();

        var code = await ContractCommand.RunAsync(
            ["snapshot", "--out", _dir, "--", "/bin/sh", "-c", ShellServer.Script()],
            TextWriter.Null, err, CancellationToken.None);

        Assert.Equal(ContractCommand.UsageError, code);
        Assert.StartsWith("Snapshot error:", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_PreCancelledToken_Returns130()
    {
        if (!ShellServer.Available)
        {
            return;
        }

        using var err = new StringWriter();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var code = await ContractCommand.RunAsync(
            ["verify", "--snapshots", _dir, "--fuzz", "0", "--no-conformance", "--", "/bin/sh", "-c", ShellServer.Script()],
            TextWriter.Null, err, cts.Token);

        Assert.Equal(ContractCommand.Cancelled, code);
        Assert.Contains("Cancelled", err.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Run_CancelledWhileServerSilent_Returns130Quickly()
    {
        if (!ShellServer.Available)
        {
            return;
        }

        using var err = new StringWriter();
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var clock = Stopwatch.StartNew();

        var code = await ContractCommand.RunAsync(
            ["snapshot", "--", "/bin/sh", "-c", "sleep 30"],
            TextWriter.Null, err, cts.Token);

        clock.Stop();
        Assert.Equal(ContractCommand.Cancelled, code);
        Assert.Contains("Cancelled", err.ToString(), StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"Took {clock.Elapsed}.");
    }

    [Fact]
    public async Task Verify_HealthyServer_StillReturnsZero()
    {
        if (!ShellServer.Available)
        {
            return;
        }

        using var output = new StringWriter();

        var code = await ContractCommand.RunAsync(
            ["verify", "--snapshots", _dir, "--fuzz", "0", "--no-conformance", "--", "/bin/sh", "-c", ShellServer.Script()],
            output, TextWriter.Null, CancellationToken.None);

        Assert.Equal(ContractCommand.Success, code);
        Assert.Contains("RESULT: PASS", output.ToString(), StringComparison.Ordinal);
    }
}
