using System.Text;
using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public sealed class SnapshotSaveTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "mcp-contract-save-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }

    [Fact]
    public async Task Save_ReplacesExistingFile_AndLeavesNoTempFiles()
    {
        var path = Path.Combine(_dir, "snap.json");
        var a = Snap("first");
        var b = Snap("second");

        await a.SaveAsync(path);
        await b.SaveAsync(path);

        Assert.Equal(b.ToJson() + "\n", await File.ReadAllTextAsync(path));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Save_CancelledToken_KeepsPreviousContent()
    {
        var path = Path.Combine(_dir, "snap.json");
        var a = Snap("first");
        await a.SaveAsync(path);

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Snap("second").SaveAsync(path, cts.Token));

        Assert.Equal(a.ToJson() + "\n", await File.ReadAllTextAsync(path));
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp"));
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Save_CreatesMissingDirectories()
    {
        var path = Path.Combine(_dir, "one", "two", "snap.json");

        await Snap("first").SaveAsync(path);

        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task Save_ConcurrentWriters_ProduceParsableFile()
    {
        var path = Path.Combine(_dir, "snap.json");
        var candidates = Enumerable.Range(0, 8).Select(i => Snap("candidate-" + i)).ToArray();

        await Task.WhenAll(candidates.Select(s => s.SaveAsync(path)));

        var loaded = await ToolSchemaSnapshot.LoadAsync(path);
        Assert.Contains(candidates, c => c.ToJson() == loaded.ToJson());
        Assert.Single(Directory.GetFiles(_dir));
    }

    [Fact]
    public async Task Save_WritesNoByteOrderMark()
    {
        var path = Path.Combine(_dir, "snap.json");

        await Snap("first").SaveAsync(path);

        var bytes = await File.ReadAllBytesAsync(path);
        Assert.Equal((byte)'{', bytes[0]);
        Assert.Equal((byte)'\n', bytes[^1]);
    }

    private static ToolSchemaSnapshot Snap(string description)
    {
        var tool = new JsonObject
        {
            ["name"] = "echo",
            ["description"] = description,
            ["inputSchema"] = new JsonObject { ["type"] = "object" },
        };
        return ToolSchemaSnapshot.Create("s", [tool], [], []);
    }
}
