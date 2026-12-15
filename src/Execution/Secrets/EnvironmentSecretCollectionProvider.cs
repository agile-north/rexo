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
        if (string.Equals(Type, "gitlab", StringComparison.OrdinalIgnoreCase))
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
                    error: $"GitLab collection mode '{mode}' is unsupported. Use mode env."));
            }
        }

        var members = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>())
        {
            var name = pair.Key?.ToString();
            var value = pair.Value?.ToString();
            if (!string.IsNullOrWhiteSpace(name) && value is not null)
            {
                members.TryAdd(name, value);
            }
        }

        if (request.FileEnvironment is { Count: > 0 })
        {
            foreach (var (name, value) in request.FileEnvironment)
            {
                if (!string.IsNullOrWhiteSpace(value) &&
                    !members.ContainsKey(name))
                {
                    members[name] = value;
                }
            }
        }

        return Task.FromResult(new SecretCollectionResolution(true, Type, $"{Type}-environment", members));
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
