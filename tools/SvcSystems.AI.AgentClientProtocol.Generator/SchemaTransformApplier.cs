using System.Text.Json.Nodes;

namespace SvcSystems.AI.AgentClientProtocol.Generator;

/// <summary>Applies configured schema merges and reference rewrites before JSON Schema parsing.</summary>
internal static class SchemaTransformApplier
{
    public static string Apply(
        string schemaText,
        string schemaPath,
        IReadOnlyList<SchemaInput> schemas,
        IReadOnlyList<SchemaGeneratorOptions.SchemaTransform> transforms)
    {
        var text = schemaText;
        foreach (var transform in transforms)
        {
            if (!Path.GetFileName(schemaPath).Equals(transform.Target, StringComparison.OrdinalIgnoreCase))
                continue;

            var sourceSchema = schemas.FirstOrDefault(candidate =>
                Path.GetFileName(candidate.Path).Equals(transform.Source, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(Path.GetDirectoryName(candidate.Path), Path.GetDirectoryName(schemaPath), StringComparison.OrdinalIgnoreCase));
            if (sourceSchema?.Text is null)
            {
                text = schemaText;
                continue;
            }

            var targetRoot = JsonNode.Parse(text)?.AsObject()
                ?? throw new InvalidOperationException($"Schema '{schemaPath}' must have an object root.");
            var sourceRoot = JsonNode.Parse(sourceSchema.Text)?.AsObject()
                ?? throw new InvalidOperationException($"Schema '{sourceSchema.Path}' must have an object root.");

            foreach (var pair in transform.RewriteDefinitionRefs)
                RewriteReferencePrefixes(sourceRoot, pair.Key, pair.Value);
            RewriteReferencePrefixes(sourceRoot, "#/definitions/", "#/$defs/");
            RewriteReferencePrefixes(targetRoot, "#/definitions/", "#/$defs/");
            foreach (var pair in transform.RewriteDefinitionRefs)
                RewriteReferencePrefixes(targetRoot, pair.Key, pair.Value);

            var sourceDefinitions = sourceRoot["definitions"]?.DeepClone() as JsonObject ??
                                    sourceRoot["$defs"]?.DeepClone() as JsonObject ?? new JsonObject();
            var targetDefinitions = targetRoot["definitions"]?.DeepClone() as JsonObject ??
                                    targetRoot["$defs"]?.DeepClone() as JsonObject ?? new JsonObject();

            var sourceWrapperName = transform.SourceRootDefinition;
            if (sourceWrapperName is not null)
            {
                var sourceWrapper = (JsonObject)sourceRoot.DeepClone();
                StripRoots(sourceWrapper, transform.StripRoots.Concat(["definitions", "$defs", "$schema", "$id"]));
                sourceDefinitions[sourceWrapperName] = sourceWrapper;
            }

            var targetWrapperName = transform.TargetRootDefinition;
            if (targetWrapperName is not null)
            {
                var targetWrapper = (JsonObject)targetRoot.DeepClone();
                StripRoots(targetWrapper, transform.StripRoots.Concat(["definitions", "$defs", "$schema", "$id"]));
                targetDefinitions[targetWrapperName] = targetWrapper;
            }

            foreach (var pair in transform.RewriteRefs)
                RewriteExactReferences(targetDefinitions, pair.Key, pair.Value);

            text = new JsonObject
            {
                ["$schema"] = "https://json-schema.org/draft/2020-12/schema",
                ["$defs"] = MergeDefinitions(targetDefinitions, sourceDefinitions)
            }.ToJsonString();
        }
        return text;
    }

    private static JsonObject MergeDefinitions(JsonObject target, JsonObject source)
    {
        var result = (JsonObject)target.DeepClone();
        foreach (var item in source)
            result[item.Key] = item.Value?.DeepClone();
        return result;
    }

    private static void StripRoots(JsonObject root, IEnumerable<string> keys)
    {
        foreach (var key in keys)
            root.Remove(key);
    }

    private static void RewriteReferencePrefixes(JsonNode? node, string from, string to)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["$ref"] is JsonValue referenceValue &&
                    referenceValue.TryGetValue<string>(out var reference) &&
                    reference.StartsWith(from, StringComparison.Ordinal))
                {
                    obj["$ref"] = to + reference.Substring(from.Length);
                }
                foreach (var property in obj.ToArray()) RewriteReferencePrefixes(property.Value, from, to);
                break;
            case JsonArray array:
                foreach (var item in array.ToArray()) RewriteReferencePrefixes(item, from, to);
                break;
        }
    }

    private static void RewriteExactReferences(JsonNode? node, string from, string to)
    {
        switch (node)
        {
            case JsonObject obj:
                if (obj["$ref"] is JsonValue referenceValue &&
                    referenceValue.TryGetValue<string>(out var reference) &&
                    string.Equals(reference, from, StringComparison.Ordinal))
                {
                    obj["$ref"] = to;
                }
                foreach (var property in obj.ToArray()) RewriteExactReferences(property.Value, from, to);
                break;
            case JsonArray array:
                foreach (var item in array.ToArray()) RewriteExactReferences(item, from, to);
                break;
        }
    }
}
