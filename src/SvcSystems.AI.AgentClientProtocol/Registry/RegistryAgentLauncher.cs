using System.Diagnostics;
using System.Runtime.InteropServices;
using SvcSystems.AI.AgentClientProtocol.Registry.Models;
using SvcSystems.AI.AgentClientProtocol.Transport;

namespace SvcSystems.AI.AgentClientProtocol.Registry;

/// <summary>Builds ACP process options from the distributions advertised by an agent registry.</summary>
/// <remarks>
/// npx and uvx run the pinned registry package spec and may fetch it into their package caches.
/// Binary archives are downloaded to a local versioned cache before the process options are returned.
/// </remarks>
public sealed class RegistryAgentLauncher : IDisposable
{
    private static readonly TimeSpan CommandProbeTimeout = TimeSpan.FromSeconds(5);
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly Func<string, CancellationToken, Task<string?>> _findUsableCommand;
    private readonly RegistryBinaryInstaller _binaryInstaller;
    private readonly RegistryAgentReleaseChannel _releaseChannel;
    private readonly bool _inheritEnvironment;
    private readonly IReadOnlyDictionary<string, string?> _environment;

    /// <summary>Creates a launcher. A supplied <see cref="HttpClient"/> remains caller-owned.</summary>
    public RegistryAgentLauncher(HttpClient? httpClient = null, RegistryAgentLauncherOptions? options = null)
        : this(httpClient, options, null)
    {
    }

    internal RegistryAgentLauncher(
        HttpClient? httpClient,
        RegistryAgentLauncherOptions? options,
        Func<string, CancellationToken, Task<string?>>? findUsableCommand)
    {
        _httpClient = httpClient ?? new HttpClient();
        _ownsHttpClient = httpClient is null;
        _releaseChannel = options?.ReleaseChannel ?? RegistryAgentReleaseChannel.Stable;
        _inheritEnvironment = options?.InheritEnvironment ?? true;
        _environment = CopyEnvironment(options?.Environment);
        _findUsableCommand = findUsableCommand ?? ((command, cancellationToken) =>
            FindUsableCommandAsync(command, _inheritEnvironment, _environment, cancellationToken));
        _binaryInstaller = new RegistryBinaryInstaller(
            _httpClient,
            options?.AgentsDirectory,
            _findUsableCommand,
            _inheritEnvironment,
            _environment,
            options?.RequireChecksum ?? false,
            options?.MaxArchiveBytes ?? 100_000_000,
            options?.MaxArchiveEntries ?? 10_000,
            options?.MaxCompressionRatio ?? 100.0);
    }

    /// <summary>
    /// Selects the first usable distribution in the configured release channel, preferring npx,
    /// then uvx, then a platform binary. Preview requests never silently fall back to stable.
    /// Package specs are passed through verbatim. Binary archives are cached under
    /// <c>AgentsDirectory/{agent-id}/{channel-version}/{platform}</c>.
    /// </summary>
    public async Task<ProcessOptions> BuildProcessOptionsAsync(
        RegistryAgent agent,
        string? workingDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(agent);
        cancellationToken.ThrowIfCancellationRequested();

        var (version, npx, uvx, binary) = GetDistribution(agent);
        var unavailable = new List<string>();
        if (npx is not null)
        {
            var command = await _findUsableCommand(OperatingSystem.IsWindows() ? "npx.cmd" : "npx", cancellationToken)
                .ConfigureAwait(false);
            if (command is not null)
            {
                return CreatePackageProcessOptions(
                    command,
                    npx.Package,
                    npx.Args,
                    workingDirectory,
                    addNpxYes: true,
                    inheritEnvironment: _inheritEnvironment,
                    processEnvironment: MergeEnvironment(_environment, npx.Env));
            }

            unavailable.Add("npx distribution advertised, but the npx command is missing or failed its --version check");
        }

        if (uvx is not null)
        {
            var command = await _findUsableCommand("uvx", cancellationToken).ConfigureAwait(false);
            if (command is not null)
            {
                return CreatePackageProcessOptions(
                    command,
                    uvx.Package,
                    uvx.Args,
                    workingDirectory,
                    addNpxYes: false,
                    inheritEnvironment: _inheritEnvironment,
                    processEnvironment: MergeEnvironment(_environment, uvx.Env));
            }

            unavailable.Add("uvx distribution advertised, but the uvx command is missing or failed its --version check");
        }

        var platform = RegistryPlatform.FromRuntimeIdentifier(RuntimeInformation.RuntimeIdentifier);
        if (platform is not null && binary is not null &&
            binary.TryGetTarget(platform, out var target) && target is not null)
        {
            var executable = await _binaryInstaller.EnsureInstalledAsync(
                agent,
                version,
                platform,
                target,
                workingDirectory,
                cancellationToken).ConfigureAwait(false);
            return new ProcessOptions
            {
                FileName = executable,
                Arguments = target.Args ?? [],
                WorkingDirectory = workingDirectory,
                InheritEnvironment = _inheritEnvironment,
                Environment = MergeEnvironment(_environment, target.Env),
            };
        }

        if (binary is not null)
        {
            unavailable.Add(platform is null
                ? "binary distribution advertised, but the current operating system or architecture is unsupported"
                : $"binary distribution advertised, but no target exists for {platform.RegistryName}");
        }

        var details = unavailable.Count > 0
            ? string.Join("; ", unavailable)
            : "no supported distribution is advertised";
        throw new RegistryAgentLaunchException(
            $"Cannot launch ACP agent '{agent.Id}': {details}. Install the required package manager, select an available distribution, or update the registry entry.");
    }

    private (string Version, PackageDistribution? Npx, PackageDistribution? Uvx, BinaryDistribution? Binary) GetDistribution(RegistryAgent agent)
    {
        return _releaseChannel switch
        {
            RegistryAgentReleaseChannel.Stable =>
                (agent.Version, agent.Distribution.Npx, agent.Distribution.Uvx, agent.Distribution.Binary),
            RegistryAgentReleaseChannel.Preview when agent.Preview is { } preview =>
                (preview.Version, preview.Distribution.Npx, preview.Distribution.Uvx, preview.Distribution.Binary),
            RegistryAgentReleaseChannel.Preview =>
                throw new RegistryAgentLaunchException($"Agent '{agent.Id}' does not advertise a preview release channel."),
            _ => throw new ArgumentOutOfRangeException(nameof(_releaseChannel), _releaseChannel, "Unknown registry release channel."),
        };
    }

    /// <summary>Releases the internally-created HTTP client, if any.</summary>
    public void Dispose()
    {
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    internal static ProcessOptions CreatePackageProcessOptions(
        string command,
        string packageSpec,
        IReadOnlyList<string>? args,
        string? workingDirectory,
        bool addNpxYes,
        bool inheritEnvironment,
        IReadOnlyDictionary<string, string?> processEnvironment)
    {
        var arguments = new List<string>();
        if (addNpxYes)
        {
            arguments.Add("--yes");
        }

        arguments.Add(packageSpec);
        if (args is not null)
        {
            arguments.AddRange(args);
        }

        return new ProcessOptions
        {
            FileName = command,
            Arguments = arguments,
            WorkingDirectory = workingDirectory,
            InheritEnvironment = inheritEnvironment,
            Environment = processEnvironment,
        };
    }

    private static IReadOnlyDictionary<string, string?> CopyEnvironment(
        IReadOnlyDictionary<string, string?>? environment)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return environment is null
            ? new Dictionary<string, string?>(comparer)
            : environment.ToDictionary(pair => pair.Key, pair => pair.Value, comparer);
    }

    private static IReadOnlyDictionary<string, string?> MergeEnvironment(
        IReadOnlyDictionary<string, string?> baseEnvironment,
        IReadOnlyDictionary<string, string>? additionalEnvironment)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var merged = baseEnvironment.ToDictionary(pair => pair.Key, pair => pair.Value, comparer);
        if (additionalEnvironment is not null)
        {
            foreach (var variable in additionalEnvironment)
            {
                merged[variable.Key] = variable.Value;
            }
        }

        return merged;
    }

    private static async Task<string?> FindUsableCommandAsync(
        string command,
        bool inheritEnvironment,
        IReadOnlyDictionary<string, string?> environment,
        CancellationToken cancellationToken)
    {
        var path = FindOnPath(command, inheritEnvironment, environment);
        if (path is null)
        {
            return null;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            ProcessEnvironment.Apply(startInfo, inheritEnvironment, environment);
            using var process = new Process { StartInfo = startInfo };
            process.StartInfo.ArgumentList.Add("--version");
            if (!process.Start())
            {
                return null;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(CommandProbeTimeout);
            var stdout = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var stderr = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
                return process.ExitCode == 0 ? path : null;
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                TryKill(process);
                return null;
            }
            catch (OperationCanceledException)
            {
                TryKill(process);
                throw;
            }
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static string? FindOnPath(
        string command,
        bool inheritEnvironment,
        IReadOnlyDictionary<string, string?> environment)
    {
        var path = GetEnvironmentValue("PATH", inheritEnvironment, environment);
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var pathExtensions = GetEnvironmentValue("PATHEXT", inheritEnvironment, environment);
        var extensions = OperatingSystem.IsWindows()
            ? pathExtensions?.Split(';', StringSplitOptions.RemoveEmptyEntries) ?? [".EXE", ".CMD", ".BAT"]
            : [string.Empty];
        foreach (var directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            foreach (var extension in extensions)
            {
                var candidateName = Path.HasExtension(command) ? command : command + extension;
                var candidate = Path.Combine(directory.Trim('"'), candidateName);
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
        }

        return null;
    }

    private static string? GetEnvironmentValue(
        string name,
        bool inheritEnvironment,
        IReadOnlyDictionary<string, string?> environment)
    {
        if (environment.TryGetValue(name, out var value))
        {
            return value;
        }

        return inheritEnvironment ? Environment.GetEnvironmentVariable(name) : null;
    }

    private static void TryKill(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // The process already exited.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Best-effort cleanup after cancellation.
        }
    }
}
