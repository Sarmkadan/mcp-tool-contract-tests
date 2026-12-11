using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

public class NormalizerPropertyTests
{
    private const int FirstSeed = 1;
    private const int LastSeed = 200;
    private const int MaxDepth = 3;
    private const int ShuffleSeedOffset = 10_000;
    private const string Draft = "https://json-schema.org/draft/2020-12/schema";

    private static readonly string[] PropertyNames = ["alpha", "beta", "gamma", "required", "enum"];
    private static readonly string[] TypeNames = ["string", "integer", "number", "boolean", "object", "array", "null"];
    private static readonly string[] DefinitionNames = ["zeta", "Alpha", "mid"];
    private static readonly string[] PatternNames = ["^x-", "^a", "^z"];

    [Fact]
    public void Normalize_IsIdempotent_ForSeededSchemas()
    {
        ForEachSeed((seed, schema) =>
        {
            var once = JsonSchemaNormalizer.Normalize(schema);
            var twice = JsonSchemaNormalizer.Normalize(once);

            Assert.True(JsonNode.DeepEquals(once, twice),
                $"seed {seed}: {once?.ToJsonString()} normalises again to {twice?.ToJsonString()}");
        });
    }

    [Fact]
    public void Normalize_IgnoresObjectKeyOrderAndRequiredEnumOrder_ForSeededSchemas()
    {
        ForEachSeed((seed, schema) =>
        {
            var shuffled = ShuffleSchema(schema, new Random(seed + ShuffleSeedOffset));

            var expected = JsonSchemaNormalizer.Normalize(schema)!.ToJsonString();
            var actual = JsonSchemaNormalizer.Normalize(shuffled)!.ToJsonString();

            Assert.True(expected == actual, $"seed {seed}: shuffled schema normalises to {actual}, expected {expected}");
        });
    }

    [Fact]
    public void SnapshotCompare_SameSchema_HasNoChanges()
    {
        ForEachSeed((seed, schema) =>
        {
            var report = ContractVerifier.Compare(Snap(schema), Snap(schema));

            Assert.True(report.Changes.Count == 0,
                $"seed {seed}: unexpected changes {string.Join("; ", report.Changes.Select(c => c.Path + " " + c.Message))}");
        });
    }

    [Fact]
    public void SnapshotCompare_RemovedProperty_IsBreakingAtThatProperty()
    {
        for (var seed = FirstSeed; seed <= LastSeed; seed++)
        {
            var random = new Random(seed);
            var schema = ObjectSchema(random, 0);
            var names = schema["properties"]!.AsObject().Select(p => p.Key).ToList();
            var removed = names[random.Next(names.Count)];
            var copy = (JsonObject)schema.DeepClone();
            copy["properties"]!.AsObject().Remove(removed);

            var report = ContractVerifier.Compare(Snap(schema), Snap(copy));

            Assert.True(report.Breaking.Any(c => c.Path.EndsWith($"/properties/{removed}", StringComparison.Ordinal)),
                $"seed {seed}: removing '{removed}' produced {string.Join("; ", report.Changes.Select(c => c.Path + " " + c.Message))}");
        }
    }

    private static void ForEachSeed(Action<int, JsonObject> check)
    {
        for (var seed = FirstSeed; seed <= LastSeed; seed++)
        {
            check(seed, ObjectSchema(new Random(seed), 0));
        }
    }

    private static ToolSchemaSnapshot Snap(JsonObject schema) => ToolSchemaSnapshot.Create(
        "srv",
        [new JsonObject { ["name"] = "tool", ["description"] = "d", ["inputSchema"] = schema.DeepClone() }],
        [],
        []);

    private static JsonObject RandomSchema(Random random, int depth)
    {
        if (depth >= MaxDepth || random.Next(10) < 3)
        {
            return Leaf(random);
        }

        return random.Next(7) switch
        {
            0 or 1 => ObjectSchema(random, depth),
            2 or 3 => ArraySchema(random, depth),
            4 => new JsonObject { ["anyOf"] = Branches(random, depth) },
            _ => Definitions(random, depth),
        };
    }

    private static JsonObject Leaf(Random random)
    {
        var schema = new JsonObject();
        if (random.Next(4) == 0)
        {
            schema["$schema"] = Draft;
        }

        if (random.Next(4) != 0)
        {
            schema["type"] = RandomType(random);
        }

        if (random.Next(3) == 0)
        {
            schema["enum"] = RandomEnum(random);
        }

        if (random.Next(3) == 0)
        {
            schema["minimum"] = random.Next(-5, 5);
        }

        if (random.Next(4) == 0)
        {
            schema["maxLength"] = random.Next(0, 20);
        }

        return schema;
    }

    private static JsonObject ObjectSchema(Random random, int depth)
    {
        var names = PropertyNames.ToList();
        ShuffleInPlace(names, random);
        var properties = new JsonObject();
        var requiredNames = new List<string>();
        var count = random.Next(1, names.Count + 1);
        for (var i = 0; i < count; i++)
        {
            properties[names[i]] = RandomSchema(random, depth + 1);
            if (random.Next(2) == 0)
            {
                requiredNames.Add(names[i]);
            }
        }

        if (requiredNames.Count > 0 && random.Next(3) == 0)
        {
            requiredNames.Add(requiredNames[0]);
        }

        ShuffleInPlace(requiredNames, random);

        var schema = new JsonObject { ["type"] = "object", ["properties"] = properties };
        if (random.Next(5) == 0)
        {
            schema["$schema"] = Draft;
        }

        if (requiredNames.Count > 0)
        {
            schema["required"] = StringArray(requiredNames);
        }

        return schema;
    }

    private static JsonObject ArraySchema(Random random, int depth)
    {
        var schema = new JsonObject { ["type"] = "array", ["minItems"] = random.Next(0, 3) };
        if (random.Next(2) == 0)
        {
            schema["maxItems"] = random.Next(3, 6);
        }

        // Tuple form (an array of schemas) is less common than a single item schema.
        schema["items"] = random.Next(3) == 0 ? Branches(random, depth) : RandomSchema(random, depth + 1);
        return schema;
    }

    private static JsonObject Definitions(Random random, int depth)
    {
        var definitions = new JsonObject();
        var names = DefinitionNames.ToList();
        ShuffleInPlace(names, random);
        foreach (var name in names.Take(random.Next(1, names.Count + 1)))
        {
            definitions[name] = RandomSchema(random, depth + 1);
        }

        var patterns = new JsonObject();
        var patternNames = PatternNames.ToList();
        ShuffleInPlace(patternNames, random);
        foreach (var pattern in patternNames.Take(random.Next(1, patternNames.Count + 1)))
        {
            patterns[pattern] = RandomSchema(random, depth + 1);
        }

        var schema = new JsonObject { ["type"] = "object", ["$defs"] = definitions, ["patternProperties"] = patterns };
        if (random.Next(2) == 0)
        {
            schema["definitions"] = new JsonObject { ["Legacy"] = Leaf(random) };
        }

        return schema;
    }

    private static JsonArray Branches(Random random, int depth)
    {
        var branches = new JsonArray();
        for (var i = 0; i < random.Next(2, 4); i++)
        {
            branches.Add(RandomSchema(random, depth + 1));
        }

        return branches;
    }

    private static JsonNode RandomType(Random random)
    {
        if (random.Next(3) == 0)
        {
            return JsonValue.Create(Pick(random, TypeNames))!;
        }

        // Type arrays of one element and of several elements (possibly repeated) are both common.
        var picks = new List<string>();
        var count = random.Next(3) == 0 ? 1 : random.Next(2, 4);
        for (var i = 0; i < count; i++)
        {
            picks.Add(Pick(random, TypeNames));
        }

        return StringArray(picks);
    }

    private static JsonArray RandomEnum(Random random)
    {
        var values = new JsonArray();
        for (var i = 0; i < random.Next(1, 6); i++)
        {
            values.Add(RandomScalar(random));
        }

        return values;
    }

    private static JsonValue? RandomScalar(Random random) => random.Next(5) switch
    {
        0 => JsonValue.Create("a"),
        1 => JsonValue.Create("b"),
        2 => JsonValue.Create(random.Next(3)),
        3 => JsonValue.Create(random.Next(2) == 0),
        _ => null,
    };

    private static JsonArray StringArray(IEnumerable<string> values)
    {
        var array = new JsonArray();
        foreach (var value in values)
        {
            array.Add(value);
        }

        return array;
    }

    // Reorders object keys at every depth, and the elements of required and enum arrays. Other arrays keep their
    // order because anyOf, items and similar keywords are order-sensitive for the normaliser.
    private static JsonNode? ShuffleSchema(JsonNode? node, Random random) => node switch
    {
        JsonObject obj => ShuffleObject(obj, random),
        JsonArray arr => new JsonArray([.. arr.Select(item => ShuffleSchema(item, random))]),
        _ => node?.DeepClone(),
    };

    private static JsonObject ShuffleObject(JsonObject obj, Random random)
    {
        var keys = obj.Select(p => p.Key).ToList();
        ShuffleInPlace(keys, random);

        var result = new JsonObject();
        foreach (var key in keys)
        {
            var value = obj[key];
            result[key] = value is JsonArray array && (key is "required" or "enum")
                ? ShuffleKeywordArray(array, random)
                : ShuffleSchema(value, random);
        }

        return result;
    }

    private static JsonArray ShuffleKeywordArray(JsonArray array, Random random)
    {
        var items = array.Select(item => ShuffleSchema(item, random)).ToList();
        ShuffleInPlace(items, random);
        return new JsonArray([.. items]);
    }

    private static void ShuffleInPlace<T>(IList<T> items, Random random)
    {
        for (var i = items.Count - 1; i > 0; i--)
        {
            var j = random.Next(i + 1);
            (items[i], items[j]) = (items[j], items[i]);
        }
    }

    private static T Pick<T>(Random random, params T[] options) => options[random.Next(options.Length)];
}
