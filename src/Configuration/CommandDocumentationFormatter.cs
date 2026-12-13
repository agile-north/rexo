namespace Rexo.Configuration;

using System.Text;
using System.Text.Json;
using Rexo.Configuration.Models;

public static class CommandDocumentationFormatter
{
    private static readonly HashSet<string> BuiltinCommandRoots = new(StringComparer.OrdinalIgnoreCase)
    {
        "capabilities", "check", "completion", "config", "doctor", "environment",
        "explain", "graph", "help", "init", "list", "new", "policies", "promote",
        "restore", "run", "ui", "update", "version",
    };

    public static string BuildUsage(string commandName, RepoCommandConfig command)
    {
        ArgumentNullException.ThrowIfNull(command);

        var firstWord = commandName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        var invocation = firstWord is not null && BuiltinCommandRoots.Contains(firstWord)
            ? $"rx run {commandName}"
            : $"rx {commandName}";
        var usage = new StringBuilder(invocation);

        if (command.Args is { Count: > 0 })
        {
            foreach (var (argumentName, argument) in command.Args)
            {
                _ = usage.Append(argument.Required
                    ? $" <{argumentName}>"
                    : $" [<{argumentName}>]");
            }
        }

        foreach (var (optionName, option) in command.Options)
        {
            var optionUsage = IsBooleanOption(option.Type)
                ? $" [--{optionName}]"
                : $" [--{optionName} <value>]";
            _ = usage.Append(optionUsage);
        }

        return usage.ToString();
    }

    public static string FormatArgument(string name, RepoArgConfig argument)
    {
        var required = argument.Required ? "required" : "optional";
        return $"{name} ({required}): {argument.Description ?? string.Empty}";
    }

    public static string FormatOption(string name, RepoOptionConfig option)
    {
        var defaultValue = option.Default is { } value
            ? $" [default: {FormatDefault(value)}]"
            : string.Empty;
        var allowed = option.Allowed is { Length: > 0 }
            ? $" [allowed: {string.Join(", ", option.Allowed)}]"
            : string.Empty;
        var description = string.IsNullOrWhiteSpace(option.Description)
            ? string.Empty
            : $": {option.Description}";
        return $"--{name} ({option.Type}){defaultValue}{allowed}{description}";
    }

    public static bool IsBooleanOption(string type) =>
        type.Equals("bool", StringComparison.OrdinalIgnoreCase) ||
        type.Equals("boolean", StringComparison.OrdinalIgnoreCase);

    private static string FormatDefault(JsonElement value) =>
        value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : value.ToString();
}
