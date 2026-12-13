namespace Rexo.Execution;

using Rexo.Core.Models;

public sealed class CommandRegistry
{
    private readonly Dictionary<string, Func<CommandInvocation, CancellationToken, Task<CommandResult>>> _handlers =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Func<CommandInvocation, CancellationToken, Task<CommandResult>>> _builtinHandlers =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Func<CommandInvocation, CancellationToken, Task<CommandResult>>> _configuredHandlers =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _aliasTargets =
        new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> Names => _handlers.Keys.ToArray();

    public void Register(string name, Func<CommandInvocation, CancellationToken, Task<CommandResult>> handler)
    {
        _handlers[name] = handler;
    }

    public void RegisterBuiltin(string name, Func<CommandInvocation, CancellationToken, Task<CommandResult>> handler)
    {
        _builtinHandlers[name] = handler;
        _handlers[name] = handler;
    }

    public void RegisterConfigured(string name, Func<CommandInvocation, CancellationToken, Task<CommandResult>> handler)
    {
        _configuredHandlers[name] = handler;
        _handlers[name] = handler;
    }

    public void RegisterConfiguredAlias(
        string name,
        string target,
        Func<CommandInvocation, CancellationToken, Task<CommandResult>> handler)
    {
        _aliasTargets[name] = target;
        RegisterConfigured(name, handler);
    }

    public bool TryResolve(string name, out Func<CommandInvocation, CancellationToken, Task<CommandResult>>? handler) =>
        _configuredHandlers.TryGetValue(name, out handler) || _handlers.TryGetValue(name, out handler);

    public bool TryResolveBuiltin(string name, out Func<CommandInvocation, CancellationToken, Task<CommandResult>>? handler) =>
        _builtinHandlers.TryGetValue(name, out handler);

    public bool TryResolveConfigured(string name, out Func<CommandInvocation, CancellationToken, Task<CommandResult>>? handler) =>
        _configuredHandlers.TryGetValue(name, out handler);

    public bool TryGetAliasTarget(string name, out string target)
    {
        if (_aliasTargets.TryGetValue(name, out var aliasTarget))
        {
            target = aliasTarget;
            return true;
        }

        target = string.Empty;
        return false;
    }
}
