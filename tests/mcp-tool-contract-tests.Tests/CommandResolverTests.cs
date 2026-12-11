namespace McpToolContractTests.Tests;

public sealed class CommandResolverTests
{
    private static HashSet<string> Files(params string[] paths) => new(paths, StringComparer.OrdinalIgnoreCase);

    private static string Resolve(
        string command,
        IReadOnlyList<string> arguments,
        HashSet<string> files,
        string? path = @"C:\a;C:\nodejs",
        string? pathExt = ".COM;.EXE;.BAT;.CMD") =>
        CommandResolver.Resolve(command, arguments, isWindows: true, path, pathExt, files.Contains);

    [Fact]
    public void NonWindows_ReturnsCommandUnchanged()
    {
        var result = CommandResolver.Resolve(
            "npx",
            [],
            isWindows: false,
            @"/usr/bin",
            ".EXE",
            _ => true);

        Assert.Equal("npx", result);
    }

    [Fact]
    public void Windows_FindsCmdShimOnPath()
    {
        var files = Files(@"C:\nodejs\npx.cmd");

        var result = Resolve("npx", ["-y", "@modelcontextprotocol/server-everything"], files);

        Assert.Equal(@"C:\nodejs\npx.cmd", result);
    }

    [Fact]
    public void Windows_PrefersExeOverCmdInSameDirectory()
    {
        var files = Files(@"C:\nodejs\tool.cmd", @"C:\nodejs\tool.exe");

        var result = Resolve("tool", [], files);

        Assert.Equal(@"C:\nodejs\tool.exe", result);
    }

    [Fact]
    public void Windows_FirstPathEntryWins()
    {
        var files = Files(@"C:\nodejs\npx.cmd", @"C:\a\npx.cmd");

        var result = Resolve("npx", [], files, path: @"C:\a;C:\nodejs");

        Assert.Equal(@"C:\a\npx.cmd", result);
    }

    [Fact]
    public void Windows_CommandWithExtensionOrDirectory_IsUnchanged()
    {
        var files = Files(@"C:\nodejs\node.exe", @"C:\nodejs\server.cmd", @"C:\x\y");

        Assert.Equal("node.exe", Resolve("node.exe", [], files));
        Assert.Equal(@".\server.cmd", Resolve(@".\server.cmd", [], files));
        Assert.Equal(@"C:\x\y", Resolve(@"C:\x\y", [], files));
    }

    [Fact]
    public void Windows_NotFound_ReturnsOriginal()
    {
        var files = Files(@"C:\nodejs\other.cmd");

        var result = Resolve("npx", [], files);

        Assert.Equal("npx", result);
    }

    [Fact]
    public void Windows_MissingPathExt_UsesDefaultList()
    {
        var files = Files(@"C:\nodejs\npx.cmd");

        var result = Resolve("npx", [], files, pathExt: null);

        Assert.Equal(@"C:\nodejs\npx.cmd", result);
    }

    [Fact]
    public void Windows_BatchShimWithMetacharacterArgument_Throws()
    {
        var files = Files(@"C:\nodejs\npx.cmd");

        var ex = Assert.Throws<ArgumentException>(() => Resolve("npx", ["a&calc"], files));

        Assert.Contains("a&calc", ex.Message);
    }

    [Fact]
    public void Windows_ExeWithMetacharacterArgument_IsAllowed()
    {
        var files = Files(@"C:\nodejs\npx.exe");

        var result = Resolve("npx", ["a&calc"], files);

        Assert.Equal(@"C:\nodejs\npx.exe", result);
    }
}
