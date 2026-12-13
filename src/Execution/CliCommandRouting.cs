namespace Rexo.Execution;

public enum CliRootCommand
{
    Configured,
    Capabilities,
    Check,
    Completion,
    Config,
    Doctor,
    Environment,
    Explain,
    Graph,
    Help,
    Init,
    List,
    New,
    Policies,
    Promote,
    Restore,
    Run,
    Ui,
    Update,
    Version,
}

public static class CliCommandRouting
{
    private static readonly string[] RootCommandNames = Enum.GetValues<CliRootCommand>()
        .Where(route => route != CliRootCommand.Configured)
        .Select(route => route.ToString().ToLowerInvariant())
        .ToArray();

    public static IReadOnlyList<string> RootCommands => RootCommandNames;

    public static CliRootCommand Resolve(string command)
    {
        return Enum.TryParse<CliRootCommand>(command, ignoreCase: true, out var route) &&
            Enum.IsDefined(route) &&
            string.Equals(command, route.ToString(), StringComparison.OrdinalIgnoreCase)
                ? route
                : CliRootCommand.Configured;
    }

    public static bool RequiresRunPrefix(string commandName, bool configuredCommandAvailable = false)
    {
        var firstWord = commandName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        if (firstWord is null)
        {
            return false;
        }

        var rootCommand = Resolve(firstWord);
        return rootCommand != CliRootCommand.Configured &&
            !(rootCommand == CliRootCommand.Version && configuredCommandAvailable);
    }
}
