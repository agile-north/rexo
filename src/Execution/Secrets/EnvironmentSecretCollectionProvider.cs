namespace Rexo.Execution.Secrets;

using Rexo.Core.Abstractions;
using Rexo.Core.Models;

internal sealed class EnvironmentSecretCollectionProvider : ISecretProvider, ISecretCollectionProvider
{
    public EnvironmentSecretCollectionProvider(string type = "env")
    {
        Type = type;
    }

    public string Type { get; }

    public Task<SecretResolution> ResolveAsync(SecretRequest request, CancellationToken cancellationToken)
    {
        var value = GetEnvironmentValue(request.Selector);
        return Task.FromResult(value is null
            ? new SecretResolution(request.Name, false, null, Type, "none", $"Environment secret '{request.Selector}' is missing.")
            : new SecretResolution(request.Name, true, value, Type, "process-env", null, false));
    }

    public Task<SecretCollectionResolution> ResolveCollectionAsync(
        SecretCollectionRequest request,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.Equals(Type, "gitlab", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(Type, "gitlab-ci", StringComparison.OrdinalIgnoreCase))
        {
            if (request.Settings is not { Count: > 0 } settings ||
                !settings.TryGetValue("mode", out var mode) ||
                string.IsNullOrWhiteSpace(mode) ||
                string.Equals(mode, "env", StringComparison.OrdinalIgnoreCase))
            {
                // Env is the only GitLab collection mode implemented here.
            }
            else
            {
                return Task.FromResult(new SecretCollectionResolution(
                    false,
                    Type,
                    "gitlab",
                    error: $"GitLab collection mode '{mode}' is unsupported. Use mode env.",
                    failureKind: SecretCollectionFailureKind.UnsupportedCapability));
            }
        }

        if (string.IsNullOrWhiteSpace(request.Prefix) && request.Include is not { Count: > 0 })
        {
            return Task.FromResult(new SecretCollectionResolution(
                false, Type, $"{Type}-environment",
                error: "Environment-backed collections require a prefix or explicit include list.",
                failureKind: SecretCollectionFailureKind.InvalidConfiguration));
        }

        var sourceComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var sourceComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        var selected = new Dictionary<string, (string Name, string Value)>(sourceComparer);
        var processNames = new Dictionary<string, string>(sourceComparer);
        foreach (var pair in Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = pair.Key?.ToString();
            var value = pair.Value?.ToString();
            if (string.IsNullOrWhiteSpace(name) || !IsSelected(name, request, sourceComparer, sourceComparison))
            {
                continue;
            }

            processNames.TryAdd(name, name);
            if (string.IsNullOrWhiteSpace(value) && !IsOptional(name, request, sourceComparer))
            {
                continue;
            }

            selected.TryAdd(name, (processNames[name], value ?? string.Empty));
        }

        if (request.FileEnvironment is { Count: > 0 })
        {
            foreach (var (name, value) in request.FileEnvironment)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(name) ||
                    !IsSelected(name, request, sourceComparer, sourceComparison))
                {
                    continue;
                }

                var hasProcessValue = selected.TryGetValue(name, out var processValue);
                var processValueIsUsable = hasProcessValue && !string.IsNullOrWhiteSpace(processValue.Value);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    var effectiveName = processNames.TryGetValue(name, out var processName)
                        ? processName
                        : name;
                    if (!processValueIsUsable)
                    {
                        selected[name] = (effectiveName, value);
                    }
                }
                else if (IsOptional(name, request, sourceComparer) && !processValueIsUsable)
                {
                    var effectiveName = processNames.TryGetValue(name, out var processName)
                        ? processName
                        : name;
                    selected[name] = (effectiveName, value);
                }
            }
        }

        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in selected.Values)
        {
            cancellationToken.ThrowIfCancellationRequested();
            members.Add(name, value);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new SecretCollectionResolution(true, Type, $"{Type}-environment", members));
    }

    private static bool IsSelected(
        string name,
        SecretCollectionRequest request,
        StringComparer sourceComparer,
        StringComparison sourceComparison)
    {
        var prefix = request.Prefix;
        if (!string.IsNullOrEmpty(prefix) && !name.StartsWith(prefix, sourceComparison))
        {
            return false;
        }

        if (request.Exclude?.Contains(name, sourceComparer) == true)
        {
            return false;
        }

        return request.Include is not { Count: > 0 } ||
            request.Include.Contains(name, sourceComparer);
    }

    private static bool IsOptional(
        string name,
        SecretCollectionRequest request,
        StringComparer sourceComparer) =>
        request.Optional?.Contains(name, sourceComparer) == true;

    private static string? GetEnvironmentValue(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return null;
        }

        var value = Environment.GetEnvironmentVariable(name);
        return !string.IsNullOrWhiteSpace(value) ? value : null;
    }
}
