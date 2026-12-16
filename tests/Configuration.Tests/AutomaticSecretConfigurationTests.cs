namespace Rexo.Configuration.Tests;

using Rexo.Configuration;

[Collection("EnvironmentVariableSensitive")]
public sealed class AutomaticSecretConfigurationTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RepositoryAndPolicySchemasAcceptAutomaticRoutes(bool policy, bool yaml)
    {
        var directory = Path.Join(Path.GetTempPath(), $"rexo-auto-schema-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Join(directory, yaml ? "config.yaml" : "config.json");
        var schema = policy ? "policy.schema.json" : "rexo.schema.json";
        var json = $$"""
            {
              "$schema": "{{schema}}",
              "schemaVersion": "1.0",
              "name": "automatic",
              "secrets": {
                "defaults": { "providerChain": [{ "provider": "auto" }] },
                "providers": { "auto": { "type": "env" } },
                "items": { "key": { "env": "SYNTHETIC_KEY" } },
                "collections": {
                  "application": {
                    "providerChain": [{ "provider": "auto", "prefix": "APP_", "stripPrefix": true }]
                  }
                }
              }
            }
            """;
        var yamlText = $$"""
            $schema: {{schema}}
            schemaVersion: "1.0"
            name: automatic
            secrets:
              defaults:
                providerChain:
                  - provider: auto
              providers:
                auto:
                  type: env
              items:
                key:
                  env: SYNTHETIC_KEY
              collections:
                application:
                  providerChain:
                    - provider: auto
                      prefix: APP_
                      stripPrefix: true
            """;
        try
        {
            await File.WriteAllTextAsync(path, yaml ? yamlText : json);
            var secrets = policy
                ? (await RepoConfigurationLoader.LoadPolicyAsync(path, CancellationToken.None))!.Secrets
                : (await RepoConfigurationLoader.LoadAsync(path, CancellationToken.None)).Secrets;

            Assert.Equal("auto", secrets!.Defaults!.ProviderChain![0].Provider);
            Assert.Equal("env", secrets.Providers!["auto"].Type);
            Assert.Equal("auto", secrets.Collections!["application"].ProviderChain![0].Provider);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepositoryAndPolicySchemasRejectAutomaticNamedProviderTypes(bool policy)
    {
        var directory = Path.Join(Path.GetTempPath(), $"rexo-auto-schema-invalid-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var path = Path.Join(directory, "config.json");
        var schema = policy ? "policy.schema.json" : "rexo.schema.json";
        try
        {
            await File.WriteAllTextAsync(path, $$"""
                {
                  "$schema": "{{schema}}",
                  "schemaVersion": "1.0",
                  "name": "automatic",
                  "secrets": { "providers": { "bad": { "type": "AuTo" } } }
                }
                """);

            if (policy)
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    RepoConfigurationLoader.LoadPolicyAsync(path, CancellationToken.None));
                Assert.Contains("provider: auto", error.Message, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    RepoConfigurationLoader.LoadAsync(path, CancellationToken.None));
                Assert.Contains("provider: auto", error.Message, StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
