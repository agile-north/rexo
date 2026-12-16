namespace Rexo.Execution.Tests;

using System.Text.Json;
using Rexo.Configuration;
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
    [InlineData(true, "awx", "awx")]
    [InlineData(false, "ansible", "ansible")]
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
    [InlineData(true, "github-actions")]
    [InlineData(true, "azure-devops")]
    [InlineData(true, "gitlab-ci")]
    [InlineData(true, "awx")]
    [InlineData(false, "ansible")]
    public async Task AutomaticIndividualUsesRuntimeProcessLookupBeforeFile(bool isCi, string runtime)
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
            using var resolver = CreateResolver(config, isCi, runtime,
                new Dictionary<string, string> { [variable] = "file-value" });

            var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal("process-value", result.ResolvedValues["key"]);
            Assert.Equal(runtime, result.Metadata["key"].Provider);
            Assert.Equal(runtime, resolver.DetectedSecretRuntime);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    [Theory]
    [InlineData(true, "awx", "ci", "awx", "REXO_AUTO_BROAD_AWX", "REXO_AUTO_EXACT_AWX")]
    [InlineData(false, "ansible", "local", "ansible", "REXO_AUTO_BROAD_ANSIBLE", "REXO_AUTO_EXACT_ANSIBLE")]
    public async Task EarlierBroadAutomaticRoutePrecedesLaterExactRuntimeRoute(
        bool isCi,
        string runtime,
        string broadRuntime,
        string exactRuntime,
        string broadName,
        string exactName)
    {
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new()
                {
                    ProviderChain =
                    [
                        new() { Provider = "auto", Runtime = broadRuntime, Env = broadName },
                        new() { Provider = "auto", Runtime = exactRuntime, Env = exactName },
                    ],
                    FallbackToEnvironment = false,
                },
            },
        });
        using var resolver = CreateResolver(config, isCi, runtime, new Dictionary<string, string>
        {
            [broadName] = "earlier-broad-value",
            [exactName] = "later-exact-value",
        });

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("earlier-broad-value", result.ResolvedValues["key"]);
        Assert.Equal(runtime, resolver.DescribeAutomaticItemProvider(config.Secrets!.Items!["key"]));
        Assert.Equal(runtime, resolver.DetectedSecretRuntime);
    }

    [Theory]
    [InlineData(true, "awx", "ci", "awx", "REXO_BROAD_AWX_COLLECTION", "REXO_EXACT_AWX_COLLECTION")]
    [InlineData(false, "ansible", "local", "ansible", "REXO_BROAD_ANSIBLE_COLLECTION", "REXO_EXACT_ANSIBLE_COLLECTION")]
    public async Task EarlierBroadAutomaticCollectionRoutePrecedesLaterExactRoute(
        bool isCi,
        string runtime,
        string broadRuntime,
        string exactRuntime,
        string broadName,
        string exactName)
    {
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    ProviderChain =
                    [
                        new() { Provider = "auto", Runtime = broadRuntime, Include = [broadName] },
                        new() { Provider = "auto", Runtime = exactRuntime, Include = [exactName] },
                    ],
                    ExposeInTemplates = true,
                },
            },
        });
        using var resolver = CreateResolver(config, isCi, runtime, new Dictionary<string, string>
        {
            [broadName] = "earlier-broad-value",
            [exactName] = "later-exact-value",
        });

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("earlier-broad-value", result.ResolvedValues[broadName]);
        Assert.Equal(
            runtime,
            resolver.DescribeAutomaticCollectionProvider(config.Secrets!.Collections!["application"]));
        Assert.Equal(runtime, resolver.CollectionResolutions["application"].Provider);
    }

    [Theory]
    [InlineData(true, "github-actions")]
    [InlineData(true, "awx")]
    [InlineData(false, "ansible")]
    public async Task UnavailableRuntimeProviderFallsBackToEnvironmentForBothOperations(bool isCi, string runtime)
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
        using var resolver = CreateResolver(config, isCi, runtime, new Dictionary<string, string>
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

    [Fact]
    public async Task AutomaticReferenceFailureDoesNotRetryImplicitFallbackWithItemSettings()
    {
        const string variable = "REXO_AUTO_ISOLATED_FALLBACK";
        const string reference = "op://sensitive/application/api-key";
        var original = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, reference);
        var external = new FakeProvider("exec", null, "unsafe external diagnostic");
        var onePassword = new FakeProvider("1password", null, $"failed for {reference}: token=unsafe");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(external);
        registry.Register(onePassword);
        var config = Config(new RepoSecretsConfig
        {
            Providers = new Dictionary<string, RepoSecretProviderConfig>
            {
                ["vault"] = new()
                {
                    Type = "exec",
                    Auth = new Dictionary<string, string> { ["vaultToken"] = "vault-auth" },
                    Settings = new Dictionary<string, JsonElement> { ["command"] = JsonSerializer.SerializeToElement("vault-tool") },
                },
                ["op"] = new()
                {
                    Type = "1password",
                    Auth = new Dictionary<string, string> { ["serviceAccountToken"] = "op-auth" },
                },
            },
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["apiKey"] = new()
                {
                    Env = variable,
                    Settings = new Dictionary<string, JsonElement> { ["command"] = JsonSerializer.SerializeToElement("unrelated-tool") },
                    ProviderChain =
                    [
                        new() { ProviderRef = "vault", Selector = "secret/application/api-key" },
                        new() { Provider = "auto", Env = variable },
                    ],
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions",
            new Dictionary<string, string> { [variable] = "file-value-must-not-win" }, registry);

        try
        {
            var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal(1, external.Calls);
            Assert.Equal("unrelated-tool", external.LastRequest!.Settings!["command"]);
            Assert.Equal(1, onePassword.Calls);
            Assert.Equal("op-auth", onePassword.LastRequest!.Auth!["serviceAccountToken"]);
            Assert.DoesNotContain("vaultToken", onePassword.LastRequest.Auth.Keys);
            Assert.Null(onePassword.LastRequest.Settings);
            Assert.Empty(result.ResolvedValues);
            Assert.DoesNotContain(result.Errors, error =>
                error.Message.Contains(reference, StringComparison.Ordinal) ||
                error.Message.Contains("unsafe", StringComparison.Ordinal) ||
                error.Message.Contains("vault-tool", StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    [Fact]
    public async Task ExplicitEnvironmentReferenceWithSettingsIsNotReusedByAutomaticRouting()
    {
        const string variable = "REXO_AUTO_REVERSE_REFERENCE";
        const string reference = "op://synthetic/reverse/field";
        var original = Environment.GetEnvironmentVariable(variable);
        Environment.SetEnvironmentVariable(variable, reference);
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
                    Settings = new Dictionary<string, JsonElement> { ["command"] = JsonSerializer.SerializeToElement("external-tool") },
                    ProviderChain =
                    [
                        new() { Provider = "env", Env = variable },
                        new() { Provider = "auto", Env = variable },
                    ],
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions",
            new Dictionary<string, string> { [variable] = "file-value-must-not-win" }, registry);

        try
        {
            var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal(2, onePassword.Calls);
            Assert.Equal("external-tool", onePassword.Requests[0].Settings!["command"]);
            Assert.Null(onePassword.Requests[1].Settings);
            Assert.Empty(result.ResolvedValues);
            Assert.DoesNotContain(result.Errors, error => error.Message.Contains(reference, StringComparison.Ordinal));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variable, original);
        }
    }

    [Fact]
    public async Task DistinctImplicitFallbackEnvironmentUsesIsolatedReferenceSettings()
    {
        const string automaticVariable = "REXO_AUTO_DISTINCT_AUTOMATIC";
        const string fallbackVariable = "REXO_AUTO_DISTINCT_FALLBACK";
        const string reference = "op://synthetic/distinct/fallback";
        var original = Environment.GetEnvironmentVariable(fallbackVariable);
        Environment.SetEnvironmentVariable(fallbackVariable, reference);
        var runtimeProvider = new FakeProvider("github-actions", null);
        var onePassword = new FakeProvider("1password", "resolved-fallback");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(runtimeProvider);
        registry.Register(onePassword);
        var config = Config(new RepoSecretsConfig
        {
            Providers = new Dictionary<string, RepoSecretProviderConfig>
            {
                ["op"] = new()
                {
                    Type = "1password",
                    Auth = new Dictionary<string, string> { ["serviceAccountToken"] = "op-auth" },
                },
            },
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new()
                {
                    Env = fallbackVariable,
                    Settings = new Dictionary<string, JsonElement>
                    {
                        ["command"] = JsonSerializer.SerializeToElement("unrelated-tool"),
                    },
                    ProviderChain = [new() { Provider = "auto", Env = automaticVariable }],
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>(), registry);

        try
        {
            var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal("resolved-fallback", result.ResolvedValues["key"]);
            Assert.Equal(1, runtimeProvider.Calls);
            Assert.Equal(1, onePassword.Calls);
            Assert.Null(onePassword.LastRequest!.Settings);
            Assert.Equal("op-auth", onePassword.LastRequest.Auth!["serviceAccountToken"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(fallbackVariable, original);
        }
    }

    [Fact]
    public async Task AutomaticRoutingReusesEquivalentRuntimeProcessAttempt()
    {
        const string variable = "REXO_AUTO_RUNTIME_EQUIVALENCE";
        var runtimeProvider = new FakeProvider("github-actions", null);
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(runtimeProvider);
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new()
                {
                    ProviderChain =
                    [
                        new() { Provider = "github-actions", Env = variable },
                        new() { Provider = "auto", Env = variable },
                    ],
                },
            },
        });
        using var resolver = CreateResolver(
            config, true, "github-actions", new Dictionary<string, string> { [variable] = "file-fallback-value" }, registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("file-fallback-value", result.ResolvedValues["key"]);
        Assert.Equal(1, runtimeProvider.Calls);
    }

    [Fact]
    public async Task AutomaticRoutingDoesNotReuseDifferentRuntimeProviderSelector()
    {
        const string explicitSelector = "REXO_AUTO_EXPLICIT_RUNTIME_SELECTOR";
        const string automaticSelector = "REXO_AUTO_DIFFERENT_RUNTIME_SELECTOR";
        var runtimeProvider = new FakeProvider("github-actions", null);
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(runtimeProvider);
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new()
                {
                    ProviderChain =
                    [
                        new() { Provider = "github-actions", Env = explicitSelector },
                        new() { Provider = "auto", Env = automaticSelector },
                    ],
                    FallbackToEnvironment = false,
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions",
            new Dictionary<string, string> { [automaticSelector] = "distinct-value" }, registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("distinct-value", result.ResolvedValues["key"]);
        Assert.Equal(2, runtimeProvider.Calls);
        Assert.Equal(explicitSelector, runtimeProvider.Requests[0].Selector);
        Assert.Equal(automaticSelector, runtimeProvider.Requests[1].Selector);
    }

    [Fact]
    public async Task DifferentExplicitEnvironmentRouteAfterAutomaticRouteRemainsEligible()
    {
        const string automaticSelector = "REXO_AUTO_DIFFERENT_FIRST";
        const string explicitSelector = "REXO_AUTO_DIFFERENT_SECOND";
        var runtimeProvider = new FakeProvider("github-actions", null);
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(runtimeProvider);
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new()
                {
                    ProviderChain =
                    [
                        new() { Provider = "auto", Env = automaticSelector },
                        new() { Provider = "env", Env = explicitSelector },
                    ],
                    FallbackToEnvironment = false,
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions",
            new Dictionary<string, string> { [explicitSelector] = "explicit-value" }, registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("explicit-value", result.ResolvedValues["key"]);
        Assert.Equal(1, runtimeProvider.Calls);
        Assert.Equal(automaticSelector, runtimeProvider.Requests[0].Selector);
    }

    [Fact]
    public async Task AutomaticRouteWithSharedExternalSettingsFallsBackWithoutForwardingThem()
    {
        var external = new FakeCollectionProvider("exec", new Dictionary<string, string>(), success: false);
        var automatic = new FakeCollectionProvider("env", new Dictionary<string, string> { ["API_KEY"] = "automatic-value" });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(external);
        registry.Register(automatic);
        var config = Config(new RepoSecretsConfig
        {
            Providers = new Dictionary<string, RepoSecretProviderConfig>
            {
                ["preferred"] = new()
                {
                    Type = "exec",
                    Auth = new Dictionary<string, string> { ["token"] = "external-auth" },
                    Settings = new Dictionary<string, JsonElement> { ["command"] = JsonSerializer.SerializeToElement("named-tool") },
                },
            },
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    ProviderChain =
                    [
                        new()
                        {
                            ProviderRef = "preferred",
                            Selector = "secret/application",
                            Settings = new Dictionary<string, JsonElement>
                            {
                                ["command"] = JsonSerializer.SerializeToElement("route-tool"),
                            },
                        },
                        new() { Provider = "auto" },
                    ],
                    Settings = new Dictionary<string, JsonElement>
                    {
                        ["command"] = JsonSerializer.SerializeToElement("shared-tool"),
                        ["mode"] = JsonSerializer.SerializeToElement("json"),
                        ["valuePath"] = JsonSerializer.SerializeToElement("data.data"),
                    },
                    Include = ["API_KEY"],
                    ExposeInTemplates = true,
                },
            },
        });
        using var resolver = CreateResolver(config, false, null, new Dictionary<string, string>(), registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(1, external.Calls);
        Assert.Equal("route-tool", external.LastRequest!.Settings!["command"]);
        Assert.Equal("external-auth", external.LastRequest.Auth!["token"]);
        Assert.Equal(1, automatic.Calls);
        Assert.Null(automatic.LastRequest!.Settings);
        Assert.Null(automatic.LastRequest.Auth);
        Assert.Equal("automatic-value", result.ResolvedValues["API_KEY"]);
    }

    [Fact]
    public void PassiveCollectionValidationAcceptsSharedExternalSettingsWithoutInvokingProviders()
    {
        var external = new FakeCollectionProvider("exec", new Dictionary<string, string>());
        var automatic = new FakeCollectionProvider("env", new Dictionary<string, string>());
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(external);
        registry.Register(automatic);
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    ProviderChain =
                    [
                        new()
                        {
                            Provider = "exec",
                            Settings = new Dictionary<string, JsonElement>
                            {
                                ["command"] = JsonSerializer.SerializeToElement("vault"),
                            },
                        },
                        new() { Provider = "auto" },
                    ],
                    Settings = new Dictionary<string, JsonElement>
                    {
                        ["mode"] = JsonSerializer.SerializeToElement("json"),
                        ["valuePath"] = JsonSerializer.SerializeToElement("data.data"),
                    },
                    Include = ["API_KEY"],
                },
            },
        });
        using var resolver = CreateResolver(config, false, null, new Dictionary<string, string>(), registry);

        var errors = resolver.ValidateCollectionConfigurations();

        Assert.Empty(errors);
        Assert.Equal(0, external.Calls);
        Assert.Equal(0, automatic.Calls);
    }

    [Fact]
    public async Task AutomaticCollectionAcceptsEnvModeAndDoesNotForwardIt()
    {
        var automatic = new FakeCollectionProvider("env", new Dictionary<string, string> { ["API_KEY"] = "value" });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(automatic);
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    Provider = "auto",
                    Include = ["API_KEY"],
                    Settings = new Dictionary<string, JsonElement> { ["mode"] = JsonSerializer.SerializeToElement("env") },
                },
            },
        });
        using var resolver = CreateResolver(config, false, null, new Dictionary<string, string>(), registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Null(automatic.LastRequest!.Settings);
    }

    [Fact]
    public async Task ExplicitGitLabCollectionStillRejectsRemoteMode()
    {
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    Provider = "gitlab-ci",
                    Include = ["API_KEY"],
                    Settings = new Dictionary<string, JsonElement> { ["mode"] = JsonSerializer.SerializeToElement("vault") },
                },
            },
        });
        using var resolver = CreateResolver(config, true, "gitlab-ci", new Dictionary<string, string>());

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains(result.Errors, error => error.Message.Contains("mode", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task InactiveAutomaticEnvironmentCollectionDoesNotResolveOrOwnRequiredMembers()
    {
        var baseConfig = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["repository"] = new() { Provider = "auto", Include = ["API_KEY"], Required = true, MapToEnv = true, ExposeInTemplates = true },
            },
        }) with
        {
            Environments = new Dictionary<string, RepoEnvironmentConfig>
            {
                ["production"] = new()
                {
                    Secrets = new RepoSecretsConfig
                    {
                        Collections = new Dictionary<string, RepoSecretCollectionConfig>
                        {
                            ["production"] = new() { Provider = "auto", Include = ["PRODUCTION_ONLY"], Required = true, MapToEnv = true, ExposeInTemplates = true },
                        },
                    },
                },
            },
        };
        var config = RepoConfigurationLoader.ApplyEnvironment(baseConfig, "production");
        using var resolver = CreateResolver(config, false, null, new Dictionary<string, string>
        {
            ["API_KEY"] = "repository-value",
            ["PRODUCTION_ONLY"] = "production-value",
        });

        var result = await resolver.PreflightRequiredAsync(
            ["API_KEY", "PRODUCTION_ONLY"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Array.Empty<string>(),
            activateEnvironmentCollections: false,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("repository-value", result.ResolvedValues["API_KEY"]);
        Assert.Equal("repository-value", result.MappedEnvironment["API_KEY"]);
        Assert.False(result.ResolvedValues.ContainsKey("PRODUCTION_ONLY"));
        Assert.False(result.MappedEnvironment.ContainsKey("PRODUCTION_ONLY"));
        Assert.False(resolver.CollectionResolutions.ContainsKey("production"));
        Assert.True(resolver.CollectionResolutions.ContainsKey("repository"));
        Assert.Contains(result.Errors, error => error.Message.Contains("PRODUCTION_ONLY", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ActiveAutomaticEnvironmentCollectionOverridesRepositoryAndIndividualItem()
    {
        var baseConfig = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["repository"] = new() { Provider = "auto", Include = ["API_KEY", "EXPLICIT"], Required = true, MapToEnv = true, ExposeInTemplates = true },
            },
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["EXPLICIT"] = new()
                {
                    Provider = "auto",
                    Env = "ITEM_EXPLICIT",
                    Required = true,
                    MapToEnv = "EXPLICIT_RUNTIME",
                    ExposeInTemplates = true,
                },
            },
        }) with
        {
            Environments = new Dictionary<string, RepoEnvironmentConfig>
            {
                ["production"] = new()
                {
                    Secrets = new RepoSecretsConfig
                    {
                        Collections = new Dictionary<string, RepoSecretCollectionConfig>
                        {
                            ["production"] = new()
                            {
                                Provider = "auto",
                                Prefix = "PRODUCTION_",
                                StripPrefix = true,
                                Include = ["PRODUCTION_API_KEY"],
                                Required = true,
                                MapToEnv = true,
                                ExposeInTemplates = true,
                            },
                        },
                    },
                },
            },
        };
        var config = RepoConfigurationLoader.ApplyEnvironment(baseConfig, "production");
        using var resolver = CreateResolver(config, false, null, new Dictionary<string, string>
        {
            ["API_KEY"] = "repository-value",
            ["PRODUCTION_API_KEY"] = "production-value",
            ["EXPLICIT"] = "collection-value",
            ["ITEM_EXPLICIT"] = "individual-value",
        });

        var result = await resolver.PreflightRequiredAsync(
            Array.Empty<string>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Array.Empty<string>(),
            activateEnvironmentCollections: true,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("production-value", result.ResolvedValues["API_KEY"]);
        Assert.Equal("production-value", result.MappedEnvironment["API_KEY"]);
        Assert.Equal("individual-value", result.ResolvedValues["EXPLICIT"]);
        Assert.Equal("individual-value", result.MappedEnvironment["EXPLICIT_RUNTIME"]);
        Assert.False(result.MappedEnvironment.ContainsKey("EXPLICIT"));
        Assert.Equal("env", resolver.CollectionResolutions["production"].Provider);
        Assert.Equal("env", resolver.CollectionResolutions["repository"].Provider);
    }

    [Fact]
    public async Task SameNameAutomaticEnvironmentCollectionReplacesRepositoryDefinition()
    {
        var baseConfig = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    ProviderChain = [new() { Provider = "exec", Selector = "secret/old" }, new() { Provider = "auto" }],
                    Include = ["REPOSITORY_API_KEY"],
                    MapToEnv = true,
                    ExposeInTemplates = true,
                },
            },
        }) with
        {
            Environments = new Dictionary<string, RepoEnvironmentConfig>
            {
                ["production"] = new()
                {
                    Secrets = new RepoSecretsConfig
                    {
                        Collections = new Dictionary<string, RepoSecretCollectionConfig>
                        {
                            ["application"] = new()
                            {
                                Provider = "auto",
                                Prefix = "PRODUCTION_",
                                StripPrefix = true,
                                Include = ["PRODUCTION_API_KEY"],
                                MapToEnv = true,
                                ExposeInTemplates = true,
                            },
                        },
                    },
                },
            },
        };
        var config = RepoConfigurationLoader.ApplyEnvironment(baseConfig, "production");
        var external = new FakeCollectionProvider("exec", new Dictionary<string, string> { ["REPOSITORY_API_KEY"] = "old-value" });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(external);
        using var resolver = CreateResolver(config, false, null,
            new Dictionary<string, string> { ["PRODUCTION_API_KEY"] = "production-value" }, registry);

        var result = await resolver.PreflightRequiredAsync(
            Array.Empty<string>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Array.Empty<string>(),
            activateEnvironmentCollections: true,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("production-value", result.ResolvedValues["API_KEY"]);
        Assert.Equal("production-value", result.MappedEnvironment["API_KEY"]);
        Assert.Equal(0, external.Calls);
        var effectiveCollection = config.Secrets!.Collections!["application"];
        Assert.Equal("auto", effectiveCollection.Provider);
        Assert.Null(effectiveCollection.ProviderChain);
    }

    [Fact]
    public async Task InactiveAutomaticCollectionRouteDoesNotAffectApplicableRouteOwnership()
    {
        var runtime = new FakeCollectionProvider("github-actions", new Dictionary<string, string> { ["API_KEY"] = "runtime-value" });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(runtime);
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    ProviderChain =
                    [
                        new() { Provider = "auto", Runtime = "local" },
                        new() { Provider = "auto", Runtime = "github-actions" },
                    ],
                    Include = ["API_KEY"],
                    Required = true,
                    ExposeInTemplates = true,
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>(), registry);

        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("runtime-value", result.ResolvedValues["API_KEY"]);
        Assert.Equal(1, runtime.Calls);
        Assert.Equal("github-actions", resolver.CollectionResolutions["application"].Provider);
    }

    [Fact]
    public async Task InactiveAutomaticCollectionRouteDoesNotOwnCommandRequiredMember()
    {
        var runtime = new FakeCollectionProvider("github-actions", new Dictionary<string, string> { ["API_KEY"] = "runtime-value" });
        var registry = new SecretProviderRegistry();
        registry.Register(runtime);
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["inactive"] = new()
                {
                    ProviderChain = [new() { Provider = "auto", Runtime = "local" }],
                    Include = ["INACTIVE_ONLY"],
                    Required = false,
                },
                ["active"] = new()
                {
                    ProviderChain = [new() { Provider = "auto", Runtime = "github-actions" }],
                    Include = ["API_KEY"],
                    Required = true,
                    ExposeInTemplates = true,
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>(), registry);

        var result = await resolver.PreflightRequiredAsync(
            ["INACTIVE_ONLY", "API_KEY"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Array.Empty<string>(),
            activateEnvironmentCollections: true,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal("runtime-value", result.ResolvedValues["API_KEY"]);
        Assert.Equal(1, runtime.Calls);
        Assert.Contains(result.Errors, error =>
            error.Message.Contains("INACTIVE_ONLY", StringComparison.Ordinal) &&
            error.Message.Contains("not defined by an individual secret or collection", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Errors, error => error.Source == "secrets.collections.inactive");
    }

    [Fact]
    public async Task CancellationBeforeAutomaticIndividualRoutePreventsProviderInvocation()
    {
        var runtimeProvider = new FakeProvider("github-actions", "must-not-resolve");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(runtimeProvider);
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig> { ["key"] = new() { Provider = "auto", Env = "REXO_AUTO_CANCELLED" } },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>(), registry);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            resolver.PreflightRequiredAsync(cancellation.Token));

        Assert.Equal(0, runtimeProvider.Calls);
        Assert.Empty(resolver.ResolvedValues);
    }

    [Fact]
    public async Task CancellationBeforeAutomaticCollectionRoutePreventsProviderInvocation()
    {
        var runtimeProvider = new FakeCollectionProvider("github-actions", new Dictionary<string, string> { ["API_KEY"] = "must-not-resolve" });
        var registry = new SecretProviderRegistry();
        registry.Register(runtimeProvider);
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new() { Provider = "auto", Include = ["API_KEY"], Required = true },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>(), registry);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            resolver.PreflightRequiredAsync(cancellation.Token));

        Assert.Equal(0, runtimeProvider.Calls);
        Assert.Empty(resolver.ResolvedValues);
        Assert.Empty(resolver.CollectionResolutions);
    }

    [Fact]
    public async Task CancellationDuringAutomaticIndividualProviderStopsFallbackAndPublishesNothing()
    {
        var runtimeProvider = new BlockingSecretProvider("github-actions");
        var laterProvider = new FakeProvider("exec", "must-not-resolve");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(runtimeProvider);
        registry.Register(laterProvider);
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new()
                {
                    ProviderChain = [new() { Provider = "auto", Env = "REXO_AUTO_CANCEL_DURING" }, new() { Provider = "exec" }],
                    FallbackToEnvironment = false,
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>(), registry);
        using var cancellation = new CancellationTokenSource();
        var resolution = resolver.PreflightRequiredAsync(cancellation.Token);
        await runtimeProvider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolution);

        Assert.Equal(1, runtimeProvider.Calls);
        Assert.Equal(0, laterProvider.Calls);
        Assert.Empty(resolver.ResolvedValues);
    }

    [Fact]
    public async Task CancellationDuringAutomaticReferenceResolutionStopsFallbackAndPublishesNothing()
    {
        const string reference = "op://synthetic/cancelled/field";
        var runtimeProvider = new FakeProvider("github-actions", reference);
        var onePasswordProvider = new BlockingSecretProvider("1password");
        var laterProvider = new FakeProvider("exec", "must-not-resolve");
        var registry = new SecretProviderRegistry();
        registry.Register(runtimeProvider);
        registry.Register(onePasswordProvider);
        registry.Register(laterProvider);
        var config = Config(new RepoSecretsConfig
        {
            Items = new Dictionary<string, RepoSecretConfig>
            {
                ["key"] = new()
                {
                    ProviderChain = [new() { Provider = "auto" }, new() { Provider = "exec" }],
                    FallbackToEnvironment = false,
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>(), registry);
        using var cancellation = new CancellationTokenSource();
        var resolution = resolver.PreflightRequiredAsync(cancellation.Token);
        await onePasswordProvider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolution);

        Assert.Equal(1, runtimeProvider.Calls);
        Assert.Equal(1, onePasswordProvider.Calls);
        Assert.Equal(0, laterProvider.Calls);
        Assert.Empty(resolver.ResolvedValues);
    }

    [Fact]
    public async Task CancellationDuringAutomaticCollectionStopsFallbackAndRegistersNothing()
    {
        var runtimeProvider = new BlockingCollectionProvider("github-actions");
        var laterProvider = new FakeCollectionProvider("exec", new Dictionary<string, string> { ["API_KEY"] = "must-not-resolve" });
        var registry = new SecretProviderRegistry();
        registry.Register(new EnvironmentSecretCollectionProvider());
        registry.Register(runtimeProvider);
        registry.Register(laterProvider);
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    ProviderChain =
                    [
                        new() { Provider = "auto" },
                        new()
                        {
                            Provider = "exec",
                            Settings = new Dictionary<string, JsonElement>
                            {
                                ["command"] = JsonSerializer.SerializeToElement("later-tool"),
                            },
                        },
                    ],
                    Include = ["API_KEY"],
                    Prefix = "API_",
                    ExposeInTemplates = true,
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>(), registry);
        using var cancellation = new CancellationTokenSource();
        var resolution = resolver.PreflightRequiredAsync(cancellation.Token);
        await runtimeProvider.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resolution);

        Assert.Equal(1, runtimeProvider.Calls);
        Assert.Equal(0, laterProvider.Calls);
        Assert.Empty(resolver.ResolvedValues);
        Assert.Empty(resolver.CollectionResolutions);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task CancellationDuringAutomaticCollectionReferenceResolutionRejectsCandidate(int cancelOnCall)
    {
        using var cancellation = new CancellationTokenSource();
        var runtimeProvider = new FakeCollectionProvider("github-actions", new Dictionary<string, string>
        {
            ["APP_FIRST"] = "op://synthetic/first/field",
            ["APP_LAST"] = "op://synthetic/last/field",
        });
        var onePasswordProvider = new CancelOnCallSecretProvider(cancellation, cancelOnCall);
        var fallbackProvider = new FakeCollectionProvider("exec", new Dictionary<string, string>
        {
            ["APP_FIRST"] = "must-not-resolve",
            ["APP_LAST"] = "must-not-resolve",
        });
        var registry = new SecretProviderRegistry();
        registry.Register(runtimeProvider);
        registry.Register(onePasswordProvider);
        registry.Register(fallbackProvider);
        var config = Config(new RepoSecretsConfig
        {
            Collections = new Dictionary<string, RepoSecretCollectionConfig>
            {
                ["application"] = new()
                {
                    ProviderChain =
                    [
                        new() { Provider = "auto" },
                        new()
                        {
                            Provider = "exec",
                            Settings = new Dictionary<string, JsonElement>
                            {
                                ["command"] = JsonSerializer.SerializeToElement("later-tool"),
                            },
                        },
                    ],
                    Prefix = "APP_",
                    StripPrefix = true,
                    Include = ["APP_FIRST", "APP_LAST"],
                    ExposeInTemplates = true,
                    MapToEnv = true,
                },
            },
        });
        using var resolver = CreateResolver(config, true, "github-actions", new Dictionary<string, string>(), registry);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            resolver.PreflightRequiredAsync(cancellation.Token));

        Assert.Equal(1, runtimeProvider.Calls);
        Assert.Equal(cancelOnCall, onePasswordProvider.Calls);
        Assert.Equal(0, fallbackProvider.Calls);
        Assert.Empty(resolver.ResolvedValues);
        Assert.Empty(resolver.MappedEnvironment);
        Assert.Empty(resolver.CollectionResolutions);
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
    public async Task CollectionAttemptDeduplicationRetainsRoutesWithDifferentOptionalMembers()
    {
        const string optionalMember = "REXO_AUTO_OPTIONAL_EQUIVALENCE";
        var original = Environment.GetEnvironmentVariable(optionalMember);
        Environment.SetEnvironmentVariable(optionalMember, null);
        try
        {
            var config = Config(new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["application"] = new()
                    {
                        ProviderChain =
                        [
                            new() { Provider = "auto", Include = [optionalMember], Optional = [] },
                            new() { Provider = "env", Include = [optionalMember], Optional = [optionalMember] },
                        ],
                    },
                },
            });
            using var resolver = CreateResolver(config, false, null, new Dictionary<string, string>());

            var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.True(result.Success);
            Assert.True(resolver.CollectionResolutions["application"].Success);
            Assert.Empty(resolver.CollectionResolutions["application"].Members!);
        }
        finally
        {
            Environment.SetEnvironmentVariable(optionalMember, original);
        }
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

    private sealed class FakeProvider(string type, string? value, string? error = null) : ISecretProvider
    {
        public string Type => type;
        public int Calls { get; private set; }
        public SecretRequest? LastRequest { get; private set; }
        public List<SecretRequest> Requests { get; } = [];

        public Task<SecretResolution> ResolveAsync(SecretRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            LastRequest = request;
            Requests.Add(request);
            return Task.FromResult(new SecretResolution(
                request.Name, value is not null, value, Type, "test", value is null ? error ?? "provider failed" : null));
        }
    }

    private sealed class FakeCollectionProvider(
        string type,
        IReadOnlyDictionary<string, string> members,
        bool success = true)
        : ISecretProvider, ISecretCollectionProvider
    {
        public string Type => type;
        public int Calls { get; private set; }
        public SecretCollectionRequest? LastRequest { get; private set; }

        public Task<SecretResolution> ResolveAsync(SecretRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new SecretResolution(request.Name, false, null, Type, "test"));

        public Task<SecretCollectionResolution> ResolveCollectionAsync(
            SecretCollectionRequest request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Calls++;
            LastRequest = request;
            return Task.FromResult(new SecretCollectionResolution(
                success, Type, "test", success ? members : null,
                error: success ? null : "provider unavailable",
                failureKind: success ? SecretCollectionFailureKind.None : SecretCollectionFailureKind.ProviderUnavailable));
        }
    }

    private sealed class BlockingSecretProvider(string type) : ISecretProvider
    {
        public string Type => type;
        public int Calls { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<SecretResolution> ResolveAsync(SecretRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new SecretResolution(request.Name, true, "unreachable", Type, "test");
        }
    }

    private sealed class CancelOnCallSecretProvider(
        CancellationTokenSource cancellation,
        int cancelOnCall) : ISecretProvider
    {
        public string Type => "1password";
        public int Calls { get; private set; }

        public Task<SecretResolution> ResolveAsync(SecretRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            if (Calls == cancelOnCall)
            {
                cancellation.Cancel();
            }

            return Task.FromResult(new SecretResolution(
                request.Name, true, $"resolved-{Calls}", Type, "synthetic"));
        }
    }

    private sealed class BlockingCollectionProvider(string type) : ISecretProvider, ISecretCollectionProvider
    {
        public string Type => type;
        public int Calls { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<SecretResolution> ResolveAsync(SecretRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new SecretResolution(request.Name, false, null, Type, "test"));

        public async Task<SecretCollectionResolution> ResolveCollectionAsync(
            SecretCollectionRequest request,
            CancellationToken cancellationToken)
        {
            Calls++;
            Started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return new SecretCollectionResolution(true, Type, "test", new Dictionary<string, string>());
        }
    }
}
