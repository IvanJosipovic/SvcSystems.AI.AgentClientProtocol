using System.Diagnostics;

namespace SvcSystems.AI.AgentClientProtocol.Transport;

internal static class ProcessEnvironment
{
    public static void Apply(
        ProcessStartInfo startInfo,
        bool inheritEnvironment,
        IReadOnlyDictionary<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentNullException.ThrowIfNull(environment);

        if (!inheritEnvironment)
        {
            startInfo.Environment.Clear();
        }

        foreach (var variable in environment)
        {
            if (variable.Value is null)
            {
                startInfo.Environment.Remove(variable.Key);
            }
            else
            {
                startInfo.Environment[variable.Key] = variable.Value;
            }
        }
    }
}
