using System.Collections.Concurrent;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace McpToolContractTests;

/// <summary>
/// A small JSON Schema validator covering the keywords MCP tool schemas use in practice:
/// type, enum, const, numeric and length bounds, pattern, multipleOf, required, properties,
/// additionalProperties, items, allOf, anyOf, oneOf and not. Unknown keywords are ignored.
/// </summary>
internal static class JsonSchemaValidator
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(100);

    public static bool IsValid(JsonNode? instance, JsonNode? schema) => Validate(instance, schema).Count == 0;

    public static List<string> Validate(JsonNode? instance, JsonNode? schema)
    {
        var errors = new List<string>();
        Validate(instance, schema, "$", errors);
        return errors;
    }

    private static void Validate(JsonNode? instance, JsonNode? schema, string path, List<string> errors)
    {
        if (schema is JsonValue boolSchema && boolSchema.GetValueKind() is System.Text.Json.JsonValueKind.False)
        {
            errors.Add($"{path}: no value is allowed here");
            return;
        }

        if (schema is not JsonObject s)
        {
            return;
        }

        var kind = Json.Kind(instance);
        var types = TypeSet(s);
        if (types is not null && !types.Any(t => t == kind || (t == "number" && kind == "integer")))
        {
            errors.Add($"{path}: expected {string.Join(" or ", types)} but got {kind}");
            return;
        }

        if (s["enum"] is JsonArray allowed && !allowed.Any(a => JsonNode.DeepEquals(a, instance)))
        {
            errors.Add($"{path}: value {Json.Text(instance)} is not one of {allowed.ToJsonString()}");
        }

        if (s.ContainsKey("const") && !JsonNode.DeepEquals(s["const"], instance))
        {
            errors.Add($"{path}: value must be {Json.Text(s["const"])}");
        }

        if (kind is "integer" or "number" && Json.TryGetNumber(instance, out var number))
        {
            CheckNumber(s, number, path, errors);
        }
        else if (kind == "string")
        {
            CheckString(s, instance!.GetValue<string>(), path, errors);
        }
        else if (instance is JsonArray array)
        {
            CheckArray(s, array, path, errors);
        }
        else if (instance is JsonObject obj)
        {
            CheckObject(s, obj, path, errors);
        }

        CheckCombinators(instance, s, path, errors);
    }

    public static IReadOnlyList<string>? TypeSet(JsonObject schema) => schema["type"] switch
    {
        JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.String => [v.GetValue<string>()],
        JsonArray a => [.. Json.StringItems(a)],
        _ => null,
    };

    private static void CheckNumber(JsonObject s, double value, string path, List<string> errors)
    {
        if (Json.TryGetNumber(s["minimum"], out var min) && value < min)
        {
            errors.Add($"{path}: {Json.Num(value)} is less than minimum {Json.Num(min)}");
        }

        if (Json.TryGetNumber(s["maximum"], out var max) && value > max)
        {
            errors.Add($"{path}: {Json.Num(value)} is greater than maximum {Json.Num(max)}");
        }

        if (Json.TryGetNumber(s["exclusiveMinimum"], out var xmin) && value <= xmin)
        {
            errors.Add($"{path}: {Json.Num(value)} must be greater than {Json.Num(xmin)}");
        }

        if (Json.TryGetNumber(s["exclusiveMaximum"], out var xmax) && value >= xmax)
        {
            errors.Add($"{path}: {Json.Num(value)} must be less than {Json.Num(xmax)}");
        }

        if (Json.TryGetNumber(s["multipleOf"], out var step) && step > 0)
        {
            var quotient = value / step;
            if (Math.Abs(quotient - Math.Round(quotient)) > 1e-9)
            {
                errors.Add($"{path}: {Json.Num(value)} is not a multiple of {Json.Num(step)}");
            }
        }
    }

    private static void CheckString(JsonObject s, string value, string path, List<string> errors)
    {
        var length = 0;
        foreach (var _ in value.EnumerateRunes())
        {
            length++;
        }

        if (Json.TryGetInt(s["minLength"], out var minLength) && length < minLength)
        {
            errors.Add($"{path}: string shorter than {minLength}");
        }

        if (Json.TryGetInt(s["maxLength"], out var maxLength) && length > maxLength)
        {
            errors.Add($"{path}: string longer than {maxLength}");
        }

        var pattern = Json.GetString(s, "pattern");
        if (pattern is not null)
        {
            var regex = PatternCache.Get(pattern);
            if (regex is null)
            {
                // An invalid pattern cannot be enforced.
                return;
            }

            try
            {
                if (!regex.IsMatch(value))
                {
                    errors.Add($"{path}: string does not match pattern {pattern}");
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Treat pathological patterns as unenforceable.
            }
        }
    }

    private static void CheckArray(JsonObject s, JsonArray array, string path, List<string> errors)
    {
        if (Json.TryGetInt(s["minItems"], out var minItems) && array.Count < minItems)
        {
            errors.Add($"{path}: fewer than {minItems} items");
        }

        if (Json.TryGetInt(s["maxItems"], out var maxItems) && array.Count > maxItems)
        {
            errors.Add($"{path}: more than {maxItems} items");
        }

        if (Json.GetBool(s, "uniqueItems") && Json.HasSemanticDuplicate(array))
        {
            errors.Add($"{path}: items are not unique");
        }

        // Tuple form: "prefixItems" (2020-12), or an "items" array (draft-07) whose schemas apply by position.
        var tuple = s["prefixItems"] as JsonArray;
        var legacyTuple = tuple is null ? s["items"] as JsonArray : null;
        var tupleSchemas = tuple ?? legacyTuple;
        var tupleCount = tupleSchemas?.Count ?? 0;
        if (tupleSchemas is not null)
        {
            for (var i = 0; i < Math.Min(tupleCount, array.Count); i++)
            {
                Validate(array[i], tupleSchemas[i], $"{path}[{i}]", errors);
            }
        }

        // The schema for elements after the tuple: "items" (2020-12, or a single schema) or "additionalItems" (draft-07 tuple).
        var restSchema = legacyTuple is not null ? s["additionalItems"] : s["items"];
        if (restSchema is not null && restSchema is not JsonArray)
        {
            for (var i = tupleCount; i < array.Count; i++)
            {
                Validate(array[i], restSchema, $"{path}[{i}]", errors);
            }
        }

        if (s["contains"] is JsonNode containsSchema)
        {
            var matches = 0;
            for (var i = 0; i < array.Count; i++)
            {
                var itemErrors = new List<string>();
                Validate(array[i], containsSchema, $"{path}[{i}]", itemErrors);
                if (itemErrors.Count == 0)
                {
                    matches++;
                }
            }

            var minContains = Json.TryGetInt(s["minContains"], out var min) ? min : 1;
            if (matches < minContains)
            {
                errors.Add(matches == 0
                    ? $"{path}: no item matches 'contains'"
                    : $"{path}: fewer than {minContains} items match 'contains'");
            }

            if (Json.TryGetInt(s["maxContains"], out var maxContains) && matches > maxContains)
            {
                errors.Add($"{path}: more than {maxContains} items match 'contains'");
            }
        }
    }

    private static void CheckObject(JsonObject s, JsonObject obj, string path, List<string> errors)
    {
        if (s["required"] is JsonArray required)
        {
            foreach (var name in Json.StringItems(required))
            {
                if (!obj.ContainsKey(name))
                {
                    errors.Add($"{path}: missing required property '{name}'");
                }
            }
        }

        if (Json.TryGetInt(s["minProperties"], out var minProps) && obj.Count < minProps)
        {
            errors.Add($"{path}: fewer than {minProps} properties");
        }

        if (Json.TryGetInt(s["maxProperties"], out var maxProps) && obj.Count > maxProps)
        {
            errors.Add($"{path}: more than {maxProps} properties");
        }

        if (s["propertyNames"] is JsonNode propertyNamesSchema)
        {
            foreach (var key in obj.Select(p => p.Key))
            {
                var nameErrors = new List<string>();
                Validate(JsonValue.Create(key), propertyNamesSchema, path, nameErrors);
                if (nameErrors.Count > 0)
                {
                    errors.Add($"{path}: property name '{key}' is invalid");
                }
            }
        }

        if (s["dependentRequired"] is JsonObject dependentRequired)
        {
            foreach (var (trigger, dependents) in dependentRequired)
            {
                if (!obj.ContainsKey(trigger) || dependents is not JsonArray dependentList)
                {
                    continue;
                }

                foreach (var dependent in Json.StringItems(dependentList))
                {
                    if (!obj.ContainsKey(dependent))
                    {
                        errors.Add($"{path}: property '{dependent}' is required when '{trigger}' is present");
                    }
                }
            }
        }

        if (s["dependentSchemas"] is JsonObject dependentSchemas)
        {
            foreach (var (trigger, dependentSchema) in dependentSchemas)
            {
                if (obj.ContainsKey(trigger))
                {
                    Validate(obj, dependentSchema, path, errors);
                }
            }
        }

        var properties = s["properties"] as JsonObject;
        var patternProperties = s["patternProperties"] as JsonObject;
        foreach (var (name, value) in obj)
        {
            var covered = false;
            if (properties is not null && properties.TryGetPropertyValue(name, out var propertySchema))
            {
                Validate(value, propertySchema, $"{path}.{name}", errors);
                covered = true;
            }

            if (patternProperties is not null && ApplyPatternProperties(patternProperties, name, value, path, errors))
            {
                covered = true;
            }

            if (covered)
            {
                continue;
            }

            switch (s["additionalProperties"])
            {
                case JsonValue v when v.GetValueKind() == System.Text.Json.JsonValueKind.False:
                    errors.Add($"{path}: unexpected property '{name}'");
                    break;
                case JsonObject additional:
                    Validate(value, additional, $"{path}.{name}", errors);
                    break;
            }
        }
    }

    /// <summary>
    /// Validates <paramref name="value"/> against every <c>patternProperties</c> schema whose pattern matches
    /// <paramref name="name"/>. Returns true when at least one pattern covers the name, so that
    /// <c>additionalProperties</c> does not apply to it. A pattern that cannot be compiled or times out
    /// is not enforced, but still covers the name to avoid reporting a valid property as unexpected.
    /// </summary>
    private static bool ApplyPatternProperties(JsonObject patternProperties, string name, JsonNode? value, string path, List<string> errors)
    {
        var covered = false;
        foreach (var (pattern, patternSchema) in patternProperties)
        {
            var regex = PatternCache.Get(pattern);
            if (regex is null)
            {
                // Uncompilable pattern: it cannot be enforced, so the name is treated as covered.
                covered = true;
                continue;
            }

            try
            {
                if (regex.IsMatch(name))
                {
                    covered = true;
                    Validate(value, patternSchema, $"{path}.{name}", errors);
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // Pathological pattern: unenforceable, so the name is treated as covered.
                covered = true;
            }
        }

        return covered;
    }

    private static void CheckCombinators(JsonNode? instance, JsonObject s, string path, List<string> errors)
    {
        if (s["allOf"] is JsonArray allOf)
        {
            foreach (var sub in allOf)
            {
                Validate(instance, sub, path, errors);
            }
        }

        if (s["anyOf"] is JsonArray anyOf && anyOf.Count > 0 && !anyOf.Any(sub => IsValid(instance, sub)))
        {
            errors.Add($"{path}: value does not match any schema in anyOf");
        }

        if (s["oneOf"] is JsonArray oneOf && oneOf.Count > 0 && oneOf.Count(sub => IsValid(instance, sub)) != 1)
        {
            errors.Add($"{path}: value must match exactly one schema in oneOf");
        }

        if (s["not"] is JsonNode not && IsValid(instance, not))
        {
            errors.Add($"{path}: value must not match the 'not' schema");
        }

        if (s["if"] is JsonNode ifSchema)
        {
            var branch = IsValid(instance, ifSchema) ? s["then"] : s["else"];
            if (branch is not null)
            {
                Validate(instance, branch, path, errors);
            }
        }
    }
}

/// <summary>
/// Compiles JSON Schema (ECMA-262) patterns once and reuses them. The cache is cleared when it
/// grows past 256 entries, which bounds memory for long-running fuzzing over many schemas.
/// </summary>
internal static class PatternCache
{
    private const int MaxEntries = 256;

    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(100);

    private static readonly ConcurrentDictionary<string, Regex?> Cache = new(StringComparer.Ordinal);

    /// <summary>
    /// Returns the compiled regex for <paramref name="pattern"/>, or null when the pattern cannot be
    /// compiled. A null result means the pattern is not enforced.
    /// </summary>
    public static Regex? Get(string pattern)
    {
        if (Cache.Count >= MaxEntries)
        {
            Cache.Clear();
        }

        return Cache.GetOrAdd(pattern, Compile);
    }

    private static Regex? Compile(string pattern)
    {
        try
        {
            return new Regex(pattern, RegexOptions.CultureInvariant | RegexOptions.ECMAScript, MatchTimeout);
        }
        catch (ArgumentException)
        {
            // ECMAScript mode rejects constructs such as lookbehind, \p{..} and named groups.
        }

        try
        {
            return new Regex(RewriteDigitEscapes(pattern), RegexOptions.CultureInvariant, MatchTimeout);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Rewrites <c>\d</c> and <c>\D</c> to ASCII-only equivalents so that .NET does not match Unicode
    /// decimal digits. Escape pairs are copied unchanged, so an escaped backslash followed by a
    /// <c>d</c> is left alone.
    /// </summary>
    private static string RewriteDigitEscapes(string pattern)
    {
        var sb = new StringBuilder(pattern.Length + 16);
        var inClass = false;

        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                var next = pattern[++i];
                if (next == 'd')
                {
                    sb.Append(inClass ? "0-9" : "[0-9]");
                }
                else if (next == 'D' && !inClass)
                {
                    sb.Append("[^0-9]");
                }
                else
                {
                    sb.Append(c).Append(next);
                }
            }
            else
            {
                if (c == '[' && !inClass)
                {
                    inClass = true;
                }
                else if (c == ']' && inClass)
                {
                    inClass = false;
                }

                sb.Append(c);
            }
        }

        return sb.ToString();
    }
}
