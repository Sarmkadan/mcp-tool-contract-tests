using System.Text.Json.Nodes;

namespace McpToolContractTests;

/// <summary>
/// Produces a canonical form of a JSON Schema so that two schemas with the same meaning
/// serialise to the same text: object keys are sorted, <c>required</c>, <c>enum</c> and
/// <c>type</c> arrays are sorted and de-duplicated, single-element <c>type</c> arrays are
/// collapsed and the <c>$schema</c> marker is dropped.
/// </summary>
public static class JsonSchemaNormalizer
{
    /// <summary>Returns a normalised deep copy of <paramref name="schema"/>.</summary>
    /// <param name="schema">The schema to normalise; may be <c>null</c>.</param>
    /// <returns>The normalised copy.</returns>
    public static JsonNode? Normalize(JsonNode? schema) => NormalizeSchema(schema);

    private static JsonNode? NormalizeSchema(JsonNode? node)
    {
        if (node is not JsonObject obj)
        {
            return NormalizeValue(node);
        }

        var result = new JsonObject();
        foreach (var (key, value) in obj.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (key == "$schema")
            {
                continue;
            }

            result[key] = key switch
            {
                "required" when value is JsonArray arr => SortedArray(arr, distinct: true),
                "enum" when value is JsonArray arr => SortedArray(arr, distinct: true),
                "type" when value is JsonArray arr => CollapseType(arr),
                "properties" or "patternProperties" or "$defs" or "definitions" when value is JsonObject map => NormalizeMap(map),
                _ => NormalizeSchema(value),
            };
        }

        return result;
    }

    private static JsonObject NormalizeMap(JsonObject map)
    {
        var result = new JsonObject();
        foreach (var (key, value) in map.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            result[key] = NormalizeSchema(value);
        }

        return result;
    }

    private static JsonNode? NormalizeValue(JsonNode? node) => node switch
    {
        JsonArray arr => new JsonArray([.. arr.Select(NormalizeSchema)]),
        _ => node?.DeepClone(),
    };

    private static JsonArray SortedArray(JsonArray arr, bool distinct)
    {
        var items = arr.Select(n => (Text: Json.Text(n), Node: n)).OrderBy(x => x.Text, StringComparer.Ordinal).ToList();
        if (distinct)
        {
            items = [.. items.DistinctBy(x => x.Text)];
        }

        return new JsonArray([.. items.Select(x => x.Node?.DeepClone())]);
    }

    private static JsonNode? CollapseType(JsonArray arr)
    {
        var sorted = SortedArray(arr, distinct: true);
        return sorted.Count == 1 ? sorted[0]?.DeepClone() : sorted;
    }
}
