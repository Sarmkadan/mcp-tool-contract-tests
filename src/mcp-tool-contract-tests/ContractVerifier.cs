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
        static Dictionary<string, bool> Arguments(JsonObject prompt)
        {
            // Tolerates hand-edited snapshots with duplicate names: the first occurrence wins.
            var result = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var argument in (prompt["arguments"] as JsonArray ?? []).OfType<JsonObject>())
            {
                if (Json.GetString(argument, "name") is { } name)
                {
                    result.TryAdd(name, Json.GetBool(argument, "required"));
                }
            }

            return result;
        }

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
        private static readonly string[] CompositeKeywords = ["anyOf", "oneOf", "allOf"];

        /// <summary>Keywords handled explicitly by <see cref="Compare"/> or excluded from this comparison.</summary>
        private static readonly HashSet<string> HandledKeywords = new(
            LowerBounds.Concat(UpperBounds).Concat(
            [
                "type", "enum", "pattern", "format", "multipleOf", "const", "description", "properties", "required",
                "additionalProperties", "items", "anyOf", "oneOf", "allOf", "$ref", "$defs", "definitions", "$schema",
            ]),
            StringComparer.Ordinal);

        private static readonly HashSet<string> AnnotationKeywords = new(StringComparer.Ordinal)
        {
            "title", "default", "examples", "deprecated", "readOnly", "writeOnly", "$comment", "$id", "$anchor",
        };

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

            if (before is not JsonObject bRaw || after is not JsonObject cRaw)
            {
                if (!JsonNode.DeepEquals(before, after))
                {
                    changes.Add(new ContractChange(ChangeSeverity.Breaking, path,
                        $"schema changed from {Json.Text(before)} to {Json.Text(after)}"));
                }

                return;
            }

            var b = Simplify(bRaw);
            var c = Simplify(cRaw);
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

            foreach (var keyword in CompositeKeywords)
            {
                CompareBranches(path, keyword, b[keyword] as JsonArray, c[keyword] as JsonArray);
            }

            CompareRemainingKeywords(path, b, c);
        }

        /// <summary>
        /// Compares keywords that <see cref="Compare"/> does not handle explicitly. <c>uniqueItems</c> is classified
        /// by direction; annotation keywords are informational; every other keyword is reported as breaking
        /// because its semantics are not modelled.
        /// </summary>
        private void CompareRemainingKeywords(string path, JsonObject b, JsonObject c)
        {
            var keywords = b.Select(p => p.Key).Concat(c.Select(p => p.Key))
                .Distinct(StringComparer.Ordinal)
                .Where(k => !HandledKeywords.Contains(k))
                .Order(StringComparer.Ordinal);
            foreach (var keyword in keywords)
            {
                if (JsonNode.DeepEquals(b[keyword], c[keyword]))
                {
                    continue;
                }

                if (keyword == "uniqueItems")
                {
                    var before = Json.GetBool(b, keyword);
                    var after = Json.GetBool(c, keyword);
                    if (before != after)
                    {
                        var message = $"uniqueItems changed from {before.ToString().ToLowerInvariant()} to {after.ToString().ToLowerInvariant()}";
                        if (after)
                        {
                            Tighten(path, message);
                        }
                        else
                        {
                            Loosen(path, message);
                        }
                    }
                }
                else if (AnnotationKeywords.Contains(keyword))
                {
                    changes.Add(new ContractChange(ChangeSeverity.Info, path, $"{keyword} changed"));
                }
                else
                {
                    changes.Add(new ContractChange(ChangeSeverity.Breaking, $"{path}/{keyword}",
                        $"{keyword} changed; this keyword is compared conservatively"));
                }
            }
        }

        /// <summary>
        /// Matches the branches of one composite keyword. Branches are paired by normalised text first,
        /// then by type set; paired branches are compared recursively. Unpaired branches are added or removed.
        /// For anyOf and oneOf an added branch loosens the schema and a removed one tightens it; allOf
        /// is a conjunction, so the directions are reversed.
        /// </summary>
        private void CompareBranches(string path, string keyword, JsonArray? before, JsonArray? after)
        {
            if (JsonNode.DeepEquals(before, after))
            {
                return;
            }

            var befores = ToBranches(before);
            var afters = ToBranches(after);
            var pairs = new List<(Branch Before, Branch After)>();

            foreach (var branch in befores.ToList())
            {
                var match = afters.FirstOrDefault(a => a.Text == branch.Text);
                if (match is not null)
                {
                    befores.Remove(branch);
                    afters.Remove(match);
                }
            }

            foreach (var branch in befores.ToList())
            {
                var match = branch.TypeKey is null ? null : afters.FirstOrDefault(a => a.TypeKey == branch.TypeKey);
                if (match is not null)
                {
                    pairs.Add((branch, match));
                    befores.Remove(branch);
                    afters.Remove(match);
                }
            }

            foreach (var (previous, current) in pairs)
            {
                Compare($"{path}/{keyword}/{current.Index}", previous.Node, current.Node);
            }

            var removedTightens = keyword != "allOf";
            foreach (var branch in befores)
            {
                var branchPath = $"{path}/{keyword}/{branch.Index}";
                if (removedTightens)
                {
                    Tighten(branchPath, $"{keyword} branch removed");
                }
                else
                {
                    Loosen(branchPath, $"{keyword} branch removed");
                }
            }

            foreach (var branch in afters)
            {
                var branchPath = $"{path}/{keyword}/{branch.Index}";
                if (removedTightens)
                {
                    Loosen(branchPath, $"{keyword} branch added");
                }
                else
                {
                    Tighten(branchPath, $"{keyword} branch added");
                }
            }
        }

        private static List<Branch> ToBranches(JsonArray? branches)
            => (branches ?? []).Select((node, index) => new Branch(
                index,
                node,
                JsonSchemaNormalizer.Normalize(node)?.ToJsonString() ?? "null",
                node is JsonObject o && JsonSchemaValidator.TypeSet(o) is { } types
                    ? string.Join("|", types.Order(StringComparer.Ordinal))
                    : null)).ToList();

        private sealed record Branch(int Index, JsonNode? Node, string Text, string? TypeKey);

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
                Tighten(path, $"{keyword} {Json.Num(after)} introduced");
            }
            else if (!hasAfter)
            {
                Loosen(path, $"{keyword} {Json.Num(before)} removed");
            }
            else if (before != after)
            {
                var tighter = tighterWhenHigher ? after > before : after < before;
                var message = $"{keyword} changed from {Json.Num(before)} to {Json.Num(after)}";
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

            var forbiddenBefore = IsFalse(before);
            var forbiddenAfter = IsFalse(after);
            if (!forbiddenBefore && forbiddenAfter)
            {
                Tighten(path, "additional properties are no longer allowed");
            }
            else if (forbiddenBefore && !forbiddenAfter)
            {
                Loosen(path, "additional properties are now allowed");
            }
            else if (!forbiddenBefore && !forbiddenAfter)
            {
                var constrainedBefore = before is JsonObject;
                var constrainedAfter = after is JsonObject;
                if (!constrainedBefore && constrainedAfter)
                {
                    Tighten(path, "additional properties are now restricted by a schema");
                }
                else if (constrainedBefore && !constrainedAfter)
                {
                    Loosen(path, "additional properties are no longer restricted by a schema");
                }
            }
        }

        /// <summary>
        /// Rewrites a schema into an equivalent form. A single-branch composite becomes its branch, and
        /// <c>anyOf: [T, {"type":"null"}]</c> becomes <c>type: [T..., "null"]</c>. Sibling keywords are kept
        /// unless they conflict with the rewritten branch, in which case the schema is returned unchanged.
        /// </summary>
        private static JsonObject Simplify(JsonObject schema)
        {
            foreach (var keyword in CompositeKeywords)
            {
                if (schema[keyword] is JsonArray { Count: 1 } single
                    && single[0] is JsonObject inner
                    && TryMerge(inner, schema, keyword) is { } unwrapped)
                {
                    return Simplify(unwrapped);
                }
            }

            if (schema["anyOf"] is JsonArray { Count: 2 } pair
                && pair[0] is JsonObject first && pair[1] is JsonObject second
                && (IsNullType(first) ? second : IsNullType(second) ? first : null) is { } value
                && JsonSchemaValidator.TypeSet(value) is { } types
                && !types.Contains("null")
                && !value.ContainsKey("enum") && !value.ContainsKey("const"))
            {
                var nullable = (JsonObject)value.DeepClone();
                nullable["type"] = new JsonArray([.. types.Select(t => JsonValue.Create(t)), JsonValue.Create("null")]);
                if (TryMerge(nullable, schema, "anyOf") is { } folded)
                {
                    return Simplify(folded);
                }
            }

            return schema;
        }

        private static bool IsNullType(JsonObject schema)
            => schema.Count == 1 && JsonSchemaValidator.TypeSet(schema) is { Count: 1 } types && types[0] == "null";

        /// <summary>Copies <paramref name="inner"/> and adds the keys of <paramref name="outer"/> except <paramref name="omitted"/>.</summary>
        /// <returns>The merged schema, or <c>null</c> when a shared key has different values.</returns>
        private static JsonObject? TryMerge(JsonObject inner, JsonObject outer, string omitted)
        {
            var merged = (JsonObject)inner.DeepClone();
            foreach (var (key, value) in outer)
            {
                if (key == omitted)
                {
                    continue;
                }

                if (merged[key] is { } existing)
                {
                    if (!JsonNode.DeepEquals(existing, value))
                    {
                        return null;
                    }
                }
                else
                {
                    merged[key] = value?.DeepClone();
                }
            }

            return merged;
        }

        private static bool IsFalse(JsonNode? node)
            => node is JsonValue v && v.GetValueKind() == System.Text.Json.JsonValueKind.False;

        private static HashSet<string> RequiredSet(JsonObject schema)
            => Json.StringItems(schema["required"]).ToHashSet(StringComparer.Ordinal);

        private void Tighten(string path, string message)
            => changes.Add(new ContractChange(isOutput ? ChangeSeverity.Additive : ChangeSeverity.Breaking, path, message));

        private void Loosen(string path, string message)
            => changes.Add(new ContractChange(isOutput ? ChangeSeverity.Breaking : ChangeSeverity.Additive, path, message));
    }
}
