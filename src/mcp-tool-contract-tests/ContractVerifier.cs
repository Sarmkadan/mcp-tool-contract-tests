using System.Text.Json.Nodes;

namespace McpToolContractTests;

/// <summary>
/// Compares two <see cref="ToolSchemaSnapshot"/> instances and classifies each difference.
/// Input schemas are compared from the caller's point of view (tightening breaks callers),
/// output schemas from the consumer's point of view (loosening breaks consumers).
/// </summary>
public static class ContractVerifier
{
    private static readonly string[] LowerBounds = ["minimum", "exclusiveMinimum", "minLength", "minItems", "minProperties"];
    private static readonly string[] UpperBounds = ["maximum", "exclusiveMaximum", "maxLength", "maxItems", "maxProperties"];

    /// <summary>Compares <paramref name="baseline"/> with <paramref name="current"/>.</summary>
    /// <param name="baseline">The approved snapshot.</param>
    /// <param name="current">The snapshot of the running server.</param>
    /// <returns>The classified differences.</returns>
    public static ContractReport Compare(ToolSchemaSnapshot baseline, ToolSchemaSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(baseline);
        ArgumentNullException.ThrowIfNull(current);

        var changes = new List<ContractChange>();
        CompareKeyed(baseline.Tools, current.Tools, "tools", "tool", changes, (path, b, c) =>
        {
            CompareDescription(path, b, c, changes);
            new SchemaDiff(changes, isOutput: false).Compare($"{path}/inputSchema", b["inputSchema"], c["inputSchema"]);
            if (b["outputSchema"] is not null || c["outputSchema"] is not null)
            {
                new SchemaDiff(changes, isOutput: true).Compare($"{path}/outputSchema", b["outputSchema"], c["outputSchema"]);
            }
        });
        CompareKeyed(baseline.Prompts, current.Prompts, "prompts", "prompt", changes, (path, b, c) =>
        {
            CompareDescription(path, b, c, changes);
            ComparePromptArguments(path, b, c, changes);
        });
        CompareKeyed(baseline.Resources, current.Resources, "resources", "resource", changes, (path, b, c) =>
        {
            CompareDescription(path, b, c, changes);
            if (Json.GetString(b, "mimeType") != Json.GetString(c, "mimeType"))
            {
                changes.Add(new ContractChange(ChangeSeverity.Breaking, path,
                    $"mimeType changed from {Json.Text(b["mimeType"])} to {Json.Text(c["mimeType"])}"));
            }

            if (Json.GetString(b, "name") != Json.GetString(c, "name"))
            {
                changes.Add(new ContractChange(ChangeSeverity.Info, path, "name changed"));
            }
        });
        return new ContractReport(changes);
    }

    private static void CompareKeyed(
        IReadOnlyDictionary<string, JsonObject> baseline,
        IReadOnlyDictionary<string, JsonObject> current,
        string section,
        string label,
        List<ContractChange> changes,
        Action<string, JsonObject, JsonObject> compareEntry)
    {
        foreach (var (key, b) in baseline)
        {
            var path = $"{section}/{key}";
            if (current.TryGetValue(key, out var c))
            {
                compareEntry(path, b, c);
            }
            else
            {
                changes.Add(new ContractChange(ChangeSeverity.Breaking, path, $"{label} was removed"));
            }
        }

        foreach (var key in current.Keys.Where(k => !baseline.ContainsKey(k)))
        {
            changes.Add(new ContractChange(ChangeSeverity.Additive, $"{section}/{key}", $"{label} was added"));
        }
    }

    private static void CompareDescription(string path, JsonObject b, JsonObject c, List<ContractChange> changes)
    {
        if (Json.GetString(b, "description") != Json.GetString(c, "description"))
        {
            changes.Add(new ContractChange(ChangeSeverity.Info, path, "description changed"));
        }
    }

    private static void ComparePromptArguments(string path, JsonObject b, JsonObject c, List<ContractChange> changes)
    {
        static Dictionary<string, bool> Arguments(JsonObject prompt) => (prompt["arguments"] as JsonArray ?? [])
            .OfType<JsonObject>()
            .Where(a => Json.GetString(a, "name") is not null)
            .ToDictionary(a => Json.GetString(a, "name")!, a => Json.GetBool(a, "required"), StringComparer.Ordinal);

        var before = Arguments(b);
        var after = Arguments(c);
        foreach (var (name, wasRequired) in before)
        {
            var argPath = $"{path}/arguments/{name}";
            if (!after.TryGetValue(name, out var isRequired))
            {
                changes.Add(new ContractChange(ChangeSeverity.Breaking, argPath, "argument was removed"));
            }
            else if (!wasRequired && isRequired)
            {
                changes.Add(new ContractChange(ChangeSeverity.Breaking, argPath, "argument became required"));
            }
            else if (wasRequired && !isRequired)
            {
                changes.Add(new ContractChange(ChangeSeverity.Additive, argPath, "argument became optional"));
            }
        }

        foreach (var (name, isRequired) in after.Where(a => !before.ContainsKey(a.Key)))
        {
            changes.Add(isRequired
                ? new ContractChange(ChangeSeverity.Breaking, $"{path}/arguments/{name}", "new required argument")
                : new ContractChange(ChangeSeverity.Additive, $"{path}/arguments/{name}", "new optional argument"));
        }
    }

    private sealed class SchemaDiff(List<ContractChange> changes, bool isOutput)
    {
        public void Compare(string path, JsonNode? before, JsonNode? after)
        {
            if (before is null && after is null)
            {
                return;
            }

            if (before is null)
            {
                Tighten(path, "schema was introduced");
                return;
            }

            if (after is null)
            {
                Loosen(path, "schema was removed");
                return;
            }

            if (before is not JsonObject b || after is not JsonObject c)
            {
                if (!JsonNode.DeepEquals(before, after))
                {
                    changes.Add(new ContractChange(ChangeSeverity.Breaking, path,
                        $"schema changed from {Json.Text(before)} to {Json.Text(after)}"));
                }

                return;
            }

            CompareTypes(path, b, c);
            CompareEnum(path, b, c);
            CompareBounds(path, b, c);
            CompareKeyword(path, b, c, "pattern");
            CompareKeyword(path, b, c, "format");
            CompareKeyword(path, b, c, "multipleOf");
            if (b.ContainsKey("const") || c.ContainsKey("const"))
            {
                if (!JsonNode.DeepEquals(b["const"], c["const"]))
                {
                    changes.Add(new ContractChange(ChangeSeverity.Breaking, path, "const value changed"));
                }
            }

            if (Json.GetString(b, "description") != Json.GetString(c, "description"))
            {
                changes.Add(new ContractChange(ChangeSeverity.Info, path, "description changed"));
            }

            CompareProperties(path, b, c);
            CompareAdditionalProperties(path, b, c);
            if (b["items"] is not null || c["items"] is not null)
            {
                Compare($"{path}/items", b["items"], c["items"]);
            }

            foreach (var combinator in new[] { "anyOf", "oneOf", "allOf" })
            {
                if (!JsonNode.DeepEquals(b[combinator], c[combinator]))
                {
                    changes.Add(new ContractChange(ChangeSeverity.Breaking, $"{path}/{combinator}",
                        $"{combinator} changed; composite schemas are compared conservatively"));
                }
            }
        }

        private void CompareTypes(string path, JsonObject b, JsonObject c)
        {
            var before = JsonSchemaValidator.TypeSet(b);
            var after = JsonSchemaValidator.TypeSet(c);
            if (before is null && after is null)
            {
                return;
            }

            if (before is null)
            {
                Tighten(path, $"type restricted to {string.Join("|", after!)}");
                return;
            }

            if (after is null)
            {
                Loosen(path, "type restriction removed");
                return;
            }

            static bool Covers(IReadOnlyList<string> set, string type)
                => set.Contains(type) || (type == "integer" && set.Contains("number"));

            var lost = before.Where(t => !Covers(after, t)).ToList();
            var gained = after.Where(t => !Covers(before, t)).ToList();
            var description = $"type changed from {string.Join("|", before)} to {string.Join("|", after)}";
            if (lost.Count > 0)
            {
                Tighten(path, $"{description} (narrowed)");
            }

            if (gained.Count > 0)
            {
                Loosen(path, $"{description} (widened)");
            }
        }

        private void CompareEnum(string path, JsonObject b, JsonObject c)
        {
            var before = (b["enum"] as JsonArray)?.Select(Json.Text).ToHashSet(StringComparer.Ordinal);
            var after = (c["enum"] as JsonArray)?.Select(Json.Text).ToHashSet(StringComparer.Ordinal);
            if (before is null && after is null)
            {
                return;
            }

            if (before is null)
            {
                Tighten(path, "enum restriction introduced");
                return;
            }

            if (after is null)
            {
                Loosen(path, "enum restriction removed");
                return;
            }

            var removed = before.Except(after).Order(StringComparer.Ordinal).ToList();
            var added = after.Except(before).Order(StringComparer.Ordinal).ToList();
            if (removed.Count > 0)
            {
                Tighten(path, $"enum values removed: {string.Join(", ", removed)}");
            }

            if (added.Count > 0)
            {
                Loosen(path, $"enum values added: {string.Join(", ", added)}");
            }
        }

        private void CompareBounds(string path, JsonObject b, JsonObject c)
        {
            foreach (var keyword in LowerBounds)
            {
                CompareBound(path, b, c, keyword, tighterWhenHigher: true);
            }

            foreach (var keyword in UpperBounds)
            {
                CompareBound(path, b, c, keyword, tighterWhenHigher: false);
            }
        }

        private void CompareBound(string path, JsonObject b, JsonObject c, string keyword, bool tighterWhenHigher)
        {
            var hasBefore = Json.TryGetNumber(b[keyword], out var before);
            var hasAfter = Json.TryGetNumber(c[keyword], out var after);
            if (!hasBefore && !hasAfter)
            {
                return;
            }

            if (!hasBefore)
            {
                Tighten(path, $"{keyword} {after} introduced");
            }
            else if (!hasAfter)
            {
                Loosen(path, $"{keyword} {before} removed");
            }
            else if (before != after)
            {
                var tighter = tighterWhenHigher ? after > before : after < before;
                var message = $"{keyword} changed from {before} to {after}";
                if (tighter)
                {
                    Tighten(path, message);
                }
                else
                {
                    Loosen(path, message);
                }
            }
        }

        private void CompareKeyword(string path, JsonObject b, JsonObject c, string keyword)
        {
            var before = b[keyword];
            var after = c[keyword];
            if (JsonNode.DeepEquals(before, after))
            {
                return;
            }

            if (after is null)
            {
                Loosen(path, $"{keyword} removed");
            }
            else
            {
                Tighten(path, $"{keyword} changed from {Json.Text(before)} to {Json.Text(after)}");
            }
        }

        private void CompareProperties(string path, JsonObject b, JsonObject c)
        {
            var beforeProps = b["properties"] as JsonObject ?? [];
            var afterProps = c["properties"] as JsonObject ?? [];
            var beforeRequired = RequiredSet(b);
            var afterRequired = RequiredSet(c);

            foreach (var (name, schema) in beforeProps)
            {
                var propPath = $"{path}/properties/{name}";
                if (!afterProps.TryGetPropertyValue(name, out var afterSchema))
                {
                    changes.Add(new ContractChange(ChangeSeverity.Breaking, propPath, "property was removed"));
                    continue;
                }

                if (!beforeRequired.Contains(name) && afterRequired.Contains(name))
                {
                    Tighten(propPath, "property became required");
                }
                else if (beforeRequired.Contains(name) && !afterRequired.Contains(name))
                {
                    Loosen(propPath, "property became optional");
                }

                Compare(propPath, schema, afterSchema);
            }

            foreach (var (name, _) in afterProps.Where(p => !beforeProps.ContainsKey(p.Key)))
            {
                var propPath = $"{path}/properties/{name}";
                if (isOutput)
                {
                    changes.Add(new ContractChange(ChangeSeverity.Additive, propPath, "new property"));
                }
                else if (afterRequired.Contains(name))
                {
                    changes.Add(new ContractChange(ChangeSeverity.Breaking, propPath, "new required property"));
                }
                else
                {
                    changes.Add(new ContractChange(ChangeSeverity.Additive, propPath, "new optional property"));
                }
            }

            foreach (var name in afterRequired.Where(r => !beforeRequired.Contains(r) && !afterProps.ContainsKey(r) && !beforeProps.ContainsKey(r)))
            {
                Tighten($"{path}/required/{name}", "undeclared property became required");
            }
        }

        private void CompareAdditionalProperties(string path, JsonObject b, JsonObject c)
        {
            var before = b["additionalProperties"];
            var after = c["additionalProperties"];
            if (before is JsonObject && after is JsonObject)
            {
                Compare($"{path}/additionalProperties", before, after);
                return;
            }

            var allowedBefore = !IsFalse(before);
            var allowedAfter = !IsFalse(after);
            if (allowedBefore && !allowedAfter)
            {
                Tighten(path, "additional properties are no longer allowed");
            }
            else if (!allowedBefore && allowedAfter)
            {
                Loosen(path, "additional properties are now allowed");
            }
        }

        private static bool IsFalse(JsonNode? node)
            => node is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.False;

        private static HashSet<string> RequiredSet(JsonObject schema)
            => (schema["required"] as JsonArray ?? []).Select(r => Json.Text(r).Trim('"')).ToHashSet(StringComparer.Ordinal);

        private void Tighten(string path, string message)
            => changes.Add(new ContractChange(isOutput ? ChangeSeverity.Additive : ChangeSeverity.Breaking, path, message));

        private void Loosen(string path, string message)
            => changes.Add(new ContractChange(isOutput ? ChangeSeverity.Breaking : ChangeSeverity.Additive, path, message));
    }
}
