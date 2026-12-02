using System.Text.Json;
using Microsoft.OpenApi;

namespace SvcSystems.AI.AgentClientProtocol.Generator;

internal sealed partial class SchemaModelBuilder
{
    private ClassModel BuildClass(string name, OpenApiSchema schema)
    {
        var properties = BuildProperties(name, schema, excludedProperties: []);
        return new ClassModel(
            name,
            properties)
        {
            Description = schema.Description
        };
    }

    private IReadOnlyList<PropertyModel> BuildProperties(
        string ownerName,
        OpenApiSchema schema,
        IReadOnlyCollection<string> excludedProperties)
    {
        ValidateSupportedConstructs(ownerName, schema);
        var properties = GetProperties(ownerName, schema, new HashSet<string>(StringComparer.Ordinal));
        var results = new List<PropertyModel>();
        var usedIdentifiers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in properties)
        {
            if (excludedProperties.Contains(property.Key)) continue;

            var required = property.Value.Required;
            var resolved = Resolve(property.Value.Schema);
            var nullable = !required || resolved?.Type?.HasFlag(JsonSchemaType.Null) == true || HasNullCase(resolved);
            var typeName = GetTypeName(ownerName, property.Key, property.Value.Schema, nullable);
            var identifier = NamingPolicy.PropertyIdentifier(property.Key);
            if (string.Equals(identifier, ownerName, StringComparison.Ordinal)) identifier += "Value";
            var baseIdentifier = identifier;
            var suffix = 2;
            while (!usedIdentifiers.Add(identifier)) identifier = baseIdentifier + suffix++;
            results.Add(new PropertyModel(
                property.Key,
                identifier,
                typeName,
                required,
                nullable,
                resolved?.Const,
                description: property.Value.Schema.Description ?? resolved?.Description,
                defaultOnNull: HasBooleanExtension(property.Value.Schema, "x-deserialize-default-on-null")));
        }
        return results;
    }

    private static bool HasBooleanExtension(IOpenApiSchema schema, string name) =>
        schema.Extensions is { } extensions &&
        extensions.TryGetValue(name, out var extension) &&
        extension is JsonNodeExtension node &&
        node.Node.GetValueKind() == JsonValueKind.True;

    private string GetTypeName(string owner, string property, IOpenApiSchema schema, bool nullable)
    {
        if (schema is OpenApiSchemaReference reference)
        {
            var name = GetReferenceDefinitionName(reference);
            if (name is null)
            {
                ReportUnsupported(owner, $"reference '{reference.Reference?.Id ?? "(unknown)"}' has no definition name");
                return "JsonElement" + (nullable ? "?" : string.Empty);
            }
            if (!_definitions.TryGetValue(name, out var definition))
            {
                ReportUnsupported(owner, $"unresolved schema reference '{reference.Reference?.Id ?? name}'");
                return "JsonElement" + (nullable ? "?" : string.Empty);
            }
            var resolvedDefinition = Resolve(definition);
            if (resolvedDefinition is null)
            {
                ReportUnsupported(owner, $"unresolved schema definition '{name}'");
                return "JsonElement" + (nullable ? "?" : string.Empty);
            }
            ValidateSupportedConstructs(owner, resolvedDefinition);
            var referenceNullable = nullable || resolvedDefinition.Type?.HasFlag(JsonSchemaType.Null) == true || HasNullCase(resolvedDefinition);
            if (TryGetClosedStringEnum(resolvedDefinition, out _))
            {
                return ApplyNullability(AddDefinition(name, definition), referenceNullable);
            }
            if (resolvedDefinition.AllOf is { Count: 1 })
            {
                return GetTypeName(owner, property, resolvedDefinition.AllOf[0], referenceNullable);
            }
            if (resolvedDefinition.OneOf is { Count: 1 })
            {
                return GetTypeName(owner, property, resolvedDefinition.OneOf[0], referenceNullable);
            }
            if (resolvedDefinition.AnyOf is { Count: 1 })
            {
                return GetTypeName(owner, property, resolvedDefinition.AnyOf[0], referenceNullable);
            }
            if (resolvedDefinition.Type?.HasFlag(JsonSchemaType.Array) == true)
            {
                return GetTypeName(owner, property, resolvedDefinition, referenceNullable);
            }
            if (IsUnconstrainedSchema(resolvedDefinition))
            {
                // ACP extension request/response/notification payloads are intentionally
                // unconstrained by the schema. Preserve their arbitrary JSON value.
                return ApplyNullability("JsonElement", referenceNullable);
            }
            var typeName = PrimitiveType(resolvedDefinition)
                ?? OpenEnumPrimitiveType(resolvedDefinition)
                ?? AddDefinition(name, definition);
            return ApplyNullability(typeName, referenceNullable);
        }

        var concrete = Resolve(schema);
        if (concrete is null)
        {
            ReportUnsupported(owner, $"unresolved schema reference for property '{property}'");
            return "JsonElement" + (nullable ? "?" : string.Empty);
        }
        ValidateSupportedConstructs(owner, concrete);
        var hasNull = nullable || HasNullCase(concrete) || concrete.Type?.HasFlag(JsonSchemaType.Null) == true;

        var nonNullAlternatives = (concrete.AnyOf ?? concrete.OneOf)?.Where(alternative => !IsNull(alternative)).ToArray();
        if (hasNull && nonNullAlternatives is { Length: 1 })
        {
            return GetTypeName(owner, property, nonNullAlternatives[0], nullable: true);
        }

        if (concrete.AllOf is { Count: 1 })
        {
            return GetTypeName(owner, property, concrete.AllOf[0], hasNull);
        }
        if (concrete.OneOf is { Count: 1 })
        {
            return GetTypeName(owner, property, concrete.OneOf[0], hasNull);
        }
        if (concrete.AnyOf is { Count: 1 })
        {
            return GetTypeName(owner, property, concrete.AnyOf[0], hasNull);
        }

        if (TryGetClosedStringEnum(concrete, out var enumValues))
        {
            var enumName = NamingPolicy.GeneratedTypeName(owner, property) + "Enum";
            AddModelOnce(enumName, () => new EnumModel(enumName, NamingPolicy.EnumMembers(enumValues)) { Description = concrete.Description });
            return ApplyNullability(enumName, hasNull);
        }

        var openEnum = OpenEnumPrimitiveType(concrete);
        if (openEnum is not null)
        {
            return ApplyNullability(openEnum, hasNull);
        }

        if (IsUnion(concrete))
        {
            var unionName = NamingPolicy.GeneratedTypeName(owner, property);
            if (!_emitted.Contains(unionName))
            {
                _building.Add(unionName);
                AddUnion(unionName, concrete);
                if (_model.Types.LastOrDefault(type => type.Name == unionName) is { } unionType)
                    unionType.Description ??= concrete.Description;
                _building.Remove(unionName);
                _emitted.Add(unionName);
            }
            return ApplyNullability(unionName, hasNull);
        }

        if (concrete.Items is not null)
        {
            return ApplyNullability("List<" + GetTypeName(owner, property + "Item", concrete.Items, nullable: false) + ">", hasNull);
        }

        if (concrete.AdditionalProperties is not null)
        {
            var keyType = AddInlinePropertyNamesEnum(owner, property, concrete);
            return ApplyNullability("Dictionary<" + keyType + ", " + GetTypeName(owner, property + "Value", concrete.AdditionalProperties, nullable: false) + ">", hasNull);
        }

        if (concrete.Type?.HasFlag(JsonSchemaType.Object) == true && concrete.Properties is null && concrete.AdditionalPropertiesAllowed)
        {
            return ApplyNullability("Dictionary<string, JsonElement>", hasNull);
        }

        if (concrete.Properties is { Count: > 0 } || concrete.Type?.HasFlag(JsonSchemaType.Object) == true)
        {
            var inlineName = NamingPolicy.GeneratedTypeName(owner, property);
            if (!_emitted.Contains(inlineName))
            {
                _model.Types.Add(BuildClass(inlineName, concrete));
                _emitted.Add(inlineName);
            }
            return ApplyNullability(inlineName, hasNull);
        }

        var primitive = PrimitiveType(concrete);
        if (primitive is null && !IsUnconstrainedSchema(concrete) && !IsNull(concrete))
        {
            ReportUnsupported(owner, $"property '{property}' uses a schema construct with no supported CLR representation");
        }
        primitive ??= "JsonElement";
        return ApplyNullability(primitive, hasNull);
    }

    private Dictionary<string, PropertyEntry> GetProperties(
        string ownerName,
        OpenApiSchema schema,
        HashSet<string> visitedDefinitions)
    {
        var properties = new Dictionary<string, PropertyEntry>(StringComparer.Ordinal);
        if (schema.Properties is not null)
        {
            foreach (var property in schema.Properties)
            {
                properties[property.Key] = new PropertyEntry(property.Value, schema.Required?.Contains(property.Key) == true);
            }
        }

        foreach (var parent in schema.AllOf ?? [])
        {
            var target = Resolve(parent);
            if (target is null)
            {
                var referenceName = GetReferenceDefinitionName(parent);
                ReportUnsupported(ownerName, $"unresolved allOf reference '{referenceName ?? "(unknown)"}'");
                continue;
            }
            ValidateSupportedConstructs(ownerName, target);
            if (parent is OpenApiSchemaReference reference)
            {
                var definitionName = GetReferenceDefinitionName(reference);
                if (definitionName is not null && !visitedDefinitions.Add(definitionName)) continue;
            }

            foreach (var inherited in GetProperties(ownerName, target, visitedDefinitions))
            {
                properties[inherited.Key] = inherited.Value;
            }
        }
        return properties;
    }

}
