using System.Reflection;

namespace McpContract.Cli;

/// <summary>Answers <c>-h</c>, <c>--help</c>, <c>help</c> and <c>--version</c> before the command line is parsed.</summary>
internal static class CliInfo
{
    // Options that take their value from the next token when written without '='.
    private static readonly HashSet<string> ValueOptions = ["--snapshots", "--out", "--fuzz", "--seed", "--timeout"];

    /// <summary>
    /// Handles informational flags that appear before the server command line (<c>--</c> or the first positional token).
    /// Writes usage or the version to <paramref name="output"/> and returns 0; returns <c>null</c> when parsing should continue.
    /// </summary>
    public static int? TryHandle(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count > 0 && args[0] == "help")
        {
            output.WriteLine(CliArguments.Usage);
            return 0;
        }

        // The first token is the command name unless it is a global flag.
        var i = args.Count > 0 && !args[0].StartsWith('-') ? 1 : 0;
        for (; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--" || !arg.StartsWith('-'))
            {
                break;
            }

            switch (arg)
            {
                case "-h" or "--help":
                    output.WriteLine(CliArguments.Usage);
                    return 0;
                case "--version":
                    output.WriteLine(VersionText());
                    return 0;
            }

            if (ValueOptions.Contains(arg))
            {
                i++;
            }
        }

        return null;
    }

    private static string VersionText()
    {
        var assembly = typeof(CliInfo).Assembly;
        var version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?? assembly.GetName().Version?.ToString(3)
            ?? "0.0.0";
        var plus = version.IndexOf('+');
        return plus >= 0 ? version[..plus] : version;
    }
}
