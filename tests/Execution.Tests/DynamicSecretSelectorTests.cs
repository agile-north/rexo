namespace Rexo.Execution.Tests;

using System.Text.Json;
using Rexo.Configuration;
using Rexo.Configuration.Models;
using Rexo.Core.Abstractions;
using Rexo.Core.Environment;
using Rexo.Core.Models;
using Rexo.Execution.Secrets;
using Rexo.Templating;
using Rexo.Versioning;

[Collection("EnvVar Mutation Sequential")]
public sealed class DynamicSecretSelectorTests
{
    private static readonly CiInfo Local = new(false, null, null, null, false);
    private static readonly string[] VaultArguments = ["kv", "get", "-format=json", "{selector}"];
    private const string Input = "REXO_DYNAMIC_SELECTOR_TEST_INPUT";
    private const string Fallback = "REXO_DYNAMIC_SELECTOR_TEST_FALLBACK";

    [Fact]
    public async Task SameCollectionConfigurationSelectsIndependentSources()
    {
        var provider = new RecordingProvider();
        var config = CollectionConfig("{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}");
        var authored = config.Secrets!.Collections!["application"].Selector;
        var registry = Registry(provider);

        using var first = new ConfigSecretResolver(config, Files((Input, "source-a")), registry, Local);
        var firstResult = await first.PreflightRequiredAsync(CancellationToken.None);
        using var second = new ConfigSecretResolver(config, Files((Input, "source-b")), registry, Local);
        var secondResult = await second.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(firstResult.Success);
        Assert.True(secondResult.Success);
        Assert.Equal(["source-a", "source-b"], provider.CollectionSelectors);
        Assert.Equal("value-source-a", firstResult.MappedEnvironment["API_KEY"]);
        Assert.Equal("value-source-b", secondResult.MappedEnvironment["API_KEY"]);
        Assert.False(secondResult.MappedEnvironment.ContainsKey("OPTIONAL_KEY"));
        Assert.Equal(authored, config.Secrets.Collections["application"].Selector);
        Assert.DoesNotContain("source-a", JsonSerializer.Serialize(firstResult), StringComparison.Ordinal);
        Assert.DoesNotContain("value-source-a", JsonSerializer.Serialize(firstResult), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("yaml")]
    [InlineData("json")]
    public async Task LoadedConfigurationIsPortableAcrossSourceInputs(string format)
    {
        var root = Path.Join(Path.GetTempPath(), $"rexo-selectors-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var originalInput = Environment.GetEnvironmentVariable(Input);
        var originalFallback = Environment.GetEnvironmentVariable(Fallback);
        try
        {
            var path = Path.Join(root, $"rexo.{format}");
            var content = format == "yaml"
                ? """
                  $schema: rexo.schema.json
                  schemaVersion: "1.0"
                  name: portable
                  secrets:
                    collections:
                      application:
                        provider: 1password
                        selector: "{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT ?? env.REXO_DYNAMIC_SELECTOR_TEST_FALLBACK}}"
                        include: [API_KEY, OPTIONAL_KEY]
                        optional: [OPTIONAL_KEY]
                        mapToEnv: true
                  """
                : """
                  {
                    "$schema": "rexo.schema.json",
                    "schemaVersion": "1.0",
                    "name": "portable",
                    "secrets": { "collections": { "application": {
                      "provider": "1password",
                      "selector": "{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT ?? env.REXO_DYNAMIC_SELECTOR_TEST_FALLBACK}}",
                      "include": ["API_KEY", "OPTIONAL_KEY"],
                      "optional": ["OPTIONAL_KEY"],
                      "mapToEnv": true
                    } } }
                  }
                  """;
            await File.WriteAllTextAsync(path, content);
            var config = await RepoConfigurationLoader.LoadAsync(path, CancellationToken.None);
            var provider = new RecordingProvider("1password");
            var registry = Registry(provider);
            Environment.SetEnvironmentVariable(Input, "source-a");
            Environment.SetEnvironmentVariable(Fallback, "source-b");
            using var first = new ConfigSecretResolver(config, RepositoryEnvironmentFiles.Load(root), registry, Local);
            var a = await first.PreflightRequiredAsync(CancellationToken.None);
            Environment.SetEnvironmentVariable(Input, null);
            using var second = new ConfigSecretResolver(config, RepositoryEnvironmentFiles.Load(root), registry, Local);
            var b = await second.PreflightRequiredAsync(CancellationToken.None);

            Assert.True(a.Success);
            Assert.True(b.Success);
            Assert.Equal(["source-a", "source-b"], provider.CollectionSelectors);
            Assert.Equal("value-source-a", a.MappedEnvironment["API_KEY"]);
            Assert.Equal("value-source-b", b.MappedEnvironment["API_KEY"]);
            Assert.False(b.MappedEnvironment.ContainsKey("OPTIONAL_KEY"));
            Assert.Equal(content, await File.ReadAllTextAsync(path));
            Assert.DoesNotContain("source-b", JsonSerializer.Serialize(b), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Input, originalInput);
            Environment.SetEnvironmentVariable(Fallback, originalFallback);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SelectorInputsUseRepositoryEnvironmentPrecedenceAndRespectDisabledFiles()
    {
        var root = Path.Join(Path.GetTempPath(), $"rexo-selector-env-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(root, ".rexo"));
        var original = Environment.GetEnvironmentVariable(Input);
        try
        {
            Environment.SetEnvironmentVariable(Input, null);
            await File.WriteAllTextAsync(Path.Join(root, ".env"), $"{Input}=root-source");
            await File.WriteAllTextAsync(Path.Join(root, ".rexo", ".env"), $"{Input}=nested-source");
            var provider = new RecordingProvider();
            var registry = Registry(provider);
            var config = CollectionConfig("{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}");
            using (var nested = new ConfigSecretResolver(config, RepositoryEnvironmentFiles.Load(root), registry, Local))
            {
                Assert.True((await nested.PreflightRequiredAsync(CancellationToken.None)).Success);
            }
            File.Delete(Path.Join(root, ".rexo", ".env"));
            using (var rootOnly = new ConfigSecretResolver(config, RepositoryEnvironmentFiles.Load(root), registry, Local))
            {
                Assert.True((await rootOnly.PreflightRequiredAsync(CancellationToken.None)).Success);
            }
            using (var disabled = new ConfigSecretResolver(config, RepositoryEnvironmentFiles.Load(root, false), registry, Local))
            {
                Assert.False((await disabled.PreflightRequiredAsync(CancellationToken.None)).Success);
            }
            Environment.SetEnvironmentVariable(Input, "process-source");
            using (var process = new ConfigSecretResolver(config, RepositoryEnvironmentFiles.Load(root), registry, Local))
            {
                Assert.True((await process.PreflightRequiredAsync(CancellationToken.None)).Success);
            }
            Assert.Equal(["nested-source", "root-source", "process-source"], provider.CollectionSelectors);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Input, original);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SelectorInputIsNotInheritedByIsolatedCommand()
    {
        var root = Path.Join(Path.GetTempPath(), $"rexo-selector-isolation-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var original = Environment.GetEnvironmentVariable(Input);
        try
        {
            Environment.SetEnvironmentVariable(Input, "sensitive-source");
            var shellCommand = OperatingSystem.IsWindows()
                ? "if defined REXO_DYNAMIC_SELECTOR_TEST_INPUT (echo LEAK) else (echo CLEAN) & if defined API_KEY (echo MAPPED)"
                : "if [ -n \"$REXO_DYNAMIC_SELECTOR_TEST_INPUT\" ]; then echo LEAK; else echo CLEAN; fi; if [ -n \"$API_KEY\" ]; then echo MAPPED; fi";
            var config = CollectionConfig("{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}") with
            {
                Runtime = new RepoRuntimeConfig
                {
                    Environment = new RepoRuntimeEnvironmentConfig(LoadFiles: false, Inherit: false, Allow: []),
                },
                Commands = new Dictionary<string, RepoCommandConfig>
                {
                    ["run"] = new RepoCommandConfig(
                        "run", new Dictionary<string, RepoOptionConfig>(),
                        [new RepoStepConfig(Id: "check", Run: shellCommand)]),
                },
            };
            var provider = new RecordingProvider();
            var registry = new CommandRegistry();
            var executor = new DefaultCommandExecutor(registry);
            var loader = new ConfigCommandLoader(new BuiltinRegistry(), new TemplateRenderer(),
                VersionProviderRegistry.CreateDefault(), new Artifacts.ArtifactProviderRegistry(), Registry(provider));
            loader.LoadInto(registry, config, root, executor);
            var invocation = new CommandInvocation(
                new Dictionary<string, string>(), new Dictionary<string, string?>(), false, null, root);

            var result = await executor.ExecuteAsync("run", invocation, CancellationToken.None);

            Assert.True(result.Success, result.Message);
            var output = Assert.IsType<string>(result.Steps[0].Outputs["stdout"]);
            Assert.Contains("CLEAN", output, StringComparison.Ordinal);
            Assert.Contains("MAPPED", output, StringComparison.Ordinal);
            Assert.DoesNotContain("LEAK", output, StringComparison.Ordinal);
            Assert.DoesNotContain("sensitive-source", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Input, original);
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("primary", "secondary", "primary")]
    [InlineData("", "secondary", "secondary")]
    [InlineData("  ", "secondary", "secondary")]
    public async Task CoalescingSelectsFirstNonEmptyInput(string first, string second, string expected)
    {
        var provider = new RecordingProvider();
        var config = CollectionConfig("{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT ?? env.REXO_DYNAMIC_SELECTOR_TEST_FALLBACK}}");
        using var resolver = new ConfigSecretResolver(config, Files((Input, first), (Fallback, second)), Registry(provider), Local);
        Assert.True((await resolver.PreflightRequiredAsync(CancellationToken.None)).Success);
        Assert.Equal(expected, Assert.Single(provider.CollectionSelectors));
    }

    [Fact]
    public async Task MissingCollectionSelectorDoesNotAttemptNextProvider()
    {
        var provider = new RecordingProvider();
        var config = CollectionConfig(null);
        config.Secrets!.Collections!["application"] = config.Secrets.Collections["application"] with
        {
            Provider = null,
            ProviderChain =
            [
                new RepoSecretCollectionRouteConfig { Provider = "recording", Selector = "{{env.REXO_DYNAMIC_SELECTOR_MISSING}}" },
                new RepoSecretCollectionRouteConfig { Provider = "recording", Selector = "literal" },
            ],
        };
        using var resolver = new ConfigSecretResolver(config, Files(), Registry(provider), Local);
        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);
        Assert.False(result.Success);
        Assert.Empty(provider.CollectionSelectors);
        Assert.Contains(result.Errors, error => error.Message.Contains("REXO_DYNAMIC_SELECTOR_MISSING", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OptionalMissingSelectorDoesNotPublishMembers()
    {
        var provider = new RecordingProvider();
        var config = CollectionConfig("{{env.REXO_DYNAMIC_OPTIONAL_MISSING}}");
        config.Secrets!.Collections!["application"] = config.Secrets.Collections["application"] with { Required = false };
        using var resolver = new ConfigSecretResolver(config, Files(), Registry(provider), Local);
        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);
        Assert.True(result.Success);
        Assert.Empty(result.MappedEnvironment);
        Assert.Empty(provider.CollectionSelectors);
    }

    [Fact]
    public async Task ProviderFailureStillAllowsExplicitCollectionFallback()
    {
        var first = new RecordingProvider("first") { FailCollection = true };
        var second = new RecordingProvider("second");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(first);
        registry.Register(second);
        var config = CollectionConfig(null);
        config.Secrets!.Collections!["application"] = config.Secrets.Collections["application"] with
        {
            Provider = null,
            ProviderChain =
            [
                new RepoSecretCollectionRouteConfig { Provider = "first", Selector = "{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}" },
                new RepoSecretCollectionRouteConfig { Provider = "second", Selector = "literal" },
            ],
        };
        using var resolver = new ConfigSecretResolver(config, Files((Input, "source")), registry, Local);
        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal("source", Assert.Single(first.CollectionSelectors));
        Assert.Equal("literal", Assert.Single(second.CollectionSelectors));
        Assert.Equal("value-literal", result.MappedEnvironment["API_KEY"]);
    }

    [Fact]
    public async Task CancellationPreventsLaterProviderAttempts()
    {
        var first = new RecordingProvider("first") { CancelCollection = true };
        var second = new RecordingProvider("second");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(first);
        registry.Register(second);
        var config = CollectionConfig(null);
        config.Secrets!.Collections!["application"] = config.Secrets.Collections["application"] with
        {
            Provider = null,
            ProviderChain =
            [
                new RepoSecretCollectionRouteConfig { Provider = "first", Selector = "{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}" },
                new RepoSecretCollectionRouteConfig { Provider = "second", Selector = "literal" },
            ],
        };
        using var cancellation = new CancellationTokenSource();
        first.CancelSource = cancellation;
        using var resolver = new ConfigSecretResolver(config, Files((Input, "source")), registry, Local);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolver.PreflightRequiredAsync(cancellation.Token));
        Assert.Empty(second.CollectionSelectors);
    }

    [Fact]
    public async Task InapplicableRouteAndLaterRouteDoNotResolveSelectors()
    {
        var provider = new RecordingProvider();
        var config = CollectionConfig(null);
        config.Secrets!.Collections!["application"] = config.Secrets.Collections["application"] with
        {
            Provider = null,
            ProviderChain =
            [
                new RepoSecretCollectionRouteConfig { Provider = "recording", Runtime = "ci", Selector = "{{env.REXO_DYNAMIC_MISSING_CI}}" },
                new RepoSecretCollectionRouteConfig { Provider = "recording", Selector = "selected" },
                new RepoSecretCollectionRouteConfig { Provider = "recording", Selector = "{{env.REXO_DYNAMIC_MISSING_LATER}}" },
            ],
        };
        using var resolver = new ConfigSecretResolver(config, Files(), Registry(provider), Local);
        Assert.True((await resolver.PreflightRequiredAsync(CancellationToken.None)).Success);
        Assert.Equal("selected", Assert.Single(provider.CollectionSelectors));
    }

    [Fact]
    public async Task IndividualSelectorIsResolvedAndProviderErrorsAreSanitized()
    {
        var provider = new RecordingProvider { Fail = true };
        var config = ItemConfig(new RepoSecretConfig
        {
            Provider = "recording",
            Selector = "op://{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}/item/token",
            FallbackToEnvironment = false,
        });
        using var resolver = new ConfigSecretResolver(config, Files((Input, "private-vault")), Registry(provider), Local);
        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal("op://private-vault/item/token", Assert.Single(provider.ItemSelectors));
        Assert.DoesNotContain("private-vault", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Errors, error => error.Message.Contains("private-vault", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectionProviderFailuresDoNotExposeSelector(bool throws)
    {
        var provider = new RecordingProvider { FailCollection = true, ThrowCollection = throws };
        using var resolver = new ConfigSecretResolver(
            CollectionConfig("{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}"),
            Files((Input, "sensitive-selector-value")), Registry(provider), Local);
        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);
        Assert.False(result.Success);
        Assert.DoesNotContain("sensitive-selector-value", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Errors, error => error.Message.Contains("sensitive-selector-value", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExplicitEnvironmentNameAvoidsUnusedSelector()
    {
        var config = ItemConfig(new RepoSecretConfig
        {
            Provider = "env",
            Env = "REXO_DYNAMIC_ITEM_VALUE",
            Selector = "{{env.REXO_DYNAMIC_MISSING_UNUSED}}",
        });
        using var resolver = new ConfigSecretResolver(config, Files(("REXO_DYNAMIC_ITEM_VALUE", "secret")), Registry(new RecordingProvider()), Local);
        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal("secret", result.ResolvedValues["token"]);
    }

    [Fact]
    public async Task UnsafeSelectorAndMissingIndividualInputNeverInvokeProvider()
    {
        var provider = new RecordingProvider();
        var config = ItemConfig(new RepoSecretConfig
        {
            Provider = "recording",
            Selector = "{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}",
        });
        using (var missing = new ConfigSecretResolver(config, Files(), Registry(provider), Local))
        {
            Assert.False((await missing.PreflightRequiredAsync(CancellationToken.None)).Success);
        }
        using (var unsafeResolver = new ConfigSecretResolver(config, Files((Input, "--unsafe")), Registry(provider), Local))
        {
            Assert.False((await unsafeResolver.PreflightRequiredAsync(CancellationToken.None)).Success);
        }
        Assert.Empty(provider.ItemSelectors);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    public async Task PresentEmptyProcessInputDoesNotFallThroughToSameFileVariable(string processValue)
    {
        var old = Environment.GetEnvironmentVariable(Input);
        try
        {
            Environment.SetEnvironmentVariable(Input, processValue);
            var provider = new RecordingProvider();
            using var resolver = new ConfigSecretResolver(
                CollectionConfig("{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT ?? env.REXO_DYNAMIC_SELECTOR_TEST_FALLBACK}}"),
                Files((Input, "not-selected"), (Fallback, "explicit-fallback")), Registry(provider), Local);
            Assert.True((await resolver.PreflightRequiredAsync(CancellationToken.None)).Success);
            Assert.Equal("explicit-fallback", Assert.Single(provider.CollectionSelectors));
        }
        finally
        {
            Environment.SetEnvironmentVariable(Input, old);
        }
    }

    [Fact]
    public async Task DefaultChainAndNamedProviderUseResolvedItemSelector()
    {
        var provider = new RecordingProvider();
        var config = ItemConfig(new RepoSecretConfig { FallbackToEnvironment = false });
        config = config with
        {
            Secrets = config.Secrets! with
            {
                Providers = new Dictionary<string, RepoSecretProviderConfig>
                {
                    ["named"] = new() { Type = "recording" },
                },
                Defaults = new RepoSecretDefaultsConfig
                {
                    ProviderChain =
                    [
                        new RepoSecretProviderRouteConfig
                        {
                            ProviderRef = "named",
                            Selector = "secret/{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}",
                        },
                    ],
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, Files((Input, "tenant")), Registry(provider), Local);
        Assert.True((await resolver.PreflightRequiredAsync(CancellationToken.None)).Success);
        Assert.Equal("secret/tenant", Assert.Single(provider.ItemSelectors));
    }

    [Fact]
    public async Task SelectedEnvironmentDoesNotResolveOtherEnvironmentInputs()
    {
        var config = new RepoConfig("selectors", [], [])
        {
            Environments = new Dictionary<string, RepoEnvironmentConfig>
            {
                ["development"] = new()
                {
                    Secrets = CollectionConfig("{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}").Secrets,
                },
                ["production"] = new()
                {
                    Secrets = CollectionConfig("{{env.REXO_DYNAMIC_PRODUCTION_MISSING}}").Secrets,
                },
            },
        };
        var effective = RepoConfigurationLoader.ApplyEnvironment(config, "development");
        var provider = new RecordingProvider();
        using var resolver = new ConfigSecretResolver(effective, Files((Input, "development-source")), Registry(provider), Local);
        Assert.True((await resolver.PreflightRequiredAsync(CancellationToken.None)).Success);
        Assert.Equal("development-source", Assert.Single(provider.CollectionSelectors));
    }

    [Fact]
    public async Task RuntimeInapplicableCollectionDoesNotEvaluateItsSelector()
    {
        var provider = new RecordingProvider();
        var config = CollectionConfig(null);
        config.Secrets!.Collections!["application"] = config.Secrets.Collections["application"] with
        {
            Provider = null,
            ProviderChain =
            [
                new RepoSecretCollectionRouteConfig { Provider = "recording", Runtime = "local", Selector = "{{env.REXO_DYNAMIC_LOCAL_MISSING}}" },
                new RepoSecretCollectionRouteConfig { Provider = "recording", Runtime = "ci", Selector = "ci-source" },
            ],
        };
        using var resolver = new ConfigSecretResolver(config, Files(), Registry(provider),
            new CiInfo(true, "github-actions", null, null, false));
        Assert.True((await resolver.PreflightRequiredAsync(CancellationToken.None)).Success);
        Assert.Equal("ci-source", Assert.Single(provider.CollectionSelectors));
    }

    [Fact]
    public async Task AutomaticCiCollectionDoesNotEvaluateLocalSelector()
    {
        var config = CollectionConfig(null);
        config.Secrets!.Collections!["application"] = config.Secrets.Collections["application"] with
        {
            Provider = null,
            ProviderChain =
            [
                new RepoSecretCollectionRouteConfig { Provider = "1password", Runtime = "local", Selector = "{{env.REXO_DYNAMIC_LOCAL_MISSING}}" },
                new RepoSecretCollectionRouteConfig { Provider = "auto", Runtime = "ci" },
            ],
        };
        using var resolver = new ConfigSecretResolver(config,
            Files(("API_KEY", "ci-secret")), SecretProviderRegistry.CreateDefault(),
            new CiInfo(true, "github-actions", null, null, false));
        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal("ci-secret", result.MappedEnvironment["API_KEY"]);
    }

    [Fact]
    public async Task DynamicEnvironmentSelectorNamesAnEnvironmentVariableRatherThanTheSecret()
    {
        var config = ItemConfig(new RepoSecretConfig
        {
            Provider = "env",
            Selector = "{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}",
            FallbackToEnvironment = false,
        });
        using var resolver = new ConfigSecretResolver(config,
            Files((Input, "REXO_DYNAMIC_NAMED_VALUE"), ("REXO_DYNAMIC_NAMED_VALUE", "actual-secret")),
            Registry(new RecordingProvider()), Local);
        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal("actual-secret", result.ResolvedValues["token"]);
        Assert.DoesNotContain("REXO_DYNAMIC_NAMED_VALUE", JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "github-actions")]
    [InlineData(true, "awx")]
    [InlineData(false, "ansible")]
    [InlineData(false, null)]
    public async Task AutomaticRoutingRetainsDynamicEnvironmentLookup(bool isCi, string? runtime)
    {
        var config = ItemConfig(new RepoSecretConfig
        {
            Provider = "auto",
            Selector = "{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}",
            FallbackToEnvironment = false,
        });
        using var resolver = new ConfigSecretResolver(config,
            Files((Input, "REXO_DYNAMIC_AUTO_VALUE"), ("REXO_DYNAMIC_AUTO_VALUE", "automatic-secret")),
            Registry(new RecordingProvider()), new CiInfo(isCi, runtime, null, null, false));
        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal("automatic-secret", result.ResolvedValues["token"]);
        Assert.Equal("env", result.Metadata["token"].Provider);
        Assert.Equal("file-env", result.Metadata["token"].Source);
    }

    [Fact]
    public async Task ExecProviderReceivesSelectorAsStructuredArgument()
    {
        IReadOnlyList<string>? arguments = null;
        var exec = new ExecSecretProvider((command, args, _, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("vault", command);
            arguments = args.ToArray();
            return Task.FromResult(new PrivateSecretProcess.Result(
                true, 0, """{"data":{"data":{"API_KEY":"value"}}}""", false, false));
        });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(exec);
        var config = CollectionConfig("secret/{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}");
        config.Secrets!.Collections!["application"] = config.Secrets.Collections["application"] with
        {
            Provider = "exec",
            Settings = new Dictionary<string, JsonElement>
            {
                ["command"] = JsonSerializer.SerializeToElement("vault"),
                ["args"] = JsonSerializer.SerializeToElement(VaultArguments),
                ["valuePath"] = JsonSerializer.SerializeToElement("data.data"),
            },
        };
        using var resolver = new ConfigSecretResolver(config, Files((Input, "tenant a")), registry, Local);
        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal(["kv", "get", "-format=json", "secret/tenant a"], arguments);
        Assert.Equal("value", result.MappedEnvironment["API_KEY"]);
    }

    [Fact]
    public async Task OnePasswordCollectionReceivesResolvedSelectorAsOneArgument()
    {
        IReadOnlyList<string>? arguments = null;
        var op = new OnePasswordSecretProvider((command, args, _, cancellationToken) =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            Assert.Equal("op", command);
            arguments = args.ToArray();
            return Task.FromResult(new PrivateSecretProcess.Result(
                true, 0, """[{"name":"API_KEY","value":"value"}]""", false, false));
        });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(op);
        var config = CollectionConfig("{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}");
        config.Secrets!.Collections!["application"] = config.Secrets.Collections["application"] with { Provider = "1password" };
        using var resolver = new ConfigSecretResolver(config, Files((Input, "development source")), registry, Local);
        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);
        Assert.True(result.Success);
        Assert.Equal(["environment", "secret", "list", "development source", "--reveal", "--format=json"], arguments);
    }

    [Fact]
    public async Task ProviderFailureDoesNotRetryCoalescingAlternatives()
    {
        var provider = new RecordingProvider { Fail = true };
        var config = ItemConfig(new RepoSecretConfig
        {
            Provider = "recording",
            Selector = "{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT ?? env.REXO_DYNAMIC_SELECTOR_TEST_FALLBACK}}",
            FallbackToEnvironment = false,
        });
        using var resolver = new ConfigSecretResolver(config, Files((Input, "first"), (Fallback, "second")), Registry(provider), Local);
        Assert.False((await resolver.PreflightRequiredAsync(CancellationToken.None)).Success);
        Assert.Equal("first", Assert.Single(provider.ItemSelectors));
    }

    [Fact]
    public async Task ResolverKeepsRepeatedSelectorInputsConsistent()
    {
        var old = Environment.GetEnvironmentVariable(Input);
        try
        {
            Environment.SetEnvironmentVariable(Input, "original-source");
            var provider = new RecordingProvider();
            var config = ItemConfig(new RepoSecretConfig
            {
                Provider = "recording",
                Selector = "{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}",
                FallbackToEnvironment = false,
            });
            config.Secrets!.Items!["later"] = new RepoSecretConfig
            {
                Provider = "recording",
                Selector = "{{env.REXO_DYNAMIC_SELECTOR_TEST_INPUT}}",
                Required = false,
                ExposeInTemplates = false,
                FallbackToEnvironment = false,
            };
            using var resolver = new ConfigSecretResolver(config, Files(), Registry(provider), Local);
            Assert.True((await resolver.PreflightRequiredAsync(CancellationToken.None)).Success);
            Environment.SetEnvironmentVariable(Input, "changed-source");
            Assert.Equal("secret", await resolver.GetSecretValueAsync("later", CancellationToken.None));
            Assert.Equal(["original-source", "original-source"], provider.ItemSelectors);
        }
        finally
        {
            Environment.SetEnvironmentVariable(Input, old);
        }
    }

    [Fact]
    public void StructuralValidationIncludesAllSelectorLocations()
    {
        var config = ItemConfig(new RepoSecretConfig
        {
            Selector = "{{secrets.notAllowed}}",
            ProviderChain = [new RepoSecretProviderRouteConfig { Provider = "env", Selector = "{{env.BAD-NAME}}" }],
        });
        config = config with
        {
            Secrets = config.Secrets! with
            {
                Defaults = new RepoSecretDefaultsConfig
                {
                    ProviderChain = [new RepoSecretProviderRouteConfig { Provider = "env", Selector = "{{env.MISSING" }],
                },
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["application"] = new() { Provider = "recording", Selector = "{{env.VALID}}" },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, Files(), Registry(new RecordingProvider()), Local);
        var errors = resolver.ValidateSelectorConfigurations();
        Assert.Equal(3, errors.Count);
        Assert.All(errors, error => Assert.Equal(ErrorCodes.ConfigSchemaInvalid, error.Code));
    }

    private static RepoConfig CollectionConfig(string? selector) => new("selectors", [], [])
    {
        Secrets = new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    Provider = "recording",
                    Selector = selector,
                    Include = ["API_KEY", "OPTIONAL_KEY"],
                    Optional = ["OPTIONAL_KEY"],
                    MapToEnv = true,
                },
            },
        },
    };

    private static RepoConfig ItemConfig(RepoSecretConfig item) => new("selectors", [], [])
    {
        Secrets = new RepoSecretsConfig { Items = new Dictionary<string, RepoSecretConfig> { ["token"] = item } },
    };

    private static Dictionary<string, string> Files(params (string Name, string Value)[] values) =>
        values.ToDictionary(value => value.Name, value => value.Value, StringComparer.Ordinal);

    private static SecretProviderRegistry Registry(RecordingProvider provider)
    {
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(provider);
        return registry;
    }

    private sealed class RecordingProvider(string type = "recording") : ISecretProvider, ISecretCollectionProvider
    {
        public string Type => type;
        public bool Fail { get; init; }
        public bool FailCollection { get; init; }
        public bool ThrowCollection { get; init; }
        public bool CancelCollection { get; init; }
        public CancellationTokenSource? CancelSource { get; set; }
        public List<string?> ItemSelectors { get; } = [];
        public List<string?> CollectionSelectors { get; } = [];

        public Task<SecretResolution> ResolveAsync(SecretRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ItemSelectors.Add(request.Selector);
            return Task.FromResult(Fail
                ? new SecretResolution(request.Name, false, null, Type, request.Selector!, $"failed: {request.Selector}")
                : new SecretResolution(request.Name, true, "secret", Type, "recording"));
        }

        public Task<SecretCollectionResolution> ResolveCollectionAsync(SecretCollectionRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            CollectionSelectors.Add(request.Selector);
            if (CancelCollection)
            {
                CancelSource!.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }
            if (ThrowCollection)
            {
                throw new InvalidOperationException($"failure {request.Selector}");
            }
            if (FailCollection)
            {
                return Task.FromResult(new SecretCollectionResolution(
                    false, Type, request.Selector!, error: $"failure {request.Selector}",
                    failureKind: SecretCollectionFailureKind.Authentication, safeDiagnostic: true));
            }
            return Task.FromResult(new SecretCollectionResolution(
                true, Type, request.Selector ?? Type,
                new Dictionary<string, string> { ["API_KEY"] = $"value-{request.Selector}" }));
        }
    }
}
