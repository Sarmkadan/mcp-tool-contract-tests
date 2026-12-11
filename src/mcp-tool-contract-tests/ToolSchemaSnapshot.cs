using System.Text.Json;
using System.Text.Json.Nodes;

namespace McpToolContractTests;

/// <summary>
/// A normalised, diff-friendly record of every tool, prompt and resource a server exposes.
/// Volatile data such as the server version is deliberately left out so snapshots only change
/// when the contract does.
/// </summary>
public sealed class ToolSchemaSnapshot
{
    /// <summary>The snapshot file format version written by this library.</summary>
    public const int CurrentFormatVersion = 1;

    /// <summary>Default file name used inside a snapshot directory.</summary>
    public const string DefaultFileName = "mcp-contract.snapshot.json";

    // Windows can refuse a replace while another process holds the target open; retry before giving up.
    private const int MoveRetries = 3;
    private static readonly TimeSpan MoveRetryDelay = TimeSpan.FromMilliseconds(20);

    private ToolSchemaSnapshot(
        string? serverName,
        SortedDictionary<string, JsonObject> tools,
        SortedDictionary<string, JsonObject> prompts,
        SortedDictionary<string, JsonObject> resources)
    {
        ServerName = serverName;
        Tools = tools;
        Prompts = prompts;
        Resources = resources;
    }

    /// <summary>Gets the server name reported during initialize.</summary>
    public string? ServerName { get; }

    /// <summary>Gets the tools keyed by name. Each entry holds description, inputSchema and optional outputSchema.</summary>
    public IReadOnlyDictionary<string, JsonObject> Tools { get; }

    /// <summary>Gets the prompts keyed by name. Each entry holds description and the sorted argument list.</summary>
    public IReadOnlyDictionary<string, JsonObject> Prompts { get; }

    /// <summary>Gets the resources keyed by URI.</summary>
    public IReadOnlyDictionary<string, JsonObject> Resources { get; }

    /// <summary>
    /// Builds a snapshot from raw <c>tools/list</c>, <c>prompts/list</c> and <c>resources/list</c> entries.
    /// </summary>
    /// <param name="serverName">Server name, if known.</param>
    /// <param name="tools">Raw tool definitions.</param>
    /// <param name="prompts">Raw prompt definitions.</param>
    /// <param name="resources">Raw resource definitions.</param>
    /// <returns>The normalised snapshot.</returns>
    /// <exception cref="McpProtocolException">An entry has no name/URI or a name is listed twice.</exception>
    public static ToolSchemaSnapshot Create(
        string? serverName,
        IEnumerable<JsonObject> tools,
        IEnumerable<JsonObject> prompts,
        IEnumerable<JsonObject> resources)
    {
        ArgumentNullException.ThrowIfNull(tools);
        ArgumentNullException.ThrowIfNull(prompts);
        ArgumentNullException.ThrowIfNull(resources);

        var toolMap = Index(tools, "name", "tool", NormalizeTool);
        var promptMap = Index(prompts, "name", "prompt", NormalizePrompt);
        var resourceMap = Index(resources, "uri", "resource", NormalizeResource);
        return new ToolSchemaSnapshot(serverName, toolMap, promptMap, resourceMap);
    }

    /// <summary>Parses a snapshot previously produced by <see cref="ToJson"/>.</summary>
    /// <param name="json">Snapshot text.</param>
    /// <returns>The snapshot.</returns>
    /// <exception cref="FormatException">The text is not a valid snapshot.</exception>
    public static ToolSchemaSnapshot Parse(string json)
    {
        JsonObject root;
        try
        {
            root = JsonNode.Parse(json) as JsonObject ?? throw new FormatException("Snapshot root must be a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new FormatException("Snapshot is not valid JSON.", ex);
        }

        if (!Json.TryGetInt(root["formatVersion"], out var version) || version > CurrentFormatVersion)
        {
            throw new FormatException($"Unsupported snapshot formatVersion {Json.Text(root["formatVersion"])}.");
        }

        return new ToolSchemaSnapshot(
            Json.GetString(root, "server"),
            ReadMap(root, "tools"),
            ReadMap(root, "prompts"),
            ReadMap(root, "resources"));
    }

    /// <summary>Loads a snapshot from disk.</summary>
    /// <param name="path">File path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The snapshot.</returns>
    public static async Task<ToolSchemaSnapshot> LoadAsync(string path, CancellationToken cancellationToken = default)
        => Parse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false));

    /// <summary>Writes the snapshot to disk, creating the directory if needed.</summary>
    /// <param name="path">File path.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A task that completes when the file is written.</returns>
    /// <remarks>
    /// The text is written to a temporary file next to <paramref name="path"/> and then moved over it, so
    /// readers never see a partial file. If the save fails or is cancelled, the previous content of
    /// <paramref name="path"/> is kept and the temporary file is removed.
    /// </remarks>
    public async Task SaveAsync(string path, CancellationToken cancellationToken = default)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var tempPath = Path.Combine(
            directory ?? string.Empty,
            Path.GetFileName(fullPath) + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp");
        try
        {
            await File.WriteAllTextAsync(tempPath, ToJson() + "\n", cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await MoveOverAsync(tempPath, fullPath, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDelete(tempPath);
            throw;
        }
    }

    /// <summary>Serialises the snapshot as stable, indented JSON.</summary>
    /// <returns>The JSON text.</returns>
    public string ToJson()
    {
        var root = new JsonObject
        {
            ["formatVersion"] = CurrentFormatVersion,
            ["server"] = ServerName,
            ["tools"] = WriteMap(Tools),
            ["prompts"] = WriteMap(Prompts),
            ["resources"] = WriteMap(Resources),
        };
        return root.ToJsonString(Json.Indented).Replace("\r\n", "\n", StringComparison.Ordinal);
    }

    private static async Task MoveOverAsync(string source, string destination, CancellationToken cancellationToken)
    {
        for (var retry = 0; ; retry++)
        {
            try
            {
                File.Move(source, destination, overwrite: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && retry < MoveRetries)
            {
                await Task.Delay(MoveRetryDelay, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static SortedDictionary<string, JsonObject> Index(
        IEnumerable<JsonObject> items, string keyName, string label, Func<JsonObject, JsonObject> normalize)
    {
        var map = new SortedDictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var key = Json.GetString(item, keyName)
                ?? throw new McpProtocolException($"A {label} entry has no '{keyName}': {item.ToJsonString()}");
            if (!map.TryAdd(key, normalize(item)))
            {
                throw new McpProtocolException($"The server lists {label} '{key}' more than once.");
            }
        }

        return map;
    }

    private static JsonObject NormalizeTool(JsonObject tool)
    {
        var entry = new JsonObject
        {
            ["description"] = Json.GetString(tool, "description"),
            ["inputSchema"] = JsonSchemaNormalizer.Normalize(tool["inputSchema"]) ?? new JsonObject { ["type"] = "object" },
        };
        if (tool["outputSchema"] is JsonNode output)
        {
            entry["outputSchema"] = JsonSchemaNormalizer.Normalize(output);
        }

        return entry;
    }

    private static JsonObject NormalizePrompt(JsonObject prompt)
    {
        var promptName = Json.GetString(prompt, "name");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var arguments = new List<JsonObject>();
        foreach (var node in prompt["arguments"] as JsonArray ?? [])
        {
            if (node is not JsonObject argument || Json.GetString(argument, "name") is not { } name)
            {
                throw new McpProtocolException($"Prompt '{promptName}' has an argument without a 'name'.");
            }

            if (!names.Add(name))
            {
                throw new McpProtocolException($"Prompt '{promptName}' lists argument '{name}' more than once.");
            }

            arguments.Add(new JsonObject
            {
                ["name"] = name,
                ["description"] = Json.GetString(argument, "description"),
                ["required"] = Json.GetBool(argument, "required"),
            });
        }

        return new JsonObject
        {
            ["description"] = Json.GetString(prompt, "description"),
            ["arguments"] = new JsonArray([.. arguments.OrderBy(a => Json.GetString(a, "name"), StringComparer.Ordinal)]),
        };
    }

    private static JsonObject NormalizeResource(JsonObject resource) => new()
    {
        ["name"] = Json.GetString(resource, "name"),
        ["description"] = Json.GetString(resource, "description"),
        ["mimeType"] = Json.GetString(resource, "mimeType"),
    };

    private static JsonObject WriteMap(IReadOnlyDictionary<string, JsonObject> map)
    {
        var result = new JsonObject();
        foreach (var (key, value) in map)
        {
            result[key] = value.DeepClone();
        }

        return result;
    }

    private static SortedDictionary<string, JsonObject> ReadMap(JsonObject root, string name)
    {
        var map = new SortedDictionary<string, JsonObject>(StringComparer.Ordinal);
        if (!root.ContainsKey(name))
        {
            return map;
        }

        if (root[name] is not JsonObject section)
        {
            throw new FormatException($"Snapshot section '{name}' must be an object.");
        }

        try
        {
            foreach (var (key, value) in section)
            {
                map[key] = value as JsonObject ?? throw new FormatException($"Snapshot entry {name}/{key} must be an object.");
            }
        }
        catch (ArgumentException ex)
        {
            throw new FormatException($"Snapshot section '{name}' contains a duplicate entry.", ex);
        }

        return map;
    }
}
