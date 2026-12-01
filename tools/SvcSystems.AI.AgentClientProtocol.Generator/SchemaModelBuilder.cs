using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.OpenApi;

namespace SvcSystems.AI.AgentClientProtocol.Generator;

internal sealed class SchemaModelBuilder(
    Action<Diagnostic>? reportDiagnostic,
    DiagnosticDescriptor unsupportedSchema,
    SchemaGeneratorOptions? options = null)
{
    private readonly SchemaGeneratorOptions _options = options ?? SchemaGeneratorOptions.Empty;
    private readonly Dictionary<string, IOpenApiSchema> _definitions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _allOfUnionReferenceCounts = new(StringComparer.Ordinal);
    private readonly SchemaModel _model = new();
    private readonly HashSet<string> _emitted = new(StringComparer.Ordinal);
    private readonly HashSet<string> _building = new(StringComparer.Ordinal);
    private readonly HashSet<string> _reportedUnsupported = new(StringComparer.Ordinal);

    public SchemaModel Build(OpenApiSchema root)
    {
        foreach (var definition in root.Definitions ?? new Dictionary<string, IOpenApiSchema>())
        {
            var definitionName = Identifier(UppercaseFirst(definition.Key));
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
                var messageType = definition.Key.EndsWith("Notification", StringComparison.Ordinal)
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
                              type.Name == PropertyNamesEnumName(name) ||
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
            _model.Types.Add(new EnumModel(name, values));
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
            var keyType = hasEnumKeys ? PropertyNamesEnumName(name) : "string";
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

    private void AddUnion(string name, OpenApiSchema schema)
    {
        var discriminatorName = GetDiscriminatorName(name, schema);
        if (discriminatorName is not null)
        {
            AddTaggedUnion(name, schema, discriminatorName);
            return;
        }

        var branches = (schema.AnyOf ?? schema.OneOf ?? []).Where(branch => !IsNull(branch)).ToArray();
        var caseNames = branches
            .Select((branch, index) => GetTypeName(name, "Case" + index, branch, nullable: false))
            .ToArray();

        if (caseNames.Length == 0)
        {
            ReportUnsupported(name, "empty anyOf/oneOf");
            return;
        }

        if (TryMergePropertyBagUnion(name, schema, branches)) return;

        InheritEnclosingPropertiesIntoCaseModels(name, schema, branches, caseNames);

        var branchProperties = branches.Select(branch =>
        {
            var branchSchema = Resolve(branch);
            return branchSchema is null
                ? new Dictionary<string, PropertyEntry>(StringComparer.Ordinal)
                : GetProperties(name, branchSchema, new HashSet<string>(StringComparer.Ordinal));
        }).ToArray();
        var classifierProperties = caseNames.Select((caseName, index) =>
        {
            if (!caseName.StartsWith("List<", StringComparison.Ordinal)) return branchProperties[index];
            var itemType = caseName.Substring(5, caseName.Length - 6);
            var itemModel = _model.Types.OfType<ClassModel>().FirstOrDefault(type => type.Name == itemType);
            if (itemModel is null) return branchProperties[index];
            return itemModel.Properties.ToDictionary(
                property => property.WireName,
                property => new PropertyEntry(
                    new OpenApiSchema { Const = property.ConstValue },
                    property.IsRequired),
                StringComparer.Ordinal);
        }).ToArray();
        var defaultCaseIndex = FindDefaultCaseWithMissingDiscriminator(classifierProperties);
        var defaultCaseName = defaultCaseIndex >= 0 && defaultCaseIndex < caseNames.Length ? caseNames[defaultCaseIndex] : null;
        var discriminatorProperty = GetClassifierDiscriminatorProperty(classifierProperties);
        var unknownDiscriminatorFallbackCaseName = _options.UsesDefaultCaseForUnknownDiscriminator(name)
            ? defaultCaseName
            : null;
        if (_options.UsesDefaultCaseForUnknownDiscriminator(name) &&
            (discriminatorProperty is null || unknownDiscriminatorFallbackCaseName is null))
        {
            ReportUnsupported(name, "unknownDiscriminatorFallbacks requires a string discriminator and an inferred default case");
        }
        var caseModels = caseNames.Select((caseName, index) =>
        {
            var properties = classifierProperties[index];
            var constants = properties
                .Select(property => (property.Key, Value: Resolve(property.Value.Schema)?.Const))
                .Where(property => property.Value is not null)
                .ToDictionary(property => property.Key, property => property.Value!, StringComparer.Ordinal);
            var uniqueProperties = properties.Keys
                .Where(propertyName => classifierProperties
                    .Where((_, otherIndex) => otherIndex != index)
                    .All(other => !other.ContainsKey(propertyName)))
                .ToArray();
            var caseType = _model.Types.OfType<ClassModel>().FirstOrDefault(type => type.Name == caseName);
            var branchSchema = Resolve(branches[index]);
            var isTagFallbackCase = discriminatorProperty is not null &&
                caseName != defaultCaseName &&
                properties.TryGetValue(discriminatorProperty, out var tagProperty) &&
                tagProperty.Required && Resolve(tagProperty.Schema)?.Const is null;
            if (caseType is not null &&
                branchSchema is { AdditionalPropertiesAllowed: true, AdditionalProperties: null } &&
                (caseName == unknownDiscriminatorFallbackCaseName || isTagFallbackCase))
            {
                caseType.EnableExtensionData();
            }
            var isPlainObject = caseType is not null && caseType.BaseType is null &&
                caseType.DiscriminatorName is null && caseType.DiscriminatorCases.Count == 0;
            return new UnionCaseModel(
                caseName,
                constants,
                properties.Keys.ToArray(),
                properties.Where(property => property.Value.Required).Select(property => property.Key).ToArray(),
                uniqueProperties,
                isPlainObject);
        }).ToArray();
        _model.Types.Add(new UnionModel(
            name,
            caseNames,
            defaultCaseName,
            caseModels,
            discriminatorProperty: discriminatorProperty,
            unknownDiscriminatorFallbackCaseName: unknownDiscriminatorFallbackCaseName)
        {
            Description = schema.Description
        });
        AddConstUnionDiscriminator(name, branches.ToArray());
    }

    /// <summary>
    /// Merges a union whose branches are all plain property bags into a single class that declares the
    /// properties of every branch.
    /// </summary>
    /// <remarks>
    /// ACP writes an <c>anyOf</c> of object shapes to describe one flat object that satisfies exactly one
    /// of them: <c>ElicitationFormMode</c> carries <c>requestedSchema</c> beside either a session or a
    /// request scope, and both scopes are ordinary objects. Such a union has nothing to discriminate on -
    /// no constant and no conflicting member - so a union type cannot express the payload either; a class
    /// that declares the union of the branch properties round trips it exactly, and the properties that
    /// only some branches declare become optional. Merging also lets an enclosing object such as
    /// <c>CreateElicitationRequest</c> inherit its <c>message</c>/<c>_meta</c> into the case models that
    /// reference the merged class.
    /// </remarks>
    private bool TryMergePropertyBagUnion(string name, OpenApiSchema schema, IReadOnlyList<IOpenApiSchema> branches)
    {
        if (GetMergedPropertyBag(name, schema, branches) is not { } properties) return false;

        _model.Types.Add(new ClassModel(name, properties)
        {
            Description = schema.Description
        });
        return true;
    }

    /// <summary>
    /// Builds the property list a union of plain property bags merges into, or <see langword="null"/> when
    /// the union carries discriminator information and therefore has to stay a union.
    /// </summary>
    private IReadOnlyList<PropertyModel>? GetMergedPropertyBag(string name, OpenApiSchema schema, IReadOnlyList<IOpenApiSchema> branches)
    {
        // The union has to carry properties of its own: that is what makes it one flat object rather than
        // a choice between distinct shapes.
        if (branches.Count < 2 || schema.Properties is not { Count: > 0 }) return null;

        var ownerProperties = BuildProperties(name, schema, excludedProperties: []);
        if (ownerProperties.Any(property => property.ConstValue is not null)) return null;

        var branchProperties = new List<IReadOnlyList<PropertyModel>>(branches.Count);
        foreach (var branch in branches)
        {
            // Only the reused-shape form ({allOf: [$ref definition]}) merges: such a branch names a shared
            // scope or body and adds nothing of its own. Inline variants (a result and an error, text and
            // blob) describe genuinely different payloads, so they stay a union.
            if (branch is not OpenApiSchema branchSchema || GetSingleAllOfReferenceName(branchSchema) is null) return null;

            var properties = BuildProperties(name, branchSchema, excludedProperties: []);
            if (properties.Count == 0) return null;
            if (properties.Any(property => property.ConstValue is not null)) return null;
            branchProperties.Add(properties);
        }

        var order = ownerProperties.Select(property => property.WireName).ToList();
        var merged = ownerProperties.ToDictionary(property => property.WireName, StringComparer.Ordinal);
        var branchOnly = new Dictionary<string, List<PropertyModel>>(StringComparer.Ordinal);
        foreach (var properties in branchProperties)
        {
            foreach (var property in properties)
            {
                if (merged.TryGetValue(property.WireName, out var existing))
                {
                    if (!string.Equals(existing.TypeName, property.TypeName, StringComparison.Ordinal)) return null;
                    continue;
                }

                if (!branchOnly.TryGetValue(property.WireName, out var declarations))
                {
                    order.Add(property.WireName);
                    declarations = [];
                    branchOnly[property.WireName] = declarations;
                }
                declarations.Add(property);
            }
        }

        foreach (var declaration in branchOnly)
        {
            var declarations = declaration.Value;
            var first = declarations[0];
            if (declarations.Any(property => !string.Equals(property.TypeName, first.TypeName, StringComparison.Ordinal))) return null;

            // A member that only some branches declare has to accept being absent, so it cannot stay
            // required and it has to admit null.
            var required = declarations.Count == branchProperties.Count && declarations.All(property => property.IsRequired);
            merged[declaration.Key] = required
                ? first
                : new PropertyModel(
                    first.WireName,
                    first.Identifier,
                    ApplyNullability(first.TypeName, nullable: true),
                    isRequired: false,
                    isNullable: true,
                    first.ConstValue,
                    first.IsIgnored,
                    first.Description);
        }

        return [.. order.Select(wireName => merged[wireName])];
    }

    /// <summary>
    /// Copies properties declared by a union and its branches onto generated case models.
    /// </summary>
    /// <remarks>
    /// This keeps branch-level discriminator constants and enclosing fields on the flattened wire object.
    /// For example, <c>SetSessionConfigOptionRequest</c> keeps <c>sessionId</c>/<c>configId</c> beside its
    /// value union, and <c>CreateElicitationResponse</c> keeps the <c>action</c> discriminator beside the
    /// reused <c>ElicitationAcceptAction</c> body. Only unions that fully own their case models are changed;
    /// a case built from a definition shared by other unions is left untouched.
    /// </remarks>
    private void InheritEnclosingPropertiesIntoCaseModels(
        string name,
        OpenApiSchema schema,
        IReadOnlyList<IOpenApiSchema> branches,
        IReadOnlyList<string> caseNames)
    {
        for (var index = 0; index < caseNames.Count; index++)
        {
            var caseName = caseNames[index];
            var isInlineCase = string.Equals(caseName, name + "Case" + index, StringComparison.Ordinal);
            var branchSchema = Resolve(branches[index]);
            var isReusedReference = branchSchema is not null &&
                string.Equals(caseName, GetReusableAllOfReferenceName(schema, branchSchema), StringComparison.Ordinal);
            if (!isInlineCase && !isReusedReference) return;
            if (_model.Types.FindIndex(type => type.Name == caseName && type is ClassModel) < 0) return;
        }

        var enclosingProperties = BuildProperties(name, schema, excludedProperties: []);
        for (var index = 0; index < caseNames.Count; index++)
        {
            var branchProperties = BuildProperties(caseNames[index], Resolve(branches[index])!, excludedProperties: []);
            MergePropertiesIntoClass(caseNames[index], [.. branchProperties, .. enclosingProperties]);
        }
    }

    private void MergePropertiesIntoClass(string typeName, IReadOnlyList<PropertyModel> inherited)
    {
        var index = _model.Types.FindIndex(type => type.Name == typeName);
        if (index < 0 || _model.Types[index] is not ClassModel model) return;

        var merged = model.Properties
            .Concat(inherited)
            .GroupBy(property => property.WireName, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
        _model.Types[index] = new ClassModel(
            model.Name,
            merged,
            model.BaseType,
            model.DiscriminatorName,
            model.DiscriminatorCases,
            model.HasExtensionData)
        {
            Description = model.Description,
            IsInternal = model.IsInternal,
            Side = model.Side
        };
    }

    private string? GetClassifierDiscriminatorProperty(IReadOnlyList<Dictionary<string, PropertyEntry>> caseProperties)
    {
        var candidateProperties = caseProperties
            .SelectMany(properties => properties
                .Where(property => Resolve(property.Value.Schema)?.Const is string)
                .Select(property => property.Key))
            .Distinct(StringComparer.Ordinal);
        var validCandidates = new List<(string PropertyName, int TagCount)>();

        foreach (var candidate in candidateProperties)
        {
            var values = new HashSet<string>(StringComparer.Ordinal);
            var missingCases = 0;
            var fallbackCases = 0;
            var isValid = true;
            foreach (var properties in caseProperties)
            {
                if (!properties.TryGetValue(candidate, out var property))
                {
                    missingCases++;
                    continue;
                }

                var schema = Resolve(property.Schema);
                if (!property.Required || schema?.Type?.HasFlag(JsonSchemaType.String) != true)
                {
                    isValid = false;
                    break;
                }

                if (schema.Const is string value)
                {
                    if (value.Length == 0 || !values.Add(value))
                    {
                        isValid = false;
                        break;
                    }
                }
                else
                {
                    fallbackCases++;
                }
            }

            if (isValid && values.Count > 0 && missingCases + fallbackCases <= 1)
                validCandidates.Add((candidate, values.Count));
        }

        if (validCandidates.Count == 0) return null;
        var highestTagCount = validCandidates.Max(candidate => candidate.TagCount);
        var bestCandidates = validCandidates.Where(candidate => candidate.TagCount == highestTagCount).ToArray();
        return bestCandidates.Length == 1 ? bestCandidates[0].PropertyName : null;
    }

    private int FindDefaultCaseWithMissingDiscriminator(IReadOnlyList<Dictionary<string, PropertyEntry>> caseProperties)
    {
        // Infer a fallback only when one case omits a property that every other case requires as a const.
        var inferredCases = new HashSet<int>();
        var candidateProperties = caseProperties
            .SelectMany(properties => properties.Keys)
            .Distinct(StringComparer.Ordinal);

        foreach (var propertyName in candidateProperties)
        {
            var defaultCaseIndex = -1;
            var taggedCasesAreComplete = true;
            for (var index = 0; index < caseProperties.Count; index++)
            {
                if (!caseProperties[index].TryGetValue(propertyName, out var property))
                {
                    if (defaultCaseIndex >= 0)
                    {
                        taggedCasesAreComplete = false;
                        break;
                    }

                    defaultCaseIndex = index;
                    continue;
                }

                if (!property.Required || Resolve(property.Schema)?.Const is null)
                {
                    taggedCasesAreComplete = false;
                    break;
                }
            }

            if (taggedCasesAreComplete && defaultCaseIndex >= 0)
                inferredCases.Add(defaultCaseIndex);
        }

        return inferredCases.Count == 1 ? inferredCases.Single() : -1;
    }

    private void AddConstUnionDiscriminator(string name, IReadOnlyList<IOpenApiSchema> branches)
    {
        var branchConstants = branches
            .Where(branch => !IsNull(branch))
            .Select(branch =>
            {
                var branchSchema = Resolve(branch);
                if (branchSchema is null)
                {
                    ReportUnsupported(name, "unresolved union branch reference");
                    return Array.Empty<(string Key, string? Value)>();
                }
                return GetProperties(name, branchSchema, new HashSet<string>(StringComparer.Ordinal))
                    .Select(property => (property.Key, Value: Resolve(property.Value.Schema)?.Const))
                    .Where(property => property.Value is not null)
                    .ToArray();
            })
            .Where(properties => properties.Length == 1)
            .ToArray();
        if (branchConstants.Length == 0) return;

        var propertyName = branchConstants[0][0].Key;
        if (!branchConstants.All(properties => string.Equals(properties[0].Key, propertyName, StringComparison.Ordinal))) return;
        var values = branchConstants.Select(properties => properties[0].Value!).Distinct(StringComparer.Ordinal).ToList();
        var enumName = name + "Discriminator";
        if (_model.Types.All(type => !string.Equals(type.Name, enumName, StringComparison.Ordinal)))
        {
            _model.Types.Add(CreateDiscriminatorEnum(enumName, values));
        }
    }

    private void AddTaggedUnion(string name, OpenApiSchema schema, string discriminatorName)
    {
        var cases = new List<DiscriminatorCase>();
        var variants = new List<ClassModel>();
        var branchVariants = new List<ClassModel>();
        var commonProperties = BuildProperties(name, schema, excludedProperties: [discriminatorName]);
        var allowsUnknown = _options.AllowsUnknownDiscriminators(name);
        var branchSchemasAreObjects = true;
        var index = 0;

        foreach (var branch in schema.OneOf ?? schema.AnyOf ?? [])
        {
            var branchSchema = Resolve(branch);
            if (branchSchema is null)
            {
                branchSchemasAreObjects = false;
                ReportUnsupported(name, "unresolved union branch reference");
                index++;
                continue;
            }

            branchSchemasAreObjects &= IsObject(branchSchema);
            var properties = GetProperties(name, branchSchema, new HashSet<string>(StringComparer.Ordinal));
            var discriminatorValue = properties.TryGetValue(discriminatorName, out var discriminatorProperty)
                ? Resolve(discriminatorProperty.Schema)?.Const
                : null;
            discriminatorValue ??= InferDiscriminatorValueFromVariantTitle(name, schema, branchSchema, discriminatorName);
            var caseDefinition = GetReferenceDefinitionName(branch) ?? branchSchema.Title ?? "Variant" + index;
            if (string.IsNullOrEmpty(discriminatorValue))
            {
                branchSchemasAreObjects = false;
                // Skipping the branch would silently drop a case from the generated union, so report it instead.
                ReportUnsupported(name, "union branch '" + caseDefinition + "' has no '" + discriminatorName + "' discriminator value");
                index++;
                continue;
            }
            if (cases.Any(item => string.Equals(item.DiscriminatorValue, discriminatorValue, StringComparison.Ordinal)))
            {
                branchSchemasAreObjects = false;
                ReportUnsupported(name, "union branch '" + caseDefinition + "' repeats the '" + discriminatorValue + "' discriminator value");
                index++;
                continue;
            }
            var referencedVariantName = GetReusableAllOfReferenceName(schema, branchSchema);
            if (referencedVariantName is not null && _definitions.TryGetValue(referencedVariantName, out var referencedDefinition))
            {
                AddDefinition(referencedVariantName, referencedDefinition);
            }
            var variantName = referencedVariantName ?? Identifier(name + Pascal(caseDefinition) + Pascal(discriminatorValue!));
            var variantProperties = commonProperties
                .Concat(BuildProperties(variantName, branchSchema, excludedProperties: allowsUnknown ? [] : [discriminatorName]))
                .GroupBy(property => property.WireName, StringComparer.Ordinal)
                .Select(group => group.First())
                .ToArray();
            var existingIndex = _model.Types.FindIndex(type => type.Name == variantName);
            var existing = existingIndex >= 0 ? _model.Types[existingIndex] as ClassModel : null;
            var effectiveVariantProperties = existing is null
                ? variantProperties
                : existing.Properties.Concat(variantProperties)
                    .GroupBy(property => property.WireName, StringComparer.Ordinal)
                    .Select(group => group.First())
                    .ToArray();
            var variant = new ClassModel(
                variantName,
                effectiveVariantProperties,
                baseType: allowsUnknown ? null : name,
                hasExtensionData: existing?.HasExtensionData ?? false)
            {
                Description = branchSchema.Description
            };
            if (existingIndex >= 0) _model.Types[existingIndex] = variant;
            else variants.Add(variant);
            branchVariants.Add(variant);
            cases.Add(new DiscriminatorCase(variantName, discriminatorValue!));
            index++;
        }

        if (allowsUnknown)
        {
            if (branchSchemasAreObjects && branchVariants.Count == cases.Count)
            {
                var unknownCaseName = GetUniqueGeneratedTypeName(name + "Unknown");
                var tagProperty = new PropertyModel(
                    discriminatorName,
                    Identifier(Pascal(discriminatorName)),
                    "string",
                    isRequired: true,
                    isNullable: false);
                var unknownCase = new ClassModel(
                    unknownCaseName,
                    [tagProperty],
                    hasExtensionData: true)
                {
                    Description = "Preserves an unrecognized " + discriminatorName + " variant."
                };
                var caseModels = branchVariants.Select(variant => new UnionCaseModel(
                    variant.Name,
                    variant.Properties
                        .Where(property => property.ConstValue is not null)
                        .ToDictionary(property => property.WireName, property => property.ConstValue!, StringComparer.Ordinal),
                    variant.Properties.Select(property => property.WireName).ToArray(),
                    variant.Properties.Where(property => property.IsRequired).Select(property => property.WireName).ToArray(),
                    [])).Append(new UnionCaseModel(
                        unknownCaseName,
                        new Dictionary<string, string>(StringComparer.Ordinal),
                        [discriminatorName],
                        [discriminatorName],
                        [])).ToArray();
                _model.Types.AddRange(variants);
                _model.Types.Add(unknownCase);
                _model.Types.Add(new UnionModel(
                    name,
                    [.. cases.Select(item => item.TypeName), unknownCaseName],
                    caseModels: caseModels,
                    allowUnknownDiscriminator: true,
                    discriminatorProperty: discriminatorName));
                return;
            }

            var fallbackModels = branchVariants.Select(variant => new UnionCaseModel(
                variant.Name,
                variant.Properties
                    .Where(property => property.ConstValue is not null)
                    .ToDictionary(property => property.WireName, property => property.ConstValue!, StringComparer.Ordinal),
                variant.Properties.Select(property => property.WireName).ToArray(),
                variant.Properties.Where(property => property.IsRequired).Select(property => property.WireName).ToArray(),
                [])).Append(new UnionCaseModel("JsonElement", new Dictionary<string, string>(StringComparer.Ordinal), [], [], [])).ToArray();
            _model.Types.AddRange(variants);
            _model.Types.Add(new UnionModel(
                name,
                [.. cases.Select(item => item.TypeName), "JsonElement"],
                caseModels: fallbackModels,
                allowUnknownDiscriminator: true,
                discriminatorProperty: discriminatorName));
            return;
        }

        _model.Types.Add(new ClassModel(name, [], discriminatorName: discriminatorName, discriminatorCases: cases)
        {
            Description = schema.Description
        });
        _model.Types.AddRange(variants);
        var discriminatorEnumName = name + "Discriminator";
        if (_model.Types.All(type => !string.Equals(type.Name, discriminatorEnumName, StringComparison.Ordinal)))
        {
            _model.Types.Add(CreateDiscriminatorEnum(
                discriminatorEnumName,
                cases.Select(item => item.DiscriminatorValue)));
        }
    }

    private static EnumModel CreateDiscriminatorEnum(string name, IEnumerable<string> discriminatorValues)
    {
        var values = new List<string> { "unknown" };
        var seen = new HashSet<string>(values, StringComparer.Ordinal);
        foreach (var value in discriminatorValues)
        {
            if (seen.Add(value)) values.Add(value);
        }

        return new EnumModel(name, values);
    }

    private string GetUniqueGeneratedTypeName(string baseName)
    {
        var candidate = Identifier(baseName);
        var suffix = 2;
        while (_definitions.ContainsKey(candidate) || _model.Types.Any(type => type.Name == candidate))
        {
            candidate = Identifier(baseName + suffix++);
        }
        return candidate;
    }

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
        foreach (var property in properties)
        {
            if (excludedProperties.Contains(property.Key)) continue;

            var required = property.Value.Required;
            var resolved = Resolve(property.Value.Schema);
            var nullable = !required || resolved?.Type?.HasFlag(JsonSchemaType.Null) == true || HasNullCase(resolved);
            var typeName = GetTypeName(ownerName, property.Key, property.Value.Schema, nullable);
            var identifier = Identifier(Pascal(property.Key));
            if (string.Equals(identifier, ownerName, StringComparison.Ordinal)) identifier += "Value";
            results.Add(new PropertyModel(
                property.Key,
                identifier,
                typeName,
                required,
                nullable,
                resolved?.Const,
                description: property.Value.Schema.Description ?? resolved?.Description,
                defaultOnNull: HasDeserializeDefaultOnNull(property.Value.Schema)));
        }
        return results;
    }

    private static bool HasDeserializeDefaultOnNull(IOpenApiSchema schema) =>
        schema.Extensions is { } extensions &&
        extensions.TryGetValue("x-deserialize-default-on-null", out var extension) &&
        extension is JsonNodeExtension node &&
        node.Node.GetValueKind() == System.Text.Json.JsonValueKind.True;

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
            var enumName = Identifier(owner + Pascal(property) + "Enum");
            AddModelOnce(enumName, () => new EnumModel(enumName, enumValues) { Description = concrete.Description });
            return ApplyNullability(enumName, hasNull);
        }

        var openEnum = OpenEnumPrimitiveType(concrete);
        if (openEnum is not null)
        {
            return ApplyNullability(openEnum, hasNull);
        }

        if (IsUnion(concrete))
        {
            var unionName = Identifier(owner + Pascal(property));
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
            var inlineName = Identifier(owner + Pascal(property));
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
        return Identifier(UppercaseFirst(slash >= 0 ? referenceId.Substring(slash + 1) : referenceId));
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

        var enumName = PropertyNamesEnumName(ownerName);
        if (_definitions.ContainsKey(enumName))
        {
            ReportUnsupported(ownerName, $"generated property-name enum '{enumName}' collides with a schema definition");
            return;
        }

        AddModelOnce(enumName, () => new EnumModel(enumName, values) { Description = propertyNames.Description });
    }

    private string AddInlinePropertyNamesEnum(string ownerName, string propertyName, OpenApiSchema schema)
    {
        if (Resolve(schema.PropertyNames) is not { } propertyNames ||
            !TryGetClosedStringEnum(propertyNames, out var values))
        {
            return "string";
        }

        var enumName = Identifier(Pascal(ownerName) + Pascal(propertyName) + "PropertyName");
        if (_definitions.ContainsKey(enumName))
        {
            ReportUnsupported(ownerName, $"generated property-name enum '{enumName}' collides with a schema definition");
            return "string";
        }

        AddModelOnce(enumName, () => new EnumModel(enumName, values) { Description = propertyNames.Description });
        return enumName;
    }

    private static string PropertyNamesEnumName(string ownerName) => Identifier(Pascal(ownerName) + "PropertyName");

    private void ReportUnsupported(string name, string detail)
    {
        if (reportDiagnostic is null || !_reportedUnsupported.Add(name + "\0" + detail)) return;
        reportDiagnostic(Diagnostic.Create(unsupportedSchema, Location.None, name, detail));
    }

    private static string ApplyNullability(string type, bool nullable) =>
        !nullable || type.EndsWith("?", StringComparison.Ordinal) ? type : type + "?";

    private static string UppercaseFirst(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value.Substring(1);

    private static string Pascal(string value) => string.Concat(value.Split(new[] { '_', '-', '.', ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(part => char.ToUpperInvariant(part[0]) + part.Substring(1)));

    private static string Identifier(string value)
    {
        var result = new string(value.Select(character => char.IsLetterOrDigit(character) || character == '_' ? character : '_').ToArray());
        if (result.Length == 0 || !char.IsLetter(result[0]) && result[0] != '_') result = "_" + result;
        return result;
    }

    private sealed class PropertyEntry(IOpenApiSchema schema, bool required)
    {
        public IOpenApiSchema Schema { get; } = schema;
        public bool Required { get; } = required;
    }
}
