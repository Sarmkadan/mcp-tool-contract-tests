using McpToolContractTests;

namespace McpContract.Cli;

/// <summary>Executes <c>verify</c> and <c>snapshot</c> against a child-process server.</summary>
internal static class ContractCommand
{
    public const int Success = 0;
    public const int ContractFailure = 1;
    public const int UsageError = 2;
    public const int StartFailure = 3;
    public const int Cancelled = 130;

    public static async Task<int> RunAsync(IReadOnlyList<string> args, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var parsed = CliArguments.Parse(args, out var parseError);
        if (parsed is null)
        {
            await error.WriteLineAsync(parseError).ConfigureAwait(false);
            return UsageError;
        }

        McpServerUnderTest server;
        try
        {
            server = await McpServerUnderTest.StartAsync(
                parsed.Executable,
                parsed.ExecutableArguments,
                new McpServerOptions { RequestTimeout = parsed.Timeout },
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await error.WriteLineAsync("Cancelled.").ConfigureAwait(false);
            return Cancelled;
        }
        catch (Exception ex) when (ex is McpServerStartException or McpProtocolException or InvalidOperationException)
        {
            await error.WriteLineAsync($"Could not start MCP server '{parsed.Executable}': {ex.Message}").ConfigureAwait(false);
            return StartFailure;
        }

        await using (server.ConfigureAwait(false))
        {
            try
            {
                return parsed.Command == "snapshot"
                    ? await SnapshotAsync(server, parsed, output, cancellationToken).ConfigureAwait(false)
                    : await VerifyAsync(server, parsed, output, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                await error.WriteLineAsync("Cancelled.").ConfigureAwait(false);
                return Cancelled;
            }
            catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
            {
                await error.WriteLineAsync($"Snapshot error: {ex.Message}").ConfigureAwait(false);
                return UsageError;
            }
            catch (McpProtocolException ex)
            {
                await error.WriteLineAsync($"Protocol failure: {ex.Message}").ConfigureAwait(false);
                if (server.StandardError.Length > 0)
                {
                    await error.WriteLineAsync("Server stderr:\n" + server.StandardError).ConfigureAwait(false);
                }

                return ContractFailure;
            }
        }
    }

    private static async Task<int> SnapshotAsync(McpServerUnderTest server, CliArguments args, TextWriter output, CancellationToken ct)
    {
        var snapshot = await server.CaptureSnapshotAsync(ct).ConfigureAwait(false);
        if (args.OutputFile is null)
        {
            await output.WriteLineAsync(snapshot.ToJson()).ConfigureAwait(false);
        }
        else
        {
            await snapshot.SaveAsync(args.OutputFile, ct).ConfigureAwait(false);
            await output.WriteLineAsync($"Snapshot written to {args.OutputFile}").ConfigureAwait(false);
        }

        return Success;
    }

    private static async Task<int> VerifyAsync(McpServerUnderTest server, CliArguments args, TextWriter output, CancellationToken ct)
    {
        var failed = false;
        var warnings = false;
        await output.WriteLineAsync($"Server: {server.ServerName ?? "(unnamed)"}").ConfigureAwait(false);

        await output.WriteLineAsync("== Schema contract").ConfigureAwait(false);
        var contract = await server.VerifySchemasAsync(args.SnapshotDirectory, new ContractVerificationOptions
        {
            UpdateSnapshot = args.Update,
            ThrowOnBreakingChanges = false,
        }, ct).ConfigureAwait(false);
        await output.WriteAsync(contract.Format()).ConfigureAwait(false);
        failed |= contract.HasBreakingChanges && !contract.BaselineWritten;
        warnings |= contract.Additive.Any();

        if (args.Conformance)
        {
            await output.WriteLineAsync("== Protocol conformance").ConfigureAwait(false);
            var conformance = await server.RunConformanceAsync(new ConformanceOptions { Timeout = args.Timeout }, ct).ConfigureAwait(false);
            await output.WriteAsync(conformance.Format()).ConfigureAwait(false);
            failed |= !conformance.Passed;
            warnings |= conformance.Checks.Any(c => c.Status == ConformanceStatus.Warning);
        }

        if (args.FuzzIterations > 0)
        {
            await output.WriteLineAsync("== Fuzzing").ConfigureAwait(false);
            foreach (var tool in await server.ListToolsAsync(ct).ConfigureAwait(false))
            {
                var name = tool["name"]?.GetValue<string>();
                if (name is null)
                {
                    continue;
                }

                var report = await server.FuzzToolAsync(name, args.FuzzIterations, new FuzzOptions
                {
                    Seed = args.Seed,
                    CallTimeout = args.Timeout,
                    ThrowOnFailure = false,
                }, ct).ConfigureAwait(false);
                await output.WriteAsync(report.Format()).ConfigureAwait(false);
                failed |= !report.Passed;
                warnings |= report.Warnings.Any();
                if (server.HasExited)
                {
                    await output.WriteLineAsync("Server exited; remaining tools were not fuzzed.").ConfigureAwait(false);
                    break;
                }
            }
        }

        var result = failed || (args.Strict && warnings) ? ContractFailure : Success;
        await output.WriteLineAsync(result == Success ? "RESULT: PASS" : "RESULT: FAIL").ConfigureAwait(false);
        return result;
    }
}
