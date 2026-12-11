using System.Globalization;
using System.Text.Json.Nodes;

namespace McpToolContractTests;

/// <summary>A generated set of tool arguments.</summary>
/// <param name="Arguments">The value sent as <c>arguments</c> in <c>tools/call</c>.</param>
/// <param name="ExpectValid">Whether the arguments satisfy the input schema.</param>
/// <param name="Description">What the case exercises.</param>
public sealed record FuzzCase(JsonNode? Arguments, bool ExpectValid, string Description);

/// <summary>
/// Generates tool arguments from a JSON Schema: values that satisfy it and values that are
/// "slightly" invalid (a missing required property, a wrong type, an out-of-range number,
/// an unknown enum member, an unexpected property, a null, a non-object payload).
/// Every case is checked with the built-in validator, so <see cref="FuzzCase.ExpectValid"/> is reliable.
/// Generation is deterministic for a given seed.
/// </summary>
public sealed class SchemaFuzzer
{
    private const int MaxDepth = 4;
    private const string Alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 _-";
    private const int GeneratedSizeCap = 4096;
    private const double MaxSafeInteger = 9007199254740992d;
    private readonly Random _random;

    /// <summary>Initializes a new instance of the <see cref="SchemaFuzzer"/> class.</summary>
    /// <param name="seed">Seed for reproducible generation.</param>
    public SchemaFuzzer(int seed)
    {
        _random = new Random(seed);
    }

    /// <summary>Generates up to <paramref name="iterations"/> cases, alternating valid and invalid ones.</summary>
    /// <param name="inputSchema">The tool's input schema.</param>
    /// <param name="iterations">Number of cases to produce.</param>
    /// <returns>The generated cases. Fewer are returned if the schema admits no invalid (or no valid) values.</returns>
    public IReadOnlyList<FuzzCase> GenerateCases(JsonObject inputSchema, int iterations)
    {
        ArgumentNullException.ThrowIfNull(inputSchema);
        ArgumentOutOfRangeException.ThrowIfNegative(iterations);

        var cases = new List<FuzzCase>(iterations);
        var validFailures = 0;
        var invalidFailures = 0;
        for (var attempt = 0; cases.Count < iterations && attempt < iterations * 20; attempt++)
        {
            var wantValid = (attempt % 2 == 0 && validFailures < iterations * 5) || invalidFailures >= iterations * 5;
            var valid = GenerateValue(inputSchema, 0) as JsonObject ?? [];
            if (wantValid)
            {
                if (JsonSchemaValidator.IsValid(valid, inputSchema))
                {
                    cases.Add(new FuzzCase(valid, true, "valid arguments"));
                }
                else
                {
                    validFailures++;
                }

                continue;
            }

            var (mutated, description) = Mutate(valid, inputSchema);
            if (description is not null && !JsonSchemaValidator.IsValid(mutated, inputSchema))
            {
                cases.Add(new FuzzCase(mutated, false, description));
            }
            else
            {
                invalidFailures++;
            }

            if (validFailures >= iterations * 5 && invalidFailures >= iterations * 5)
            {
                break;
            }
        }

        return cases;
    }

    /// <summary>Generates a single value that should satisfy <paramref name="schema"/>.</summary>
    /// <param name="schema">The schema.</param>
    /// <returns>The generated value.</returns>
    public JsonNode? GenerateValid(JsonNode? schema) => GenerateValue(schema, 0);

    private JsonNode? GenerateValue(JsonNode? schema, int depth)
    {
        if (schema is not JsonObject declared)
        {
            return RandomString(0, 8);
        }

        var s = declared["allOf"] is JsonArray ? MergeAllOf(declared) : declared;
        if (s["enum"] is JsonArray choices && choices.Count > 0)
        {
            return choices[_random.Next(choices.Count)]?.DeepClone();
        }

        if (s.ContainsKey("const"))
        {
            return s["const"]?.DeepClone();
        }

        foreach (var combinator in new[] { "anyOf", "oneOf" })
        {
            if (s[combinator] is JsonArray branches && branches.Count > 0)
            {
                var merged = CopyWithout(s, combinator);
                if (branches[_random.Next(branches.Count)] is JsonObject branch)
                {
                    MergeInto(merged, branch);
                }

                return GenerateValue(merged, depth);
            }
        }

        var types = JsonSchemaValidator.TypeSet(s);
        string type;
        if (types is null || types.Count == 0)
        {
            type = s["properties"] is not null || s["required"] is not null ? "object" : "string";
        }
        else
        {
            var nonNull = types.Where(t => t != "null").ToList();
            type = nonNull.Count > 0 ? nonNull[_random.Next(nonNull.Count)] : "null";
        }

        return type switch
        {
            "string" => GenerateString(s),
            "integer" => GenerateInteger(s),
            "number" => GenerateNumber(s),
            "boolean" => JsonValue.Create(_random.Next(2) == 0),
            "array" => GenerateArray(s, depth),
            "object" => GenerateObject(s, depth),
            _ => null,
        };
    }

    /// <summary>
    /// Flattens <c>allOf</c> into a single schema. The schema's own keywords come first, then each branch
    /// is merged in; the input is not modified.
    /// </summary>
    private static JsonObject MergeAllOf(JsonObject schema)
    {
        var merged = CopyWithout(schema, "allOf");
        if (schema["allOf"] is JsonArray branches)
        {
            foreach (var branch in branches)
            {
                if (branch is JsonObject branchSchema)
                {
                    MergeInto(merged, branchSchema["allOf"] is JsonArray ? MergeAllOf(branchSchema) : branchSchema);
                }
            }
        }

        return merged;
    }

    private static JsonObject CopyWithout(JsonObject schema, string key)
    {
        var copy = new JsonObject();
        foreach (var (name, value) in schema)
        {
            if (name != key)
            {
                copy[name] = value?.DeepClone();
            }
        }

        return copy;
    }

    /// <summary>
    /// Merges <paramref name="source"/> into <paramref name="target"/> (which must be owned by the caller).
    /// Properties and required names are unioned, a property declared twice becomes <c>allOf</c> of both
    /// subschemas, enum is intersected (an empty intersection keeps the target's enum), numeric bounds take
    /// the stricter value, and <c>additionalProperties: false</c> wins. Other keywords keep the target's value.
    /// </summary>
    private static void MergeInto(JsonObject target, JsonObject source)
    {
        if (source["properties"] is JsonObject sourceProperties)
        {
            if (target["properties"] is not JsonObject properties)
            {
                properties = new JsonObject();
                target["properties"] = properties;
            }

            foreach (var (name, subschema) in sourceProperties)
            {
                if (properties[name] is not JsonNode existing)
                {
                    properties[name] = subschema?.DeepClone();
                }
                else if (!JsonNode.DeepEquals(existing, subschema))
                {
                    properties[name] = new JsonObject
                    {
                        ["allOf"] = new JsonArray(existing.DeepClone(), subschema?.DeepClone()),
                    };
                }
            }
        }

        if (Json.StringItems(source["required"]).ToList() is { Count: > 0 } names)
        {
            if (target["required"] is not JsonArray required)
            {
                required = new JsonArray();
                target["required"] = required;
            }

            var present = Json.StringItems(required).ToHashSet(StringComparer.Ordinal);
            foreach (var name in names)
            {
                if (present.Add(name))
                {
                    required.Add(JsonValue.Create(name));
                }
            }
        }

        if (source["enum"] is JsonArray sourceEnum)
        {
            if (target["enum"] is JsonArray targetEnum)
            {
                var shared = targetEnum
                    .Where(t => sourceEnum.Any(v => Json.Text(v) == Json.Text(t)))
                    .Select(t => t?.DeepClone())
                    .ToArray();
                if (shared.Length > 0)
                {
                    target["enum"] = new JsonArray(shared);
                }
            }
            else
            {
                target["enum"] = sourceEnum.DeepClone();
            }
        }

        PickBound(target, source, "minimum", keepHigher: true);
        PickBound(target, source, "minLength", keepHigher: true);
        PickBound(target, source, "minItems", keepHigher: true);
        PickBound(target, source, "maximum", keepHigher: false);
        PickBound(target, source, "maxLength", keepHigher: false);
        PickBound(target, source, "maxItems", keepHigher: false);

        if (IsFalse(source["additionalProperties"]))
        {
            target["additionalProperties"] = JsonValue.Create(false);
        }

        foreach (var (name, value) in source)
        {
            if (!target.ContainsKey(name))
            {
                target[name] = value?.DeepClone();
            }
        }
    }

    private static void PickBound(JsonObject target, JsonObject source, string key, bool keepHigher)
    {
        if (!Json.TryGetNumber(source[key], out var incoming))
        {
            return;
        }

        if (!Json.TryGetNumber(target[key], out var current) || (keepHigher ? incoming > current : incoming < current))
        {
            target[key] = source[key]!.DeepClone();
        }
    }

    private static bool IsFalse(JsonNode? node)
        => node is JsonValue value && value.GetValueKind() == System.Text.Json.JsonValueKind.False;

    private JsonValue GenerateString(JsonObject s)
    {
        // The validator does not check "format", so a formatted value is only used when it also meets the length bounds.
        if (FormattedString(Json.GetString(s, "format")) is { } formatted && FitsLength(formatted, s))
        {
            return JsonValue.Create(formatted)!;
        }

        var min = Math.Min(Json.TryGetInt(s["minLength"], out var minLength) ? Math.Max(0, minLength) : 0, GeneratedSizeCap);
        var max = Math.Min(Json.TryGetInt(s["maxLength"], out var maxLength) ? Math.Max(min, maxLength) : min + 12, GeneratedSizeCap);
        return JsonValue.Create(RandomString(min, Math.Min(max, min + 24)))!;
    }

    private string? FormattedString(string? format)
    {
        switch (format)
        {
            case "date-time":
                return new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                    .AddMinutes(_random.Next(5_000_000)).ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            case "date":
                return new DateTime(2020, 1, 1).AddDays(_random.Next(3650)).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            case "email":
                return $"user{_random.Next(10_000)}@example.com";
            case "uri":
                return $"https://example.com/item/{_random.Next(10_000)}";
            case "uuid":
                var bytes = new byte[16];
                _random.NextBytes(bytes);
                return new Guid(bytes).ToString();
            default:
                return null;
        }
    }

    private static bool FitsLength(string value, JsonObject s)
        => (!Json.TryGetInt(s["minLength"], out var min) || value.Length >= min)
            && (!Json.TryGetInt(s["maxLength"], out var max) || value.Length <= max);

    private string RandomString(int min, int max)
    {
        var length = _random.Next(min, max + 1);
        return string.Create(length, _random, static (span, random) =>
        {
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = Alphabet[random.Next(Alphabet.Length)];
            }
        });
    }

    private static (double Low, double High) Range(JsonObject s, double defaultSpan)
    {
        double? low = Json.TryGetNumber(s["minimum"], out var min) ? min : null;
        double? high = Json.TryGetNumber(s["maximum"], out var max) ? max : null;
        // Exclusive bounds move to the nearest representable double, so a window such as (x, x + 1e-6) keeps its values.
        if (Json.TryGetNumber(s["exclusiveMinimum"], out var xmin))
        {
            low = Math.Max(low ?? double.MinValue, Math.BitIncrement(xmin));
        }

        if (Json.TryGetNumber(s["exclusiveMaximum"], out var xmax))
        {
            high = Math.Min(high ?? double.MaxValue, Math.BitDecrement(xmax));
        }

        var lo = low ?? (high.HasValue ? high.Value - defaultSpan : -defaultSpan / 2);
        var hi = high ?? lo + defaultSpan;
        return (lo, Math.Max(lo, hi));
    }

    private JsonValue GenerateInteger(JsonObject s)
    {
        var (low, high) = Range(s, 2000);
        var declaredLow = HasLowerBound(s);
        var declaredHigh = HasUpperBound(s);

        // Defaults stay inside the safe-integer range. A declared bound beyond it is kept as is, and the opposite side is
        // limited to 2000 values from it, because clamping the declared bound would produce values the schema rejects.
        long lo;
        long hi;
        if (declaredLow && low > MaxSafeInteger)
        {
            lo = ToLong(Math.Ceiling(low));
            hi = ToLong(Math.Min(Math.Floor(high), Math.Ceiling(low) + 2000));
        }
        else if (declaredHigh && high < -MaxSafeInteger)
        {
            hi = ToLong(Math.Floor(high));
            lo = ToLong(Math.Max(Math.Ceiling(low), Math.Floor(high) - 2000));
        }
        else
        {
            lo = ToLong(Math.Ceiling(Math.Clamp(low, -MaxSafeInteger, MaxSafeInteger)));
            hi = ToLong(Math.Floor(Math.Clamp(high, -MaxSafeInteger, MaxSafeInteger)));
        }

        if (hi < lo)
        {
            hi = lo;
        }

        if (Json.TryGetNumber(s["multipleOf"], out var step) && step >= 1 && step == Math.Floor(step))
        {
            var m = ToLong(step);
            var firstK = lo / m;
            if (lo % m != 0 && lo > 0)
            {
                firstK++;
            }

            var lastK = hi / m;
            if (hi % m != 0 && hi < 0)
            {
                lastK--;
            }

            // A range with no multiple of the step (for example 7..9 with multipleOf 5) yields its lower bound.
            return JsonValue.Create(lastK < firstK ? lo : NextInRange(firstK, lastK) * m)!;
        }

        return JsonValue.Create(NextInRange(lo, hi))!;
    }

    /// <summary>Returns a uniformly random value in the inclusive range; the span is computed unsigned so it cannot overflow.</summary>
    private long NextInRange(long low, long high)
    {
        var span = unchecked((ulong)high - (ulong)low);
        if (span >= long.MaxValue)
        {
            return _random.Next(2) == 0 ? low : high;
        }

        return low + _random.NextInt64(0, (long)span + 1);
    }

    private static bool HasLowerBound(JsonObject s) => s["minimum"] is not null || s["exclusiveMinimum"] is not null;

    private static bool HasUpperBound(JsonObject s) => s["maximum"] is not null || s["exclusiveMaximum"] is not null;

    private static long ToLong(double value) => value switch
    {
        >= 9.2233720368547758E18 => long.MaxValue,
        <= -9.2233720368547758E18 => long.MinValue,
        _ => (long)value,
    };

    private JsonValue GenerateNumber(JsonObject s)
    {
        var (low, high) = Range(s, 2000);
        var t = _random.NextDouble();
        var span = high - low;
        var raw = double.IsFinite(span) ? low + (t * span) : (low * (1 - t)) + (high * t);

        // Round for readable output only when the rounded value stays inside the bounds; a sliver-wide window would lose its values otherwise.
        var rounded = Math.Round(raw, 3);
        var value = !double.IsFinite(raw) ? low : rounded >= low && rounded <= high ? rounded : raw;
        return JsonValue.Create(Math.Clamp(value, low, high));
    }

    private JsonArray GenerateArray(JsonObject s, int depth)
    {
        var min = Math.Min(Json.TryGetInt(s["minItems"], out var minItems) ? Math.Max(0, minItems) : 0, GeneratedSizeCap);
        var max = Math.Min(Json.TryGetInt(s["maxItems"], out var maxItems) ? Math.Max(min, maxItems) : min + 3, GeneratedSizeCap);
        var count = depth >= MaxDepth ? min : _random.Next(min, Math.Min(max, min + 3) + 1);
        var array = new JsonArray();
        var unique = Json.GetBool(s, "uniqueItems");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < count * 4 && array.Count < count; i++)
        {
            var item = GenerateValue(s["items"], depth + 1);
            if (!unique || seen.Add(Json.Text(item)))
            {
                array.Add(item);
            }
        }

        return array;
    }

    private JsonObject GenerateObject(JsonObject s, int depth)
    {
        var result = new JsonObject();
        var required = Json.StringItems(s["required"]).ToHashSet(StringComparer.Ordinal);
        var properties = s["properties"] as JsonObject ?? [];
        foreach (var (name, propertySchema) in properties)
        {
            if (required.Contains(name) || (depth < MaxDepth && _random.Next(2) == 0))
            {
                result[name] = GenerateValue(propertySchema, depth + 1);
            }
        }

        foreach (var name in required.Where(r => !result.ContainsKey(r)))
        {
            result[name] = RandomString(1, 8);
        }

        return result;
    }

    private (JsonNode? Value, string? Description) Mutate(JsonObject valid, JsonObject schema)
    {
        var copy = (JsonObject)valid.DeepClone();
        var slots = new List<(JsonObject Parent, JsonObject ParentSchema, string Name, JsonObject Schema, string Path)>();
        CollectSlots(copy, schema, "", slots);

        var strategies = new List<Func<(JsonNode?, string?)>>();
        var requiredSlots = new List<(JsonObject Parent, string Name, string Path)>();
        CollectRequired(copy, schema, "", requiredSlots);
        if (requiredSlots.Count > 0)
        {
            strategies.Add(() =>
            {
                var (parent, name, path) = requiredSlots[_random.Next(requiredSlots.Count)];
                parent.Remove(name);
                return (copy, $"missing required property '{path}'");
            });
        }

        foreach (var slot in slots)
        {
            var types = JsonSchemaValidator.TypeSet(slot.Schema);
            if (types is { Count: > 0 })
            {
                strategies.Add(() =>
                {
                    JsonNode? wrong = types.Contains("string") ? JsonValue.Create(12345) : JsonValue.Create("not-a-" + types[0]);
                    slot.Parent[slot.Name] = wrong;
                    return (copy, $"wrong type for '{slot.Path}' ({Json.Kind(wrong)} instead of {string.Join("|", types)})");
                });
                if (!types.Contains("null"))
                {
                    strategies.Add(() =>
                    {
                        slot.Parent[slot.Name] = null;
                        return (copy, $"null for non-nullable '{slot.Path}'");
                    });
                }

                if (types.Contains("integer") && !types.Contains("number"))
                {
                    strategies.Add(() =>
                    {
                        slot.Parent[slot.Name] = 1.5;
                        return (copy, $"fractional value for integer '{slot.Path}'");
                    });
                }
            }

            if (slot.Schema["enum"] is JsonArray)
            {
                strategies.Add(() =>
                {
                    slot.Parent[slot.Name] = "__not_in_enum__";
                    return (copy, $"value outside enum for '{slot.Path}'");
                });
            }

            if (Json.TryGetNumber(slot.Schema["maximum"], out var max))
            {
                strategies.Add(() =>
                {
                    slot.Parent[slot.Name] = Math.Floor(max) + 1;
                    return (copy, $"'{slot.Path}' above maximum {max}");
                });
            }

            if (Json.TryGetNumber(slot.Schema["minimum"], out var min))
            {
                strategies.Add(() =>
                {
                    slot.Parent[slot.Name] = Math.Ceiling(min) - 1;
                    return (copy, $"'{slot.Path}' below minimum {min}");
                });
            }

            // Lengths beyond the generated-size cap are skipped: building such a string would allocate gigabytes.
            if (Json.TryGetInt(slot.Schema["maxLength"], out var maxLength) && maxLength is >= 0 and < GeneratedSizeCap)
            {
                strategies.Add(() =>
                {
                    slot.Parent[slot.Name] = new string('x', maxLength + 1);
                    return (copy, $"'{slot.Path}' longer than maxLength {maxLength}");
                });
            }

            if (Json.TryGetInt(slot.Schema["minLength"], out var minLength) && minLength is > 0 and <= GeneratedSizeCap)
            {
                strategies.Add(() =>
                {
                    slot.Parent[slot.Name] = new string('x', minLength - 1);
                    return (copy, $"'{slot.Path}' shorter than minLength {minLength}");
                });
            }
        }

        if (schema["additionalProperties"] is JsonValue ap && ap.GetValueKind() == System.Text.Json.JsonValueKind.False)
        {
            strategies.Add(() =>
            {
                copy["__unexpected__"] = true;
                return (copy, "unexpected extra property");
            });
        }

        strategies.Add(() => (JsonValue.Create("not-an-object"), "arguments is a string instead of an object"));
        strategies.Add(() => (new JsonArray(1, 2, 3), "arguments is an array instead of an object"));

        return strategies[_random.Next(strategies.Count)]();
    }

    private static void CollectSlots(
        JsonObject value,
        JsonObject schema,
        string prefix,
        List<(JsonObject Parent, JsonObject ParentSchema, string Name, JsonObject Schema, string Path)> slots)
    {
        if (schema["properties"] is not JsonObject properties)
        {
            return;
        }

        foreach (var (name, child) in value.ToList())
        {
            if (properties[name] is not JsonObject childSchema)
            {
                continue;
            }

            var path = prefix.Length == 0 ? name : $"{prefix}.{name}";
            slots.Add((value, schema, name, childSchema, path));
            if (child is JsonObject nested)
            {
                CollectSlots(nested, childSchema, path, slots);
            }
        }
    }

    private static void CollectRequired(JsonObject value, JsonObject schema, string prefix, List<(JsonObject, string, string)> slots)
    {
        foreach (var name in Json.StringItems(schema["required"]))
        {
            if (value.ContainsKey(name))
            {
                slots.Add((value, name, prefix.Length == 0 ? name : $"{prefix}.{name}"));
            }
        }

        if (schema["properties"] is JsonObject properties)
        {
            foreach (var (name, child) in value.ToList())
            {
                if (child is JsonObject nested && properties[name] is JsonObject childSchema)
                {
                    CollectRequired(nested, childSchema, prefix.Length == 0 ? name : $"{prefix}.{name}", slots);
                }
            }
        }
    }
}
