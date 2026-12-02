using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.OpenApi;

namespace SvcSystems.AI.AgentClientProtocol.Generator;

/// <summary>
/// Builds a <see cref="SchemaModel"/> from a parsed OpenAPI/JSON Schema document.
/// </summary>
/// <remarks>
/// Several classifications are heuristic because JSON Schema does not declare them directly:
/// <list type="bullet">
/// <item>Property-bag unions merge into one class only when every branch is a single <c>allOf</c> reference and the union declares its own properties.</item>
/// <item>Tagged unions are inferred from required constant string properties; a branch that omits the tag becomes the default case.</item>
/// <item>Tagged hierarchies stay open (<c>abstract</c>) unless the union is listed in <c>closedDiscriminators</c>.</item>
/// <item>AllOf targets shared by more than one union are not reused as variant classes.</item>
/// </list>
/// Each heuristic fires only on the schema shapes it recognizes; anything unrecognized falls back to a union or
/// raw <c>JsonElement</c> payload rather than being dropped. Unsupported ACP schema extensions are surfaced with
/// an informational diagnostic so schema evolution is not silent.
/// </remarks>
internal sealed partial class SchemaModelBuilder(
    Action<Diagnostic>? reportDiagnostic,
    DiagnosticDescriptor unsupportedSchema,
    SchemaGeneratorOptions? options = null,
    DiagnosticDescriptor? unsupportedExtension = null,
    string? schemaPath = null)
{
    private readonly SchemaGeneratorOptions _options = options ?? SchemaGeneratorOptions.Empty;
    private readonly Location _location = DiagnosticLocations.ForFile(schemaPath);
    private readonly Dictionary<string, IOpenApiSchema> _definitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _allOfUnionReferenceCounts = new(StringComparer.Ordinal);
    private readonly SchemaModel _model = new();
    private readonly HashSet<string> _emitted = new(StringComparer.Ordinal);
    private readonly HashSet<string> _building = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reportedUnsupported = new(StringComparer.Ordinal);
    private readonly HashSet<string> _unsupportedExtensions = new(StringComparer.Ordinal);

    public SchemaModel Build(OpenApiSchema root)
    {
        foreach (var definition in root.Definitions ?? new Dictionary<string, IOpenApiSchema>())
        {
            var definitionName = NamingPolicy.DefinitionName(definition.Key);
            if (_definitions.ContainsKey(definitionName))
            {
                ReportUnsupported(definitionName, "definition name collides with another generated type name");
                continue;
            }
            _definitions.Add(definitionName, definition.Value);
            if (definition.Value.Extensions is { } extensions &&
                extensions.TryGetValue("x-method", out var methodExtension) &&
                methodExtension is JsonNodeExtension methodNode &&
                methodNode.Node.GetValueKind() == JsonValueKind.String &&
                methodNode.Node.GetValue<string>() is { Length: > 0 } method)
            {
                var side = extensions.TryGetValue("x-side", out var sideExtension) && sideExtension is JsonNodeExtension sideNode
                    ? sideNode.Node.GetValue<string>() ?? string.Empty
                    : string.Empty;
                var explicitMessageType = extensions.TryGetValue("x-message-type", out var messageTypeExtension) &&
                    messageTypeExtension is JsonNodeExtension messageTypeNode &&
                    messageTypeNode.Node.GetValueKind() == JsonValueKind.String
                        ? messageTypeNode.Node.GetValue<string>()
                        : null;
                var messageType = explicitMessageType is "request" or "notification" or "response"
                    ? explicitMessageType
                    : definition.Key.EndsWith("Notification", StringComparison.Ordinal)
                        ? "notification"
                        : definition.Key.EndsWith("Request", StringComparison.Ordinal) ? "request" : "response";
                if (!_model.Methods.Any(item => item.Name == method && item.Side == side && item.MessageType == messageType))
                    _model.Methods.Add(new RpcMethodModel(method, side, messageType));
            }
        }

        if (_definitions.Count == 0)
        {
            _definitions.Add("RootSchema", root);
        }

        BuildAllOfUnionReferenceCounts(root);
        foreach (var definition in _definitions)
        {
            var name = definition.Key;
            var existingTypeNames = new HashSet<string>(_model.Types.Select(type => type.Name), StringComparer.Ordinal);
            AddDefinition(name, definition.Value);
            var side = GetSide(definition.Value);
            if (side is "client" or "agent")
            {
                foreach (var type in _model.Types.Where(type =>
                             type.Name == name || !existingTypeNames.Contains(type.Name)))
                {
                    type.Side = side;
                }
            }
            if (IsInternalDefinition(definition.Value))
            {
                foreach (var type in _model.Types.Where(type =>
                              type.Name == name ||
                              type.Name == NamingPolicy.PropertyNamesEnumName(name) ||
                              type.Name.StartsWith(name, StringComparison.Ordinal) &&
                              type.Name.Length > name.Length &&
                              char.IsUpper(type.Name[name.Length])))
                {
                    type.IsInternal = true;
                }
            }
        }

        // The rendered aggregation files (JsonContext, Discriminators) walk the type and method
        // lists, so emit in a stable name order. Without this an upstream reorder of the schema's
        // $defs would reshuffle those committed files even though no type changed. Sorting runs after
        // all lookups above, so no build behaviour depends on it.
        //
        // List.Sort is not stable, so the comparators must be total: type names are unique (AddDefinition
        // dedupes via _emitted, and variant names are merged through FindIndex) and method triples are
        // guaranteed unique by the guard above, so no two entries compare equal and the order is fully
        // determined by the model.
        _model.Types.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
        _model.Methods.Sort(static (left, right) =>
        {
            var byName = string.CompareOrdinal(left.Name, right.Name);
            if (byName != 0) return byName;
            var bySide = string.CompareOrdinal(left.Side, right.Side);
            return bySide != 0 ? bySide : string.CompareOrdinal(left.MessageType, right.MessageType);
        });

        if (unsupportedExtension is not null)
        {
            foreach (var extensionName in _unsupportedExtensions.OrderBy(name => name, StringComparer.Ordinal))
                reportDiagnostic?.Invoke(Diagnostic.Create(unsupportedExtension, _location, extensionName));
        }

        return _model;
    }

    private void BuildAllOfUnionReferenceCounts(OpenApiSchema root)
    {
        var visited = new HashSet<OpenApiSchema>();
        Visit(root);
        foreach (var definition in _definitions.Values)
        {
            Visit(Resolve(definition));
        }

        void Visit(IOpenApiSchema? candidate)
        {
            var schema = Resolve(candidate);
            if (schema is null || !visited.Add(schema)) return;

            var branches = schema.OneOf ?? schema.AnyOf;
            if (branches is { Count: > 1 })
            {
                foreach (var branch in branches)
                {
                    var branchSchema = Resolve(branch);
                    if (branchSchema is null) continue;

                    if (GetSingleAllOfReferenceName(branchSchema) is { } referenceName)
                    {
                        _allOfUnionReferenceCounts.TryGetValue(referenceName, out var count);
                        _allOfUnionReferenceCounts[referenceName] = count + 1;
                    }

                    Visit(branchSchema);
                }
            }

            foreach (var property in schema.Properties?.Values ?? []) Visit(property);
            foreach (var part in schema.AllOf ?? []) Visit(part);
            foreach (var part in schema.AnyOf ?? []) Visit(part);
            foreach (var part in schema.OneOf ?? []) Visit(part);
            Visit(schema.Items);
            Visit(schema.AdditionalProperties);
            Visit(schema.PropertyNames);
        }
    }

    private static string? GetSide(IOpenApiSchema schema) =>
        schema.Extensions is { } extensions &&
        extensions.TryGetValue("x-side", out var sideExtension) &&
        sideExtension is JsonNodeExtension sideNode &&
        sideNode.Node.GetValueKind() == JsonValueKind.String
            ? sideNode.Node.GetValue<string>()
            : null;

    private string AddDefinition(string name, IOpenApiSchema definition)
    {
        if (_emitted.Contains(name) || !_building.Add(name)) return name;
        var schema = Resolve(definition);
        if (schema is null)
        {
            ReportUnsupported(name, "unresolved definition reference");
            _building.Remove(name);
            return name;
        }

        var originalTypeCount = _model.Types.Count;

        ValidateSupportedConstructs(name, schema);
        AddPropertyNamesEnum(name, schema);
        if (TryGetClosedStringEnum(schema, out var values))
        {
            _model.Types.Add(new EnumModel(name, NamingPolicy.EnumMembers(values)));
        }
        else if (OpenEnumPrimitiveType(schema) is not null)
        {
            // Extensible string/numeric enums use their primitive wire type.
        }
        else if (IsUnion(schema))
        {
            AddUnion(name, schema);
        }
        else if (IsDictionaryDefinition(schema))
        {
            var hasEnumKeys = Resolve(schema.PropertyNames) is { } propertyNames &&
                TryGetClosedStringEnum(propertyNames, out _);
            var keyType = hasEnumKeys ? NamingPolicy.PropertyNamesEnumName(name) : "string";
            var valueType = GetTypeName(name, "Value", schema.AdditionalProperties!, nullable: false);
            _model.Types.Add(new DictionaryModel(name, keyType, valueType));
        }
        else if (IsObject(schema))
        {
            _model.Types.Add(BuildClass(name, schema));
        }
        else if (PrimitiveType(schema) is null &&
            !IsNull(schema) &&
            !IsUnconstrainedSchema(schema) &&
            schema.Items is null &&
            schema.OneOf is not { Count: 1 } &&
            schema.AnyOf is not { Count: 1 } &&
            schema.AllOf is not { Count: 1 })
        {
            ReportUnsupported(name, "schema definition has no supported CLR representation");
        }

        var definedType = _model.Types.Skip(originalTypeCount).FirstOrDefault(type => type.Name == name)
            ?? _model.Types.FirstOrDefault(type => type.Name == name);
        if (definedType is not null)
        {
            definedType.Description ??= schema.Description;
        }

        _building.Remove(name);
        _emitted.Add(name);
        return name;
    }


    private OpenApiSchema? Resolve(IOpenApiSchema? schema)
    {
        if (schema is null) return null;
        if (schema is OpenApiSchema concrete) return concrete;
        if (schema is OpenApiSchemaReference reference)
        {
            if (reference.Target is OpenApiSchema target) return target;
            var name = GetReferenceDefinitionName(reference);
            if (name is not null && _definitions.TryGetValue(name, out var definition) && definition is OpenApiSchema definitionSchema)
                return definitionSchema;
        }
        return null;
    }

    private string? GetDiscriminatorName(string unionName, OpenApiSchema schema)
    {
        var explicitDiscriminator = schema.Discriminator?.PropertyName;
        if (!string.IsNullOrWhiteSpace(explicitDiscriminator))
        {
            var explicitBranches = (schema.OneOf ?? schema.AnyOf ?? [])
                .Select(branch => Resolve(branch))
                .ToArray();
            return explicitBranches.All(branch => branch is null || IsObject(branch))
                ? explicitDiscriminator
                : null;
        }

        var branches = (schema.OneOf ?? schema.AnyOf ?? [])
            .Select(branch => Resolve(branch))
            .ToArray();
        if (branches.Any(branch => branch is null))
        {
            ReportUnsupported(unionName, "unresolved union branch reference");
            return null;
        }
        if (branches.Any(branch => !IsObject(branch!))) return null;

        var branchConstants = branches
            .Select(branch => GetProperties(unionName, branch!, new HashSet<string>(StringComparer.Ordinal))
                .Where(property => Resolve(property.Value.Schema)?.Const is not null)
                .Select(property => (property.Key, property.Value, Schema: Resolve(property.Value.Schema)!))
                .ToArray())
            .ToArray();
        if (branchConstants.Any(constants => constants.Length > 1)) return null;

        string? commonProperty = null;
        foreach (var constants in branchConstants.Where(constants => constants.Length == 1))
        {
            if (commonProperty is not null && !string.Equals(commonProperty, constants[0].Key, StringComparison.Ordinal)) return null;
            commonProperty = constants[0].Key;
        }

        if (commonProperty is null) return null;

        var discriminatorValues = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < branches.Length; index++)
        {
            if (branchConstants[index].Length == 1)
            {
                var (propertyName, property, discriminatorSchema) = branchConstants[index][0];
                var discriminatorValue = discriminatorSchema.Const;
                if (propertyName != commonProperty ||
                    !property.Required ||
                    discriminatorSchema.Type?.HasFlag(JsonSchemaType.String) != true ||
                    string.IsNullOrEmpty(discriminatorValue) ||
                    !discriminatorValues.Add(discriminatorValue!))
                {
                    return null;
                }
                continue;
            }

            var branch = branches[index]!;
            if (InferDiscriminatorValueFromVariantTitle(unionName, schema, branch, commonProperty) is null)
            {
                return null;
            }
        }

        return commonProperty;
    }

    private string? InferDiscriminatorValueFromVariantTitle(
        string unionName,
        OpenApiSchema unionSchema,
        OpenApiSchema branchSchema,
        string discriminatorName)
    {
        // A reused variant hierarchy needs a tag for each concrete subtype. Accept a branch title only
        // when every sibling already defines a distinct, required tag in the schema.
        if (string.IsNullOrWhiteSpace(branchSchema.Title) ||
            GetReusableAllOfReferenceName(unionSchema, branchSchema) is null)
        {
            return null;
        }

        var branchProperties = GetProperties(unionName, branchSchema, new HashSet<string>(StringComparer.Ordinal));
        if (branchProperties.ContainsKey(discriminatorName)) return null;

        var siblingValues = new HashSet<string>(StringComparer.Ordinal);
        var siblingCount = 0;
        foreach (var sibling in unionSchema.OneOf ?? unionSchema.AnyOf ?? [])
        {
            var siblingSchema = Resolve(sibling);
            if (siblingSchema is null || ReferenceEquals(siblingSchema, branchSchema)) continue;

            siblingCount++;
            var properties = GetProperties(unionName, siblingSchema, new HashSet<string>(StringComparer.Ordinal));
            if (!properties.TryGetValue(discriminatorName, out var property) || !property.Required)
            {
                return null;
            }

            var discriminatorSchema = Resolve(property.Schema);
            var discriminatorValue = discriminatorSchema?.Const;
            if (discriminatorSchema?.Type?.HasFlag(JsonSchemaType.String) != true ||
                string.IsNullOrEmpty(discriminatorValue) ||
                !siblingValues.Add(discriminatorValue!))
            {
                return null;
            }
        }

        return siblingCount >= 2 && !siblingValues.Contains(branchSchema.Title!)
            ? branchSchema.Title
            : null;
    }

    private string? GetReusableAllOfReferenceName(OpenApiSchema unionSchema, OpenApiSchema schema)
    {
        var name = GetSingleAllOfReferenceName(schema);
        if (name is null) return null;

        var matchingBranches = (unionSchema.OneOf ?? unionSchema.AnyOf ?? [])
            .Select(Resolve)
            .Count(branch => branch is not null && GetSingleAllOfReferenceName(branch) == name);
        if (matchingBranches != 1 ||
            !_allOfUnionReferenceCounts.TryGetValue(name, out var unionReferenceCount) ||
            unionReferenceCount != 1)
        {
            return null;
        }

        // A plain object definition is reused directly. A union definition only becomes reusable once the
        // merge turned it into a class, which happens before an enclosing union inherits its properties.
        var target = _definitions.TryGetValue(name, out var definition) ? Resolve(definition) : null;
        if (target is null || !IsObject(target)) return null;
        if (!IsUnion(target)) return name;
        return _model.Types.Any(type => type.Name == name && type is ClassModel) ? name : null;
    }

    private string? GetSingleAllOfReferenceName(OpenApiSchema schema)
    {
        if (schema.AllOf is not { Count: 1 } || schema.AllOf[0] is not OpenApiSchemaReference reference) return null;
        var name = GetReferenceDefinitionName(reference);
        return name is not null && _definitions.ContainsKey(name) ? name : null;
    }

    private string? GetReferenceDefinitionName(IOpenApiSchema schema)
    {
        var reference = schema as OpenApiSchemaReference;
        return reference is null ? null : GetReferenceDefinitionName(reference);
    }

    private static string? GetReferenceDefinitionName(OpenApiSchemaReference reference)
    {
        var id = reference.Reference?.Id;
        if (string.IsNullOrWhiteSpace(id)) return null;
        var referenceId = id!;
        var slash = referenceId.LastIndexOf('/');
        return NamingPolicy.ReferenceName(referenceId);
    }

    private static bool IsObject(OpenApiSchema schema) =>
        schema.Properties is { Count: > 0 } || schema.Type?.HasFlag(JsonSchemaType.Object) == true || schema.AllOf is { Count: > 0 };

    private static bool IsDictionaryDefinition(OpenApiSchema schema) =>
        schema.AdditionalProperties is not null &&
        schema.Properties is not { Count: > 0 } &&
        schema.AllOf is not { Count: > 0 } &&
        schema.AnyOf is not { Count: > 0 } &&
        schema.OneOf is not { Count: > 0 };

    private static bool IsUnconstrainedSchema(OpenApiSchema schema) =>
        schema.Type is null &&
        schema.Properties is not { Count: > 0 } &&
        schema.AnyOf is not { Count: > 0 } &&
        schema.OneOf is not { Count: > 0 } &&
        schema.AllOf is not { Count: > 0 } &&
        schema.Items is null &&
        schema.AdditionalProperties is null;

    private void ValidateSupportedConstructs(string name, OpenApiSchema schema)
    {
        if (unsupportedExtension is not null && schema.Extensions is { } extensions)
        {
            foreach (var extensionName in extensions.Keys)
            {
                if (extensionName.StartsWith("x-", StringComparison.Ordinal) &&
                    extensionName is not ("x-method" or "x-message-type" or "x-side" or "x-docs-ignore" or
                        "x-deserialize-default-on-null"))
                {
                    _unsupportedExtensions.Add(extensionName);
                }
            }
        }
        if (schema.PatternProperties is { Count: > 0 })
        {
            ReportUnsupported(name, "patternProperties are not supported");
        }
        if (schema.DependentSchemas is { Count: > 0 })
        {
            ReportUnsupported(name, "dependentSchemas are not supported");
        }
        if (schema.Extensions?.ContainsKey("prefixItems") == true)
        {
            ReportUnsupported(name, "tuple arrays using prefixItems are not supported");
        }
        if (schema.PropertyNames is not null &&
            (Resolve(schema.PropertyNames) is not { } propertyNames || !TryGetClosedStringEnum(propertyNames, out _)))
        {
            ReportUnsupported(name, "propertyNames constraints other than a closed string enum are not supported");
        }
        if (schema.Type is { } type)
        {
            var nonNullTypes = (int)(type & ~JsonSchemaType.Null);
            if (nonNullTypes != 0 && (nonNullTypes & (nonNullTypes - 1)) != 0)
            {
                ReportUnsupported(name, "type arrays containing multiple non-null types are not supported");
            }
        }
    }

    private static bool IsUnion(OpenApiSchema schema) =>
        schema.OneOf is { Count: > 1 } || schema.AnyOf is { Count: > 1 };

    private bool IsInternalDefinition(IOpenApiSchema definition)
    {
        var schema = Resolve(definition);
        if (schema?.Extensions is null || !schema.Extensions.TryGetValue("x-docs-ignore", out var extension)) return false;
        return extension is JsonNodeExtension nodeExtension && nodeExtension.Node.GetValueKind() == JsonValueKind.True;
    }

    private bool IsNull(IOpenApiSchema schema) => Resolve(schema)?.Type == JsonSchemaType.Null;

    private bool HasNullCase(OpenApiSchema? schema) =>
        schema?.AnyOf?.Any(IsNull) == true || schema?.OneOf?.Any(IsNull) == true;

    private bool TryGetClosedStringEnum(OpenApiSchema schema, out IReadOnlyList<string> values)
    {
        values = [];

        if (schema.Enum is { Count: > 0 } enumValues)
        {
            var stringValues = new List<string>(enumValues.Count);
            foreach (var enumValue in enumValues)
            {
                if (enumValue is not JsonValue jsonValue || !jsonValue.TryGetValue<string>(out var stringValue))
                {
                    return false;
                }

                stringValues.Add(stringValue);
            }

            values = stringValues;
            return true;
        }

        var alternatives = schema.OneOf ?? schema.AnyOf;
        if (alternatives is not { Count: > 0 }) return false;
        var result = new List<string>();
        foreach (var alternative in alternatives)
        {
            var item = Resolve(alternative);
            if (item?.Const is null || item.Type?.HasFlag(JsonSchemaType.String) != true) return false;
            result.Add(item.Const);
        }
        values = result;
        return true;
    }

    private static string? PrimitiveType(OpenApiSchema schema)
    {
        if (schema.Type is not { } type) return null;
        if (type.HasFlag(JsonSchemaType.String)) return "string";
        if (type.HasFlag(JsonSchemaType.Boolean)) return "bool";
        if (type.HasFlag(JsonSchemaType.Integer)) return schema.Format switch
        {
            "uint32" => "uint",
            "uint64" => "ulong",
            "int32" => "int",
            _ => "long"
        };
        if (type.HasFlag(JsonSchemaType.Number)) return schema.Format == "float" ? "float" : "double";
        if (type.HasFlag(JsonSchemaType.Array)) return "List<JsonElement>";
        return null;
    }

    private string? OpenEnumPrimitiveType(OpenApiSchema schema)
    {
        var alternatives = schema.AnyOf ?? schema.OneOf;
        if (alternatives is not { Count: > 1 }) return null;
        var primitiveTypes = alternatives
            .Select(Resolve)
            .Where(item => item is not null)
            .Select(item => PrimitiveType(item!))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return primitiveTypes.Length == 1 && primitiveTypes[0] is "string" or "int" or "long" or "uint" or "ulong"
            ? primitiveTypes[0]
            : null;
    }

    private void AddModelOnce(string name, Func<TypeModel> create)
    {
        if (_emitted.Add(name)) _model.Types.Add(create());
    }

    private void AddPropertyNamesEnum(string ownerName, OpenApiSchema schema)
    {
        if (Resolve(schema.PropertyNames) is not { } propertyNames ||
            !TryGetClosedStringEnum(propertyNames, out var values))
        {
            return;
        }

        var enumName = NamingPolicy.PropertyNamesEnumName(ownerName);
        if (_definitions.ContainsKey(enumName))
        {
            ReportUnsupported(ownerName, $"generated property-name enum '{enumName}' collides with a schema definition");
            return;
        }

        AddModelOnce(enumName, () => new EnumModel(enumName, NamingPolicy.EnumMembers(values)) { Description = propertyNames.Description });
    }

    private string AddInlinePropertyNamesEnum(string ownerName, string propertyName, OpenApiSchema schema)
    {
        if (Resolve(schema.PropertyNames) is not { } propertyNames ||
            !TryGetClosedStringEnum(propertyNames, out var values))
        {
            return "string";
        }

        var enumName = NamingPolicy.PropertyNamesEnumName(ownerName + NamingPolicy.Pascal(propertyName));
        if (_definitions.ContainsKey(enumName))
        {
            ReportUnsupported(ownerName, $"generated property-name enum '{enumName}' collides with a schema definition");
            return "string";
        }

        AddModelOnce(enumName, () => new EnumModel(enumName, NamingPolicy.EnumMembers(values)) { Description = propertyNames.Description });
        return enumName;
    }

    private void ReportUnsupported(string name, string detail)
    {
        if (reportDiagnostic is null || !_reportedUnsupported.Add(name + "\0" + detail)) return;
        reportDiagnostic(Diagnostic.Create(unsupportedSchema, _location, name, detail));
    }

    private static string ApplyNullability(string type, bool nullable) =>
        !nullable || type.EndsWith("?", StringComparison.Ordinal) ? type : type + "?";

    private sealed class PropertyEntry(IOpenApiSchema schema, bool required)
    {
        public IOpenApiSchema Schema { get; } = schema;
        public bool Required { get; } = required;
    }
}
