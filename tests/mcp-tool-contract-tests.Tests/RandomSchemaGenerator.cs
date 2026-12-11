using System.Text.Json.Nodes;

namespace McpToolContractTests.Tests;

/// <summary>
/// Builds random, well-formed JSON Schemas from a seed. Covers type unions that include null, nested objects and
/// arrays up to depth 4, minItems/maxItems/uniqueItems, enum and const, fractional exclusive bounds one micro apart,
/// integer multipleOf (including ranges that contain no multiple), string lengths beyond the default span, and
/// anyOf/oneOf/allOf. The same seed always yields the same schema.
/// </summary>
internal static class RandomSchemaGenerator
{
    private const int MaxDepth = 4;
    private const long SafeIntegerEdge = 9007199254740993L;
    private static readonly string[] PropertyNames = ["alpha", "beta", "gamma", "delta", "epsilon"];

    /// <summary>Returns a random object schema for <paramref name="seed"/>.</summary>
    public static JsonObject Generate(int seed)
    {
        var random = new Random(seed);
        var root = ObjectSchema(random, 0);
        return random.Next(6) switch
        {
            0 => new JsonObject { ["anyOf"] = new JsonArray(root, ObjectSchema(random, 1)) },
            1 => new JsonObject { ["allOf"] = new JsonArray(root, ObjectSchema(random, 1)) },
            _ => root,
        };
    }

    private static JsonObject Schema(Random random, int depth)
    {
        var schema = random.Next(depth >= MaxDepth ? 6 : 10) switch
        {
            0 => StringSchema(random),
            1 => IntegerSchema(random),
            2 => NumberSchema(random),
            3 => new JsonObject { ["type"] = "boolean" },
            4 => EnumSchema(random),
            5 => new JsonObject { ["const"] = RandomScalar(random) },
            6 => ArraySchema(random, depth),
            7 => ObjectSchema(random, depth),
            8 => Combinator(random, depth, "anyOf"),
            _ => Combinator(random, depth, "oneOf"),
        };

        if (schema["type"] is JsonValue typeValue && random.Next(3) == 0)
        {
            var type = typeValue.GetValue<string>();
            schema["type"] = new JsonArray(type, "null");
        }

        return schema;
    }

    private static JsonObject StringSchema(Random random)
    {
        var schema = new JsonObject { ["type"] = "string" };
        if (random.Next(4) == 0)
        {
            schema["format"] = Pick(random, "date-time", "date", "email", "uri", "uuid");
        }

        var min = random.Next(50) == 0 ? 1_000_000_000 : Pick(random, 0, 1, 3, 13, 30, 60);
        if (random.Next(2) == 0)
        {
            schema["minLength"] = min;
        }

        if (random.Next(3) == 0)
        {
            var max = random.Next(8) == 0 ? int.MaxValue : Math.Max(0, min + random.Next(-8, 40));
            schema["maxLength"] = max;
        }

        return schema;
    }

    private static JsonObject IntegerSchema(Random random)
    {
        var schema = new JsonObject { ["type"] = "integer" };
        if (random.Next(3) == 0)
        {
            // Every integer in [min, min + step - 2] is off the multiples of step, so no valid value exists.
            var step = random.Next(2, 13);
            var min = random.Next(-20, 20) * step + 1;
            schema["multipleOf"] = step;
            schema["minimum"] = min;
            schema["maximum"] = min + step - 2;
            return schema;
        }

        if (random.Next(3) == 0)
        {
            schema["multipleOf"] = random.Next(1, 9);
        }

        if (random.Next(2) == 0)
        {
            schema["minimum"] = IntegerBound(random);
        }

        if (random.Next(2) == 0)
        {
            schema["maximum"] = IntegerBound(random);
        }

        return schema;
    }

    private static JsonValue IntegerBound(Random random) => JsonValue.Create(Pick(random,
        -5L, 0L, 7L, 1000L, 3_000_000_000_000L, SafeIntegerEdge, -SafeIntegerEdge, long.MaxValue, long.MinValue))!;

    private static JsonObject NumberSchema(Random random)
    {
        var schema = new JsonObject { ["type"] = "number" };
        var low = Math.Round((random.NextDouble() * 20) - 10, 3);
        if (random.Next(2) == 0)
        {
            // An open interval only a sliver wide, e.g. (x, x + 1e-6).
            schema["exclusiveMinimum"] = low;
            schema["exclusiveMaximum"] = low + Pick(random, 1e-6, 5e-7, 1e-9, 0.25);
        }
        else if (random.Next(2) == 0)
        {
            schema["minimum"] = low;
            schema["maximum"] = low + random.NextDouble();
        }

        return schema;
    }

    private static JsonObject EnumSchema(Random random)
    {
        var values = new JsonArray();
        for (var i = 0; i < random.Next(1, 5); i++)
        {
            values.Add(RandomScalar(random));
        }

        return new JsonObject { ["enum"] = values };
    }

    private static JsonValue? RandomScalar(Random random) => random.Next(6) switch
    {
        0 => JsonValue.Create("red"),
        1 => JsonValue.Create("blue"),
        2 => JsonValue.Create(random.Next(-3, 4)),
        3 => JsonValue.Create(random.Next(2) == 0),
        4 => JsonValue.Create(Math.Round(random.NextDouble(), 2)),
        _ => null,
    };

    private static JsonObject ArraySchema(Random random, int depth)
    {
        var schema = new JsonObject { ["type"] = "array" };
        var min = random.Next(40) == 0 ? 400 : random.Next(0, 4);
        var max = min + random.Next(0, 4);
        schema["minItems"] = min;
        if (random.Next(3) == 0)
        {
            // Sometimes maxItems is below minItems, which admits no value at all.
            schema["maxItems"] = random.Next(5) == 0 ? Math.Max(0, min - 1) : max;
        }

        if (random.Next(3) == 0)
        {
            schema["uniqueItems"] = true;
        }

        if (random.Next(8) != 0)
        {
            schema["items"] = Schema(random, depth + 1);
        }

        return schema;
    }

    private static JsonObject ObjectSchema(Random random, int depth)
    {
        var schema = new JsonObject { ["type"] = "object" };
        var properties = new JsonObject();
        var required = new JsonArray();
        var count = random.Next(0, 5);
        for (var i = 0; i < count; i++)
        {
            var name = PropertyNames[i];
            properties[name] = Schema(random, depth + 1);
            if (random.Next(2) == 0)
            {
                required.Add(name);
            }
        }

        schema["properties"] = properties;
        if (required.Count > 0)
        {
            schema["required"] = required;
        }

        if (random.Next(4) == 0)
        {
            schema["additionalProperties"] = false;
        }

        return schema;
    }

    private static JsonObject Combinator(Random random, int depth, string keyword)
    {
        var branches = new JsonArray();
        for (var i = 0; i < random.Next(2, 4); i++)
        {
            branches.Add(Schema(random, depth + 1));
        }

        return new JsonObject { [keyword] = branches };
    }

    private static T Pick<T>(Random random, params T[] options) => options[random.Next(options.Length)];
}
