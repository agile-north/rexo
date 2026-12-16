namespace Rexo.Execution.Secrets;

using Rexo.Core.Abstractions;

public sealed class SecretProviderRegistry
{
    private readonly Dictionary<string, ISecretProvider> _providers = new(StringComparer.OrdinalIgnoreCase);

    public static SecretProviderRegistry CreateDefault()
    {
        var registry = new SecretProviderRegistry();
        registry.Register(new EnvironmentSecretCollectionProvider("env"));
        registry.Register(new EnvironmentSecretCollectionProvider("github-actions"));
        registry.Register(new EnvironmentSecretCollectionProvider("azure-devops"));
        registry.Register(new EnvironmentSecretCollectionProvider("gitlab-ci"));
        registry.Register(new EnvironmentSecretCollectionProvider("gitlab"));
        registry.Register(new EnvironmentSecretCollectionProvider("awx"));
        registry.Register(new EnvironmentSecretCollectionProvider("ansible"));
        registry.Register(new ExecSecretProvider());
        registry.Register(new OnePasswordSecretProvider());
        registry.Register(new GitLabSecretProvider());
        registry.Register(new GitHubActionsSecretProvider());
        registry.Register(new AzureDevOpsSecretProvider());
        registry.Register(new GitLabCiSecretProvider());
        return registry;
    }

    public void Register(ISecretProvider provider)
    {
        _providers[provider.Type] = provider;
    }

    public bool TryResolve(string type, out ISecretProvider? provider)
    {
        if (string.IsNullOrWhiteSpace(type))
        {
            provider = null;
            return false;
        }

        return _providers.TryGetValue(type, out provider);
    }
}
