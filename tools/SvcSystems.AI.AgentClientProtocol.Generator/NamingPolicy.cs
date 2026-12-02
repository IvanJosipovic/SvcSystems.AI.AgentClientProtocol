using Microsoft.CodeAnalysis.CSharp;

namespace SvcSystems.AI.AgentClientProtocol.Generator;

/// <summary>
/// Centralizes all generated identifier derivation so the model builder, renderers, and classifier
/// emitter cannot disagree about names for the same schema value.
/// </summary>
internal static class NamingPolicy
{
    private static readonly char[] WordSeparators = ['_', '-', '.', ' ', '/'];

    public static string UppercaseFirst(string value) =>
        value.Length == 0 ? value : char.ToUpperInvariant(value[0]) + value.Substring(1);

    public static string Pascal(string value) => string.Concat(
        value.Split(WordSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Select(part => char.ToUpperInvariant(part[0]) + part.Substring(1)));

    public static string Identifier(string value)
    {
        var identifier = new string(value
            .Select(character => char.IsLetterOrDigit(character) || character == '_' ? character : '_')
            .ToArray());
        if (identifier.Length == 0 || !char.IsLetter(identifier[0]) && identifier[0] != '_')
            identifier = "_" + identifier;
        return SyntaxFacts.GetKeywordKind(identifier) != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None ||
               SyntaxFacts.GetContextualKeywordKind(identifier) != Microsoft.CodeAnalysis.CSharp.SyntaxKind.None
            ? "@" + identifier
            : identifier;
    }

    public static string DefinitionName(string name) => Identifier(UppercaseFirst(name));

    public static string ReferenceName(string referenceId)
    {
        if (string.IsNullOrWhiteSpace(referenceId)) return string.Empty;
        var slash = referenceId.LastIndexOf('/');
        return DefinitionName(slash >= 0 ? referenceId.Substring(slash + 1) : referenceId);
    }

    public static string PropertyIdentifier(string property) => Identifier(Pascal(property));

    public static string GeneratedTypeName(string owner, string property) =>
        Identifier(owner + Pascal(property));

    public static string PropertyNamesEnumName(string owner) =>
        Identifier(Pascal(owner) + "PropertyName");

    public static IReadOnlyList<EnumMemberModel> EnumMembers(IEnumerable<string> values)
    {
        var usedNames = new HashSet<string>(StringComparer.Ordinal);
        var members = new List<EnumMemberModel>();
        var index = 0;
        foreach (var value in values)
        {
            var pascalName = Pascal(value);
            var baseName = string.IsNullOrEmpty(pascalName)
                ? "Value" + index
                : Identifier(pascalName);
            var memberName = baseName;
            var suffix = 2;
            while (!usedNames.Add(memberName)) memberName = baseName + suffix++;
            members.Add(new EnumMemberModel(value, memberName));
            index++;
        }
        return members;
    }

    public static string Literal(string value) => SymbolDisplay.FormatLiteral(value, quote: true);
}
