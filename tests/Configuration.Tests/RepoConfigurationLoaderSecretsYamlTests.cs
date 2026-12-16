namespace Rexo.Configuration.Tests;

using Rexo.Configuration;
using Rexo.Configuration.Models;

[Collection("EnvironmentVariableSensitive")]
public sealed class RepoConfigurationLoaderSecretsYamlTests
{
    [Fact]
    public async Task LoadAsyncParsesSecretCollectionsInYaml()
    {
        var dir = Path.Join(Path.GetTempPath(), $"rexo-yaml-collections-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var configPath = Path.Join(dir, "rexo.yml");
        await File.WriteAllTextAsync(
            configPath,
            """
            $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
            schemaVersion: "1.0"
            name: yaml-collections-sample
            aliases: {}
            secrets:
              collections:
                application:
                  provider: 1password
                  selector: "<environment-id>"
                  prefix: APP_
                  stripPrefix: true
                  include: [APP_DATABASE_PASSWORD]
                  exclude: [APP_DATABASE_USERNAME]
                  required: false
                  mapToEnv: true
                  exposeInTemplates: true
            """);

        try
        {
            var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);
            var collection = config.Secrets?.Collections?["application"];

            Assert.NotNull(collection);
            Assert.Equal("1password", collection!.Provider);
            Assert.Equal("<environment-id>", collection.Selector);
            Assert.True(collection.StripPrefix);
            Assert.True(collection.MapToEnv);
            Assert.True(collection.ExposeInTemplates);
            Assert.Equal(["APP_DATABASE_PASSWORD"], collection.Include);
            Assert.Equal(["APP_DATABASE_USERNAME"], collection.Exclude);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }

    [Fact]
    public async Task LoadAsyncRejectsConflictingCollectionProviderConfiguration()
    {
        var dir = Path.Join(Path.GetTempPath(), $"rexo-yaml-invalid-collections-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var configPath = Path.Join(dir, "rexo.yml");
        await File.WriteAllTextAsync(
            configPath,
            """
            $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
            schemaVersion: "1.0"
            name: invalid-yaml-collections
            aliases: {}
            secrets:
              collections:
                application:
                  provider: env
                  providerChain:
                    - provider: exec
            """);

        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(
                () => RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None));
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }

    [Fact]
    public void ApplyEnvironmentRetainsRepositoryCollectionsAndReplacesSameNameCollection()
    {
        var repositoryCollection = new RepoSecretCollectionConfig
        {
            Provider = "env",
            Prefix = "DEFAULT_",
            StripPrefix = true,
        };
        var environmentCollection = new RepoSecretCollectionConfig
        {
            Provider = "env",
            Prefix = "PROD_",
            StripPrefix = true,
        };
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["application"] = repositoryCollection,
                    ["shared"] = new() { Provider = "env", Include = ["SHARED_KEY"] },
                },
            },
            Environments = new Dictionary<string, RepoEnvironmentConfig>
            {
                ["production"] = new()
                {
                    Secrets = new RepoSecretsConfig
                    {
                        Collections = new Dictionary<string, RepoSecretCollectionConfig>
                        {
                            ["application"] = environmentCollection,
                        },
                    },
                },
            },
        };

        var applied = RepoConfigurationLoader.ApplyEnvironment(config, "production");

        Assert.Same(repositoryCollection, applied.BaseSecrets!.Collections!["application"]);
        Assert.Same(environmentCollection, applied.Secrets!.Collections!["application"]);
        Assert.True(applied.EnvironmentSpecificSecretCollectionNames!.Contains("application"));
        Assert.False(applied.EnvironmentSpecificSecretCollectionNames.Contains("shared"));
    }

    [Fact]
    public async Task LoadAsyncParsesYamlSecretsContract()
    {
        var originalOverlay = Environment.GetEnvironmentVariable("REXO_OVERLAY");
        Environment.SetEnvironmentVariable("REXO_OVERLAY", null);

        var dir = Path.Join(Path.GetTempPath(), $"rexo-yaml-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var configPath = Path.Join(dir, "rexo.yml");

        await File.WriteAllTextAsync(
            configPath,
            """
            $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
            schemaVersion: "1.0"
            name: yaml-secrets-sample
            commands:
              run:
                description: Run
                options: {}
                steps:
                  - run: echo hi
            aliases: {}
            secrets:
              defaults:
                provider: env
                required: true
                cache:
                  enabled: false
            """);

        try
        {
            var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);

            Assert.NotNull(config.Secrets);
            Assert.Equal("env", config.Secrets!.Defaults!.Provider);
            Assert.True(config.Secrets.Defaults.Required);
            Assert.Equal(false, config.Secrets.Defaults.Cache!.Enabled);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REXO_OVERLAY", originalOverlay);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }

    [Fact]
    public async Task LoadAsyncParsesJsonSecretsProvidersAndItems()
    {
        var originalOverlay = Environment.GetEnvironmentVariable("REXO_OVERLAY");
        Environment.SetEnvironmentVariable("REXO_OVERLAY", null);

        var dir = Path.Join(Path.GetTempPath(), $"rexo-json-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var configPath = Path.Join(dir, "rexo.json");

        await File.WriteAllTextAsync(
            configPath,
            """
            {
              "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
              "schemaVersion": "1.0",
              "name": "json-secrets-sample",
              "commands": {
                "run": {
                  "description": "Run",
                  "options": {},
                  "steps": [
                    { "run": "echo hi" }
                  ]
                }
              },
              "aliases": {},
              "secrets": {
                "defaults": {
                  "provider": "exec",
                  "required": true
                },
                "providers": {
                  "shared": {
                    "type": "exec",
                    "settings": {
                      "command": "pwsh"
                    }
                  }
                },
                "items": {
                  "demo": {
                    "providerRef": "shared",
                    "selector": "abc",
                    "settings": {
                      "mode": "raw"
                    }
                  }
                }
              }
            }
            """);

        try
        {
            var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);

            Assert.NotNull(config.Secrets);
            Assert.NotNull(config.Secrets!.Providers);
            Assert.True(config.Secrets.Providers!.ContainsKey("shared"));
            Assert.NotNull(config.Secrets.Items);
            Assert.True(config.Secrets.Items!.ContainsKey("demo"));
            Assert.Equal("shared", config.Secrets.Items["demo"].ProviderRef);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REXO_OVERLAY", originalOverlay);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }

    [Fact]
    public async Task LoadAsyncParsesYamlSecretsProviderChain()
    {
        var originalOverlay = Environment.GetEnvironmentVariable("REXO_OVERLAY");
        Environment.SetEnvironmentVariable("REXO_OVERLAY", null);

        var dir = Path.Join(Path.GetTempPath(), $"rexo-yaml-secrets-chain-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var configPath = Path.Join(dir, "rexo.yml");

        await File.WriteAllTextAsync(
            configPath,
            """
            $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
            schemaVersion: "1.0"
            name: yaml-secrets-chain-sample
            commands:
              run:
                description: Run
                options: {}
                steps:
                  - run: echo hi
            aliases: {}
            secrets:
              defaults:
                providerChain:
                  - runtime: local
                    providerRef: localExec
                  - runtime: ci
                    provider: env
              providers:
                localExec:
                  type: exec
                  settings:
                    command: pwsh
              items:
                chainSecret:
                  required: true
            """);

        try
        {
            var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);

            Assert.NotNull(config.Secrets);
            Assert.NotNull(config.Secrets!.Defaults!.ProviderChain);
            Assert.Equal(2, config.Secrets.Defaults.ProviderChain!.Count);
            Assert.Equal("local", config.Secrets.Defaults.ProviderChain[0].Runtime);
            Assert.Equal("localExec", config.Secrets.Defaults.ProviderChain[0].ProviderRef);
            Assert.Equal("ci", config.Secrets.Defaults.ProviderChain[1].Runtime);
            Assert.Equal("env", config.Secrets.Defaults.ProviderChain[1].Provider);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REXO_OVERLAY", originalOverlay);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }

    [Fact]
    public async Task LoadAsyncAcceptsAwxAndAnsibleProviderRuntimeSelectors()
    {
        var originalOverlay = Environment.GetEnvironmentVariable("REXO_OVERLAY");
        Environment.SetEnvironmentVariable("REXO_OVERLAY", null);

        var dir = Path.Join(Path.GetTempPath(), $"rexo-yaml-automation-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var configPath = Path.Join(dir, "rexo.yml");

        await File.WriteAllTextAsync(
            configPath,
            """
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: yaml-automation-secrets
                commands:
                  run:
                    description: Run
                    steps:
                      - run: echo hi
                secrets:
                  defaults:
                    providerChain:
                      - provider: awx
                        runtime: awx
                      - provider: ansible
                        runtime: ansible
                  collections:
                    application:
                      providerChain:
                        - provider: awx
                          runtime: awx
                          prefix: APP_
                        - provider: ansible
                          runtime: ansible
                          include:
                            - API_KEY
                """);

        try
        {
            var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);

            var defaultProviderChain = config.Secrets?.Defaults?.ProviderChain;
            Assert.NotNull(defaultProviderChain);
            var applicationProviderChain = config.Secrets?.Collections?["application"].ProviderChain;
            Assert.NotNull(applicationProviderChain);
            Assert.Equal("awx", defaultProviderChain[0].Provider);
            Assert.Equal("awx", defaultProviderChain[0].Runtime);
            Assert.Equal("ansible", defaultProviderChain[1].Provider);
            Assert.Equal("ansible", defaultProviderChain[1].Runtime);
            Assert.Equal("awx", applicationProviderChain[0].Provider);
            Assert.Equal("ansible", applicationProviderChain[1].Runtime);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REXO_OVERLAY", originalOverlay);
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }

    [Fact]
    public async Task LoadPolicyAsyncAcceptsAwxAndAnsibleProviderRuntimeSelectors()
    {
        var dir = Path.Join(Path.GetTempPath(), $"rexo-policy-automation-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var policyPath = Path.Join(dir, "policy.yaml");

        await File.WriteAllTextAsync(
            policyPath,
            """
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/policy.schema.json
                schemaVersion: "1.0"
                name: automation-secrets-policy
                secrets:
                  defaults:
                    providerChain:
                      - provider: awx
                        runtime: awx
                      - provider: ansible
                        runtime: ansible
                """);

        try
        {
            var policy = await RepoConfigurationLoader.LoadPolicyAsync(policyPath, CancellationToken.None);

            Assert.NotNull(policy?.Secrets?.Defaults?.ProviderChain);
            var routes = policy!.Secrets!.Defaults!.ProviderChain!;
            Assert.Equal("awx", routes[0].Runtime);
            Assert.Equal("ansible", routes[1].Runtime);
        }
        finally
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, true);
            }
        }
    }
}
