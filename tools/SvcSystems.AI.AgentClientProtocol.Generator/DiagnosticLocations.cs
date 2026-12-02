using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace SvcSystems.AI.AgentClientProtocol.Generator;

/// <summary>Creates diagnostics locations that point at the offending input file.</summary>
internal static class DiagnosticLocations
{
    public static Location ForFile(string? path) =>
        string.IsNullOrEmpty(path)
            ? Location.None
            : Location.Create(
                path!,
                new TextSpan(0, 0),
                new LinePositionSpan(new LinePosition(0, 0), new LinePosition(0, 0)));
}
