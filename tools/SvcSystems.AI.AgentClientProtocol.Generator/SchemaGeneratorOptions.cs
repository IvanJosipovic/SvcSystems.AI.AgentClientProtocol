using System.Text.Json;

namespace SvcSystems.AI.AgentClientProtocol.Generator;

internal sealed class SchemaGeneratorOptions
{
    private const string DefaultModelNamespace = "SvcSystems.AI.AgentClientProtocol.Generated";
    private const string DefaultSerializationNamespace = "SvcSystems.AI.AgentClientProtocol.Serialization";
    private const string DefaultJsonContextName = "JsonContext";

    private readonly HashSet<string> _allowUnknownDiscriminators;
    private readonly HashSet<string> _unknownDiscriminatorFallbacks;
    private readonly HashSet<string> _closedDiscriminators;
    private readonly IReadOnlyList<SchemaTransform> _schemaTransforms;

    private SchemaGeneratorOptions(
        HashSet<string> allowUnknownDiscriminators,
        HashSet<string> unknownDiscriminatorFallbacks,
        HashSet<string> closedDiscriminators,
        IReadOnlyList<SchemaTransform> schemaTransforms,
        string modelNamespace,
        string? clientNamespace,
        string? agentNamespace,
        string serializationNamespace,
        string jsonContextName,
        bool generateJsonContext)
    {
        _allowUnknownDiscriminators = allowUnknownDiscriminators;
        _unknownDiscriminatorFallbacks = unknownDiscriminatorFallbacks;
        _closedDiscriminators = closedDiscriminators;
        _schemaTransforms = schemaTransforms;
        ModelNamespace = modelNamespace;
        ClientNamespace = clientNamespace;
        AgentNamespace = agentNamespace;
        SerializationNamespace = serializationNamespace;
        JsonContextName = jsonContextName;
        GenerateJsonContext = generateJsonContext;
    }

    public static SchemaGeneratorOptions Empty { get; } = new(
        [], [], [], [], DefaultModelNamespace, null, null, DefaultSerializationNamespace, DefaultJsonContextName, false);

    public string ModelNamespace { get; }
    public string? ClientNamespace { get; }
    public string? AgentNamespace { get; }
    public string SerializationNamespace { get; }
    public string JsonContextName { get; }
    public bool GenerateJsonContext { get; }

    public static SchemaGeneratorOptions Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Empty;

        using var document = JsonDocument.Parse(json!);
        var root = document.RootElement;
        var allowUnknown = ReadNames(root, "allowUnknownDiscriminators");
        var unknownDiscriminatorFallbacks = ReadNames(root, "unknownDiscriminatorFallbacks");
        var closedDiscriminators = ReadNames(root, "closedDiscriminators");
        var schemaTransforms = ReadSchemaTransforms(root);

        return new SchemaGeneratorOptions(
            allowUnknown,
            unknownDiscriminatorFallbacks,
            closedDiscriminators,
            schemaTransforms,
            ReadString(root, "namespace") ?? DefaultModelNamespace,
            ReadString(root, "clientNamespace"),
            ReadString(root, "agentNamespace"),
            ReadString(root, "serializationNamespace") ?? DefaultSerializationNamespace,
            ReadString(root, "jsonContextName") ?? DefaultJsonContextName,
            ReadBoolean(root, "generateJsonContext"));
    }

    public bool AllowsUnknownDiscriminators(string unionName) => _allowUnknownDiscriminators.Contains(unionName);

    public bool UsesDefaultCaseForUnknownDiscriminator(string unionName) => _unknownDiscriminatorFallbacks.Contains(unionName);

    public bool IsClosedDiscriminator(string unionName) => _closedDiscriminators.Contains(unionName);

    public IReadOnlyList<SchemaTransform> SchemaTransforms => _schemaTransforms;

    private static IReadOnlyList<SchemaTransform> ReadSchemaTransforms(JsonElement root)
    {
        if (!root.TryGetProperty("schemaTransforms", out var transforms) ||
            transforms.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var result = new List<SchemaTransform>();
        foreach (var item in transforms.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            var source = ReadString(item, "source");
            var target = ReadString(item, "target");
            if (source is null || target is null) continue;
            result.Add(new SchemaTransform(
                source,
                target,
                ReadString(item, "sourceRootDefinition"),
                ReadString(item, "targetRootDefinition"),
                ReadStringArray(item, "stripRoots"),
                ReadStringMap(item, "rewriteDefinitionRefs"),
                ReadStringMap(item, "rewriteRefs")));
        }
        return result;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.Array
            ? property.EnumerateArray()
                .Where(item => item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 })
                .Select(item => item.GetString()!)
                .ToArray()
            : [];

    private static IReadOnlyDictionary<string, string> ReadStringMap(JsonElement root, string propertyName)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!root.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.Object)
            return result;
        foreach (var item in property.EnumerateObject())
        {
            if (item.Value.ValueKind == JsonValueKind.String && item.Value.GetString() is { Length: > 0 } value)
                result[item.Name] = value;
        }
        return result;
    }

    private static HashSet<string> ReadNames(JsonElement root, string propertyName)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (!root.TryGetProperty(propertyName, out var property) || property.ValueKind != JsonValueKind.Array) return names;
        foreach (var item in property.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String && item.GetString() is { Length: > 0 } name) names.Add(name);
        }
        return names;
    }

    private static string? ReadString(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var property) &&
        property.ValueKind == JsonValueKind.String &&
        property.GetString() is { Length: > 0 } value
            ? value
            : null;

    internal sealed class SchemaTransform(
        string source,
        string target,
        string? sourceRootDefinition,
        string? targetRootDefinition,
        IReadOnlyList<string> stripRoots,
        IReadOnlyDictionary<string, string> rewriteDefinitionRefs,
        IReadOnlyDictionary<string, string> rewriteRefs)
    {
        public string Source { get; } = source;
        public string Target { get; } = target;
        public string? SourceRootDefinition { get; } = sourceRootDefinition;
        public string? TargetRootDefinition { get; } = targetRootDefinition;
        public IReadOnlyList<string> StripRoots { get; } = stripRoots;
        public IReadOnlyDictionary<string, string> RewriteDefinitionRefs { get; } = rewriteDefinitionRefs;
        public IReadOnlyDictionary<string, string> RewriteRefs { get; } = rewriteRefs;
    }

    private static bool ReadBoolean(JsonElement root, string propertyName) =>
        root.TryGetProperty(propertyName, out var property) && property.ValueKind == JsonValueKind.True;
}
