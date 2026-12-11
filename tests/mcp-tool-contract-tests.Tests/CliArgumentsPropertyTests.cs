using System.Globalization;
using McpContract.Cli;

namespace McpToolContractTests.Tests;

// Seeded property checks for CliArguments.Parse. Every case is derived from Random(seed), so a failure names the seed
// that reproduces it. Culture facts change CurrentCulture, so the class shares the CurrentCulture collection.
[Collection("CurrentCulture")]
public sealed class CliArgumentsPropertyTests
{
    private const int SeedCount = 500;

    private static readonly string[] TokenPool =
    [
        "verify", "snapshot", "help", "--update", "--fuzz", "--seed", "--timeout", "--out", "--snapshots",
        "--strict", "--no-conformance", "--", "-h", "-1", "0", "5", "99999999999", "٣", "1e3", "", " \t ",
        new string('x', 10_000), "ünïcode 🙂", "node", "server.js", "--fuzz=5",
    ];

    private static readonly string[] Executables = ["node", "server.js", "./bin/server", "dotnet", "プログラム", "-weird"];

    private static readonly string[] ServerArguments =
    [
        "--fuzz", "--seed", "--out", "--update", "--", "--strict", "-h", "--help", "--fuzz=5", "--port", "8080",
        "verify", "snapshot", "-1", "", "1",
    ];

    private static readonly string[] SnapshotDirectories = ["snaps", "dir with spaces", "数据", "ü/ö", "-dash"];

    private static readonly string[] OutputFiles = ["out.json", "reports/contract snapshot.json", "ß.json"];

    private static readonly int[] FuzzValues = [0, 1, 20, 999, int.MaxValue];

    private static readonly int[] SeedValues = [int.MinValue, -1, 0, 20260101, int.MaxValue];

    private static readonly int[] TimeoutValues = [1, 250, 10_000, int.MaxValue];

    private sealed record Spec(
        string Command,
        string? SnapshotDirectory,
        string? OutputFile,
        bool Update,
        bool NoConformance,
        bool Strict,
        int? Fuzz,
        int? Seed,
        int? TimeoutMs,
        string Executable,
        string[] ExecutableArguments);

    [Fact]
    public void Parse_NeverThrows_OnRandomTokenSequences()
    {
        for (var seed = 1; seed <= SeedCount; seed++)
        {
            var random = new Random(seed);
            var tokens = new List<string>();
            if (random.Next(2) == 0)
            {
                tokens.Add(random.Next(2) == 0 ? "verify" : "snapshot");
            }

            var length = random.Next(0, 13);
            for (var n = 0; n < length; n++)
            {
                tokens.Add(TokenPool[random.Next(TokenPool.Length)]);
            }

            CliArguments? result;
            string? error;
            try
            {
                result = CliArguments.Parse(tokens, out error);
            }
            catch (Exception ex)
            {
                Assert.Fail($"seed {seed}: Parse threw {ex.GetType().Name}: {ex.Message} for [{Describe(tokens)}]");
                return;
            }

            if (result is not null)
            {
                Assert.True(error is null, $"seed {seed}: result and error both set for [{Describe(tokens)}]");
            }
            else
            {
                Assert.False(string.IsNullOrEmpty(error), $"seed {seed}: neither result nor error for [{Describe(tokens)}]");
            }
        }
    }

    [Fact]
    public void Parse_RoundTrip_ValidCommandLines()
    {
        for (var seed = 1; seed <= SeedCount; seed++)
        {
            var random = new Random(seed);
            var spec = Generate(random);
            var tokens = Render(spec, random);

            var parsed = CliArguments.Parse(tokens, out var error);

            Assert.True(error is null, $"seed {seed}: unexpected error '{error}' for [{Describe(tokens)}]");
            Assert.NotNull(parsed);
            AssertSame(Expected(spec), parsed, seed, tokens);
        }
    }

    [Fact]
    public void Parse_OptionsForOtherCommand_AlwaysRejected()
    {
        var verifyOnly = new (string Option, string[] Value)[]
        {
            ("--snapshots", ["snaps"]),
            ("--update", []),
            ("--no-conformance", []),
            ("--strict", []),
            ("--fuzz", ["5"]),
            ("--seed", ["7"]),
        };

        foreach (var (option, value) in verifyOnly)
        {
            var tokens = new List<string> { "snapshot", option };
            tokens.AddRange(value);
            tokens.Add("node");

            Assert.Null(CliArguments.Parse(tokens, out var error));
            Assert.Contains($"Unknown option '{option}' for 'snapshot'.", error);
        }

        Assert.Null(CliArguments.Parse(["verify", "--out", "file.json", "node"], out var outError));
        Assert.Contains("Unknown option '--out' for 'verify'.", outError);
    }

    [Fact]
    public void Parse_Fuzz_AcceptsIntMaxValue_RejectsOverflow()
    {
        var max = CliArguments.Parse(["verify", "--fuzz", "2147483647", "node"], out var maxError);
        Assert.Null(maxError);
        Assert.Equal(int.MaxValue, max!.FuzzIterations);

        Assert.Null(CliArguments.Parse(["verify", "--fuzz", "2147483648", "node"], out var overflowError));
        Assert.Equal("--fuzz requires a non-negative integer.", overflowError);
    }

    [Fact]
    public void Parse_Seed_AcceptsNegative()
    {
        var args = CliArguments.Parse(["verify", "--seed", "-5", "node"], out var error);
        Assert.Null(error);
        Assert.Equal(-5, args!.Seed);

        var min = CliArguments.Parse(["verify", "--seed", "-2147483648", "node"], out var minError);
        Assert.Null(minError);
        Assert.Equal(int.MinValue, min!.Seed);

        Assert.Null(CliArguments.Parse(["verify", "--seed", "2147483648", "node"], out var overflowError));
        Assert.Equal("--seed requires an integer.", overflowError);
    }

    [Fact]
    public void Parse_Timeout_ZeroRejected()
    {
        Assert.Null(CliArguments.Parse(["verify", "--timeout", "0", "node"], out var zeroError));
        Assert.Equal("--timeout requires a positive number of milliseconds.", zeroError);

        Assert.Null(CliArguments.Parse(["snapshot", "--timeout", "-1", "node"], out var negativeError));
        Assert.Equal("--timeout requires a positive number of milliseconds.", negativeError);

        var one = CliArguments.Parse(["snapshot", "--timeout", "1", "node"], out var error);
        Assert.Null(error);
        Assert.Equal(TimeSpan.FromMilliseconds(1), one!.Timeout);
    }

    [Fact]
    public void Parse_Numbers_AreCultureInvariant()
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            foreach (var name in new[] { "ar-SA", "ru-RU" })
            {
                CultureInfo.CurrentCulture = new CultureInfo(name);

                Assert.Null(CliArguments.Parse(["verify", "--fuzz", "٣", "node"], out var arabicError));
                Assert.Equal("--fuzz requires a non-negative integer.", arabicError);

                Assert.Null(CliArguments.Parse(["verify", "--seed", "١٢", "node"], out var seedError));
                Assert.Equal("--seed requires an integer.", seedError);

                Assert.Null(CliArguments.Parse(["verify", "--fuzz", "1 000", "node"], out var groupedError));
                Assert.Equal("--fuzz requires a non-negative integer.", groupedError);

                var args = CliArguments.Parse(["verify", "--fuzz", "3", "--seed", "4", "node"], out var error);
                Assert.Null(error);
                Assert.Equal(3, args!.FuzzIterations);
                Assert.Equal(4, args.Seed);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Regression_OutEmptyValue_IsRejectedLikeSnapshots()
    {
        Assert.Null(CliArguments.Parse(["snapshot", "--out", "", "node"], out var error));
        Assert.Equal("--out requires a file path.", error);

        Assert.Null(CliArguments.Parse(["snapshot", "--out=", "node"], out var inlineError));
        Assert.Equal("--out requires a file path.", inlineError);
    }

    [Fact]
    public void Parse_DoubleDash_ThenOptionLikeExecutable_IsTreatedAsExecutable()
    {
        var args = CliArguments.Parse(["verify", "--", "--strict", "--fuzz", "5"], out var error);

        Assert.Null(error);
        Assert.Equal("--strict", args!.Executable);
        Assert.Equal(["--fuzz", "5"], args.ExecutableArguments);
        Assert.False(args.Strict);
        Assert.Equal(20, args.FuzzIterations);
    }

    private static Spec Generate(Random random)
    {
        var verify = random.Next(2) == 0;
        var serverArgs = Enumerable.Range(0, random.Next(0, 6)).Select(_ => Pick(random, ServerArguments)).ToArray();

        return new Spec(
            Command: verify ? "verify" : "snapshot",
            SnapshotDirectory: verify && Chance(random) ? Pick(random, SnapshotDirectories) : null,
            OutputFile: !verify && Chance(random) ? Pick(random, OutputFiles) : null,
            Update: verify && Chance(random),
            NoConformance: verify && Chance(random),
            Strict: verify && Chance(random),
            Fuzz: verify && Chance(random) ? Pick(random, FuzzValues) : null,
            Seed: verify && Chance(random) ? Pick(random, SeedValues) : null,
            TimeoutMs: Chance(random) ? Pick(random, TimeoutValues) : null,
            Executable: Pick(random, Executables),
            ExecutableArguments: serverArgs);
    }

    // Renders the spec as a command line. Each value option may first appear with a decoy value, and the real
    // occurrence comes later, so last-wins repetition is part of the round trip. Option groups are shuffled.
    private static List<string> Render(Spec spec, Random random)
    {
        var groups = new List<List<string>>();

        if (spec.SnapshotDirectory is { } directory)
        {
            groups.Add(Group(random, ["--snapshots", "decoy-dir"], ["--snapshots", directory], Chance(random)));
        }

        if (spec.OutputFile is { } file)
        {
            groups.Add(Group(random, ["--out", "decoy.json"], ["--out", file], Chance(random)));
        }

        if (spec.Fuzz is { } fuzz)
        {
            groups.Add(Group(random, ["--fuzz", "7"], ["--fuzz", fuzz.ToString(CultureInfo.InvariantCulture)], Chance(random)));
        }

        if (spec.Seed is { } seed)
        {
            groups.Add(Group(random, ["--seed", "1"], ["--seed", seed.ToString(CultureInfo.InvariantCulture)], Chance(random)));
        }

        if (spec.TimeoutMs is { } timeout)
        {
            groups.Add(Group(random, ["--timeout", "9"], ["--timeout", timeout.ToString(CultureInfo.InvariantCulture)], Chance(random)));
        }

        if (spec.Update)
        {
            groups.Add(["--update"]);
        }

        if (spec.NoConformance)
        {
            groups.Add(["--no-conformance"]);
        }

        if (spec.Strict)
        {
            groups.Add(["--strict"]);
        }

        for (var i = groups.Count - 1; i > 0; i--)
        {
            var j = random.Next(i + 1);
            (groups[i], groups[j]) = (groups[j], groups[i]);
        }

        var tokens = new List<string> { spec.Command };
        foreach (var group in groups)
        {
            tokens.AddRange(group);
        }

        if (Chance(random))
        {
            tokens.Add("--");
        }

        tokens.Add(spec.Executable);
        tokens.AddRange(spec.ExecutableArguments);
        return tokens;
    }

    private static List<string> Group(Random random, string[] decoy, string[] real, bool withDecoy)
    {
        var group = new List<string>();
        if (withDecoy)
        {
            group.AddRange(decoy);
        }

        group.AddRange(real);
        return group;
    }

    private static CliArguments Expected(Spec spec) => new()
    {
        Command = spec.Command,
        Executable = spec.Executable,
        ExecutableArguments = spec.ExecutableArguments,
        SnapshotDirectory = spec.SnapshotDirectory ?? "mcp-contract",
        OutputFile = spec.OutputFile,
        Update = spec.Update,
        FuzzIterations = spec.Fuzz ?? 20,
        Seed = spec.Seed ?? 20260101,
        Timeout = TimeSpan.FromMilliseconds(spec.TimeoutMs ?? 10_000),
        Conformance = !spec.NoConformance,
        Strict = spec.Strict,
    };

    private static void AssertSame(CliArguments expected, CliArguments actual, int seed, List<string> tokens)
    {
        var context = $"seed {seed} [{Describe(tokens)}]";
        Assert.Equal(expected.Command, actual.Command);
        Assert.Equal(expected.SnapshotDirectory, actual.SnapshotDirectory);
        Assert.Equal(expected.OutputFile, actual.OutputFile);
        Assert.Equal(expected.Update, actual.Update);
        Assert.Equal(expected.FuzzIterations, actual.FuzzIterations);
        Assert.Equal(expected.Seed, actual.Seed);
        Assert.Equal(expected.Timeout, actual.Timeout);
        Assert.Equal(expected.Conformance, actual.Conformance);
        Assert.Equal(expected.Strict, actual.Strict);
        Assert.Equal(expected.Executable, actual.Executable);
        Assert.True(expected.ExecutableArguments.SequenceEqual(actual.ExecutableArguments),
            $"{context}: executable arguments differ");
    }

    private static T Pick<T>(Random random, T[] values) => values[random.Next(values.Length)];

    private static bool Chance(Random random) => random.Next(2) == 0;

    // Keeps failure messages readable when a token is the 10 000-character filler.
    private static string Describe(IEnumerable<string> tokens) =>
        string.Join(", ", tokens.Select(t => t.Length <= 40 ? $"\"{t}\"" : $"<{t.Length} chars>"));
}
