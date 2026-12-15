namespace Rexo.Execution.Secrets;

using System.Text.Json;
using Rexo.Core.Abstractions;
using Rexo.Core.Models;

internal sealed class ExecSecretProvider : ISecretProvider, ISecretCollectionProvider
{
    private readonly Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>?, CancellationToken, Task<PrivateSecretProcess.Result>> _runProcess;

    public ExecSecretProvider()
        : this(PrivateSecretProcess.RunAsync)
    {
    }

    internal ExecSecretProvider(
        Func<string, IReadOnlyList<string>, IReadOnlyDictionary<string, string>?, CancellationToken, Task<PrivateSecretProcess.Result>> runProcess)
    {
        _runProcess = runProcess;
    }

    public string Type => "exec";

    public async Task<SecretCollectionResolution> ResolveCollectionAsync(
        SecretCollectionRequest request,
        CancellationToken cancellationToken)
    {
        var settings = request.Settings ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!settings.TryGetValue("command", out var command) || string.IsNullOrWhiteSpace(command))
        {
            return new(false, Type, Type, error: "Exec collection provider requires settings.command.",
                failureKind: SecretCollectionFailureKind.InvalidConfiguration);
        }

        settings.TryGetValue("args", out var rawArgs);
        settings.TryGetValue("arguments", out var argumentsAlias);
        if (!string.IsNullOrWhiteSpace(rawArgs) &&
            !string.IsNullOrWhiteSpace(argumentsAlias) &&
            !string.Equals(rawArgs, argumentsAlias, StringComparison.Ordinal))
        {
            return new(false, Type, Type, error: "Exec collection args and arguments settings conflict.",
                failureKind: SecretCollectionFailureKind.InvalidConfiguration);
        }

        if (string.IsNullOrWhiteSpace(rawArgs))
        {
            rawArgs = argumentsAlias;
        }

        if (!TryParseCollectionArguments(rawArgs, out var parsedArgs))
        {
            return new(false, Type, Type, error: "Exec collection arguments are malformed.",
                failureKind: SecretCollectionFailureKind.InvalidConfiguration);
        }

        var selectorReferenced = parsedArgs.Any(arg => arg.Contains("{selector}", StringComparison.Ordinal));
        var args = SecretProcessRunner.MaterializeArguments(parsedArgs, request.Selector, request.Name, out _).ToList();
        var appendSelector = true;
        if (settings.TryGetValue("appendSelector", out var appendSelectorRaw) &&
            !bool.TryParse(appendSelectorRaw, out appendSelector))
        {
            return new(false, Type, Type, error: "Exec collection appendSelector must be a boolean.",
                failureKind: SecretCollectionFailureKind.InvalidConfiguration);
        }

        settings.TryGetValue("valuePath", out var valuePath);
        if (valuePath is not null &&
            (string.IsNullOrWhiteSpace(valuePath) ||
             valuePath.Split('.').Any(string.IsNullOrWhiteSpace)))
        {
            return new(false, Type, Type, error: "Exec collection valuePath contains an empty path segment.",
                failureKind: SecretCollectionFailureKind.InvalidConfiguration);
        }

        if (appendSelector && !selectorReferenced && !string.IsNullOrWhiteSpace(request.Selector))
        {
            args.Add(request.Selector);
        }

        var processResult = await _runProcess(command, args, null, cancellationToken);
        if (!processResult.Started)
        {
            return new(false, Type, Type, error: "Exec collection command could not be started.",
                failureKind: SecretCollectionFailureKind.ProviderUnavailable);
        }

        if (processResult.OutputLimitExceeded)
        {
            return new(false, Type, Type, error: "Exec collection command exceeded the output limit.",
                failureKind: SecretCollectionFailureKind.MalformedResponse);
        }

        if (processResult.ExitCode != 0 || processResult.StandardOutput is null)
        {
            return new(false, Type, Type, error: $"Exec collection command failed with exit code {processResult.ExitCode}.",
                failureKind: SecretCollectionFailureKind.ProviderUnavailable);
        }

        return ParseCollection(processResult.StandardOutput, valuePath);
    }

    private static bool TryParseCollectionArguments(string? rawArgs, out IReadOnlyList<string> arguments)
    {
        arguments = [];
        if (string.IsNullOrWhiteSpace(rawArgs))
        {
            return true;
        }

        var trimmed = rawArgs.Trim();
        if (trimmed.Length > 0 && trimmed[0] == '[')
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                {
                    return false;
                }

                var parsed = new List<string>();
                foreach (var value in document.RootElement.EnumerateArray())
                {
                    if (value.ValueKind != JsonValueKind.String)
                    {
                        return false;
                    }

                    parsed.Add(value.GetString()!);
                }

                arguments = parsed;
                return true;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        if (!HasBalancedQuotes(trimmed))
        {
            return false;
        }

        arguments = SecretProcessRunner.ParseArguments(trimmed);
        return true;
    }

    private static bool HasBalancedQuotes(string value)
    {
        var quote = false;
        foreach (var character in value)
        {
            if (character == '"')
            {
                quote = !quote;
            }
        }

        return !quote;
    }

    internal static SecretCollectionResolution ParseCollection(string json, string? path)
    {
        if (path is not null &&
            (string.IsNullOrWhiteSpace(path) || path.Split('.').Any(string.IsNullOrWhiteSpace)))
        {
            return new(false, "exec", "exec", error: "Exec collection valuePath contains an empty path segment.",
                failureKind: SecretCollectionFailureKind.InvalidConfiguration);
        }

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (ContainsDuplicateProperties(doc.RootElement))
            {
                return new(false, "exec", "exec", error: "Exec collection response contains duplicate JSON properties.",
                    failureKind: SecretCollectionFailureKind.MalformedResponse);
            }

            var element = doc.RootElement;
            if (!string.IsNullOrWhiteSpace(path))
            {
                var segments = path.Split('.');
                if (segments.Any(string.IsNullOrWhiteSpace))
                {
                    return new(false, "exec", "exec", error: "Exec collection valuePath contains an empty path segment.",
                        failureKind: SecretCollectionFailureKind.InvalidConfiguration);
                }

                foreach (var segment in segments)
                {
                    if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(segment, out element))
                    {
                        return new(false, "exec", "exec", error: "Exec collection valuePath does not identify an object.",
                            failureKind: SecretCollectionFailureKind.InvalidConfiguration);
                    }
                }

            }

            if (element.ValueKind != JsonValueKind.Object)
            {
                return new(false, "exec", "exec", error: "Exec collection response must be an object of strings.",
                    failureKind: SecretCollectionFailureKind.MalformedResponse);
            }

            var members = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in element.EnumerateObject())
            {
                if (string.IsNullOrWhiteSpace(property.Name) ||
                    property.Value.ValueKind != JsonValueKind.String ||
                    !members.TryAdd(property.Name, property.Value.GetString()!))
                {
                    return new(false, "exec", "exec", error: "Exec collection response contains an invalid or duplicate member.",
                        failureKind: SecretCollectionFailureKind.MalformedResponse);
                }
            }

            return new(true, "exec", "exec", members);
        }
        catch (JsonException)
        {
            return new(false, "exec", "exec", error: "Exec collection response is not valid JSON.",
                failureKind: SecretCollectionFailureKind.MalformedResponse);
        }
    }

    private static bool ContainsDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name) || ContainsDuplicateProperties(property.Value))
                {
                    return true;
                }
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            return element.EnumerateArray().Any(ContainsDuplicateProperties);
        }

        return false;
    }

    public async Task<SecretResolution> ResolveAsync(SecretRequest request, CancellationToken cancellationToken)
    {
        var settings = request.Settings ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!settings.TryGetValue("command", out var command) || string.IsNullOrWhiteSpace(command))
        {
            return new SecretResolution(
                request.Name,
                false,
                null,
                Type,
                "exec",
                "Exec provider requires settings.command.");
        }

        settings.TryGetValue("args", out var rawArgs);
        if (string.IsNullOrWhiteSpace(rawArgs) && settings.TryGetValue("arguments", out var arguments))
        {
            rawArgs = arguments;
        }

        var parsedArgs = SecretProcessRunner.ParseArguments(rawArgs);
        var materializedArgs = SecretProcessRunner.MaterializeArguments(parsedArgs, request.Selector, request.Name, out var selectorReferenced).ToList();

        var appendSelector = !settings.TryGetValue("appendSelector", out var appendSelectorRaw)
            || !string.Equals(appendSelectorRaw, "false", StringComparison.OrdinalIgnoreCase);

        if (appendSelector && !selectorReferenced && !string.IsNullOrWhiteSpace(request.Selector))
        {
            materializedArgs.Add(request.Selector);
        }

        var processResult = await SecretProcessRunner.RunAsync(command, materializedArgs, cancellationToken);
        if (!processResult.Success)
        {
            return new SecretResolution(
                request.Name,
                false,
                null,
                Type,
                "exec",
                processResult.Error ?? $"Exec provider command failed with exit code {processResult.ExitCode}.");
        }

        var mode = settings.TryGetValue("mode", out var modeValue)
            ? modeValue
            : "raw";

        string? secretValue;
        if (string.Equals(mode, "json", StringComparison.OrdinalIgnoreCase))
        {
            settings.TryGetValue("valuePath", out var valuePath);
            secretValue = TryExtractJsonValue(processResult.Stdout, valuePath ?? "value");
            if (string.IsNullOrWhiteSpace(secretValue))
            {
                return new SecretResolution(
                    request.Name,
                    false,
                    null,
                    Type,
                    "exec",
                    "Exec provider JSON mode could not resolve a value from command output.");
            }
        }
        else
        {
            secretValue = processResult.Stdout.Trim();
        }

        return new SecretResolution(
            request.Name,
            !string.IsNullOrWhiteSpace(secretValue),
            secretValue,
            Type,
            "exec");
    }

    private static string? TryExtractJsonValue(string json, string path)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var element = doc.RootElement;
            var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            foreach (var segment in segments)
            {
                if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(segment, out element))
                {
                    return null;
                }
            }

            return element.ValueKind switch
            {
                JsonValueKind.String => element.GetString(),
                JsonValueKind.Number => element.GetRawText(),
                JsonValueKind.True => bool.TrueString.ToLowerInvariant(),
                JsonValueKind.False => bool.FalseString.ToLowerInvariant(),
                _ => element.ToString(),
            };
        }
        catch
        {
            return null;
        }
    }
}
