using Microsoft.CodeAnalysis;

namespace SvcSystems.AI.AgentClientProtocol.Generator;

internal sealed class SchemaInput(string path, string pairKey, string? text)
{
    public string Path { get; } = path;
    public string PairKey { get; } = pairKey;
    public string Text { get; } = text ?? string.Empty;

    public static SchemaInput Create(AdditionalText file, System.Threading.CancellationToken cancellationToken)
    {
        var normalizedPath = file.Path.Replace('\\', '/');
        var fileName = System.IO.Path.GetFileName(file.Path);
        var pairKey = fileName.Equals("schema.json", StringComparison.OrdinalIgnoreCase)
            ? normalizedPath.Substring(0, normalizedPath.Length - ".json".Length)
            : normalizedPath.Substring(0, normalizedPath.Length - ".schema.json".Length);
        return new SchemaInput(file.Path, pairKey, file.GetText(cancellationToken)?.ToString());
    }
}
