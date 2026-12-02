using System.Collections.Immutable;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using Xunit;

namespace SvcSystems.AI.AgentClientProtocol.Generator.Tests;

public sealed class JsonSchemaSourceGeneratorTests
{
    [Fact]
    public void PascalCasesLowerCamelDefinitionNamesAndReferences()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "binaryTarget": {
                  "type": "object",
                  "properties": { "archive": { "type": "string" } }
                },
                "binaryDistribution": {
                  "type": "object",
                  "additionalProperties": { "$ref": "#/$defs/binaryTarget" }
                },
                "packageDistribution": {
                  "type": "object",
                  "properties": { "package": { "type": "string" } }
                },
                "previewChannelDistribution": {
                  "type": "object",
                  "properties": {
                    "binary": { "$ref": "#/$defs/binaryDistribution" },
                    "npx": { "$ref": "#/$defs/packageDistribution" }
                  }
                },
                "previewChannel": {
                  "type": "object",
                  "properties": { "distribution": { "$ref": "#/$defs/previewChannelDistribution" } }
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/lower-camel-definitions.schema.json");

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        foreach (var typeName in new[]
                 {
                     "BinaryDistribution",
                     "BinaryTarget",
                     "PackageDistribution",
                     "PreviewChannel",
                     "PreviewChannelDistribution",
                 })
        {
            Assert.Contains(result.GeneratedSources, source => ContainsClassDeclaration(source, typeName));
        }

        var distribution = Assert.Single(result.GeneratedSources, source => ContainsClassDeclaration(source, "PreviewChannelDistribution"));
        Assert.Contains("BinaryDistribution? Binary", distribution, StringComparison.Ordinal);
        Assert.Contains("PackageDistribution? Npx", distribution, StringComparison.Ordinal);
        var preview = Assert.Single(result.GeneratedSources, source => ContainsClassDeclaration(source, "PreviewChannel"));
        Assert.Contains("PreviewChannelDistribution? Distribution", preview, StringComparison.Ordinal);
    }

    [Fact]
    public void GeneratesModelsFromAnyJsonSchemaAdditionalFile()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "PromptRequest": {
                  "type": "object",
                  "properties": {
                    "sessionId": { "type": "string" },
                    "message": { "type": "string" },
                    "attempt": { "type": "integer", "format": "int32" }
                  },
                  "required": ["sessionId", "message"]
                },
                "Update": {
                  "oneOf": [
                    {
                      "type": "object",
                      "properties": {
                        "kind": { "type": "string", "const": "text" },
                        "text": { "type": "string" }
                      },
                      "required": ["kind", "text"]
                    },
                    {
                      "type": "object",
                      "properties": {
                        "kind": { "type": "string", "const": "finished" },
                        "reason": { "type": "string" }
                      },
                      "required": ["kind", "reason"]
                    }
                  ],
                  "discriminator": { "propertyName": "kind" }
                },
                "Payload": {
                  "anyOf": [
                    { "type": "string" },
                    { "type": "integer", "format": "int32" }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/any-protocol-version.schema.json");

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Contains(result.GeneratedSources, source => source.Contains("class PromptRequest", StringComparison.Ordinal));
        Assert.Contains(result.GeneratedSources, source => source.Contains("string SessionId", StringComparison.Ordinal));
        Assert.Contains(result.GeneratedSources, source => source.Contains("string Message", StringComparison.Ordinal));
        var update = Assert.Single(result.GeneratedSources, source => ContainsClassDeclaration(source, "Update"));
        Assert.Contains("[JsonPolymorphic(TypeDiscriminatorPropertyName = \"kind\")]", update, StringComparison.Ordinal);
        Assert.Contains("public abstract class Update", update, StringComparison.Ordinal);
        Assert.Contains("[JsonDerivedType(typeof(UpdateVariant0Text), \"text\")]", update, StringComparison.Ordinal);
        Assert.Contains("[JsonDerivedType(typeof(UpdateVariant1Finished), \"finished\")]", update, StringComparison.Ordinal);
        Assert.DoesNotContain("InferClosedTypePolymorphism", update, StringComparison.Ordinal);
        Assert.DoesNotContain(result.GeneratedSources, source => source.Contains("JsonSourceGenerationOptions", StringComparison.Ordinal));
        Assert.Contains(result.GeneratedSources, source => source.Contains("union Payload(string, int)", StringComparison.Ordinal));
    }

    [Fact]
    public void RegistersPolymorphicHierarchyWithSchemaDiscriminatorAttributes()
    {
        const string schema = """
            {
              "$defs": {
                "Message": {
                  "oneOf": [
                    {
                      "type": "object",
                      "properties": {
                        "kind": { "type": "string", "const": "created" },
                        "id": { "type": "string" }
                      },
                      "required": ["kind", "id"]
                    },
                    {
                      "type": "object",
                      "properties": {
                        "kind": { "type": "string", "const": "deleted" },
                        "reason": { "type": "string" }
                      },
                      "required": ["kind", "reason"]
                    }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/closed-tagged-object-union.schema.json", useSystemTextJsonContext: true);

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var message = Assert.Single(result.GeneratedSources, source => ContainsClassDeclaration(source, "Message"));
        Assert.Contains("[JsonPolymorphic(TypeDiscriminatorPropertyName = \"kind\")]", message, StringComparison.Ordinal);
        Assert.Contains("[JsonDerivedType(typeof(MessageVariant0Created), \"created\")]", message, StringComparison.Ordinal);
        Assert.Contains("[JsonDerivedType(typeof(MessageVariant1Deleted), \"deleted\")]", message, StringComparison.Ordinal);
        Assert.DoesNotContain("InferClosedTypePolymorphism", message, StringComparison.Ordinal);
        Assert.Contains("public abstract class Message", message, StringComparison.Ordinal);
        Assert.DoesNotContain(result.GeneratedSources, source => source.Contains("union Message(", StringComparison.Ordinal));
        var jsonContext = Assert.Single(result.GeneratedSources, source => source.Contains("JsonSourceGenerationOptions", StringComparison.Ordinal));
        Assert.DoesNotContain("InferClosedTypePolymorphism", jsonContext, StringComparison.Ordinal);
        Assert.DoesNotContain(result.GeneratedSources, source => source.Contains("JsonContextPolymorphismMetadata", StringComparison.Ordinal));

        var created = Assert.Single(result.GeneratedSources, source => ContainsClassDeclaration(source, "MessageVariant0Created"));
        Assert.Contains("public sealed class MessageVariant0Created : Message", created, StringComparison.Ordinal);
        var deleted = Assert.Single(result.GeneratedSources, source => ContainsClassDeclaration(source, "MessageVariant1Deleted"));
        Assert.Contains("public sealed class MessageVariant1Deleted : Message", deleted, StringComparison.Ordinal);
    }

    [Fact]
    public void EmitsClosedPolymorphicHierarchyOnlyWhenExplicitlyConfigured()
    {
        const string schema = """
            {
              "$defs": {
                "Message": {
                  "oneOf": [
                    {
                      "type": "object",
                      "properties": { "kind": { "type": "string", "const": "created" }, "id": { "type": "string" } },
                      "required": ["kind", "id"]
                    },
                    {
                      "type": "object",
                      "properties": { "kind": { "type": "string", "const": "deleted" }, "reason": { "type": "string" } },
                      "required": ["kind", "reason"]
                    }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(
            schema,
            "closed-tagged-union.schema.json",
            generatorOptionsJson: """{ "generateJsonContext": true, "closedDiscriminators": ["Message"] }""",
            useSystemTextJsonContext: true);

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var message = Assert.Single(result.GeneratedSources, source => ContainsClassDeclaration(source, "Message"));
        Assert.Contains("public closed class Message", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("optional-tag")]
    [InlineData("numeric-tag")]
    public void DoesNotInferPolymorphicHierarchyForOptionalOrNonStringTags(string caseId)
    {
        var schema = caseId switch
        {
            "optional-tag" => """
                {
                  "$defs": {
                    "Message": {
                      "oneOf": [
                        { "type": "object", "properties": { "kind": { "type": "string", "const": "created" } } },
                        { "type": "object", "properties": { "kind": { "type": "string", "const": "deleted" } } }
                      ]
                    }
                  }
                }
                """,
            "numeric-tag" => """
                {
                  "$defs": {
                    "Message": {
                      "oneOf": [
                        {
                          "type": "object",
                          "properties": { "kind": { "type": "integer" }, "count": { "type": "integer" } },
                          "required": ["kind", "count"]
                        },
                        {
                          "type": "object",
                          "properties": { "kind": { "type": "integer" }, "name": { "type": "string" } },
                          "required": ["kind", "name"]
                        }
                      ]
                    }
                  }
                }
                """,
            _ => throw new ArgumentOutOfRangeException(nameof(caseId), caseId, null)
        };

        var result = RunGenerator(schema, "fixtures/invalid-discriminator-candidate.schema.json", useSystemTextJsonContext: true);

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.DoesNotContain(result.GeneratedSources, source => source.Contains("JsonPolymorphic", StringComparison.Ordinal));
        Assert.DoesNotContain(result.GeneratedSources, source => source.Contains("JsonDerivedType", StringComparison.Ordinal));
        Assert.Contains(result.GeneratedSources, source => source.Contains("union Message(", StringComparison.Ordinal));
    }

    [Fact]
    public void KeepsJsonElementForUnconstrainedUnionAlternatives()
    {
        const string schema = """
            {
              "$defs": {
                "Payload": {
                  "anyOf": [
                    {
                      "type": "object",
                      "properties": { "kind": { "type": "string", "const": "known" } },
                      "required": ["kind"]
                    },
                    {}
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/raw-union-fallback.schema.json");

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var union = Assert.Single(result.GeneratedSources, source => source.Contains("union Payload(", StringComparison.Ordinal));
        Assert.Contains("JsonElement", union, StringComparison.Ordinal);
        Assert.DoesNotContain(result.GeneratedSources, source => source.Contains("JsonPolymorphic", StringComparison.Ordinal));
        var classifierDefinition = GetUnionClassifierDefinition(result.GeneratedSources, "Payload").Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("            null,\n            typeof(JsonElement),", classifierDefinition, StringComparison.Ordinal);
    }

    [Fact]
    public void GeneratesValueAwareClassifiersForOverlappingNumericCases()
    {
        const string schema = """
            {
              "$defs": {
                "Int32OrInt64": {
                  "anyOf": [
                    { "type": "integer", "format": "int64" },
                    { "type": "integer", "format": "int32" }
                  ]
                },
                "Int32OrDouble": {
                  "anyOf": [
                    { "type": "number", "format": "double" },
                    { "type": "integer", "format": "int32" }
                  ]
                },
                "UInt32OrUInt64": {
                  "anyOf": [
                    { "type": "integer", "format": "uint64" },
                    { "type": "integer", "format": "uint32" }
                  ]
                },
                "FloatOrDouble": {
                  "anyOf": [
                    { "type": "number", "format": "float" },
                    { "type": "number", "format": "double" }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/numeric-unions.schema.json");

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var classifierFactory = GetSharedClassifierFactory(result.GeneratedSources);
        Assert.Contains("TryGetInt32(out _)", classifierFactory, StringComparison.Ordinal);
        Assert.Contains("TryGetInt64(out _)", classifierFactory, StringComparison.Ordinal);
        Assert.Contains("TryGetUInt32(out _)", classifierFactory, StringComparison.Ordinal);
        Assert.Contains("TryGetUInt64(out _)", classifierFactory, StringComparison.Ordinal);
        Assert.Contains("TryGetSingle(out _)", classifierFactory, StringComparison.Ordinal);
        Assert.Contains("TryGetDouble(out _)", classifierFactory, StringComparison.Ordinal);

        var int32OrInt64 = GetUnionClassifierDefinition(result.GeneratedSources, "Int32OrInt64");
        Assert.Contains("new Type[] { typeof(int), typeof(long) }", int32OrInt64, StringComparison.Ordinal);

        var int32OrDouble = GetUnionClassifierDefinition(result.GeneratedSources, "Int32OrDouble");
        Assert.Contains("new Type[] { typeof(int) }", int32OrDouble, StringComparison.Ordinal);
        Assert.Contains("new Type[] { typeof(double) }", int32OrDouble, StringComparison.Ordinal);

        var uint32OrUInt64 = GetUnionClassifierDefinition(result.GeneratedSources, "UInt32OrUInt64");
        Assert.Contains("new Type[] { typeof(uint), typeof(ulong) }", uint32OrUInt64, StringComparison.Ordinal);

        var floatOrDouble = GetUnionClassifierDefinition(result.GeneratedSources, "FloatOrDouble");
        Assert.Contains("new Type[] { typeof(double), typeof(float) }", floatOrDouble, StringComparison.Ordinal);
    }

    [Fact]
    public void UsesStructuralClassifierForObjectCasesWithDifferentRequiredProperties()
    {
        const string schema = """
            {
              "$defs": {
                "RequiredShapeUnion": {
                  "anyOf": [
                    {
                      "type": "object",
                      "properties": {
                        "first": { "type": "string" },
                        "second": { "type": "string" }
                      },
                      "required": ["first"]
                    },
                    {
                      "type": "object",
                      "properties": {
                        "first": { "type": "string" },
                        "second": { "type": "string" }
                      },
                      "required": ["second"]
                    }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/required-shape-union.schema.json", useSystemTextJsonContext: true);

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var union = Assert.Single(result.GeneratedSources, source =>
            source.Contains("union RequiredShapeUnion(", StringComparison.Ordinal));
        Assert.Contains(
            "[JsonUnion(TypeClassifier = typeof(JsonUnionTypeStructuralClassifier))]",
            union,
            StringComparison.Ordinal);
    }

    [Fact]
    public void UsesStructuralClassifierForObjectCasesWithDistinctRequiredProperties()
    {
        const string schema = """
            {
              "$defs": {
                "ResourceUnion": {
                  "oneOf": [
                    {
                      "type": "object",
                      "properties": {
                        "uri": { "type": "string" },
                        "text": { "type": "string" }
                      },
                      "required": ["uri", "text"]
                    },
                    {
                      "type": "object",
                      "properties": {
                        "uri": { "type": "string" },
                        "blob": { "type": "string" }
                      },
                      "required": ["uri", "blob"]
                    }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/resource-union.schema.json", useSystemTextJsonContext: true);

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var union = Assert.Single(result.GeneratedSources, source =>
            source.Contains("union ResourceUnion(", StringComparison.Ordinal));
        Assert.Contains(
            "[JsonUnion(TypeClassifier = typeof(JsonUnionTypeStructuralClassifier))]",
            union,
            StringComparison.Ordinal);
    }

    [Fact]
    public void KeepsCustomClassifierWhenAnObjectCaseIsShadowedByAnother()
    {
        const string schema = """
            {
              "$defs": {
                "ShadowedUnion": {
                  "oneOf": [
                    {
                      "type": "object",
                      "properties": { "id": { "type": "string" } },
                      "required": ["id"]
                    },
                    {
                      "type": "object",
                      "properties": {
                        "id": { "type": "string" },
                        "extra": { "type": "string" }
                      },
                      "required": ["id"]
                    }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/shadowed-union.schema.json", useSystemTextJsonContext: true);

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var union = Assert.Single(result.GeneratedSources, source =>
            source.Contains("union ShadowedUnion(", StringComparison.Ordinal));
        Assert.Contains("[JsonUnion]", union, StringComparison.Ordinal);
        Assert.DoesNotContain(union, "JsonUnionTypeStructuralClassifier", StringComparison.Ordinal);

        var classifierDefinition = GetUnionClassifierDefinition(result.GeneratedSources, "ShadowedUnion");
        Assert.DoesNotContain("typeof(JsonElement)", classifierDefinition, StringComparison.Ordinal);
        Assert.Contains("\"extra\"", classifierDefinition, StringComparison.Ordinal);
        Assert.Contains("new string[] { \"id\" }, new string[] {  }", classifierDefinition, StringComparison.Ordinal);
    }

    [Fact]
    public void GeneratesInitAccessorsForCollectionsDefaultedWhenNull()
    {
        const string schema = """
            {
              "$defs": {
                "CommandRequest": {
                  "type": "object",
                  "properties": {
                    "args": {
                      "type": "array",
                      "items": { "type": "string" },
                      "x-deserialize-default-on-null": true
                    }
                  }
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/null-default-collection.schema.json");

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var commandRequest = Assert.Single(result.GeneratedSources, source =>
            source.Contains("class CommandRequest", StringComparison.Ordinal));
        Assert.Contains("init => field = value is null ? new List<string>() : value", commandRequest, StringComparison.Ordinal);
        Assert.DoesNotContain("DefaultOnNullConverter", commandRequest, StringComparison.Ordinal);
    }

    [Fact]
    public void ReusesUniqueAllOfVariantsAndPreservesBranchProperties()
    {
        const string schema = """
            {
              "$defs": {
                "TextContent": {
                  "type": "object",
                  "properties": { "text": { "type": "string" } },
                  "required": ["text"]
                },
                "ImageContent": {
                  "type": "object",
                  "properties": { "url": { "type": "string" } },
                  "required": ["url"]
                },
                "ContentBlock": {
                  "oneOf": [
                    {
                      "title": "Text",
                      "allOf": [{ "$ref": "#/$defs/TextContent" }],
                      "properties": {
                        "kind": { "type": "string", "const": "text" },
                        "bold": { "type": "boolean" }
                      },
                      "required": ["kind", "bold"]
                    },
                    {
                      "title": "Image",
                      "allOf": [{ "$ref": "#/$defs/ImageContent" }],
                      "properties": { "kind": { "type": "string", "const": "image" } },
                      "required": ["kind"]
                    }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/allof-reuse.schema.json", useSystemTextJsonContext: true);

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var textContent = Assert.Single(result.GeneratedSources, source =>
            source.Contains("class TextContent", StringComparison.Ordinal));
        Assert.Contains("public sealed class TextContent : ContentBlock", textContent, StringComparison.Ordinal);
        Assert.Contains("public required bool Bold { get; init; }", textContent, StringComparison.Ordinal);
        var contentBlock = Assert.Single(result.GeneratedSources, source =>
            source.Contains("JsonPolymorphic(TypeDiscriminatorPropertyName = \"kind\")", StringComparison.Ordinal) &&
            source.Contains("class ContentBlock", StringComparison.Ordinal));
        Assert.Contains("public abstract class ContentBlock", contentBlock, StringComparison.Ordinal);
        Assert.Contains("[JsonDerivedType(typeof(TextContent), \"text\")]", contentBlock, StringComparison.Ordinal);
        Assert.Contains("[JsonDerivedType(typeof(ImageContent), \"image\")]", contentBlock, StringComparison.Ordinal);
    }

    [Fact]
    public void DoesNotReuseAnAllOfTargetSharedByMultipleTaggedUnions()
    {
        const string schema = """
            {
              "$defs": {
                "Shared": {
                  "type": "object",
                  "properties": { "value": { "type": "string" } },
                  "required": ["value"]
                },
                "LeftOnly": { "type": "object", "properties": { "left": { "type": "string" } } },
                "RightOnly": { "type": "object", "properties": { "right": { "type": "string" } } },
                "First": {
                  "oneOf": [
                    {
                      "title": "Shared",
                      "allOf": [{ "$ref": "#/$defs/Shared" }],
                      "properties": { "kind": { "type": "string", "const": "shared" } },
                      "required": ["kind"]
                    },
                    {
                      "title": "Left",
                      "allOf": [{ "$ref": "#/$defs/LeftOnly" }],
                      "properties": { "kind": { "type": "string", "const": "left" } },
                      "required": ["kind"]
                    }
                  ]
                },
                "Second": {
                  "oneOf": [
                    {
                      "title": "Shared",
                      "allOf": [{ "$ref": "#/$defs/Shared" }],
                      "properties": { "kind": { "type": "string", "const": "shared" } },
                      "required": ["kind"]
                    },
                    {
                      "title": "Right",
                      "allOf": [{ "$ref": "#/$defs/RightOnly" }],
                      "properties": { "kind": { "type": "string", "const": "right" } },
                      "required": ["kind"]
                    }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/shared-allof-variant.schema.json", useSystemTextJsonContext: true);

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var shared = Assert.Single(result.GeneratedSources, source =>
            source.Contains("class Shared", StringComparison.Ordinal));
        Assert.DoesNotContain("class Shared : First", shared, StringComparison.Ordinal);
        Assert.DoesNotContain("class Shared : Second", shared, StringComparison.Ordinal);
        var first = Assert.Single(result.GeneratedSources, source =>
            source.Contains("JsonPolymorphic(TypeDiscriminatorPropertyName = \"kind\")", StringComparison.Ordinal) &&
            source.Contains("class First", StringComparison.Ordinal));
        var second = Assert.Single(result.GeneratedSources, source =>
            source.Contains("JsonPolymorphic(TypeDiscriminatorPropertyName = \"kind\")", StringComparison.Ordinal) &&
            source.Contains("class Second", StringComparison.Ordinal));
        Assert.Contains("[JsonDerivedType(typeof(", first, StringComparison.Ordinal);
        Assert.Contains("\"shared\"", first, StringComparison.Ordinal);
        Assert.DoesNotContain("JsonDerivedType(typeof(Shared)", first, StringComparison.Ordinal);
        Assert.Contains("[JsonDerivedType(typeof(", second, StringComparison.Ordinal);
        Assert.Contains("\"shared\"", second, StringComparison.Ordinal);
        Assert.DoesNotContain("JsonDerivedType(typeof(Shared)", second, StringComparison.Ordinal);
    }

    [Fact]
    public void CarriesEnclosingUnionPropertiesAndBranchDiscriminatorsOntoCaseModels()
    {
        // Mirrors the ACP shape where the request/response object keeps required fields and the
        // discriminator beside an untagged variant union.
        const string schema = """
            {
              "$defs": {
                "AcceptBody": {
                  "type": "object",
                  "properties": { "content": { "type": "string" } }
                },
                "Response": {
                  "type": "object",
                  "properties": { "sessionId": { "type": "string" } },
                  "required": ["sessionId"],
                  "anyOf": [
                    {
                      "allOf": [{ "$ref": "#/$defs/AcceptBody" }],
                      "properties": { "action": { "type": "string", "const": "accept" } },
                      "required": ["action"]
                    },
                    {
                      "properties": {
                        "action": { "type": "string" },
                        "reason": { "type": "string" }
                      },
                      "required": ["action", "reason"]
                    }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/enclosing-union.schema.json");

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var accept = Assert.Single(result.GeneratedSources, source =>
            source.Contains("class AcceptBody", StringComparison.Ordinal));
        Assert.Contains("public string Action { get; } = \"accept\";", accept, StringComparison.Ordinal);
        Assert.Contains("public required string SessionId { get; init; }", accept, StringComparison.Ordinal);
        var decline = Assert.Single(result.GeneratedSources, source =>
            source.Contains("class ResponseCase1", StringComparison.Ordinal));
        Assert.Contains("public required string Action { get; init; }", decline, StringComparison.Ordinal);
        Assert.Contains("public required string SessionId { get; init; }", decline, StringComparison.Ordinal);
    }

    [Fact]
    public void LeavesCaseModelsSharedByMultipleUnionsUntouchedWhenCarryingEnclosingProperties()
    {
        const string schema = """
            {
              "$defs": {
                "SharedBody": {
                  "type": "object",
                  "properties": { "value": { "type": "string" } },
                  "required": ["value"]
                },
                "Left": {
                  "type": "object",
                  "properties": { "enclosingMarker": { "type": "string" } },
                  "anyOf": [
                    { "allOf": [{ "$ref": "#/$defs/SharedBody" }] },
                    { "properties": { "left": { "type": "string" } } }
                  ]
                },
                "Right": {
                  "type": "object",
                  "properties": { "enclosingMarker": { "type": "string" } },
                  "anyOf": [
                    { "allOf": [{ "$ref": "#/$defs/SharedBody" }] },
                    { "properties": { "right": { "type": "string" } } }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/shared-enclosing-union.schema.json");

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var shared = Assert.Single(result.GeneratedSources, source =>
            source.Contains("class SharedBody", StringComparison.Ordinal));
        Assert.Contains("public required string Value { get; init; }", shared, StringComparison.Ordinal);
        Assert.DoesNotContain("EnclosingMarker", shared, StringComparison.Ordinal);
    }

    [Fact]
    public void MergesPropertyBagUnionsIntoOneClassAndInheritsEnclosingProperties()
    {
        // Mirrors the ACP elicitation shape: a union whose branches reuse scope/body definitions describes
        // one flat object, so it becomes a single class the enclosing request can inherit its own members into.
        const string schema = """
            {
              "$defs": {
                "SessionScope": {
                  "type": "object",
                  "properties": {
                    "sessionId": { "type": "string" },
                    "toolCallId": { "type": "string" }
                  },
                  "required": ["sessionId"]
                },
                "RequestScope": {
                  "type": "object",
                  "properties": { "requestId": { "type": "string" } },
                  "required": ["requestId"]
                },
                "FormMode": {
                  "type": "object",
                  "properties": { "requestedSchema": { "type": "string" } },
                  "required": ["requestedSchema"],
                  "anyOf": [
                    { "allOf": [{ "$ref": "#/$defs/SessionScope" }] },
                    { "allOf": [{ "$ref": "#/$defs/RequestScope" }] }
                  ]
                },
                "CreateRequest": {
                  "type": "object",
                  "properties": { "message": { "type": "string" } },
                  "required": ["message"],
                  "anyOf": [
                    {
                      "type": "object",
                      "properties": { "mode": { "type": "string", "const": "form" } },
                      "required": ["mode"],
                      "allOf": [{ "$ref": "#/$defs/FormMode" }]
                    },
                    {
                      "type": "object",
                      "properties": { "mode": { "type": "string" } },
                      "required": ["mode"],
                      "anyOf": [
                        { "allOf": [{ "$ref": "#/$defs/SessionScope" }] },
                        { "allOf": [{ "$ref": "#/$defs/RequestScope" }] }
                      ]
                    }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/property-bag-union.schema.json");

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var formMode = Assert.Single(result.GeneratedSources, source =>
            ContainsClassDeclaration(source, "FormMode"));
        Assert.DoesNotContain("union FormMode", formMode, StringComparison.Ordinal);
        Assert.Contains("public required string RequestedSchema { get; init; }", formMode, StringComparison.Ordinal);
        Assert.Contains("public string? SessionId { get; init; }", formMode, StringComparison.Ordinal);
        Assert.Contains("public string? ToolCallId { get; init; }", formMode, StringComparison.Ordinal);
        Assert.Contains("public string? RequestId { get; init; }", formMode, StringComparison.Ordinal);
        // The enclosing request keeps its own required member and the branch discriminator on the case model.
        Assert.Contains("public string Mode { get; } = \"form\";", formMode, StringComparison.Ordinal);
        Assert.Contains("public required string Message { get; init; }", formMode, StringComparison.Ordinal);

        var nested = Assert.Single(result.GeneratedSources, source =>
            ContainsClassDeclaration(source, "CreateRequestCase1"));
        Assert.DoesNotContain("union CreateRequestCase1", nested, StringComparison.Ordinal);
        Assert.Contains("public required string Mode { get; init; }", nested, StringComparison.Ordinal);
        Assert.Contains("public required string Message { get; init; }", nested, StringComparison.Ordinal);
        Assert.Contains("public string? SessionId { get; init; }", nested, StringComparison.Ordinal);
        Assert.Contains("public string? RequestId { get; init; }", nested, StringComparison.Ordinal);

        // The enclosing union still needs its classifier: only one branch carries a mode constant.
        Assert.Contains(result.GeneratedSources, source =>
            source.Contains("public union CreateRequest(FormMode, CreateRequestCase1);", StringComparison.Ordinal));
    }

    [Fact]
    public void LeavesUnionsAsUnionsWhenBranchesAreNotReusedBodiesOrDisagreeOnAType()
    {
        const string schema = """
            {
              "$defs": {
                "TextBody": {
                  "type": "object",
                  "properties": { "text": { "type": "string" } }
                },
                "BlobBody": {
                  "type": "object",
                  "properties": { "blob": { "type": "string" } }
                },
                "InlineChoice": {
                  "type": "object",
                  "properties": { "marker": { "type": "string" } },
                  "anyOf": [
                    { "properties": { "result": { "type": "string" } } },
                    { "properties": { "error": { "type": "string" } } }
                  ]
                },
                "DirectReference": {
                  "type": "object",
                  "properties": { "marker": { "type": "string" } },
                  "anyOf": [
                    { "$ref": "#/$defs/TextBody" },
                    { "$ref": "#/$defs/BlobBody" }
                  ]
                },
                "ConflictingTypes": {
                  "type": "object",
                  "properties": { "marker": { "type": "string" } },
                  "anyOf": [
                    {
                      "allOf": [{ "$ref": "#/$defs/TextBody" }],
                      "properties": { "extra": { "type": "string" } }
                    },
                    {
                      "allOf": [{ "$ref": "#/$defs/BlobBody" }],
                      "properties": { "extra": { "type": "integer" } }
                    }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "fixtures/distinct-union-shapes.schema.json");

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        foreach (var name in new[] { "InlineChoice", "DirectReference", "ConflictingTypes" })
        {
            Assert.Contains(result.GeneratedSources, source =>
                source.Contains("union " + name + "(", StringComparison.Ordinal));
            Assert.DoesNotContain(result.GeneratedSources, source =>
                ContainsClassDeclaration(source, name));
        }
    }

    [Fact]
    public void EmitsSerializerContextInPreCompilationWhenOptedIn()
    {
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [new SchemaGenerator().AsSourceGenerator()],
            additionalTexts: [
                new TestAdditionalText("protocol.schema.json", MinimalSchema),
                new TestAdditionalText("protocol.generator.json", "{ \"generateJsonContext\": true }")],
            parseOptions: new CSharpParseOptions(LanguageVersion.Preview));

        driver = driver.RunGenerators(CreateCompilation(), TestContext.Current.CancellationToken);
        var sources = driver.GetRunResult().Results
            .SelectMany(result => result.GeneratedSources)
            .Select(result => result.SourceText.ToString())
            .ToArray();

        Assert.Contains(sources, source => source.Contains("internal partial class JsonContext : JsonSerializerContext", StringComparison.Ordinal));
        Assert.Contains(sources, source => source.Contains("JsonSerializable(typeof(global::SvcSystems.AI.AgentClientProtocol.Generated.Thing))", StringComparison.Ordinal));
    }

    [Fact]
    public void UsesMetadataMethodNamesWhenGeneratingTheMethodsClass()
    {
        var schemaPath = "methods.schema.json";
        var driver = CreateDriver([
            new TestAdditionalText(schemaPath, MinimalSchema),
            new TestAdditionalText("methods.meta.json", """
                {
                  "agentMethods": { "agent_start": "agent/start" },
                  "clientMethods": { "client_notify": "client/notify" }
                }
                """)]);

        driver = driver.RunGeneratorsAndUpdateCompilation(CreateCompilation(), out _, out var diagnostics, TestContext.Current.CancellationToken);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var methods = Assert.Single(driver.GetRunResult().Results
            .SelectMany(result => result.GeneratedSources)
            .Select(source => source.SourceText.ToString()),
            source => source.Contains("internal static class Methods", StringComparison.Ordinal));
        Assert.Contains("AgentStart = \"agent/start\"", methods, StringComparison.Ordinal);
        Assert.Contains("ClientNotify = \"client/notify\"", methods, StringComparison.Ordinal);
        Assert.DoesNotContain("AgentStart = \"agent_start\"", methods, StringComparison.Ordinal);
    }

    [Fact]
    public void AppliesConfiguredSchemaTransformsAndSkipsTheSourceSchema()
    {
        const string targetSchema = """
            {
              "$schema": "https://json-schema.org/draft-07/schema#",
              "type": "object",
              "properties": {
                "item": { "$ref": "source.schema.json" }
              }
            }
            """;
        const string sourceSchema = """
            {
              "$schema": "https://json-schema.org/draft-07/schema#",
              "definitions": {
                "Entry": { "type": "object", "properties": { "id": { "type": "string" } } }
              },
              "type": "object",
              "properties": { "entry": { "$ref": "#/definitions/Entry" } }
            }
            """;
        const string options = """
            {
              "schemaTransforms": [
                {
                  "source": "source.schema.json",
                  "target": "target.schema.json",
                  "sourceRootDefinition": "MergedSource",
                  "targetRootDefinition": "MergedTarget",
                  "rewriteDefinitionRefs": { "#/definitions/": "#/$defs/" },
                  "rewriteRefs": { "source.schema.json": "#/$defs/MergedSource" }
                }
              ]
            }
            """;

        var result = RunGeneratorWithAdditionalTexts([
            new TestAdditionalText("source.schema.json", sourceSchema),
            new TestAdditionalText("target.schema.json", targetSchema),
            new TestAdditionalText("target.generator.json", options)]);

        Assert.Empty(result.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
    }

    [Fact]
    public void WarnsAboutUnsupportedSchemaExtensions()
    {
        const string schema = """
            {
              "$defs": {
                "Request": {
                  "type": "object",
                  "properties": {
                    "value": { "type": "string", "x-deserialize-default-on-error": true }
                  }
                }
              }
            }
            """;

        var result = RunGeneratorWithAdditionalTexts([new TestAdditionalText("unsupported-extension.schema.json", schema)]);

        var diagnostic = Assert.Single(result.Where(diagnostic => diagnostic.Id == "ACPGEN009"));
        Assert.Equal(DiagnosticSeverity.Info, diagnostic.Severity);
        Assert.Contains("x-deserialize-default-on-error", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void RoutesSafeModelGraphsThroughGeneratedSerializerContext()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "Thing": { "type": "object", "properties": { "name": { "type": "string" } } },
                "Choice": { "anyOf": [{ "type": "string" }, { "type": "integer", "format": "int32" }] },
                "Container": { "type": "object", "properties": { "choice": { "$ref": "#/$defs/Choice" } } }
              }
            }
            """;

        var driver = CreateDriver([new TestAdditionalText("stj-routing.schema.json", schema)], useSystemTextJsonContext: true);
        var result = driver.RunGenerators(CreateCompilation(), TestContext.Current.CancellationToken);
        var generatedSources = result.GetRunResult().Results.SelectMany(generator => generator.GeneratedSources).Select(source => source.SourceText.ToString()).ToArray();
        var jsonContext = Assert.Single(generatedSources, source => source.Contains("JsonSourceGenerationOptions", StringComparison.Ordinal));

        Assert.Contains("JsonSerializable(typeof(global::SvcSystems.AI.AgentClientProtocol.Generated.Thing))", jsonContext, StringComparison.Ordinal);
        Assert.Contains("JsonSerializable(typeof(global::SvcSystems.AI.AgentClientProtocol.Generated.Container))", jsonContext, StringComparison.Ordinal);
        Assert.Contains("JsonSerializable(typeof(global::SvcSystems.AI.AgentClientProtocol.Generated.Choice))", jsonContext, StringComparison.Ordinal);
        Assert.DoesNotContain(generatedSources, source => source.Contains("GeneratedJson", StringComparison.Ordinal));
    }

    [Fact]
    public void GeneratesMultiplePairedSchemasIntoSeparateNamespaces()
    {
        var compilation = CreateCompilation();
        var driver = CreateDriver([
            new TestAdditionalText("one.schema.json", MinimalSchema),
            new TestAdditionalText("one.generator.json", "{ \"namespace\": \"Tests.One\" }"),
            new TestAdditionalText("two.schema.json", MinimalSchema),
            new TestAdditionalText("two.generator.json", "{ \"namespace\": \"Tests.Two\" }")]);

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out _, out var diagnostics, TestContext.Current.CancellationToken);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var sources = driver.GetRunResult().Results.SelectMany(result => result.GeneratedSources).Select(source => source.SourceText.ToString()).ToArray();
        Assert.Contains(sources, source => source.Contains("namespace Tests.One;", StringComparison.Ordinal));
        Assert.Contains(sources, source => source.Contains("namespace Tests.Two;", StringComparison.Ordinal));
    }

    [Fact]
    public void RoutesSideTaggedModelsToClientAndAgentNamespacesAndLeavesSharedModelsInModelsNamespace()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "SharedModel": { "type": "object", "properties": { "id": { "type": "string" } } },
                "ClientModel": { "type": "object", "properties": { "path": { "type": "string" } }, "x-side": "client" },
                "AgentModel": { "type": "object", "properties": { "prompt": { "type": "string" } }, "x-side": "agent" }
              }
            }
            """;
        const string options = """
            {
              "namespace": "Tests.Models",
              "clientNamespace": "Tests.Client.Models",
              "agentNamespace": "Tests.Agent.Models"
            }
            """;

        var result = RunGenerator(schema, "roles.schema.json", generatorOptionsJson: options);

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Contains(result.GeneratedSources, source => source.Contains("namespace Tests.Models;", StringComparison.Ordinal) &&
            source.Contains("class SharedModel", StringComparison.Ordinal));
        Assert.Contains(result.GeneratedSources, source => source.Contains("namespace Tests.Client.Models;", StringComparison.Ordinal) &&
            source.Contains("class ClientModel", StringComparison.Ordinal));
        Assert.Contains(result.GeneratedSources, source => source.Contains("namespace Tests.Agent.Models;", StringComparison.Ordinal) &&
            source.Contains("class AgentModel", StringComparison.Ordinal));
    }

    [Fact]
    public void PrefixesGeneratedHintNamesWithSchemaNameWithoutChangingTypeNames()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "RegistryAgent": {
                  "type": "object",
                  "properties": { "id": { "type": "string" } }
                }
              }
            }
            """;
        var driver = CreateDriver([
            new TestAdditionalText("repo/schema/registry/v1/registry.schema.json", schema),
            new TestAdditionalText("repo/schema/registry/v1/registry.generator.json", "{ \"namespace\": \"Tests.Registry\" }")]);

        driver = driver.RunGeneratorsAndUpdateCompilation(
            CreateCompilation(), out _, out var diagnostics, TestContext.Current.CancellationToken);

        Assert.Empty(diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var generatedSources = driver.GetRunResult().Results
            .SelectMany(result => result.GeneratedSources)
            .ToArray();
        var model = Assert.Single(generatedSources, source => source.HintName == "registry.RegistryAgent.g.cs");
        Assert.Contains("partial class RegistryAgent", model.SourceText.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("partial class registry.RegistryAgent", model.SourceText.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsInvalidSchemaAsGeneratorDiagnostic()
    {
        var driver = CreateDriver([new TestAdditionalText("broken.schema.json", "{ this is not json")]);
        driver.RunGeneratorsAndUpdateCompilation(CreateCompilation(), out _, out var diagnostics, TestContext.Current.CancellationToken);

        Assert.Contains(diagnostics, diagnostic => diagnostic.Id == "ACPGEN002");
    }

    [Fact]
    public void ReportsMissingSchemaWhenNoSchemaInputIsProvided()
    {
        var diagnostics = RunGeneratorWithAdditionalTexts([]);

        var diagnostic = Assert.Single(diagnostics.Where(item => item.Id == "ACPGEN001"));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public void ReportsGeneratorOptionsWithoutMatchingSchema()
    {
        var diagnostics = RunGeneratorWithAdditionalTexts([
            new TestAdditionalText("paired.schema.json", MinimalSchema),
            new TestAdditionalText("orphan.generator.json", "{ \"generateJsonContext\": true }")]);

        var diagnostic = Assert.Single(diagnostics.Where(item => item.Id == "ACPGEN004"));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public void ReportsMultipleGeneratorOptionsMatchingSchema()
    {
        // The pair keys only differ by case, so both options match the schema and the ambiguity is reported.
        var diagnostics = RunGeneratorWithAdditionalTexts([
            new TestAdditionalText("dup.schema.json", MinimalSchema),
            new TestAdditionalText("dup.generator.json", "{ \"generateJsonContext\": true }"),
            new TestAdditionalText("DUP.generator.json", "{ \"generateJsonContext\": true }")]);

        var diagnostic = Assert.Single(diagnostics.Where(item => item.Id == "ACPGEN005"));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.DoesNotContain(diagnostics, item => item.Id == "ACPGEN004");
    }

    [Fact]
    public void ReportsInvalidGeneratorOptions()
    {
        var diagnostics = RunGeneratorWithAdditionalTexts([
            new TestAdditionalText("bad-options.schema.json", MinimalSchema),
            new TestAdditionalText("bad-options.generator.json", "{ not json")]);

        var diagnostic = Assert.Single(diagnostics.Where(item => item.Id == "ACPGEN006"));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public void ReportsMultipleProtocolMetadataFilesMatchingSchema()
    {
        // The pair keys only differ by case, so both metadata files match the schema and the ambiguity is reported.
        var diagnostics = RunGeneratorWithAdditionalTexts([
            new TestAdditionalText("dup-meta.schema.json", MinimalSchema),
            new TestAdditionalText("dup-meta.meta.json", "{}"),
            new TestAdditionalText("DUP-META.meta.json", "{}")]);

        var diagnostic = Assert.Single(diagnostics.Where(item => item.Id == "ACPGEN007"));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public void ReportsInvalidProtocolMetadata()
    {
        var diagnostics = RunGeneratorWithAdditionalTexts([
            new TestAdditionalText("bad-meta.schema.json", MinimalSchema),
            new TestAdditionalText("bad-meta.meta.json", "{ not json")]);

        var diagnostic = Assert.Single(diagnostics.Where(item => item.Id == "ACPGEN008"));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public void ReportsUnresolvedSchemaReferencesAsErrors()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "Request": {
                  "type": "object",
                  "properties": {
                    "payload": { "$ref": "#/$defs/MissingPayload" }
                  }
                }
              }
            }
            """;

        var result = RunGenerator(schema, "unresolved-reference.schema.json");

        var diagnostic = Assert.Single(result.Diagnostics.Where(item => item.Id == "ACPGEN003"));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("unresolved schema reference", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsUnsupportedObjectShapesAsErrors()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "Request": {
                  "type": "object",
                  "patternProperties": {
                    "^item": { "type": "integer" }
                  }
                }
              }
            }
            """;

        var result = RunGenerator(schema, "unsupported-object-shape.schema.json");

        var diagnostic = Assert.Single(result.Diagnostics.Where(item => item.Id == "ACPGEN003"));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("patternProperties", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsTaggedUnionBranchesWithoutDiscriminatorValues()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "Notification": {
                  "discriminator": { "propertyName": "kind" },
                  "oneOf": [
                    {
                      "title": "Tagged",
                      "type": "object",
                      "properties": {
                        "kind": { "const": "tagged" },
                        "text": { "type": "string" }
                      },
                      "required": ["kind", "text"]
                    },
                    {
                      "title": "Untagged",
                      "type": "object",
                      "properties": {
                        "value": { "type": "string" }
                      },
                      "required": ["value"]
                    }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "untagged-union-branch.schema.json");

        var diagnostic = Assert.Single(result.Diagnostics.Where(item => item.Id == "ACPGEN003"));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("Untagged", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("has no 'kind' discriminator value", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsAndSkipsTaggedUnionBranchesWithRepeatedDiscriminatorValues()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "Notification": {
                  "discriminator": { "propertyName": "kind" },
                  "oneOf": [
                    {
                      "title": "First",
                      "type": "object",
                      "properties": {
                        "kind": { "const": "shared" },
                        "first": { "type": "string" }
                      },
                      "required": ["kind", "first"]
                    },
                    {
                      "title": "Second",
                      "type": "object",
                      "properties": {
                        "kind": { "const": "shared" },
                        "second": { "type": "string" }
                      },
                      "required": ["kind", "second"]
                    }
                  ]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "repeated-discriminator-value.schema.json");

        var diagnostic = Assert.Single(result.Diagnostics.Where(item => item.Id == "ACPGEN003"));
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("Second", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("repeats the 'shared' discriminator value", diagnostic.GetMessage(), StringComparison.Ordinal);
        var notification = Assert.Single(result.GeneratedSources, source =>
            ContainsClassDeclaration(source, "Notification"));
        Assert.Contains("[JsonDerivedType(typeof(NotificationFirstShared), \"shared\")]", notification, StringComparison.Ordinal);
        Assert.DoesNotContain("NotificationSecondShared", string.Join('\n', result.GeneratedSources), StringComparison.Ordinal);
    }

    [Fact]
    public void IntentionallyUnconstrainedReferencesRemainJsonElements()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "Raw-Payload": {},
                "Request": {
                  "type": "object",
                  "properties": {
                    "payload": { "$ref": "#/$defs/Raw-Payload" }
                  }
                }
              }
            }
            """;

        var result = RunGenerator(schema, "open-payload.schema.json");

        Assert.DoesNotContain(result.Diagnostics, diagnostic => diagnostic.Id == "ACPGEN003");
        Assert.Contains(result.GeneratedSources, source =>
            source.Contains("class Request", StringComparison.Ordinal) &&
            source.Contains("JsonElement? Payload", StringComparison.Ordinal));
    }

    [Fact]
    public void NullableArraysGenerateNullableCollectionsNotUnionTypes()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "Tags": { "type": ["array", "null"], "items": { "type": "string" } },
                "Request": {
                  "type": "object",
                  "properties": {
                    "inline": { "type": ["array", "null"], "items": { "type": "string" } },
                    "referenced": { "$ref": "#/$defs/Tags" }
                  }
                }
              }
            }
            """;

        var result = RunGenerator(schema, "nullable-arrays.schema.json");

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Contains(result.GeneratedSources, source =>
            source.Contains("List<string>? Inline", StringComparison.Ordinal) &&
            source.Contains("List<string>? Referenced", StringComparison.Ordinal));
        Assert.DoesNotContain(result.GeneratedSources, source => source.Contains("union RequestInline", StringComparison.Ordinal));
    }

    [Fact]
    public void ClosedStringEnumArraysGenerateClrEnumsAndWireValueMappings()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "TaskState": {
                  "type": "string",
                  "enum": ["in-progress", "awaiting_input", "done", ""]
                },
                "Task": {
                  "type": "object",
                  "properties": { "state": { "$ref": "#/$defs/TaskState" } },
                  "required": ["state"]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "enum.schema.json", useSystemTextJsonContext: true);

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var enumSource = Assert.Single(result.GeneratedSources.Where(source => source.Contains("enum TaskState", StringComparison.Ordinal)));
        Assert.Contains("InProgress", enumSource, StringComparison.Ordinal);
        Assert.Contains("JsonStringEnumMemberName(\"in-progress\")", enumSource, StringComparison.Ordinal);
        Assert.Contains("JsonStringEnumMemberName(\"awaiting_input\")", enumSource, StringComparison.Ordinal);
        Assert.Contains("Value3", enumSource, StringComparison.Ordinal);
        Assert.Contains("JsonStringEnumMemberName(\"\")", enumSource, StringComparison.Ordinal);
        var task = Assert.Single(result.GeneratedSources.Where(source => ContainsClassDeclaration(source, "Task")));
        Assert.Contains("public required TaskState State { get; init; }", task, StringComparison.Ordinal);
        var jsonContext = Assert.Single(result.GeneratedSources.Where(source => source.Contains("JsonSourceGenerationOptions", StringComparison.Ordinal)));
        Assert.Contains("JsonSerializable(typeof(global::SvcSystems.AI.AgentClientProtocol.Generated.TaskState))", jsonContext, StringComparison.Ordinal);
    }

    [Fact]
    public void DiscriminatorEnumHandlesUnknownAndNormalizedNameCollisions()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "StateUpdate": {
                  "oneOf": [
                    {
                      "type": "object",
                      "properties": {
                        "sessionUpdate": { "type": "string", "const": "unknown" },
                        "text": { "type": "string" }
                      },
                      "required": ["sessionUpdate", "text"]
                    },
                    {
                      "type": "object",
                      "properties": {
                        "sessionUpdate": { "type": "string", "const": "Unknown" },
                        "delta": { "type": "string" }
                      },
                      "required": ["sessionUpdate", "delta"]
                    }
                  ],
                  "discriminator": { "propertyName": "sessionUpdate" }
                }
              }
            }
            """;

        var result = RunGenerator(schema, "discriminator-enum-collision.schema.json");

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var discriminator = Assert.Single(result.GeneratedSources, source =>
            source.Contains("enum StateUpdateDiscriminator", StringComparison.Ordinal));
        Assert.Contains("Unknown,", discriminator, StringComparison.Ordinal);
        Assert.Contains("Unknown2", discriminator, StringComparison.Ordinal);
        Assert.DoesNotContain("Unknown3", discriminator, StringComparison.Ordinal);
        Assert.Equal(1, discriminator.Split(
            "JsonStringEnumMemberName(\"unknown\")",
            StringSplitOptions.None).Length - 1);
        Assert.Contains("JsonStringEnumMemberName(\"unknown\")", discriminator, StringComparison.Ordinal);
        Assert.Contains("JsonStringEnumMemberName(\"Unknown\")", discriminator, StringComparison.Ordinal);
        Assert.DoesNotContain(result.GeneratedSources, source =>
            source.Contains("class Discriminators", StringComparison.Ordinal));
    }

    [Fact]
    public void ClosedStringOneOfConstValuesGenerateClrEnumsInsteadOfPrimitiveStrings()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "ToolKind": {
                  "oneOf": [
                    { "type": "string", "const": "read" },
                    { "type": "string", "const": "switch_mode" }
                  ]
                },
                "PermissionChoice": {
                  "anyOf": [
                    { "type": "string", "const": "allow_once" },
                    { "type": "string", "const": "reject_once" }
                  ]
                },
                "Request": {
                  "type": "object",
                  "properties": {
                    "kind": { "$ref": "#/$defs/ToolKind" },
                    "permission": { "$ref": "#/$defs/PermissionChoice" }
                  },
                  "required": ["kind", "permission"]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "closed-oneof-enum.schema.json");

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var enumSource = Assert.Single(result.GeneratedSources, source => source.Contains("public enum ToolKind", StringComparison.Ordinal));
        Assert.Contains("JsonStringEnumMemberName(\"switch_mode\")", enumSource, StringComparison.Ordinal);
        Assert.Contains(result.GeneratedSources, source => source.Contains("public enum PermissionChoice", StringComparison.Ordinal));
        var request = Assert.Single(result.GeneratedSources, source => ContainsClassDeclaration(source, "Request"));
        Assert.Contains("public required ToolKind Kind { get; init; }", request, StringComparison.Ordinal);
        Assert.Contains("public required PermissionChoice Permission { get; init; }", request, StringComparison.Ordinal);
        Assert.DoesNotContain("public required string Kind", request, StringComparison.Ordinal);
    }

    [Fact]
    public void PropertyNamesStringEnumsGenerateEnumDictionaryKeys()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "Request": {
                  "type": "object",
                  "properties": {
                    "platforms": {
                      "type": "object",
                      "propertyNames": { "enum": ["linux-x86_64", "windows-aarch64"] },
                      "additionalProperties": { "type": "string" }
                    }
                  }
                }
              }
            }
            """;

        var result = RunGenerator(schema, "property-names-enum.schema.json");

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var enumSource = Assert.Single(result.GeneratedSources, source =>
            source.Contains("public enum RequestPlatformsPropertyName", StringComparison.Ordinal));
        Assert.Contains("JsonStringEnumMemberName(\"linux-x86_64\")", enumSource, StringComparison.Ordinal);
        Assert.Contains("JsonStringEnumMemberName(\"windows-aarch64\")", enumSource, StringComparison.Ordinal);
        var request = Assert.Single(result.GeneratedSources, source => ContainsClassDeclaration(source, "Request"));
        Assert.Contains("Dictionary<RequestPlatformsPropertyName, string>? Platforms", request, StringComparison.Ordinal);
    }

    [Fact]
    public void PropertyNamesOnDefinitionsGenerateNamedEnums()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "PlatformMap": {
                  "type": "object",
                  "propertyNames": { "enum": ["linux-x86_64", "windows-x86_64"] },
                  "additionalProperties": { "type": "string" }
                }
              }
            }
            """;

        var result = RunGenerator(schema, "definition-property-names-enum.schema.json");

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var enumSource = Assert.Single(result.GeneratedSources, source =>
            source.Contains("public enum PlatformMapPropertyName", StringComparison.Ordinal));
        Assert.Contains("JsonStringEnumMemberName(\"linux-x86_64\")", enumSource, StringComparison.Ordinal);
        Assert.Contains("JsonStringEnumMemberName(\"windows-x86_64\")", enumSource, StringComparison.Ordinal);
        var mapSource = Assert.Single(result.GeneratedSources, source => ContainsClassDeclaration(source, "PlatformMap"));
        Assert.Contains("Dictionary<PlatformMapPropertyName, string>", mapSource, StringComparison.Ordinal);
        Assert.DoesNotContain("JsonConverter", mapSource, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsPropertyNamesEnumNameCollisions()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "RequestPropertyName": { "type": "string" },
                "RequestPlatformsPropertyName": { "type": "string" },
                "Request": {
                  "type": "object",
                  "propertyNames": { "enum": ["first", "second"] },
                  "properties": {
                    "platforms": {
                      "type": "object",
                      "propertyNames": { "enum": ["linux-x86_64", "windows-x86_64"] },
                      "additionalProperties": { "type": "string" }
                    }
                  }
                }
              }
            }
            """;

        var result = RunGenerator(schema, "definition-property-names-collision.schema.json");

        var diagnostics = result.Diagnostics.Where(item => item.Id == "ACPGEN003").ToArray();
        Assert.Equal(2, diagnostics.Length);
        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.GetMessage().Contains("generated property-name enum 'RequestPropertyName' collides", StringComparison.Ordinal));
        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.GetMessage().Contains("generated property-name enum 'RequestPlatformsPropertyName' collides", StringComparison.Ordinal));
    }

    [Fact]
    public void RejectsUnsupportedPropertyNamesConstraints()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "Request": {
                  "type": "object",
                  "properties": {
                    "labels": {
                      "type": "object",
                      "propertyNames": { "type": "string", "minLength": 2 },
                      "additionalProperties": { "type": "string" }
                    }
                  }
                }
              }
            }
            """;

        var result = RunGenerator(schema, "unsupported-property-names.schema.json");

        var diagnostic = Assert.Single(result.Diagnostics.Where(item => item.Id == "ACPGEN003"));
        Assert.Contains("propertyNames constraints other than a closed string enum are not supported", diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Fact]
    public void NullPairingMakesEverySchemaTypeNullable()
    {
        const string schema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "$defs": {
                "NullableString": { "type": ["string", "null"] },
                "NullableObject": {
                  "type": ["object", "null"],
                  "properties": { "label": { "type": "string" } }
                },
                "Request": {
                  "type": "object",
                  "properties": {
                    "stringValue": { "type": ["string", "null"] },
                    "integerValue": { "type": ["integer", "null"], "format": "int32" },
                    "booleanValue": { "type": ["boolean", "null"] },
                    "items": { "type": ["array", "null"], "items": { "type": "string" } },
                    "objectValue": { "$ref": "#/$defs/NullableObject" },
                    "aliasValue": { "$ref": "#/$defs/NullableString" }
                  },
                  "required": ["stringValue", "integerValue", "booleanValue", "items", "objectValue", "aliasValue"]
                }
              }
            }
            """;

        var result = RunGenerator(schema, "null-pairs-any-type.json");
        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var request = Assert.Single(result.GeneratedSources.Where(source => source.Contains("class Request", StringComparison.Ordinal)));

        Assert.Contains("string? StringValue", request, StringComparison.Ordinal);
        Assert.Contains("int? IntegerValue", request, StringComparison.Ordinal);
        Assert.Contains("bool? BooleanValue", request, StringComparison.Ordinal);
        Assert.Contains("List<string>? Items", request, StringComparison.Ordinal);
        Assert.Contains("NullableObject? ObjectValue", request, StringComparison.Ordinal);
        Assert.Contains("string? AliasValue", request, StringComparison.Ordinal);
    }

    [Fact]
    public void PinnedSchemaGeneratesTheCompleteWireModelSet()
    {
        var schemaPath = Path.Combine(AppContext.BaseDirectory, "acp-v1.schema.json");
        var optionsPath = Path.Combine(AppContext.BaseDirectory, "acp-v1.generator.json");
        var schema = File.ReadAllText(schemaPath);
        var generatorOptions = File.ReadAllText(optionsPath);
        var result = RunGenerator(schema, "any/path/any-version.json", supportSource: JsonRpcConnectionSupportSource,
            generatorOptionsJson: generatorOptions, useSystemTextJsonContext: true);

        Assert.Empty(result.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Contains(result.GeneratedSources, source => ContainsType(source, "InitializeRequest"));
        Assert.Contains(result.GeneratedSources, source => source.Contains("public sealed partial class Implementation", StringComparison.Ordinal));
        Assert.Contains(result.GeneratedSources, source => ContainsType(source, "SessionNotification"));
        Assert.Contains(result.GeneratedSources, source => ContainsType(source, "SessionUpdate"));
        var jsonContext = Assert.Single(result.GeneratedSources.Where(source => source.Contains("JsonSourceGenerationOptions", StringComparison.Ordinal)));
        Assert.Contains("JsonSerializable(typeof(global::SvcSystems.AI.AgentClientProtocol.Agent.Models.InitializeRequest))", jsonContext, StringComparison.Ordinal);
        Assert.Contains("JsonSerializable(typeof(global::SvcSystems.AI.AgentClientProtocol.Agent.Models.PromptRequest))", jsonContext, StringComparison.Ordinal);
        Assert.DoesNotContain(result.GeneratedSources, source => source.Contains("GeneratedJson", StringComparison.Ordinal));
        Assert.Contains(result.GeneratedSources, source =>
            source.Contains("namespace SvcSystems.AI.AgentClientProtocol.Client.Models;", StringComparison.Ordinal) &&
            source.Contains("class WriteTextFileRequest", StringComparison.Ordinal));
        Assert.Contains(result.GeneratedSources, source =>
            source.Contains("namespace SvcSystems.AI.AgentClientProtocol.Models;", StringComparison.Ordinal) &&
            source.Contains("class SessionUpdate", StringComparison.Ordinal));
        var sharedClassifierFactory = GetSharedClassifierFactory(result.GeneratedSources);
        Assert.Contains(": JsonTypeClassifierFactory", sharedClassifierFactory, StringComparison.Ordinal);
        Assert.Contains("TypeClassifiers = new[] { typeof(", jsonContext, StringComparison.Ordinal);
        foreach (var (unionName, discriminatorName) in new[]
        {
            ("ContentBlock", "type"),
            ("SessionConfigOption", "type"),
            ("SessionUpdate", "sessionUpdate"),
            ("ToolCallContent", "type")
        })
        {
            var union = Assert.Single(result.GeneratedSources, source =>
                source.Contains($"public union {unionName}(", StringComparison.Ordinal));
            Assert.Contains(unionName + "Unknown", union, StringComparison.Ordinal);
            Assert.DoesNotContain("JsonElement", union, StringComparison.Ordinal);

            var fallback = Assert.Single(result.GeneratedSources, source =>
                ContainsClassDeclaration(source, unionName + "Unknown"));
            Assert.Contains($"[JsonPropertyName(\"{discriminatorName}\")]", fallback, StringComparison.Ordinal);
            Assert.Contains("public required string ", fallback, StringComparison.Ordinal);
            Assert.Contains("[JsonExtensionData]", fallback, StringComparison.Ordinal);

            Assert.Contains($"[typeof({unionName})] = new(", sharedClassifierFactory, StringComparison.Ordinal);
            var classifierDefinition = GetUnionClassifierDefinition(result.GeneratedSources, unionName).Replace("\r\n", "\n", StringComparison.Ordinal);
            Assert.Contains($"            typeof({unionName}Unknown),\n            null,", classifierDefinition, StringComparison.Ordinal);
        }

        var authMethodClassifier = GetUnionClassifierDefinition(result.GeneratedSources, "AuthMethod");
        Assert.Contains("[\"terminal\"] = typeof(AuthMethodTerminal)", authMethodClassifier, StringComparison.Ordinal);
        Assert.Contains("typeof(AuthMethodAgent)", authMethodClassifier, StringComparison.Ordinal);

        var setConfigClassifier = GetUnionClassifierDefinition(result.GeneratedSources, "SetSessionConfigOptionRequest")
            .Replace("\r\n", "\n", StringComparison.Ordinal);
        Assert.Contains("[\"boolean\"] = typeof(SetSessionConfigOptionRequestCase0)", setConfigClassifier, StringComparison.Ordinal);
        Assert.Contains(
            "            null,\n            null,\n            typeof(SetSessionConfigOptionRequestCase1),\n            typeof(SetSessionConfigOptionRequestCase1),",
            setConfigClassifier,
            StringComparison.Ordinal);

        var sessionUpdateClassifier = GetUnionClassifierDefinition(result.GeneratedSources, "SessionUpdate");
        Assert.Contains("[\"user_message_chunk\"] = typeof(SessionUpdateVariant0UserMessageChunk)", sessionUpdateClassifier, StringComparison.Ordinal);
        Assert.Contains("[\"agent_message_chunk\"] = typeof(SessionUpdateVariant1AgentMessageChunk)", sessionUpdateClassifier, StringComparison.Ordinal);
        Assert.Contains("[\"agent_thought_chunk\"] = typeof(SessionUpdateVariant2AgentThoughtChunk)", sessionUpdateClassifier, StringComparison.Ordinal);
        Assert.Contains("[\"tool_call\"] = typeof(ToolCall)", sessionUpdateClassifier, StringComparison.Ordinal);

        var elicitationClassifier = GetUnionClassifierDefinition(result.GeneratedSources, "CreateElicitationRequest");
        Assert.Contains("\"mode\"", elicitationClassifier, StringComparison.Ordinal);
        Assert.Contains("[\"form\"] = typeof(ElicitationFormMode)", elicitationClassifier, StringComparison.Ordinal);
        Assert.Contains("[\"url\"] = typeof(ElicitationUrlMode)", elicitationClassifier, StringComparison.Ordinal);
        // Each elicitation mode is one flat object, so the mode payload is a class rather than a union, and
        // the enclosing request is the union that classifies the payload by mode.
        var elicitationFormMode = Assert.Single(result.GeneratedSources, source =>
            ContainsClassDeclaration(source, "ElicitationFormMode"));
        Assert.Contains("public required ElicitationSchema RequestedSchema { get; init; }", elicitationFormMode, StringComparison.Ordinal);
        Assert.Contains("public string Mode { get; } = \"form\";", elicitationFormMode, StringComparison.Ordinal);
        Assert.Contains("public required string Message { get; init; }", elicitationFormMode, StringComparison.Ordinal);
        var elicitationUrlMode = Assert.Single(result.GeneratedSources, source =>
            ContainsClassDeclaration(source, "ElicitationUrlMode"));
        Assert.Contains("public required string ElicitationId { get; init; }", elicitationUrlMode, StringComparison.Ordinal);
        Assert.Contains("public string Mode { get; } = \"url\";", elicitationUrlMode, StringComparison.Ordinal);
        Assert.Contains(result.GeneratedSources, source => source.Contains(
            "public union CreateElicitationRequest(ElicitationFormMode, ElicitationUrlMode, CreateElicitationRequestCase2);",
            StringComparison.Ordinal));
        var multiSelectClassifier = GetUnionClassifierDefinition(result.GeneratedSources, "MultiSelectItems");
        Assert.Contains("\"anyOf\"", multiSelectClassifier, StringComparison.Ordinal);
        var mcpServer = Assert.Single(result.GeneratedSources, source => ContainsClassDeclaration(source, "McpServer"));
        Assert.Contains("[JsonPolymorphic(TypeDiscriminatorPropertyName = \"type\")]", mcpServer, StringComparison.Ordinal);
        Assert.Contains("public abstract class McpServer", mcpServer, StringComparison.Ordinal);
        Assert.Contains("[JsonDerivedType(typeof(McpServerHttp), \"http\")]", mcpServer, StringComparison.Ordinal);
        Assert.Contains("[JsonDerivedType(typeof(McpServerSse), \"sse\")]", mcpServer, StringComparison.Ordinal);
        Assert.Contains("[JsonDerivedType(typeof(McpServerStdio), \"stdio\")]", mcpServer, StringComparison.Ordinal);

        var permissionOutcome = Assert.Single(result.GeneratedSources, source =>
            ContainsClassDeclaration(source, "RequestPermissionOutcome"));
        Assert.Contains("[JsonPolymorphic(TypeDiscriminatorPropertyName = \"outcome\")]", permissionOutcome, StringComparison.Ordinal);
        Assert.Contains("public abstract class RequestPermissionOutcome", permissionOutcome, StringComparison.Ordinal);
        Assert.Contains("[JsonDerivedType(typeof(RequestPermissionOutcomeVariant0Cancelled), \"cancelled\")]", permissionOutcome, StringComparison.Ordinal);
        Assert.Contains("[JsonDerivedType(typeof(SelectedPermissionOutcome), \"selected\")]", permissionOutcome, StringComparison.Ordinal);
        Assert.DoesNotContain("InferClosedTypePolymorphism", jsonContext, StringComparison.Ordinal);
        Assert.DoesNotContain(result.GeneratedSources, source => source.Contains("JsonContextPolymorphismMetadata", StringComparison.Ordinal));

        foreach (var modelName in new[]
        {
            "AgentCapabilities",
            "ClientResponseCase1",
            "Error",
            "RequestPermissionOutcomeVariant0Cancelled",
            "SelectedPermissionOutcome"
        })
        {
            var model = Assert.Single(result.GeneratedSources, source => ContainsClassDeclaration(source, modelName));
            Assert.DoesNotContain("[JsonExtensionData]", model, StringComparison.Ordinal);
        }

        var stringPropertySchema = Assert.Single(result.GeneratedSources, source =>
            ContainsClassDeclaration(source, "StringPropertySchema"));
        Assert.Contains("public string Type { get; } = \"string\";", stringPropertySchema, StringComparison.Ordinal);
        Assert.DoesNotContain("[JsonExtensionData]", stringPropertySchema, StringComparison.Ordinal);

        var elicitationPropertyFallback = Assert.Single(result.GeneratedSources, source =>
            ContainsClassDeclaration(source, "ElicitationPropertySchemaCase5"));
        Assert.Contains("[JsonExtensionData]", elicitationPropertyFallback, StringComparison.Ordinal);

        var configuredFallback = Assert.Single(result.GeneratedSources, source =>
            ContainsClassDeclaration(source, "SetSessionConfigOptionRequestCase1"));
        Assert.Contains("[JsonExtensionData]", configuredFallback, StringComparison.Ordinal);

        using var document = JsonDocument.Parse(schema);
        foreach (var definition in document.RootElement.GetProperty("$defs").EnumerateObject())
        {
            if (!definition.Value.TryGetProperty("x-method", out _) ||
                definition.Value.TryGetProperty("x-docs-ignore", out var docsIgnore) && docsIgnore.ValueKind == JsonValueKind.True)
            {
                continue;
            }

            Assert.Contains(result.GeneratedSources, source => ContainsType(source, definition.Name));
        }
    }

    private static (ImmutableArray<string> GeneratedSources, ImmutableArray<Diagnostic> Diagnostics) RunGenerator(
        string schema,
        string path,
        string? supportSource = null,
        string? generatorOptionsJson = null,
        bool useSystemTextJsonContext = false)
    {
        var additionalTexts = ImmutableArray.CreateBuilder<AdditionalText>();
        var schemaPath = EnsureSchemaSuffix(path);
        additionalTexts.Add(new TestAdditionalText(schemaPath, schema));
        if (generatorOptionsJson is not null)
            additionalTexts.Add(new TestAdditionalText(GetOptionsPath(schemaPath), generatorOptionsJson));
        else if (useSystemTextJsonContext)
            additionalTexts.Add(new TestAdditionalText(GetOptionsPath(schemaPath), "{ \"generateJsonContext\": true }"));
        var driver = CreateDriver(additionalTexts.ToImmutable(), useSystemTextJsonContext);
        driver = driver.RunGeneratorsAndUpdateCompilation(CreateCompilation(supportSource), out var outputCompilation, out var diagnostics, TestContext.Current.CancellationToken);
        var sources = driver.GetRunResult().Results
            .Where(result => result.Generator.GetGeneratorType() == typeof(SchemaGenerator))
            .SelectMany(result => result.GeneratedSources)
            .Select(result => result.SourceText.ToString())
            .ToImmutableArray();
        return (sources, diagnostics.AddRange(outputCompilation.GetDiagnostics()));
    }

    private static ImmutableArray<Diagnostic> RunGeneratorWithAdditionalTexts(ImmutableArray<AdditionalText> additionalTexts)
    {
        var driver = CreateDriver(additionalTexts);
        driver.RunGeneratorsAndUpdateCompilation(CreateCompilation(), out _, out var diagnostics, TestContext.Current.CancellationToken);
        return diagnostics;
    }

    private static bool ContainsType(string source, string name) =>
        source.Contains("class " + name, StringComparison.Ordinal) ||
        source.Contains("union " + name + "(", StringComparison.Ordinal) ||
        source.Contains("enum " + name, StringComparison.Ordinal);

    /// <summary>Matches a class declaration for exactly <paramref name="name"/>, never a longer name it prefixes.</summary>
    private static bool ContainsClassDeclaration(string source, string name)
    {
        var token = "class " + name;
        var index = source.IndexOf(token, StringComparison.Ordinal);
        while (index >= 0)
        {
            var end = index + token.Length;
            if (end >= source.Length || !(char.IsLetterOrDigit(source[end]) || source[end] == '_')) return true;
            index = source.IndexOf(token, end, StringComparison.Ordinal);
        }

        return false;
    }

    private static string GetSharedClassifierFactory(ImmutableArray<string> generatedSources) =>
        Assert.Single(generatedSources, source => source.Contains(": JsonTypeClassifierFactory", StringComparison.Ordinal));

    private static string GetUnionClassifierDefinition(ImmutableArray<string> generatedSources, string unionName)
    {
        var factory = GetSharedClassifierFactory(generatedSources);
        var startMarker = $"[typeof({unionName})] = new(";
        var start = factory.IndexOf(startMarker, StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException($"The shared classifier factory has no definition for {unionName}.");

        var nextDefinition = factory.IndexOf("\n        [typeof(", start + startMarker.Length, StringComparison.Ordinal);
        var dictionaryEnd = factory.IndexOf("\n    };", start, StringComparison.Ordinal);
        var end = nextDefinition < 0 ? dictionaryEnd : nextDefinition;
        if (end < 0)
            throw new InvalidOperationException($"The shared classifier definition for {unionName} is incomplete.");

        return factory[start..end];
    }

    private static GeneratorDriver CreateDriver(ImmutableArray<AdditionalText> additionalTexts, bool useSystemTextJsonContext = false)
    {
        if (useSystemTextJsonContext)
        {
            var optionsPaths = additionalTexts
                .Where(item => item.Path.EndsWith(".generator.json", StringComparison.OrdinalIgnoreCase))
                .Select(item => item.Path)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var withOptions = additionalTexts.ToBuilder();
            foreach (var schema in additionalTexts.Where(item => item.Path.EndsWith(".schema.json", StringComparison.OrdinalIgnoreCase)))
            {
                var optionsPath = GetOptionsPath(schema.Path);
                if (!optionsPaths.Contains(optionsPath))
                    withOptions.Add(new TestAdditionalText(optionsPath, "{ \"generateJsonContext\": true }"));
            }
            additionalTexts = withOptions.ToImmutable();
        }

        return CSharpGeneratorDriver.Create(
            generators: useSystemTextJsonContext
                ? [new SchemaGenerator().AsSourceGenerator(), new System.Text.Json.SourceGeneration.JsonSourceGenerator().AsSourceGenerator()]
                : [new SchemaGenerator().AsSourceGenerator()],
            additionalTexts: additionalTexts,
            parseOptions: new CSharpParseOptions(LanguageVersion.Preview));
    }

    private static string EnsureSchemaSuffix(string path)
    {
        if (path.EndsWith(".schema.json", StringComparison.OrdinalIgnoreCase)) return path;
        return path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? path[..^".json".Length] + ".schema.json"
            : path + ".schema.json";
    }

    private static string GetOptionsPath(string schemaPath) =>
        schemaPath[..^".schema.json".Length] + ".generator.json";

    private static CSharpCompilation CreateCompilation(string? supportSource = null)
    {
        var platformAssemblies = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            // The generator embeds JSON enum types that conflict with the runtime assembly.
            .Where(path => !string.Equals(Path.GetFileName(path), "System.Text.Json.SourceGeneration.dll", StringComparison.OrdinalIgnoreCase))
            .Select(path => MetadataReference.CreateFromFile(path));
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview);
        var source = CSharpSyntaxTree.ParseText("global using System.Collections.Generic;", parseOptions);
        var syntaxTrees = supportSource is null
            ? new[] { source }
            : new[] { source, CSharpSyntaxTree.ParseText(supportSource, parseOptions) };
        return CSharpCompilation.Create(
            assemblyName: "GeneratedProtocolModels.Tests",
            syntaxTrees: syntaxTrees,
            references: platformAssemblies,
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
    }

    private const string MinimalSchema = """
        { "$schema": "https://json-schema.org/draft/2020-12/schema", "$defs": { "Thing": { "type": "object", "properties": { "name": { "type": "string" } } } } }
        """;

    // Supplies the callback registration contract for compile-only generator tests.
    private const string JsonRpcConnectionSupportSource = """
        namespace SvcSystems.AI.AgentClientProtocol.JsonRpc
        {
            using System;
            using System.Text.Json;
            using System.Threading;
            using System.Threading.Tasks;

            internal sealed class JsonRpcConnection
            {
                public void RegisterRequestHandler(string method, Func<JsonElement, CancellationToken, ValueTask<byte[]>> handler)
                    => throw new NotSupportedException();

                public void RegisterNotificationHandler(string method, Func<JsonElement, ValueTask> handler)
                    => throw new NotSupportedException();
            }
        }
        """;

    private sealed class TestAdditionalText(string path, string text) : AdditionalText
    {
        public override string Path { get; } = path;

        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(text);
    }
}
