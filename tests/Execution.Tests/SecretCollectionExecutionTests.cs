namespace Rexo.Execution.Tests;

using Rexo.Configuration.Models;
using Rexo.Execution.Secrets;

[Collection("EnvVar Mutation Sequential")]
public sealed class SecretCollectionExecutionTests
{
    [Fact]
    public async Task EnvironmentCollectionFiltersPrefixStripsAndMapsValues()
    {
        var prefix = "REXO_COLLECTION_TEST_";
        var original = Environment.GetEnvironmentVariable(prefix + "DATABASE_PASSWORD");
        Environment.SetEnvironmentVariable(prefix + "DATABASE_PASSWORD", "collection-secret");
        try
        {
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["application"] = new()
                        {
                            Prefix = prefix,
                            StripPrefix = true,
                            MapToEnv = true,
                            ExposeInTemplates = true,
                        },
                    },
                },
            };
            var resolver = new ConfigSecretResolver(
                config,
                new Dictionary<string, string>(),
                SecretProviderRegistry.CreateDefault());

            var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.True(preflight.Success);
            Assert.Equal("collection-secret", await resolver.GetSecretValueAsync("DATABASE_PASSWORD", CancellationToken.None));
            Assert.Equal("collection-secret", preflight.MappedEnvironment["DATABASE_PASSWORD"]);
            Assert.Equal("collection-secret", preflight.ResolvedValues["DATABASE_PASSWORD"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(prefix + "DATABASE_PASSWORD", original);
        }
    }

    [Fact]
    public async Task EnvironmentCollectionRejectsUnrestrictedAmbientImport()
    {
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["everything"] = new() { Provider = "env" },
                },
            },
        };
        var resolver = new ConfigSecretResolver(
            config,
            new Dictionary<string, string>(),
            SecretProviderRegistry.CreateDefault());

        var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(preflight.Success);
        Assert.Contains(preflight.Errors, error => error.Message.Contains("requires a prefix or include list", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExplicitItemOverridesCollectionMember()
    {
        var original = Environment.GetEnvironmentVariable("OVERRIDE_API_KEY");
        Environment.SetEnvironmentVariable("OVERRIDE_API_KEY", "override-secret");
        try
        {
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["application"] = new()
                        {
                            Include = ["OVERRIDE_API_KEY"],
                            MapToEnv = true,
                        },
                    },
                    Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["OVERRIDE_API_KEY"] = new()
                        {
                            Provider = "env",
                            Env = "OVERRIDE_API_KEY",
                            MapToEnv = "OVERRIDE_API_KEY",
                        },
                    },
                },
            };
            var resolver = new ConfigSecretResolver(
                config,
                new Dictionary<string, string>(),
                SecretProviderRegistry.CreateDefault());

            var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.True(preflight.Success);
            Assert.Equal("override-secret", preflight.MappedEnvironment["OVERRIDE_API_KEY"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable("OVERRIDE_API_KEY", original);
        }
    }

    [Fact]
    public void OnePasswordCollectionJsonParsingPreservesValues()
    {
        var result = OnePasswordSecretProvider.ParseEnvironmentJson(
            """[{"name":"API_KEY","value":"  secret  ","concealed":true},{"name":"MULTILINE","value":"line1\nline2","concealed":false}]""",
            "1password");

        Assert.True(result.Success);
        Assert.Equal("  secret  ", result.Members!["API_KEY"]);
        Assert.Equal("line1\nline2", result.Members["MULTILINE"]);
    }

    [Fact]
    public void OnePasswordCollectionJsonParsingRejectsDuplicates()
    {
        var result = OnePasswordSecretProvider.ParseEnvironmentJson(
            """[{"name":"API_KEY","value":"one","concealed":true},{"name":"api_key","value":"two","concealed":false}]""",
            "1password");

        Assert.False(result.Success);
        Assert.Null(result.Members);
        Assert.DoesNotContain("one", result.Error ?? string.Empty, StringComparison.Ordinal);
    }
}
