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
        JsonArray a => [.. a.Select(x => Json.Text(x).Trim('"'))],
        _ => null,
    };

    private static void CheckNumber(JsonObject s, double value, string path, List<string> errors)
    {
        if (Json.TryGetNumber(s["minimum"], out var min) && value < min)
        {
            errors.Add($"{path}: {value} is less than minimum {min}");
        }

        if (Json.TryGetNumber(s["maximum"], out var max) && value > max)
        {
            errors.Add($"{path}: {value} is greater than maximum {max}");
        }

        if (Json.TryGetNumber(s["exclusiveMinimum"], out var xmin) && value <= xmin)
        {
            errors.Add($"{path}: {value} must be greater than {xmin}");
        }

        if (Json.TryGetNumber(s["exclusiveMaximum"], out var xmax) && value >= xmax)
        {
            errors.Add($"{path}: {value} must be less than {xmax}");
        }

        if (Json.TryGetNumber(s["multipleOf"], out var step) && step > 0)
        {
            var quotient = value / step;
            if (Math.Abs(quotient - Math.Round(quotient)) > 1e-9)
            {
                errors.Add($"{path}: {value} is not a multiple of {step}");
            }
        }
    }

    private static void CheckString(JsonObject s, string value, string path, List<string> errors)
    {
        var length = new System.Globalization.StringInfo(value).LengthInTextElements;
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
            try
            {
                if (!Regex.IsMatch(value, pattern, RegexOptions.None, RegexTimeout))
                {
                    errors.Add($"{path}: string does not match pattern {pattern}");
                }
            }
            catch (ArgumentException)
            {
                // An invalid pattern cannot be enforced.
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

        if (Json.GetBool(s, "uniqueItems"))
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (array.Any(item => !seen.Add(Json.Text(item))))
            {
                errors.Add($"{path}: items are not unique");
            }
        }

        if (s["items"] is JsonNode itemSchema && itemSchema is not JsonArray)
        {
            for (var i = 0; i < array.Count; i++)
            {
                Validate(array[i], itemSchema, $"{path}[{i}]", errors);
            }
        }
    }

    private static void CheckObject(JsonObject s, JsonObject obj, string path, List<string> errors)
    {
        if (s["required"] is JsonArray required)
        {
            foreach (var name in required.Select(r => Json.Text(r).Trim('"')))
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

        var properties = s["properties"] as JsonObject;
        foreach (var (name, value) in obj)
        {
            if (properties is not null && properties.TryGetPropertyValue(name, out var propertySchema))
            {
                Validate(value, propertySchema, $"{path}.{name}", errors);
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
    }
}
