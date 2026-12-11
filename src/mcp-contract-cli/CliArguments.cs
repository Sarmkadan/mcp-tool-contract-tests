using System.Globalization;

namespace McpContract.Cli;

/// <summary>Parsed command line of <c>mcp-contract</c>.</summary>
internal sealed record CliArguments
{
    public const string Usage = """
        Usage:
          mcp-contract verify [options] [--] <command> [args...]
          mcp-contract snapshot [--out <file>] [--] <command> [args...]

        Starts <command> as an MCP server over stdio and checks its contract.

        Options (verify):
          --snapshots <dir>   Snapshot directory (default: ./mcp-contract)
          --update            Rewrite the snapshot with the current contract
          --fuzz <n>          Fuzz iterations per tool, 0 disables fuzzing (default: 20)
          --seed <n>          Fuzzer seed (default: 20260101)
          --timeout <ms>      Per-request timeout in milliseconds (default: 10000)
          --no-conformance    Skip the protocol conformance checklist
          --strict            Treat warnings as failures

        General options:
          -h, --help          Show this help and exit
          --version           Print the version and exit

        Exit codes: 0 success, 1 contract failure, 2 usage error, 3 server failed to start.
        """;

    public required string Command { get; init; }

    public required string Executable { get; init; }

    public IReadOnlyList<string> ExecutableArguments { get; init; } = [];

    public string SnapshotDirectory { get; init; } = "mcp-contract";

    public string? OutputFile { get; init; }

    public bool Update { get; init; }

    public int FuzzIterations { get; init; } = 20;

    public int Seed { get; init; } = 20260101;

    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(10);

    public bool Conformance { get; init; } = true;

    public bool Strict { get; init; }

    /// <summary>Parses arguments; returns <c>null</c> and an error message on invalid input.</summary>
    public static CliArguments? Parse(IReadOnlyList<string> args, out string? error)
    {
        error = null;
        if (args.Count == 0 || args[0] is "-h" or "--help" or "help")
        {
            error = Usage;
            return null;
        }

        var command = args[0];
        if (command is not ("verify" or "snapshot"))
        {
            error = $"Unknown command '{command}'.\n\n{Usage}";
            return null;
        }

        string snapshots = "mcp-contract";
        string? output = null;
        bool update = false, conformance = true, strict = false;
        int fuzz = 20, seed = 20260101, timeoutMs = 10_000;

        var i = 1;
        for (; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                i++;
                break;
            }

            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                break;
            }

            var name = arg;
            string? inline = null;
            var equals = arg.IndexOf('=', StringComparison.Ordinal);
            if (equals >= 0)
            {
                name = arg[..equals];
                inline = arg[(equals + 1)..];
                if (name is "--update" or "--strict" or "--no-conformance")
                {
                    error = $"Option '{name}' does not take a value.";
                    return null;
                }
            }

            string? Value()
            {
                if (inline is not null)
                {
                    return inline.Length == 0 ? null : inline;
                }

                if (i + 1 >= args.Count)
                {
                    return null;
                }

                i++;
                return args[i];
            }

            bool Int(out int value, int min)
            {
                var text = Value();
                return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out value) && value >= min;
            }

            switch (name)
            {
                case "--snapshots" when command == "verify":
                    snapshots = Value() ?? string.Empty;
                    if (snapshots.Length == 0)
                    {
                        error = "--snapshots requires a directory.";
                        return null;
                    }

                    break;
                case "--out" when command == "snapshot":
                    output = Value();
                    if (string.IsNullOrEmpty(output))
                    {
                        error = "--out requires a file path.";
                        return null;
                    }

                    break;
                case "--update" when command == "verify":
                    update = true;
                    break;
                case "--no-conformance" when command == "verify":
                    conformance = false;
                    break;
                case "--strict" when command == "verify":
                    strict = true;
                    break;
                case "--fuzz" when command == "verify":
                    if (!Int(out fuzz, 0))
                    {
                        error = "--fuzz requires a non-negative integer.";
                        return null;
                    }

                    break;
                case "--seed" when command == "verify":
                    if (!Int(out seed, int.MinValue))
                    {
                        error = "--seed requires an integer.";
                        return null;
                    }

                    break;
                case "--timeout":
                    if (!Int(out timeoutMs, 1))
                    {
                        error = "--timeout requires a positive number of milliseconds.";
                        return null;
                    }

                    break;
                default:
                    error = $"Unknown option '{name}' for '{command}'.";
                    return null;
            }
        }

        if (i >= args.Count)
        {
            error = $"Missing server command.\n\n{Usage}";
            return null;
        }

        return new CliArguments
        {
            Command = command,
            Executable = args[i],
            ExecutableArguments = [.. args.Skip(i + 1)],
            SnapshotDirectory = snapshots,
            OutputFile = output,
            Update = update,
            FuzzIterations = fuzz,
            Seed = seed,
            Timeout = TimeSpan.FromMilliseconds(timeoutMs),
            Conformance = conformance,
            Strict = strict,
        };
    }
}
