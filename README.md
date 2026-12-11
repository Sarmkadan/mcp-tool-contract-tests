# mcp-tool-contract-tests

Contract tests for MCP servers. The harness works with xUnit and talks to the server over in-memory pipes or piped stdio. It catches broken tool schemas, behaviour regressions and protocol mistakes in CI, before an agent runs into them.

## What

- **`McpServerUnderTest`** starts your server in-process (over in-memory pipes) or as a child process (over stdin/stdout) and runs the `initialize` handshake for you.
- **`ToolSchemaSnapshot`** records a normalised JSON Schema for every tool, prompt and resource. Keys are sorted and `required`/`enum` arrays are ordered, so the diffs stay readable.
- **`ContractVerifier`** compares the running server with the snapshot. It fails on **breaking** changes and only warns on **additive** ones.
  - Breaking: a removed tool, prompt, resource or property, a new required parameter, a narrowed type (`number` to `integer`), removed enum values, tighter bounds, `additionalProperties: false`.
  - Additive: a new tool, a new optional parameter, a widened type, a looser bound.
  - Output schemas are checked the other way round: loosening a guarantee breaks consumers.
- **`SchemaFuzzer`** builds arguments from the input schema, some valid and some slightly invalid: a missing required field, a wrong type, an out-of-range number, an unknown enum value, an extra property, `null`, or a payload that is not an object. The fuzz run passes only if every call returns a structured result or error. A crash, a hang, a malformed JSON-RPC message, or `structuredContent` that breaks the declared `outputSchema` fails it.
- **Protocol conformance checklist** covers the `initialize` result, capability negotiation, `ping`, the JSON-RPC error codes (-32700, -32600, -32601, -32602), cancellation via `notifications/cancelled` and progress notifications.
- **`mcp-contract` CLI** runs the same checks against a server written in any language.

## Why

MCP tools are an API, and agents depend on their schemas. A parameter that quietly becomes required, or an enum that loses a value, never breaks your own unit tests, but it does break every agent prompt that was tuned against the old contract. Snapshotting the schemas makes each change a reviewed decision. Fuzzing catches handlers that crash or hang on input an LLM will eventually send.

## Install

```bash
dotnet add package McpToolContractTests
```

CLI (as a local tool, from the repository):

```bash
dotnet pack src/mcp-contract-cli -o ./artifacts
dotnet new tool-manifest
dotnet tool install McpContract.Cli --add-source ./artifacts
```

Requires .NET 10.

## Quick start

```csharp
using McpToolContractTests;

public class MyServerContractTests
{
    [Fact]
    public async Task Schemas_have_no_breaking_changes()
    {
        await using var s = await McpServerUnderTest.StartAsync(MyServer.RunAsync); // (Stream input, Stream output, CancellationToken)
        await s.VerifySchemasAsync("contracts");   // first run writes contracts/mcp-contract.snapshot.json
    }

    [Fact]
    public async Task Search_tool_survives_fuzzing()
    {
        await using var s = await McpServerUnderTest.StartAsync("node", ["dist/server.js"]);
        var report = await s.FuzzToolAsync("search", iterations: 50);
        Assert.True(report.Passed, report.Format());
    }

    [Fact]
    public async Task Speaks_the_protocol()
    {
        await using var s = await McpServerUnderTest.StartAsync("python", ["-m", "my_server"]);
        var report = await s.RunConformanceAsync(new ConformanceOptions { ProgressTool = "long_job" });
        Assert.True(report.Passed, report.Format());
    }
}
```

Commit the snapshot file. To accept an intentional change, run the tests with `MCP_CONTRACT_UPDATE=1` (`true`, `yes` and `on` also work, case-insensitively; or set `ContractVerificationOptions.UpdateSnapshot`) and review the diff.

### CLI

```bash
mcp-contract verify --snapshots contracts --fuzz 25 -- node dist/server.js
mcp-contract snapshot --out contracts/mcp-contract.snapshot.json -- uvx my-mcp-server
```

On Windows, `npx`, `npm`, `pnpm` and `yarn` are `.cmd` shims. The CLI resolves the command through `PATH` and `PATHEXT`, so `-- npx -y <package>` works as it does in a terminal. Because cmd.exe re-parses batch-file arguments, the run fails before starting when the shim is a `.cmd`/`.bat` file and an argument contains `"`, `&`, `|`, `<`, `>`, `^`, `%` or a line break. Pass such values through an `.exe` launcher (for example `node` with the script path) instead.

`-h` / `--help` prints the usage and exits `0`; `--version` prints the version and exits `0`.

Exit codes: `0` pass, `1` contract failure, `2` usage error (also a snapshot that cannot be read, parsed or written), `3` the server could not be started, `130` cancelled (Ctrl+C or a CI job cancel). `--strict` also treats warnings as failures.

### Interpreting fuzz outcomes

| Outcome | Meaning | Fails the run |
|---|---|---|
| `Success` / `StructuredError` | expected behaviour | no |
| `AcceptedInvalidInput` | the server did not validate its input | warning |
| `RejectedValidInput` | business rules are stricter than the schema | warning |
| `MalformedResponse`, `OutputSchemaViolation`, `Hang`, `Crash` | broken | yes |

Fuzzing uses a fixed seed by default (`FuzzOptions.Seed`), so failures reproduce. After `FuzzOptions.MaxConsecutiveHangs` hangs in a row (default 3; `0` disables the limit) the run stops early, and the report's `StoppedEarly` and `stopped early:` line state how many cases were not run.

## Roadmap

- **v0.1** (this release): stdio and in-memory transports, snapshot verification, schema fuzzing, conformance checklist, CLI.
- **v0.2**: Streamable HTTP and SSE transports, `$ref`/`$defs` resolution in diffs and fuzzing, smarter `anyOf`/`oneOf` diffing, behaviour snapshots (recorded `tools/call` responses), resource reads and prompt rendering in the fuzzer, JUnit/SARIF output for the CLI.
- **Later**: server-to-client requests (sampling, elicitation, roots) in conformance, shrinking of failing fuzz cases.

Out of scope: evaluation with an LLM in the loop, and performance or load testing.

## License

MIT - see [LICENSE](LICENSE).
