using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public sealed class McpServerUnderTestTests : IDisposable
{
    private readonly string _snapshotDir = Path.Combine(Path.GetTempPath(), "mcp-contract-tests-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_snapshotDir))
        {
            Directory.Delete(_snapshotDir, recursive: true);
        }
    }

    [Fact]
    public async Task StartAsync_InProcess_PerformsHandshake()
    {
        await using var s = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync);

        Assert.Equal("fake-server", s.ServerName);
        Assert.NotNull(s.Capabilities["tools"]);
        Assert.Equal("2025-06-18", s.InitializeResult!["protocolVersion"]!.GetValue<string>());
    }

    [Fact]
    public async Task ListToolsAsync_FollowsPagination()
    {
        var server = new FakeMcpServer { PageSize = 2 };
        for (var i = 0; i < 5; i++)
        {
            server.Tools.Add(new FakeTool(FakeMcpServer.Tool($"t{i}", "{}"), (_, _) => Task.FromResult(FakeMcpServer.TextResult("x"))));
        }

        await using var s = await McpServerUnderTest.StartAsync(server.RunAsync);
        var tools = await s.ListToolsAsync();

        Assert.Equal(["t0", "t1", "t2", "t3", "t4"], tools.Select(t => t["name"]!.GetValue<string>()));
    }

    [Fact]
    public async Task CallToolAsync_ReturnsResult()
    {
        await using var s = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync);

        var response = await s.CallToolAsync("search", new JsonObject { ["query"] = "pizza", ["limit"] = 3 });

        Assert.True(response.IsSuccess);
        Assert.Equal(3, response.Result!["structuredContent"]!["count"]!.GetValue<long>());
    }

    [Fact]
    public async Task StartAsync_ServerThatNeverAnswers_TimesOut()
    {
        static async Task Silent(Stream input, Stream output, CancellationToken ct)
        {
            using var reader = new StreamReader(input);
            while (await reader.ReadLineAsync(ct) is not null)
            {
            }
        }

        var options = new McpServerOptions { RequestTimeout = TimeSpan.FromMilliseconds(150) };

        await Assert.ThrowsAsync<McpRequestTimeoutException>(() => McpServerUnderTest.StartAsync(Silent, options));
    }

    [Fact]
    public async Task StartAsync_ServerThatThrows_ReportsTransportClosed()
    {
        static Task Broken(Stream input, Stream output, CancellationToken ct) => throw new InvalidOperationException("boot failure");

        await Assert.ThrowsAsync<McpTransportClosedException>(() => McpServerUnderTest.StartAsync(Broken));
    }

    [Fact]
    public async Task VerifySchemasAsync_FirstRunWritesBaseline_ThenPasses()
    {
        await using var s = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync);

        var first = await s.VerifySchemasAsync(_snapshotDir);
        var second = await s.VerifySchemasAsync(_snapshotDir);

        Assert.True(first.BaselineWritten);
        Assert.True(File.Exists(Path.Combine(_snapshotDir, ToolSchemaSnapshot.DefaultFileName)));
        Assert.False(second.BaselineWritten);
        Assert.Empty(second.Changes);
    }

    [Fact]
    public async Task VerifySchemasAsync_BreakingChange_Throws()
    {
        await using (var original = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync))
        {
            await original.VerifySchemasAsync(_snapshotDir);
        }

        var changed = FakeMcpServer.Standard();
        changed.Tools.RemoveAll(t => t.Definition["name"]!.GetValue<string>() == "slow");
        await using var s = await McpServerUnderTest.StartAsync(changed.RunAsync);

        var ex = await Assert.ThrowsAsync<ContractViolationException>(() => s.VerifySchemasAsync(_snapshotDir));

        Assert.Contains(ex.Report.Breaking, c => c.Path == "tools/slow");
    }

    [Fact]
    public async Task VerifySchemasAsync_AdditiveChange_WarnsWithoutThrowing()
    {
        await using (var original = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync))
        {
            await original.VerifySchemasAsync(_snapshotDir);
        }

        var extended = FakeMcpServer.Standard();
        extended.Tools.Add(new FakeTool(FakeMcpServer.Tool("extra", "{}"), (_, _) => Task.FromResult(FakeMcpServer.TextResult("x"))));
        var warnings = new List<string>();
        await using var s = await McpServerUnderTest.StartAsync(extended.RunAsync);

        var report = await s.VerifySchemasAsync(_snapshotDir, new ContractVerificationOptions { Output = warnings.Add });

        Assert.False(report.HasBreakingChanges);
        Assert.Contains(warnings, w => w.Contains("tools/extra", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VerifySchemasAsync_UpdateSnapshot_AcceptsBreakingChange()
    {
        await using (var original = await McpServerUnderTest.StartAsync(FakeMcpServer.Standard().RunAsync))
        {
            await original.VerifySchemasAsync(_snapshotDir);
        }

        var changed = new FakeMcpServer();
        await using var s = await McpServerUnderTest.StartAsync(changed.RunAsync);

        var updated = await s.VerifySchemasAsync(_snapshotDir, new ContractVerificationOptions { UpdateSnapshot = true });
        var after = await s.VerifySchemasAsync(_snapshotDir, new ContractVerificationOptions { UpdateSnapshot = false });

        Assert.True(updated.BaselineWritten);
        Assert.True(updated.HasBreakingChanges);
        Assert.Empty(after.Changes);
    }

    [Fact]
    public async Task StartAsync_ChildProcess_SpeaksMcpOverStdio()
    {
        if (!ShellServer.Available)
        {
            return;
        }

        await using var s = await McpServerUnderTest.StartAsync("/bin/sh", ["-c", ShellServer.Script()]);

        var tools = await s.ListToolsAsync();
        var call = await s.CallToolAsync("echo", new JsonObject { ["text"] = "hi" });

        Assert.Equal("sh-server", s.ServerName);
        Assert.Equal("echo", Assert.Single(tools)["name"]!.GetValue<string>());
        Assert.True(call.IsSuccess);
    }

    [Fact]
    public async Task StartAsync_ChildProcessThatExits_ReportsTransportClosed()
    {
        if (!ShellServer.Available)
        {
            return;
        }

        await Assert.ThrowsAsync<McpTransportClosedException>(
            () => McpServerUnderTest.StartAsync("/bin/sh", ["-c", "echo 'boom' >&2; exit 3"]));
    }

    [Fact]
    public async Task StartAsync_MissingExecutable_ThrowsMcpServerStartException()
    {
        var ex = await Assert.ThrowsAsync<McpServerStartException>(
            () => McpServerUnderTest.StartAsync("/nonexistent/mcp-server-binary", []));

        Assert.IsType<Win32Exception>(ex.InnerException);
        Assert.Contains("/nonexistent/mcp-server-binary", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CrashMidRequest_ReportsExitCodeAndStderr()
    {
        if (!ShellServer.Available)
        {
            return;
        }

        const string script = """
            IFS= read -r line
            printf '%s\n' '{"jsonrpc":"2.0","id":1,"result":{"protocolVersion":"2025-06-18","capabilities":{"tools":{}},"serverInfo":{"name":"crasher","version":"1"}}}'
            IFS= read -r line
            IFS= read -r line
            echo 'fatal: index corrupted' >&2
            exit 7
            """;

        await using var s = await McpServerUnderTest.StartAsync("/bin/sh", ["-c", script]);

        var ex = await Assert.ThrowsAsync<McpTransportClosedException>(() => s.ListToolsAsync());

        Assert.Contains("exit code 7", ex.Message, StringComparison.Ordinal);
        Assert.Contains("fatal: index corrupted", ex.Message, StringComparison.Ordinal);
        Assert.Equal(7, s.ExitCode);
    }

    [Fact]
    public async Task ChattyStderr_OneMegabyte_DoesNotDeadlockAndKeepsTail()
    {
        if (!ShellServer.Available)
        {
            return;
        }

        const string padding = "stderr padding 0123456789 0123456789 0123456789 0123456789 0123456789";
        var script = $"yes '{padding}' | head -c 1048576 >&2\necho 'last stderr line' >&2\n" + ShellServer.Script();
        var server = await McpServerUnderTest.StartAsync("/bin/sh", ["-c", script]);

        var tools = await server.ListToolsAsync();
        await server.DisposeAsync();

        Assert.Equal("echo", Assert.Single(tools)["name"]!.GetValue<string>());
        Assert.True(server.StandardError.Length <= 64 * 1024);
        Assert.EndsWith("last stderr line\n", server.StandardError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DisposeAsync_ServerIgnoresEof_IsKilledWithinShutdownTimeout()
    {
        if (!ShellServer.Available)
        {
            return;
        }

        Directory.CreateDirectory(_snapshotDir);
        var pidFile = Path.Combine(_snapshotDir, "server.pid");
        var script = $"echo $$ > '{pidFile}'; trap '' PIPE; while :; do sleep 0.05; done";
        var shutdownTimeout = TimeSpan.FromMilliseconds(500);
        var server = await McpServerUnderTest.StartAsync(
            "/bin/sh", ["-c", script], new McpServerOptions { Initialize = false, ShutdownTimeout = shutdownTimeout });
        var pid = await ReadPidAsync(pidFile);

        var stopwatch = Stopwatch.StartNew();
        await server.DisposeAsync();
        stopwatch.Stop();

        Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
        Assert.True(stopwatch.Elapsed < shutdownTimeout + TimeSpan.FromSeconds(1), $"Dispose took {stopwatch.Elapsed}.");
        Assert.NotNull(server.ExitCode);
    }

    private static async Task<int> ReadPidAsync(string path)
    {
        for (var attempt = 0; attempt < 250; attempt++)
        {
            if (File.Exists(path) && int.TryParse((await File.ReadAllTextAsync(path)).Trim(), out var pid))
            {
                return pid;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException($"The server did not write its pid to {path}.");
    }

    [Fact]
    public async Task NonJsonOutput_IsRecordedAsProtocolViolation()
    {
        var server = FakeMcpServer.Standard();
        server.Tools.Add(new FakeTool(FakeMcpServer.Tool("noisy", "{}"),
            (_, _) => Task.FromResult(new JsonObject { ["__raw__"] = "debug: starting work" })));
        await using var s = await McpServerUnderTest.StartAsync(server.RunAsync);

        await Assert.ThrowsAsync<McpRequestTimeoutException>(() => s.CallToolAsync("noisy", null, TimeSpan.FromMilliseconds(150)));

        Assert.Contains(s.ProtocolViolations, v => v.Contains("debug: starting work", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InMemoryPipe_DeliversBytesInOrderAndSignalsEnd()
    {
        using var pipe = new InMemoryPipe();
        await pipe.WriteAsync("hello "u8.ToArray());
        await pipe.WriteAsync("world"u8.ToArray());
        pipe.Complete();

        using var reader = new StreamReader(pipe);
        Assert.Equal("hello world", await reader.ReadToEndAsync());
    }
}
