using System.Buffers;

namespace McpToolContractTests;

/// <summary>
/// Finds the file a bare command name refers to on Windows, where <c>CreateProcess</c> only resolves
/// <c>.exe</c> files when <c>UseShellExecute</c> is false and therefore cannot start <c>npx.cmd</c> shims.
/// </summary>
internal static class CommandResolver
{
    private const string DefaultPathExt = ".COM;.EXE;.BAT;.CMD";

    private static readonly SearchValues<char> BatchUnsafeCharacters = SearchValues.Create("\"&|<>^%\r\n");

    /// <summary>
    /// Resolves <paramref name="command"/> to a full path by searching each <c>PATH</c> directory for each
    /// <c>PATHEXT</c> extension, in that order. The current directory is not searched.
    /// </summary>
    /// <param name="command">The command as given by the user.</param>
    /// <param name="arguments">The arguments that will be passed to the command.</param>
    /// <param name="isWindows">Whether the process runs on Windows; other platforms get <paramref name="command"/> back.</param>
    /// <param name="pathVariable">The <c>PATH</c> value, split on <c>;</c>. Null or empty searches nothing.</param>
    /// <param name="pathExtVariable">The <c>PATHEXT</c> value, split on <c>;</c>. Null or empty uses <c>.COM;.EXE;.BAT;.CMD</c>.</param>
    /// <param name="fileExists">Reports whether a candidate full path exists.</param>
    /// <returns>
    /// The full path of the first match, or <paramref name="command"/> when nothing matches so that the
    /// original start error still surfaces. Commands that contain a directory separator or already have an
    /// extension are returned unchanged.
    /// </returns>
    /// <exception cref="ArgumentException">
    /// The resolved file is a <c>.cmd</c> or <c>.bat</c> file and an argument contains a character that cmd.exe
    /// would interpret (<c>"</c>, <c>&amp;</c>, <c>|</c>, <c>&lt;</c>, <c>&gt;</c>, <c>^</c>, <c>%</c>, CR or LF).
    /// </exception>
    public static string Resolve(
        string command,
        IReadOnlyList<string> arguments,
        bool isWindows,
        string? pathVariable,
        string? pathExtVariable,
        Func<string, bool> fileExists)
    {
        if (!isWindows)
        {
            return command;
        }

        var resolved = command;
        if (!command.Contains('\\') && !command.Contains('/') && !Path.HasExtension(command))
        {
            resolved = FindOnPath(command, pathVariable, pathExtVariable, fileExists) ?? command;
        }

        if (resolved.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
            || resolved.EndsWith(".bat", StringComparison.OrdinalIgnoreCase))
        {
            foreach (var argument in arguments)
            {
                if (argument.IndexOfAny(BatchUnsafeCharacters) >= 0)
                {
                    throw new ArgumentException(
                        $"Argument '{argument}' cannot be passed safely to the batch file '{resolved}': " +
                        "cmd.exe would interpret its special characters. Use an executable launcher instead.",
                        nameof(arguments));
                }
            }
        }

        return resolved;
    }

    private static string? FindOnPath(string command, string? pathVariable, string? pathExtVariable, Func<string, bool> fileExists)
    {
        if (string.IsNullOrEmpty(pathVariable))
        {
            return null;
        }

        var extensions = (string.IsNullOrEmpty(pathExtVariable) ? DefaultPathExt : pathExtVariable)
            .Split(';', StringSplitOptions.RemoveEmptyEntries);
        foreach (var directory in pathVariable.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = directory.TrimEnd('\\', '/');
            foreach (var extension in extensions)
            {
                var candidate = trimmed + "\\" + command + extension.ToLowerInvariant();
                if (fileExists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }
}
