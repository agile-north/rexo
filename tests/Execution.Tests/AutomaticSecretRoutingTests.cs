namespace Rexo.Execution.Tests;

using System.Text.Json;
using Rexo.Configuration.Models;
using Rexo.Core.Abstractions;
using Rexo.Core.Models;
using Rexo.Execution.Secrets;

[Collection("EnvVar Mutation Sequential")]
public sealed class AutomaticSecretRoutingTests
{
    [Theory]
    [InlineData(false, null, "env")]
    [InlineData(true, "github-actions", "github-actions")]
    [InlineData(true, "azure-devops", "azure-devops")]
    [InlineData(true, "gitlab-ci", "gitlab-ci")]
    [InlineData(true, "bitbucket-pipelines", "env")]
    [InlineData(true, "unknown", "env")]
    [InlineData(true, "custom", "env")]
    public async Task AutomaticCollectionsSelectTheEligibleRuntimeProvider(bool isCi, string? runtime, string expected)
    {
        var config = Config(new RepoSecretsConfig
        {
            Defaults = new() { Provider = "AUTO" },
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new() { Include = ["REXO_AUTO_TEST_FILE_KEY"], ExposeInTemplates = true },
            },
        });
        using var resolver = CreateResolver(config, isCi, runtime,
            new Dictionary<string, string> { ["REXO_AUTO_TEST_FILE_KEY"] = "synthetic-value" });

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("synthetic-value", result.ResolvedValues["REXO_AUTO_TEST_FILE_KEY"]);
        Assert.Equal(expected, resolver.CollectionResolutions["application"].Provider);
    }

    [Theory]
    [InlineData(null, null, null, null, "logical")]
    [InlineData(null, null, null, "ITEM_SELECTOR", "ITEM_SELECTOR")]
    [InlineData(null, null, "ITEM_ENV", "ITEM_SELECTOR", "ITEM_ENV")]
    [InlineData(null, "ROUTE_SELECTOR", "ITEM_ENV", "ITEM_SELECTOR", "ROUTE_SELECTOR")]
    [InlineData("ROUTE_ENV", "ROUTE_SELECTOR", "ITEM_ENV", "ITEM_SELECTOR", "ROUTE_ENV")]
    public async Task AutomaticIndividualUsesDocumentedEnvironmentNameOrder(
        string? routeEnv, string? routeSelector, string? itemEnv, string? itemSelector, string expected)
    {
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["logical"] = new()
                {
                    Env = itemEnv,
                    Selector = itemSelector,
                    ProviderChain = [new() { Provider = "auto", Env = routeEnv, Selector = routeSelector }],
                    FallbackToEnvironment = false,
                },
            },
        });
        using var resolver = CreateResolver(config, false, null, new Dictionary<string, string> { [expected] = "synthetic-value" });

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("synthetic-value", result.ResolvedValues["logical"]);
        Assert.Equal("file-env", result.Metadata["logical"].Source);
    }

    [Theory]
    [InlineData("github-actions")]
    [InlineData("azure-devops")]
    [InlineData("gitlab-ci")]
    public async Task AutomaticIndividualUsesRuntimeProcessLookupBeforeFile(string runtime)
    {
        const string variable = "REXO_AUTO_INDIVIDUAL_TEST";
        var original = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, "process-value");
        try
        {
            var config = Config(new RepoSecretsConfig
            {
                Items = new Dictionary<string, RepoSecretConfig> { ["key"] = new() { Provider = "auto", Env = variable } },
            });
            using var resolver = CreateResolver(config, true, runtime,
                new Dictionary<string, string> { [variable] = "file-value" });

            var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal("process-value", result.ResolvedValues["key"]);
            Assert.Equal(runtime, result.Metadata["key"].Provider);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    [Fact]
    public async Task UnavailableRuntimeProviderFallsBackToEnvironmentForBothOperations()
    {
        var registry = new SecretProviderRegistry();
        registry.Register(new EnvironmentSecretCollectionProvider());
        var config = Config(new RepoSecretsConfig
        {
            Defaults = new() { Provider = "auto" },
            Items = new Dictionary<string, RepoSecretConfig> { ["key"] = new() { Env = "REXO_AUTO_MISSING_PROVIDER" } },
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new() { Include = ["REXO_AUTO_MISSING_COLLECTION"] },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>
        {
            ["REXO_AUTO_MISSING_PROVIDER"] = "one",
            ["REXO_AUTO_MISSING_COLLECTION"] = "two",
        }, registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("env", result.Metadata["key"].Provider);
        Assert.Equal("env", resolver.CollectionResolutions["application"].Provider);
    }

    [Fact]
    public async Task UnsupportedRuntimeCollectionCapabilityFallsBackWithoutCallingIt()
    {
        var provider = new FakeProvider("github-actions", null);
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(provider);
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new() { Provider = "auto", Include = ["REXO_AUTO_CAPABILITY"] },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions",
            new Dictionary<string, string> { ["REXO_AUTO_CAPABILITY"] = "value" }, registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(0, provider.Calls);
        Assert.Equal("env", resolver.CollectionResolutions["application"].Provider);
    }

    [Fact]
    public async Task AutomaticCollectionRequiresAnAllowlistOrPrefix()
    {
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new() { Provider = "auto", Exclude = ["IGNORED"] },
            },
        });
        using var resolver = CreateResolver(config, false, null, new Dictionary<string, string>());

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, error => error.Message.Contains("prefix or include", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AutomaticRouteDoesNotLeakEarlierProviderSelectorOrAuthentication()
    {
        var explicitProvider = new FakeProvider("exec", null);
        var runtimeProvider = new FakeProvider("github-actions", "runtime-value");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(explicitProvider);
        registry.Register(runtimeProvider);
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new()
                {
                    ProviderChain =
                    [
                        new() { Provider = "exec", Selector = "private-path" },
                        new() { Provider = "auto", Env = "SAFE_ENV_NAME" },
                    ],
                    FallbackToEnvironment = false,
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>(), registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("runtime-value", result.ResolvedValues["key"]);
        Assert.Equal("SAFE_ENV_NAME", runtimeProvider.LastRequest!.Selector);
        Assert.Null(runtimeProvider.LastRequest.Auth);
        Assert.Null(runtimeProvider.LastRequest.Settings);
    }

    [Fact]
    public async Task FailedAutomaticReferenceIsNotExposedOrRetriedByImplicitFallback()
    {
        const string variable = "REXO_AUTO_REFERENCE_TEST";
        const string reference = "op://sensitive/item/field";
        var original = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, reference);
        try
        {
            var onePassword = new FakeProvider("1password", null);
            var registry = SecretProviderRegistry.CreateDefault();
            registry.Register(onePassword);
            var config = Config(new RepoSecretsConfig
            {
                Items = new Dictionary<string, RepoSecretConfig> { ["key"] = new() { Provider = "auto", Env = variable } },
            });
            using var resolver = CreateResolver(config, true, "github-actions",
                new Dictionary<string, string> { [variable] = "file-must-not-win" }, registry);

            var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal(1, onePassword.Calls);
            Assert.Empty(result.ResolvedValues);
            Assert.DoesNotContain(result.Errors, error => error.Message.Contains(reference, StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "github-actions")]
    public async Task AutomaticReferenceUsesExistingOnePasswordResolution(bool isCi, string? runtime)
    {
        const string variable = "REXO_AUTO_SUCCESSFUL_REFERENCE";
        const string reference = "op://synthetic/item/field";
        var onePassword = new FakeProvider("1password", "synthetic-resolved-value");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(onePassword);
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig> { ["key"] = new() { Provider = "auto", Env = variable } },
        });
        using var resolver = CreateResolver(config, isCi, runtime,
            new Dictionary<string, string> { [variable] = reference }, registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("synthetic-resolved-value", result.ResolvedValues["key"]);
        Assert.Equal(1, onePassword.Calls);
        Assert.Equal(reference, onePassword.LastRequest!.Selector);
    }

    [Fact]
    public async Task AutomaticCollectionRejectsRemoteGitLabMode()
    {
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    Provider = "auto",
                    Include = ["REXO_AUTO_GITLAB_MODE"],
                    Settings = new Dictionary<string, JsonElement> { ["mode"] = JsonSerializer.SerializeToElement("vault") },
                },
            },
        });
        using var resolver = CreateResolver(config, true, "gitlab-ci", new Dictionary<string, string>());

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, error => error.Message.Contains("mode", StringComparison.OrdinalIgnoreCase));
        Assert.Empty(result.ResolvedValues);
    }

    [Fact]
    public async Task AutomaticFallbackDoesNotConcealUnsupportedExplicitCollectionProvider()
    {
        var unsupported = new FakeProvider("unsupported", "value");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(unsupported);
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    ProviderChain = [new() { Provider = "unsupported" }, new() { Provider = "auto" }],
                    Include = ["REXO_AUTO_EXPLICIT_UNSUPPORTED"],
                },
            },
        });
        using var resolver = CreateResolver(config, false, null,
            new Dictionary<string, string> { ["REXO_AUTO_EXPLICIT_UNSUPPORTED"] = "value" }, registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, error => error.Message.Contains("unsupported", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(0, unsupported.Calls);
        Assert.Empty(result.ResolvedValues);
    }

    [Fact]
    public async Task NamedProviderAutoIsAReferenceNotARoutingDirective()
    {
        var config = Config(new RepoSecretsConfig
        {
            Providers = new Dictionary<string, RepoSecretProviderConfig> { ["auto"] = new() { Type = "env" } },
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new() { ProviderRef = "auto", Env = "REXO_AUTO_NAMED_PROVIDER" },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions",
            new Dictionary<string, string> { ["REXO_AUTO_NAMED_PROVIDER"] = "value" });

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("env", result.Metadata["key"].Provider);
    }

    [Fact]
    public async Task NamedProviderTypeAutoIsRejected()
    {
        var config = Config(new RepoSecretsConfig
        {
            Providers = new Dictionary<string, RepoSecretProviderConfig> { ["bad"] = new() { Type = "AUTO" } },
        });
        using var resolver = CreateResolver(config, false, null, new Dictionary<string, string>());

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, error => error.Message.Contains("provider: auto", StringComparison.Ordinal));
    }

    [Fact]
    public async Task InlineAutoDoesNotUseTheDirectiveAsTheImplicitEnvironmentSelector()
    {
        var original = Environment.GetEnvironmentVariable("auto");
        Environment.SetEnvironmentVariable("auto", "incorrect-value");
        try
        {
            var config = Config(new RepoSecretsConfig
            {
                Items = new Dictionary<string, RepoSecretConfig> { ["REXO_AUTO_MISSING_LOGICAL"] = new() { Provider = "auto" } },
            });
            using var resolver = CreateResolver(config, false, null, new Dictionary<string, string>());

            var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.False(result.Success);
            Assert.Empty(result.ResolvedValues);
        }
        finally
        {
            Environment.SetEnvironmentVariable("auto", original);
        }
    }

    [Fact]
    public async Task RepeatedAutomaticRoutesDoNotRepeatAFailedReference()
    {
        const string variable = "REXO_AUTO_REPEAT_REFERENCE";
        const string reference = "op://sensitive/repeated/field";
        var onePassword = new FakeProvider("1password", null);
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(onePassword);
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new()
                {
                    Env = variable,
                    ProviderChain = [new() { Provider = "auto" }, new() { Provider = "AUTO" }],
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions",
            new Dictionary<string, string> { [variable] = reference }, registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(1, onePassword.Calls);
        Assert.DoesNotContain(result.Errors, error => error.Message.Contains(reference, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, "github-actions")]
    [InlineData(true, "azure-devops")]
    [InlineData(true, "gitlab-ci")]
    public async Task EquivalentEnvironmentCollectionRoutesDoNotRepeatReferenceResolution(bool isCi, string? runtime)
    {
        const string variable = "REXO_AUTO_COLLECTION_REFERENCE";
        var onePassword = new FakeProvider("1password", null);
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(onePassword);
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    ProviderChain = [new() { Provider = "env" }, new() { Provider = "auto" }, new() { Provider = "env" }],
                    Include = [variable],
                },
            },
        });
        using var resolver = CreateResolver(config, isCi, runtime,
            new Dictionary<string, string> { [variable] = "op://sensitive/item/field" }, registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(1, onePassword.Calls);
        Assert.Empty(result.ResolvedValues);
    }

    [Fact]
    public async Task CollectionFallbackIsAtomicWhenAutomaticCandidateIsComplete()
    {
        var external = new FakeCollectionProvider("external", new Dictionary<string, string> { ["APP_A"] = "partial" });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(external);
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    ProviderChain = [new() { Provider = "external" }, new() { Provider = "auto" }],
                    Prefix = "APP_",
                    StripPrefix = true,
                    Include = ["APP_A", "APP_B"],
                    ExposeInTemplates = true,
                },
            },
        });
        using var resolver = CreateResolver(config, false, null,
            new Dictionary<string, string> { ["APP_A"] = "fallback-a", ["APP_B"] = "fallback-b" }, registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(1, external.Calls);
        Assert.Equal("fallback-a", result.ResolvedValues["A"]);
        Assert.Equal("fallback-b", result.ResolvedValues["B"]);
    }

    [Fact]
    public async Task CollectionFallbackDoesNotMergeIncompleteCandidates()
    {
        var external = new FakeCollectionProvider("external", new Dictionary<string, string> { ["APP_A"] = "partial" });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(external);
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    ProviderChain = [new() { Provider = "external" }, new() { Provider = "auto" }],
                    Prefix = "APP_",
                    StripPrefix = true,
                    Include = ["APP_A", "APP_B"],
                    MapToEnv = true,
                    ExposeInTemplates = true,
                },
            },
        });
        using var resolver = CreateResolver(config, false, null,
            new Dictionary<string, string> { ["APP_B"] = "fallback-b" }, registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Empty(result.ResolvedValues);
        Assert.Empty(result.MappedEnvironment);
    }

    [Fact]
    public async Task StopOnFirstErrorPreventsAutomaticFallback()
    {
        var external = new FakeProvider("exec", null);
        var runtime = new FakeProvider("github-actions", "value");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(external);
        registry.Register(runtime);
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new()
                {
                    ProviderChain = [new() { Provider = "exec" }, new() { Provider = "auto" }],
                    StopOnFirstError = true,
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>(), registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(1, external.Calls);
        Assert.Equal(0, runtime.Calls);
    }

    [Fact]
    public async Task InapplicableAutomaticRouteDoesNotCallRuntimeProvider()
    {
        var runtime = new FakeProvider("github-actions", "value");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(runtime);
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new()
                {
                    ProviderChain = [new() { Provider = "auto", Runtime = "local" }],
                    FallbackToEnvironment = false,
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>(), registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(0, runtime.Calls);
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task AutomaticRoutingHonorsIndividualCachePolicy(bool cacheEnabled, int expectedCalls)
    {
        var runtime = new FakeProvider("github-actions", "value");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(runtime);
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new()
                {
                    Provider = "auto",
                    ExposeInTemplates = false,
                    Cache = new() { Enabled = cacheEnabled },
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>(), registry);

        Assert.Equal("value", await resolver.GetSecretValueAsync("key", CancellationToken.None));
        Assert.Equal("value", await resolver.GetSecretValueAsync("key", CancellationToken.None));
        Assert.Equal(expectedCalls, runtime.Calls);
    }

    [Fact]
    public async Task AutomaticCollectionRetainsDistinctPrefixFallback()
    {
        var onePassword = new FakeProvider("1password", null);
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(onePassword);
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    ProviderChain =
                    [
                        new() { Provider = "env", Prefix = "PRIMARY_", StripPrefix = true },
                        new() { Provider = "auto", Prefix = "SECONDARY_", StripPrefix = true },
                    ],
                    ExposeInTemplates = true,
                },
            },
        });
        using var resolver = CreateResolver(config, false, null, new Dictionary<string, string>
        {
            ["PRIMARY_KEY"] = "op://sensitive/first/field",
            ["SECONDARY_KEY"] = "fallback",
        }, registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(1, onePassword.Calls);
        Assert.Equal("fallback", result.ResolvedValues["KEY"]);
    }

    [Fact]
    public async Task SuccessfulExplicitCollectionDoesNotInvokeAutomaticFallback()
    {
        var external = new FakeCollectionProvider("external", new Dictionary<string, string> { ["APP_KEY"] = "external-value" });
        var registry = new SecretProviderRegistry();
        registry.Register(external);
        registry.Register(new EnvironmentSecretCollectionProvider());
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    ProviderChain = [new() { Provider = "external" }, new() { Provider = "auto" }],
                    Include = ["APP_KEY"],
                    ExposeInTemplates = true,
                },
            },
        });
        using var resolver = CreateResolver(config, false, null,
            new Dictionary<string, string> { ["APP_KEY"] = "fallback-value" }, registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("external-value", result.ResolvedValues["APP_KEY"]);
        Assert.Equal("external", resolver.CollectionResolutions["application"].Provider);
        Assert.Equal(1, external.Calls);
    }

    [Fact]
    public async Task AutomaticSelectionDoesNotUseNamedExternalProviderDefinitions()
    {
        var external = new FakeProvider("1password", "should-not-be-used");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(external);
        var config = Config(new RepoSecretsConfig
        {
            Providers = new Dictionary<string, RepoSecretProviderConfig>
            {
                ["github-actions"] = new() { Type = "1password" },
            },
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new() { Provider = "auto", Env = "REXO_AUTO_NO_EXTERNAL_DISCOVERY" },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions",
            new Dictionary<string, string> { ["REXO_AUTO_NO_EXTERNAL_DISCOVERY"] = "environment-value" }, registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("environment-value", result.ResolvedValues["key"]);
        Assert.Equal(0, external.Calls);
    }

    [Fact]
    public async Task AutomaticDefaultChainIsInheritedByItemsAndCollections()
    {
        var config = Config(new RepoSecretsConfig
        {
            Defaults = new() { ProviderChain = [new() { Provider = "auto" }] },
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new() { Env = "REXO_AUTO_DEFAULT_ITEM" },
            },
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new() { Include = ["REXO_AUTO_DEFAULT_COLLECTION"] },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>
        {
            ["REXO_AUTO_DEFAULT_ITEM"] = "item-value",
            ["REXO_AUTO_DEFAULT_COLLECTION"] = "collection-value",
        });

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("item-value", result.ResolvedValues["key"]);
        Assert.Equal("github-actions", resolver.CollectionResolutions["application"].Provider);
    }

    [Fact]
    public async Task StopOnFirstErrorPreventsProgressionBeyondFailedAutomaticRoute()
    {
        var external = new FakeProvider("exec", "later-value");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(external);
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new()
                {
                    Env = "REXO_AUTO_MISSING_STOP_TEST",
                    ProviderChain = [new() { Provider = "auto" }, new() { Provider = "exec" }],
                    StopOnFirstError = true,
                },
            },
        });
        using var resolver = CreateResolver(config, false, null, new Dictionary<string, string>(), registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(0, external.Calls);
    }

    [Fact]
    public async Task IndependentAutomaticCollectionsOwnOnlyTheirIncludedMembers()
    {
        var config = Config(new RepoSecretsConfig
        {
            Defaults = new() { Provider = "auto", Required = false },
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["first"] = new() { Prefix = "AUTO_FIRST_", StripPrefix = true, Include = ["AUTO_FIRST_ALPHA"] },
                ["second"] = new() { Prefix = "AUTO_SECOND_", StripPrefix = true, Include = ["AUTO_SECOND_BETA"] },
            },
        });
        using var resolver = CreateResolver(config, false, null, new Dictionary<string, string>
        {
            ["AUTO_FIRST_ALPHA"] = "alpha",
            ["AUTO_SECOND_BETA"] = "beta",
        });

        var result = await resolver.PreflightRequiredAsync(
            ["ALPHA", "BETA"], new HashSet<string>(StringComparer.OrdinalIgnoreCase), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("alpha", await resolver.GetSecretValueAsync("ALPHA", CancellationToken.None));
        Assert.Equal("beta", await resolver.GetSecretValueAsync("BETA", CancellationToken.None));
    }

    private static RepoConfig Config(RepoSecretsConfig secrets) => new("automatic", [], []) { Secrets = secrets };

    private static ConfigSecretResolver CreateResolver(
        RepoConfig config,
        bool isCi,
        string? runtime,
        IReadOnlyDictionary<string, string> fileEnvironment,
        SecretProviderRegistry? providers = null) =>
        new(config, fileEnvironment, providers ?? SecretProviderRegistry.CreateDefault(),
            new CiInfo(isCi, runtime, null, null, false));

    private sealed class FakeProvider(string type, string? value) : ISecretProvider
    {
        public string Type => type;
        public int Calls { get; private set; }
        public SecretRequest? LastRequest { get; private set; }

        public Task<SecretResolution> ResolveAsync(SecretRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            LastRequest = request;
            return Task.FromResult(new SecretResolution(
                request.Name, value is not null, value, Type, "test", value is null ? "provider failed" : null));
        }
    }

    private sealed class FakeCollectionProvider(string type, IReadOnlyDictionary<string, string> members)
        : ISecretProvider, ISecretCollectionProvider
    {
        public string Type => type;
        public int Calls { get; private set; }

        public Task<SecretResolution> ResolveAsync(SecretRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new SecretResolution(request.Name, false, null, Type, "test"));

        public Task<SecretCollectionResolution> ResolveCollectionAsync(
            SecretCollectionRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            return Task.FromResult(new SecretCollectionResolution(true, Type, "test", members));
        }
    }
}
