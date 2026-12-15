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
        var selected = new Dictionary<string, (string Name, string Value)>(sourceComparer);
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>())
        {
            var name = pair.Key?.ToString();
            var value = pair.Value?.ToString();
            if (string.IsNullOrWhiteSpace(name) || !IsSelected(name, request))
            {
                continue;
            }

            if (names.TryGetValue(name, out var existingName) &&
                !existingName.Equals(name, StringComparison.Ordinal))
            {
                return Task.FromResult(new SecretCollectionResolution(
                    false, Type, $"{Type}-environment",
                    error: $"Environment collection contains ambiguous source names '{existingName}' and '{name}'."));
            }

            names[name] = name;
            if (value is not null && !string.IsNullOrWhiteSpace(value))
            {
                selected[name] = (name, value);
            }
        }

        if (request.FileEnvironment is { Count: > 0 })
        {
            foreach (var (name, value) in request.FileEnvironment)
            {
                if (string.IsNullOrWhiteSpace(name) || !IsSelected(name, request) ||
                    string.IsNullOrWhiteSpace(value))
                {
                    continue;
                }

                if (names.TryGetValue(name, out var existingName) &&
                    !existingName.Equals(name, StringComparison.Ordinal))
                {
                    return Task.FromResult(new SecretCollectionResolution(
                        false, Type, $"{Type}-environment",
                        error: $"Environment collection contains ambiguous source names '{existingName}' and '{name}'."));
                }

                names[name] = name;
                if (!selected.ContainsKey(name))
                {
                    selected[name] = (name, value);
                }
            }
        }

        var members = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in selected.Values)
        {
            members.Add(name, value);
        }

        return Task.FromResult(new SecretCollectionResolution(true, Type, $"{Type}-environment", members));
    }

    private static bool IsSelected(string name, SecretCollectionRequest request)
    {
        var prefix = request.Prefix;
        if (!string.IsNullOrEmpty(prefix) && !name.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        if (request.Exclude?.Contains(name, StringComparer.OrdinalIgnoreCase) == true)
        {
            return false;
        }

        return request.Include is not { Count: > 0 } ||
            request.Include.Contains(name, OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);
    }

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
