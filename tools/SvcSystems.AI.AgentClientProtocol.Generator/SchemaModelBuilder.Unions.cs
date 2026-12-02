using Microsoft.OpenApi;

namespace SvcSystems.AI.AgentClientProtocol.Generator;

internal sealed partial class SchemaModelBuilder
{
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
                    first.Description,
                    first.DefaultOnNull);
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
            model.HasExtensionData,
            model.IsClosed)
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
            var variantName = referencedVariantName ?? NamingPolicy.Identifier(name + NamingPolicy.Pascal(caseDefinition) + NamingPolicy.Pascal(discriminatorValue!));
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
                    NamingPolicy.Identifier(NamingPolicy.Pascal(discriminatorName)),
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

        _model.Types.Add(new ClassModel(
            name,
            [],
            discriminatorName: discriminatorName,
            discriminatorCases: cases,
            isClosed: _options.IsClosedDiscriminator(name))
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

        return new EnumModel(name, NamingPolicy.EnumMembers(values));
    }

    private string GetUniqueGeneratedTypeName(string baseName)
    {
        var candidate = NamingPolicy.DefinitionName(baseName);
        var suffix = 2;
        while (_definitions.ContainsKey(candidate) || _model.Types.Any(type => type.Name == candidate))
        {
            candidate = NamingPolicy.DefinitionName(baseName + suffix++);
        }
        return candidate;
    }

}
