namespace Rexo.Execution.Tests;

using Rexo.Configuration.Models;
using Rexo.Core.Abstractions;
using Rexo.Core.Models;
using Rexo.Execution.Secrets;

[Collection("EnvVar Mutation Sequential")]
public sealed class SecretCollectionExecutionTests
{
    [Fact]
    public async Task SuccessfulAllOptionalEmptyCollectionStopsFallbackChain()
    {
        var empty = new FakeCollectionProvider("empty", new Dictionary<string, string>());
        var later = new FakeCollectionProvider("later", new Dictionary<string, string> { ["APP_OPTIONAL"] = "later-value" });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(empty);
        registry.Register(later);
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["application"] = new()
                    {
                        Include = ["APP_OPTIONAL"],
                        Optional = ["APP_OPTIONAL"],
                        ProviderChain =
                        [
                            new RepoSecretCollectionRouteConfig { Provider = "empty" },
                            new RepoSecretCollectionRouteConfig { Provider = "later" },
                        ],
                    },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

        var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.True(preflight.Success);
        Assert.Equal(1, empty.Calls);
        Assert.Equal(0, later.Calls);
        Assert.False(resolver.CollectionResolutions["application"].Members!.Any());
    }

    [Fact]
    public async Task OptionalMemberDoesNotMakeProviderFailureSuccessful()
    {
        var provider = new FailingCollectionProvider("failing");
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(provider);
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["application"] = new()
                    {
                        Provider = "failing",
                        Include = ["APP_OPTIONAL"],
                        Optional = ["APP_OPTIONAL"],
                    },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

        var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(preflight.Success);
        Assert.Equal(SecretCollectionFailureKind.ProviderUnavailable, resolver.CollectionResolutions["application"].FailureKind);
    }

    [Fact]
    public async Task PresentInvalidOptionalValueRemainsInvalid()
    {
        var provider = new FakeCollectionProvider("custom", new Dictionary<string, string> { ["APP_OPTIONAL"] = " \t " });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(provider);
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["application"] = new()
                    {
                        Provider = "custom",
                        Include = ["APP_OPTIONAL"],
                        Optional = ["APP_OPTIONAL"],
                    },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

        var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(preflight.Success);
        Assert.Equal(SecretCollectionFailureKind.InvalidMemberValue, resolver.CollectionResolutions["application"].FailureKind);
    }

    [Fact]
    public async Task RouteLevelEmptyOptionalListClearsInheritedOptionalMembers()
    {
        var empty = new FakeCollectionProvider("empty", new Dictionary<string, string>());
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(empty);
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["application"] = new()
                    {
                        Include = ["APP_REQUIRED", "APP_OPTIONAL"],
                        Optional = ["APP_OPTIONAL"],
                        ProviderChain =
                        [
                            new RepoSecretCollectionRouteConfig
                            {
                                Provider = "empty",
                                Include = ["APP_OPTIONAL"],
                                Optional = [],
                            },
                        ],
                    },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

        var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(preflight.Success);
        Assert.Equal(SecretCollectionFailureKind.MissingSource, resolver.CollectionResolutions["application"].FailureKind);
        Assert.Equal(1, empty.Calls);
    }

    [Fact]
    public async Task EntirelyOptionalIncludeMayResolveEmptyButLegacyIncludeFails()
    {
        var provider = new FakeCollectionProvider("custom", new Dictionary<string, string>());
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(provider);
        var collection = new RepoSecretCollectionConfig
        {
            Provider = "custom",
            Include = ["OPTIONAL_MEMBER"],
            Optional = ["OPTIONAL_MEMBER"],
            MapToEnv = true,
        };
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig> { ["application"] = collection },
            },
        };
        using (var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry))
        {
            var result = await resolver.PreflightRequiredAsync(CancellationToken.None);
            Assert.True(result.Success);
            Assert.Empty(result.MappedEnvironment);
        }

        config.Secrets.Collections["application"] = collection with { Optional = null };
        using var legacy = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);
        Assert.False((await legacy.PreflightRequiredAsync(CancellationToken.None)).Success);
    }

    [Fact]
    public async Task LegacyEnvironmentCollectionIgnoresUnusablePrefixMembers()
    {
        const string prefix = "REXO_LEGACY_EMPTY_COLLECTION_";
        var emptyAmbient = prefix + "EMPTY_AMBIENT";
        var whitespaceAmbient = prefix + "WHITESPACE_AMBIENT";
        var usableAmbient = prefix + "USABLE_AMBIENT";
        var emptyFile = prefix + "EMPTY_FILE";
        var previous = new[]
        {
            emptyAmbient,
            whitespaceAmbient,
            usableAmbient,
            emptyFile,
        }.ToDictionary(name => name, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
        try
        {
            Environment.SetEnvironmentVariable(emptyAmbient, string.Empty);
            Environment.SetEnvironmentVariable(whitespaceAmbient, " \t ");
            Environment.SetEnvironmentVariable(usableAmbient, "database");
            Environment.SetEnvironmentVariable(emptyFile, null);
            Assert.Equal(string.Empty, Environment.GetEnvironmentVariable(emptyAmbient));
            Assert.Equal(" \t ", Environment.GetEnvironmentVariable(whitespaceAmbient));
            var provider = new EnvironmentSecretCollectionProvider();

            var result = await provider.ResolveCollectionAsync(
                new SecretCollectionRequest(
                    "application",
                    "env",
                    null,
                    null,
                    FileEnvironment: new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        [emptyFile] = string.Empty,
                    },
                    Prefix: prefix),
                CancellationToken.None);

            Assert.True(result.Success);
            var members = result.Members!;
            Assert.Single(members);
            Assert.Equal("database", members[usableAmbient]);
        }
        finally
        {
            foreach (var (name, value) in previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" \t ")]
    public async Task LegacyExplicitIncludeFailsWhenNoUsableValueExists(string? processValue)
    {
        const string name = "REXO_LEGACY_REQUIRED_COLLECTION_VALUE";
        var previous = Environment.GetEnvironmentVariable(name);
        try
        {
            Environment.SetEnvironmentVariable(name, processValue);
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["application"] = new()
                        {
                            Provider = "env",
                            Include = [name],
                        },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(
                config,
                new Dictionary<string, string>(StringComparer.Ordinal) { [name] = string.Empty },
                SecretProviderRegistry.CreateDefault());

            var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.False(result.Success);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, previous);
        }
    }

    [Fact]
    public async Task OptionalEnvironmentMembersDistinguishAbsentInvalidAndDotenvFallbackValues()
    {
        const string absentName = "REXO_OPTIONAL_COLLECTION_ABSENT";
        const string validName = "REXO_OPTIONAL_COLLECTION_VALID";
        const string invalidName = "REXO_OPTIONAL_COLLECTION_INVALID";
        const string fallbackName = "REXO_OPTIONAL_COLLECTION_FALLBACK";
        const string emptyFileName = "REXO_OPTIONAL_COLLECTION_EMPTY_FILE";
        var previous = new[]
        {
            absentName,
            validName,
            invalidName,
            fallbackName,
            emptyFileName,
        }.ToDictionary(name => name, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
        try
        {
            Environment.SetEnvironmentVariable(absentName, null);
            Environment.SetEnvironmentVariable(validName, "process-value");
            Environment.SetEnvironmentVariable(invalidName, " \t ");
            Environment.SetEnvironmentVariable(fallbackName, string.Empty);
            Environment.SetEnvironmentVariable(emptyFileName, null);
            var provider = new EnvironmentSecretCollectionProvider();
            var fileEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [fallbackName] = "dotenv-value",
                [emptyFileName] = string.Empty,
            };

            var result = await provider.ResolveCollectionAsync(
                new SecretCollectionRequest(
                    "application",
                    "env",
                    null,
                    null,
                    FileEnvironment: fileEnvironment,
                    Include: [absentName, validName, invalidName, fallbackName, emptyFileName],
                    Optional: [absentName, validName, invalidName, fallbackName, emptyFileName]),
                CancellationToken.None);

            Assert.True(result.Success);
            var members = result.Members!;
            Assert.DoesNotContain(absentName, members.Keys);
            Assert.Equal("process-value", members[validName]);
            Assert.Equal(" \t ", members[invalidName]);
            Assert.Equal("dotenv-value", members[fallbackName]);
            Assert.Equal(string.Empty, members[emptyFileName]);

            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["application"] = new()
                        {
                            Provider = "env",
                            Include = [invalidName, emptyFileName],
                            Optional = [invalidName, emptyFileName],
                        },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(
                config,
                new Dictionary<string, string>(StringComparer.Ordinal),
                SecretProviderRegistry.CreateDefault());

            var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.False(preflight.Success);
            Assert.Equal(SecretCollectionFailureKind.InvalidMemberValue, resolver.CollectionResolutions["application"].FailureKind);
        }
        finally
        {
            foreach (var (name, value) in previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    [Fact]
    public async Task OptionalEnvironmentMemberDoesNotChangeUnrelatedLegacyRequiredMemberHandling()
    {
        const string optionalName = "REXO_OPTIONAL_MIXED_COLLECTION_VALUE";
        const string legacyName = "REXO_LEGACY_MIXED_COLLECTION_EMPTY";
        var previous = new[]
        {
            optionalName,
            legacyName,
        }.ToDictionary(name => name, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
        try
        {
            Environment.SetEnvironmentVariable(optionalName, "optional-value");
            Environment.SetEnvironmentVariable(legacyName, string.Empty);
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["application"] = new()
                        {
                            Provider = "env",
                            Include = [optionalName, legacyName],
                            Optional = [optionalName],
                        },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(
                config,
                new Dictionary<string, string>(StringComparer.Ordinal),
                SecretProviderRegistry.CreateDefault());

            var result = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal(SecretCollectionFailureKind.MissingMembers, resolver.CollectionResolutions["application"].FailureKind);
        }
        finally
        {
            foreach (var (name, value) in previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }

    [Fact]
    public async Task OptionalMembersMustBelongToEffectiveInclude()
    {
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["application"] = new()
                    {
                        Provider = "env",
                        Include = ["APP_REQUIRED"],
                        Optional = ["APP_OTHER"],
                    },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), SecretProviderRegistry.CreateDefault());
        var result = await resolver.PreflightRequiredAsync(CancellationToken.None);
        Assert.False(result.Success);
        Assert.Contains(result.Errors, error => error.Message.Contains("optional members", StringComparison.Ordinal));
    }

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
            using var resolver = new ConfigSecretResolver(
                config,
                new Dictionary<string, string>(),
                SecretProviderRegistry.CreateDefault());

            var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.True(preflight.Success);
            Assert.Equal("collection-secret", await resolver.GetSecretValueAsync("DATABASE_PASSWORD", CancellationToken.None));
            Assert.Equal("collection-secret", preflight.MappedEnvironment["DATABASE_PASSWORD"]);
            Assert.Equal("collection-secret", preflight.ResolvedValues["DATABASE_PASSWORD"]);
            Assert.Equal("application", preflight.Metadata["DATABASE_PASSWORD"].Collection);
        }
        finally
        {
            Environment.SetEnvironmentVariable(prefix + "DATABASE_PASSWORD", original);
        }
    }

    [Theory]
    [InlineData("env")]
    [InlineData("awx")]
    [InlineData("ansible")]
    public async Task EnvironmentCollectionRejectsUnrestrictedAmbientImport(string provider)
    {
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["everything"] = new() { Provider = provider, Required = false },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(
            config,
            new Dictionary<string, string>(),
            SecretProviderRegistry.CreateDefault());

        var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(preflight.Success);
        Assert.Contains(preflight.Errors, error => error.Message.Contains("prefix or include list", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("awx", true)]
    [InlineData("ansible", false)]
    public async Task AutomationProviderAliasesResolveIndividualSecretsAndCollections(
        string provider,
        bool isCi)
    {
        const string itemEnvironmentName = "REXO_TEST_AUTOMATION_ITEM";
        const string collectionPrefix = "REXO_TEST_AUTOMATION_COLLECTION_";
        const string collectionEnvironmentName = collectionPrefix + "API_KEY";
        const string syntheticValue = "synthetic-automation-secret";
        var originalItemValue = Environment.GetEnvironmentVariable(itemEnvironmentName);
        var originalCollectionValue = Environment.GetEnvironmentVariable(collectionEnvironmentName);
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable(itemEnvironmentName, syntheticValue);
        Environment.SetEnvironmentVariable(collectionEnvironmentName, syntheticValue);

        try
        {
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Providers = new Dictionary<string, RepoSecretProviderConfig>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["automation"] = new() { Type = provider },
                    },
                    Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["ITEM_KEY"] = new()
                        {
                            ProviderChain =
                            [
                                new RepoSecretProviderRouteConfig
                                {
                                    ProviderRef = "automation",
                                    Runtime = provider,
                                    Env = itemEnvironmentName,
                                },
                            ],
                        },
                    },
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["application"] = new()
                        {
                            ProviderChain =
                            [
                                new RepoSecretCollectionRouteConfig
                                {
                                    ProviderRef = "automation",
                                    Runtime = provider,
                                    Prefix = collectionPrefix,
                                    StripPrefix = true,
                                    Include = [collectionEnvironmentName],
                                },
                            ],
                            MapToEnv = true,
                        },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(
                config,
                new Dictionary<string, string>(),
                SecretProviderRegistry.CreateDefault(),
                new CiInfo(isCi, provider, null, null, false));

            var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.True(preflight.Success);
            Assert.Equal(syntheticValue, preflight.ResolvedValues["ITEM_KEY"]);
            Assert.Equal(syntheticValue, preflight.AllResolvedValues!["API_KEY"]);
            Assert.Equal(provider, preflight.Metadata["ITEM_KEY"].Provider);
            Assert.Equal(provider, preflight.Metadata["API_KEY"].Provider);
            Assert.Equal(syntheticValue, preflight.MappedEnvironment["API_KEY"]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(itemEnvironmentName, originalItemValue);
            Environment.SetEnvironmentVariable(collectionEnvironmentName, originalCollectionValue);
        }
    }

    [Theory]
    [InlineData("awx", true, "ci", true)]
    [InlineData("awx", true, "local", false)]
    [InlineData("ansible", false, "local", true)]
    [InlineData("ansible", false, "ci", false)]
    public async Task AutomationRuntimeSelectorsRespectBroadCiAndLocalContexts(
        string provider,
        bool isCi,
        string runtime,
        bool shouldResolve)
    {
        const string prefix = "REXO_TEST_AUTOMATION_RUNTIME_";
        const string environmentName = prefix + "API_KEY";
        const string syntheticValue = "synthetic-runtime-secret";
        var originalValue = Environment.GetEnvironmentVariable(environmentName);
        Environment.SetEnvironmentVariable(environmentName, syntheticValue);

        try
        {
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["application"] = new()
                        {
                            ProviderChain =
                            [
                                new RepoSecretCollectionRouteConfig
                                {
                                    Provider = provider,
                                    Runtime = runtime,
                                    Prefix = prefix,
                                    StripPrefix = true,
                                    Include = [environmentName],
                                },
                            ],
                        },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(
                config,
                new Dictionary<string, string>(),
                SecretProviderRegistry.CreateDefault(),
                new CiInfo(isCi, provider, null, null, false));

            var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.Equal(shouldResolve, preflight.Success);
            if (shouldResolve)
            {
                Assert.Equal(syntheticValue, preflight.AllResolvedValues!["API_KEY"]);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(environmentName, originalValue);
        }
    }

    [Theory]
    [InlineData("awx")]
    [InlineData("ansible")]
    public async Task AutomationProviderCanBeUsedWithoutMatchingContextMarker(string providerType)
    {
        const string variableName = "REXO_TEST_AUTOMATION_EXPLICIT_PROVIDER";
        const string syntheticValue = "synthetic-explicit-provider-secret";
        var originalValue = Environment.GetEnvironmentVariable(variableName);
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable(variableName, syntheticValue);

        try
        {
            var registry = SecretProviderRegistry.CreateDefault();
            Assert.True(registry.TryResolve(providerType, out var provider));
            Assert.NotNull(provider);

            var result = await provider!.ResolveAsync(
                new SecretRequest(
                    "API_KEY",
                    providerType,
                    variableName,
                    Required: true,
                    SecretCachePolicy.Disabled),
                CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal(syntheticValue, result.Value);
            Assert.Equal(providerType, result.Provider);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variableName, originalValue);
        }
    }

    [Fact]
    public async Task CollectionDoesNotInheritIndividualOnePasswordSelector()
    {
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig
                {
                    ProviderChain =
                    [
                        new RepoSecretProviderRouteConfig
                        {
                            Provider = "1password",
                            Selector = "op://Development/Database/password",
                        },
                    ],
                },
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["application"] = new(),
                },
            },
        };
        using var resolver = new ConfigSecretResolver(
            config,
            new Dictionary<string, string>(),
            SecretProviderRegistry.CreateDefault());

        var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(preflight.Success);
        Assert.Contains(preflight.Errors, error =>
            error.Message.Contains("1Password collection resolution requires a selector", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OptionalCollectionRejectsUnsupportedRuntimeAndEmptyFiltersStructurally()
    {
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["optional"] = new()
                    {
                        Required = false,
                        ProviderChain =
                        [
                            new RepoSecretCollectionRouteConfig
                            {
                                Provider = "env",
                                Runtime = "github-action",
                                Prefix = "APP_",
                                Include = [],
                            },
                        ],
                    },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(
            config,
            new Dictionary<string, string>(),
            SecretProviderRegistry.CreateDefault());

        var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(preflight.Success);
        Assert.Contains(preflight.Errors, error =>
            error.Message.Contains("runtime 'github-action' is not supported", StringComparison.Ordinal));
        Assert.Contains(preflight.Errors, error =>
            error.Message.Contains("include and exclude lists must be omitted", StringComparison.Ordinal));
    }

    [Fact]
    public async Task OptionalCollectionRejectsWhitespaceProviderAndControlPrefixBeforeResolution()
    {
        var provider = new FakeCollectionProvider("custom",
            new Dictionary<string, string> { ["APP_API_KEY"] = "value" });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(provider);
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig { Provider = "custom" },
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["optional"] = new() { Provider = " ", Prefix = "APP_\n", Required = false },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

        var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

        Assert.False(preflight.Success);
        Assert.Equal(0, provider.Calls);
        Assert.Contains(preflight.Errors, error => error.Message.Contains("provider and providerRef", StringComparison.Ordinal));
        Assert.Contains(preflight.Errors, error => error.Message.Contains("prefix must not", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExplicitDiagnosticsActivateOptionalCollections()
    {
        const string variableName = "OPTIONAL_COLLECTION_SECRET";
        var original = Environment.GetEnvironmentVariable(variableName);
        Environment.SetEnvironmentVariable(variableName, "optional-secret");
        try
        {
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["optional"] = new()
                        {
                            Provider = "env",
                            Include = [variableName],
                            Required = false,
                        },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(
                config,
                new Dictionary<string, string>(),
                SecretProviderRegistry.CreateDefault());

            var preflight = await resolver.PreflightRequiredAsync(
                Array.Empty<string>(),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                Array.Empty<string>(),
                activateEnvironmentCollections: true,
                cancellationToken: CancellationToken.None,
                activateOptionalCollections: true);

            Assert.True(preflight.Success);
            Assert.True(resolver.CollectionResolutions["optional"].Success);
        }
        finally
        {
            Environment.SetEnvironmentVariable(variableName, original);
        }
    }

    [Fact]
    public async Task CollectionMappingCannotOverwriteConfiguredCiOutputPrefix()
    {
        var variableName = "APP_RUN_ID";
        var original = Environment.GetEnvironmentVariable(variableName);
        Environment.SetEnvironmentVariable(variableName, "secret-value");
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
                            Include = [variableName],
                            MapToEnv = true,
                        },
                    },
                },
                Outputs = new RepoOutputsConfig
                {
                    Ci = new RepoCiOutputsConfig { Prefix = "APP_" },
                },
            };
            using var resolver = new ConfigSecretResolver(
                config,
                new Dictionary<string, string>(),
                SecretProviderRegistry.CreateDefault());

            var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.False(preflight.Success);
            Assert.Contains(preflight.Errors, error => error.Message.Contains("reserved", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variableName, original);
        }
    }

    [Theory]
    [InlineData("REXO_AUTOMATION_CONTEXT")]
    [InlineData("REXO_AUTOMATION_JOB_ID")]
    [InlineData("REXO_AUTOMATION_ACTOR")]
    [InlineData("REXO_AUTOMATION_JOB_URL")]
    public async Task CollectionMappingsCannotOverwriteAutomationRuntimeVariables(string runtimeVariable)
    {
        const string prefix = "REXO_TEST_RESERVED_SOURCE_";
        var sourceName = prefix + runtimeVariable;
        var original = Environment.GetEnvironmentVariable(sourceName);
        Environment.SetEnvironmentVariable(sourceName, "synthetic-reserved-mapping-value");

        try
        {
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["application"] = new()
                        {
                            Provider = "awx",
                            Prefix = prefix,
                            StripPrefix = true,
                            Include = [sourceName],
                            MapToEnv = true,
                        },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(
                config,
                new Dictionary<string, string>(),
                SecretProviderRegistry.CreateDefault(),
                new CiInfo(true, "awx", null, null, false));

            var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.False(preflight.Success);
            Assert.Contains(preflight.Errors, error =>
                error.Message.Contains("reserved runtime variable", StringComparison.OrdinalIgnoreCase) &&
                error.Message.Contains(runtimeVariable, StringComparison.Ordinal));
            Assert.DoesNotContain("synthetic-reserved-mapping-value",
                string.Join(Environment.NewLine, preflight.Errors.Select(error => error.Message)),
                StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(sourceName, original);
        }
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
            using var resolver = new ConfigSecretResolver(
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
    public async Task IncompleteCollectionCandidateFallsBackWithoutMixingMembers()
        {
            var first = new FakeCollectionProvider("first",
                new Dictionary<string, string> { ["API_KEY"] = "first-api" });
            var second = new FakeCollectionProvider("second",
                new Dictionary<string, string>
                {
                    ["API_KEY"] = "second-api",
                    ["DATABASE_PASSWORD"] = "second-database",
                });
            var registry = SecretProviderRegistry.CreateDefault();
            registry.Register(first);
            registry.Register(second);
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Defaults = new RepoSecretDefaultsConfig { StopOnFirstError = true },
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["application"] = new()
                        {
                            ProviderChain =
                            [
                                new RepoSecretCollectionRouteConfig { Provider = "first" },
                                new RepoSecretCollectionRouteConfig { Provider = "second" },
                            ],
                            Include = ["API_KEY", "DATABASE_PASSWORD"],
                            StopOnFirstError = false,
                        },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

            var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.True(preflight.Success);
            Assert.Equal("second-api", await resolver.GetSecretValueAsync("API_KEY", CancellationToken.None));
            Assert.Equal("second-database", await resolver.GetSecretValueAsync("DATABASE_PASSWORD", CancellationToken.None));
        }

    [Fact]
    public async Task CommandRequiredTransformedMembersParticipateInCollectionFallback()
    {
        var first = new FakeCollectionProvider("first",
            new Dictionary<string, string> { ["APP_DATABASE_PASSWORD"] = "first-database" });
        var second = new FakeCollectionProvider("second",
            new Dictionary<string, string>
            {
                ["APP_DATABASE_PASSWORD"] = "second-database",
                ["APP_API_KEY"] = "second-api",
            });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(first);
        registry.Register(second);
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["application"] = new()
                    {
                        ProviderChain =
                        [
                            new RepoSecretCollectionRouteConfig { Provider = "first" },
                            new RepoSecretCollectionRouteConfig { Provider = "second" },
                        ],
                        Prefix = "APP_",
                        StripPrefix = true,
                        MapToEnv = true,
                    },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

        var preflight = await resolver.PreflightRequiredAsync(
            ["DATABASE_PASSWORD", "API_KEY"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            CancellationToken.None);

        Assert.True(preflight.Success);
        Assert.Equal(1, first.Calls);
        Assert.Equal(1, second.Calls);
        Assert.Equal("second-database", await resolver.GetSecretValueAsync("DATABASE_PASSWORD", CancellationToken.None));
        Assert.Equal("second-api", await resolver.GetSecretValueAsync("API_KEY", CancellationToken.None));
    }

    [Fact]
    public async Task EstablishedPrefixOwnershipSurvivesLaterRouteExclusionRegardlessOfRouteOrder()
    {
        async Task AssertForwardAndReverseAsync(
            IReadOnlyList<RepoSecretCollectionRouteConfig> routes)
        {
            var first = new FakeCollectionProvider("first",
                new Dictionary<string, string> { ["APP_OTHER"] = "first-other" });
            var second = new FakeCollectionProvider("second",
                new Dictionary<string, string> { ["APP_OTHER"] = "second-other" });
            var registry = SecretProviderRegistry.CreateDefault();
            registry.Register(first);
            registry.Register(second);
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["application"] = new()
                        {
                            ProviderChain = routes,
                            Prefix = "APP_",
                            StripPrefix = false,
                            Required = true,
                        },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

            var preflight = await resolver.PreflightRequiredAsync(
                ["APP_PASSWORD"],
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                CancellationToken.None);

            Assert.False(preflight.Success);
            Assert.False(resolver.CollectionResolutions["application"].Success);
            Assert.Contains(preflight.Errors, error =>
                error.Message.Contains("Required secret 'APP_PASSWORD'", StringComparison.Ordinal));
        }

        await AssertForwardAndReverseAsync(
        [
            new RepoSecretCollectionRouteConfig { Provider = "first" },
            new RepoSecretCollectionRouteConfig { Provider = "second", Exclude = ["APP_PASSWORD"] },
        ]);
        await AssertForwardAndReverseAsync(
        [
            new RepoSecretCollectionRouteConfig { Provider = "second", Exclude = ["APP_PASSWORD"] },
            new RepoSecretCollectionRouteConfig { Provider = "first" },
        ]);
    }

    [Fact]
    public async Task TwoUnrestrictedCollectionsIndependentlySatisfyRequiredMembers()
    {
        var database = new FakeCollectionProvider("database",
            new Dictionary<string, string> { ["DATABASE_PASSWORD"] = "database-secret" });
        var publishing = new FakeCollectionProvider("publishing",
            new Dictionary<string, string> { ["NUGET_API_KEY"] = "publishing-secret" });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(database);
        registry.Register(publishing);
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["database"] = new() { Provider = "database", Required = true },
                    ["publishing"] = new() { Provider = "publishing", Required = true },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

        var preflight = await resolver.PreflightRequiredAsync(
            ["DATABASE_PASSWORD", "NUGET_API_KEY"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            CancellationToken.None);

        Assert.True(preflight.Success);
        Assert.Equal("database-secret", await resolver.GetSecretValueAsync("DATABASE_PASSWORD", CancellationToken.None));
        Assert.Equal("publishing-secret", await resolver.GetSecretValueAsync("NUGET_API_KEY", CancellationToken.None));
        Assert.Equal(1, database.Calls);
        Assert.Equal(1, publishing.Calls);
    }

    [Fact]
    public async Task ReversedUnrestrictedCollectionDeclarationOrderProducesSameRegistry()
    {
        var first = new FakeCollectionProvider("first",
            new Dictionary<string, string> { ["FIRST_SECRET"] = "first-value" });
        var second = new FakeCollectionProvider("second",
            new Dictionary<string, string> { ["SECOND_SECRET"] = "second-value" });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(first);
        registry.Register(second);
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["second"] = new() { Provider = "second", Required = true },
                    ["first"] = new() { Provider = "first", Required = true },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

        var preflight = await resolver.PreflightRequiredAsync(
            ["FIRST_SECRET", "SECOND_SECRET"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            CancellationToken.None);

        Assert.True(preflight.Success);
        Assert.Equal("first-value", await resolver.GetSecretValueAsync("FIRST_SECRET", CancellationToken.None));
        Assert.Equal("second-value", await resolver.GetSecretValueAsync("SECOND_SECRET", CancellationToken.None));
    }

    [Fact]
    public async Task MultiplePrefixStrippingCollectionsIndependentlySatisfyRequiredMembers()
    {
        var database = new FakeCollectionProvider("database",
            new Dictionary<string, string> { ["DB_PASSWORD"] = "database-secret" });
        var publishing = new FakeCollectionProvider("publishing",
            new Dictionary<string, string> { ["PUBLISH_NUGET_API_KEY"] = "publishing-secret" });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(database);
        registry.Register(publishing);
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["database"] = new()
                    {
                        Provider = "database",
                        Prefix = "DB_",
                        StripPrefix = true,
                        Required = true,
                    },
                    ["publishing"] = new()
                    {
                        Provider = "publishing",
                        Prefix = "PUBLISH_",
                        StripPrefix = true,
                        Required = true,
                    },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

        var preflight = await resolver.PreflightRequiredAsync(
            ["PASSWORD", "NUGET_API_KEY"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            CancellationToken.None);

        Assert.True(preflight.Success);
        Assert.Equal("database-secret", await resolver.GetSecretValueAsync("PASSWORD", CancellationToken.None));
        Assert.Equal("publishing-secret", await resolver.GetSecretValueAsync("NUGET_API_KEY", CancellationToken.None));
    }

    [Fact]
    public async Task ReversedPrefixStrippingCollectionDeclarationOrderProducesSameRegistry()
    {
        var database = new FakeCollectionProvider("database",
            new Dictionary<string, string> { ["DB_PASSWORD"] = "database-secret" });
        var publishing = new FakeCollectionProvider("publishing",
            new Dictionary<string, string> { ["PUBLISH_NUGET_API_KEY"] = "publishing-secret" });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(database);
        registry.Register(publishing);
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["publishing"] = new()
                    {
                        Provider = "publishing",
                        Prefix = "PUBLISH_",
                        StripPrefix = true,
                        Required = true,
                    },
                    ["database"] = new()
                    {
                        Provider = "database",
                        Prefix = "DB_",
                        StripPrefix = true,
                        Required = true,
                    },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

        var preflight = await resolver.PreflightRequiredAsync(
            ["PASSWORD", "NUGET_API_KEY"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            CancellationToken.None);

        Assert.True(preflight.Success);
        Assert.Equal("database-secret", await resolver.GetSecretValueAsync("PASSWORD", CancellationToken.None));
        Assert.Equal("publishing-secret", await resolver.GetSecretValueAsync("NUGET_API_KEY", CancellationToken.None));
    }

    [Fact]
    public async Task ExcludedPrefixMemberDoesNotEstablishRequiredMemberOwnership()
    {
        var excluded = new FakeCollectionProvider("excluded",
            new Dictionary<string, string> { ["DB_PASSWORD"] = "excluded-secret" });
        var supplying = new FakeCollectionProvider("supplying",
            new Dictionary<string, string> { ["PASSWORD"] = "supplying-secret" });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(excluded);
        registry.Register(supplying);
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["excluded"] = new()
                    {
                        Provider = "excluded",
                        Prefix = "DB_",
                        StripPrefix = true,
                        Exclude = ["DB_PASSWORD"],
                        Required = false,
                    },
                    ["supplying"] = new()
                    {
                        Provider = "supplying",
                        Include = ["PASSWORD"],
                        Required = true,
                    },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

        var preflight = await resolver.PreflightRequiredAsync(
            ["PASSWORD"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            CancellationToken.None);

        Assert.True(preflight.Success);
        Assert.Equal("supplying-secret", await resolver.GetSecretValueAsync("PASSWORD", CancellationToken.None));
    }

    [Fact]
    public async Task NonStrippedExcludedPrefixMemberDoesNotEstablishOwnership()
    {
        var excluded = new FakeCollectionProvider("excluded",
            new Dictionary<string, string> { ["DB_PASSWORD"] = "excluded-secret" });
        var supplying = new FakeCollectionProvider("supplying",
            new Dictionary<string, string> { ["DB_PASSWORD"] = "supplying-secret" });
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(excluded);
        registry.Register(supplying);
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["excluded"] = new()
                    {
                        Provider = "excluded",
                        Prefix = "DB_",
                        StripPrefix = false,
                        Exclude = ["DB_PASSWORD"],
                        Required = false,
                    },
                    ["supplying"] = new()
                    {
                        Provider = "supplying",
                        Include = ["DB_PASSWORD"],
                        Required = true,
                    },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

        var preflight = await resolver.PreflightRequiredAsync(
            ["DB_PASSWORD"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            CancellationToken.None);

        Assert.True(preflight.Success);
        Assert.Equal("supplying-secret", await resolver.GetSecretValueAsync("DB_PASSWORD", CancellationToken.None));
    }

    [Fact]
    public async Task InactiveEnvironmentCollectionDoesNotInfluenceRepositoryOwnership()
    {
        var registry = SecretProviderRegistry.CreateDefault();
        registry.Register(new FakeCollectionProvider("repository",
            new Dictionary<string, string> { ["PASSWORD"] = "repository-secret" }));
        registry.Register(new FakeCollectionProvider("production",
            new Dictionary<string, string> { ["PASSWORD"] = "production-secret" }));
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["repository"] = new() { Provider = "repository", Include = ["PASSWORD"], Required = true },
                    ["production"] = new() { Provider = "production", Include = ["PASSWORD"], Required = false },
                },
            },
            EnvironmentSpecificSecretCollectionNames = new HashSet<string>(["production"], StringComparer.OrdinalIgnoreCase),
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

        var preflight = await resolver.PreflightRequiredAsync(
            ["PASSWORD"],
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            Array.Empty<string>(),
            activateEnvironmentCollections: false,
            cancellationToken: CancellationToken.None);

        Assert.True(preflight.Success);
        Assert.Equal("repository-secret", await resolver.GetSecretValueAsync("PASSWORD", CancellationToken.None));
    }

    [Fact]
    public async Task ConcurrentLookupsShareOneCollectionSnapshot()
    {
        var registry = SecretProviderRegistry.CreateDefault();
        var provider = new FakeCollectionProvider(
            "custom",
            new Dictionary<string, string> { ["API_KEY"] = "collection-value" });
        registry.Register(provider);
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["application"] = new() { Provider = "custom", Required = false },
                },
            },
        };
        using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

        var results = await Task.WhenAll(Enumerable.Range(0, 20)
            .Select(_ => resolver.GetSecretValueAsync("API_KEY", CancellationToken.None)));

        Assert.All(results, value => Assert.Equal("collection-value", value));
        Assert.Equal(1, provider.Calls);
    }

        [Fact]
        public async Task OptionalCollectionActivatesForPrefixTransformedRequiredSecret()
        {
            var provider = new FakeCollectionProvider("custom",
                new Dictionary<string, string> { ["APP_DATABASE_PASSWORD"] = "database-secret" });
            var registry = SecretProviderRegistry.CreateDefault();
            registry.Register(provider);
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["application"] = new()
                        {
                            Provider = "custom",
                            Prefix = "APP_",
                            StripPrefix = true,
                            Required = false,
                        },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

            var preflight = await resolver.PreflightRequiredAsync(
                ["DATABASE_PASSWORD"],
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                CancellationToken.None);

            Assert.True(preflight.Success);
            Assert.Equal("database-secret", await resolver.GetSecretValueAsync("DATABASE_PASSWORD", CancellationToken.None));
        }

        [Fact]
        public async Task OptionalCollectionCanBeDiscoveredByOnDemandLogicalLookup()
        {
            var provider = new FakeCollectionProvider("custom",
                new Dictionary<string, string> { ["API_KEY"] = "api-secret" });
            var registry = SecretProviderRegistry.CreateDefault();
            registry.Register(provider);
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["application"] = new()
                        {
                            Provider = "custom",
                            Required = false,
                        },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

            var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);
            var value = await resolver.GetSecretValueAsync("API_KEY", CancellationToken.None);

            Assert.True(preflight.Success);
            Assert.Equal("api-secret", value);
        }

        [Fact]
        public async Task NonEnvironmentCollectionKeepsOpReferenceLiteral()
        {
            const string reference = "op://Vault/Item/field";
            var provider = new FakeCollectionProvider("custom",
                new Dictionary<string, string> { ["API_KEY"] = reference });
            var registry = SecretProviderRegistry.CreateDefault();
            registry.Register(provider);
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["application"] = new()
                        {
                            Provider = "custom",
                            Include = ["API_KEY"],
                        },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

            var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.True(preflight.Success);
            Assert.Equal(reference, await resolver.GetSecretValueAsync("API_KEY", CancellationToken.None));
        }

        [Fact]
        public async Task CollectionMappingConflictWithIndividualSecretFailsPreflight()
        {
            var originalApiKey = Environment.GetEnvironmentVariable("API_KEY");
            var originalCredential = Environment.GetEnvironmentVariable("CREDENTIAL_SOURCE");
            Environment.SetEnvironmentVariable("API_KEY", "collection-value");
            Environment.SetEnvironmentVariable("CREDENTIAL_SOURCE", "item-value");
            try
            {
                var config = new RepoConfig("collections", [], [])
                {
                    Secrets = new RepoSecretsConfig
                    {
                        Collections = new Dictionary<string, RepoSecretCollectionConfig>
                        {
                            ["application"] = new() { Include = ["API_KEY"], MapToEnv = true },
                        },
                        Items = new Dictionary<string, RepoSecretConfig>
                        {
                            ["OTHER_SECRET"] = new()
                            {
                                Provider = "env",
                                Env = "CREDENTIAL_SOURCE",
                                MapToEnv = "API_KEY",
                            },
                        },
                    },
                };
                using var resolver = new ConfigSecretResolver(
                    config,
                    new Dictionary<string, string>(),
                    SecretProviderRegistry.CreateDefault());

                var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

                Assert.False(preflight.Success);
                Assert.Contains(preflight.Errors, error => error.Message.Contains("both map to runtime environment variable 'API_KEY'", StringComparison.Ordinal));
            }
            finally
            {
                Environment.SetEnvironmentVariable("API_KEY", originalApiKey);
                Environment.SetEnvironmentVariable("CREDENTIAL_SOURCE", originalCredential);
            }
        }

        [Fact]
        public async Task RouteStripPrefixFalseOverridesCollectionSetting()
        {
            var provider = new FakeCollectionProvider("custom",
                new Dictionary<string, string> { ["APP_DATABASE_PASSWORD"] = "database-secret" });
            var registry = SecretProviderRegistry.CreateDefault();
            registry.Register(provider);
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["application"] = new()
                        {
                            ProviderChain = [new RepoSecretCollectionRouteConfig { Provider = "custom", StripPrefix = false }],
                            Prefix = "APP_",
                            StripPrefix = true,
                        },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

            var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

            Assert.True(preflight.Success);
            Assert.Equal("database-secret", await resolver.GetSecretValueAsync("APP_DATABASE_PASSWORD", CancellationToken.None));
            Assert.Null(await resolver.GetSecretValueAsync("DATABASE_PASSWORD", CancellationToken.None));
        }

    [Theory]
    [InlineData("env", "")]
    [InlineData("env", "  ")]
    [InlineData("awx", "")]
    [InlineData("awx", "  ")]
    [InlineData("ansible", "")]
    [InlineData("ansible", "  ")]
    public async Task EnvironmentCollectionFallsBackToFileValueWhenProcessValueIsUnusable(
        string providerType,
        string processValue)
    {
        const string name = "REXO_COLLECTION_FILE_FALLBACK";
        var original = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, processValue);
        try
        {
            var provider = new EnvironmentSecretCollectionProvider(providerType);
            var result = await provider.ResolveCollectionAsync(
                new SecretCollectionRequest("application", providerType, null, null,
                    FileEnvironment: new Dictionary<string, string> { [name] = "file-secret" },
                    Include: [name]),
                CancellationToken.None);

            Assert.True(result.Success);
            Assert.Equal("file-secret", result.Members![name]);
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, original);
        }
    }

        [Theory]
        [InlineData("env")]
        [InlineData("awx")]
        [InlineData("ansible")]
        public async Task EnvironmentCollectionPrefersProcessValueOverFileValue(string providerType)
        {
            const string name = "REXO_COLLECTION_PROCESS_PRECEDENCE";
            var original = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, "process-secret");
            try
            {
                var provider = new EnvironmentSecretCollectionProvider();
                var result = await provider.ResolveCollectionAsync(
                    new SecretCollectionRequest(
                        "application",
                        providerType,
                        null,
                        null,
                        FileEnvironment: new Dictionary<string, string> { [name] = "file-secret" },
                        Include: [name]),
                    CancellationToken.None);

                Assert.True(result.Success);
                Assert.Equal("process-secret", Assert.Single(result.Members!).Value);
            }
            finally
            {
                Environment.SetEnvironmentVariable(name, original);
            }
        }

        [Fact]
        public async Task WindowsProcessVariableWinsOverCaseVariantFileVariable()
        {
            if (!OperatingSystem.IsWindows())
            {
                return;
            }

            const string processName = "REXO_COLLECTION_CASE_IDENTITY";
            const string fileName = "rexo_collection_case_identity";
            var original = Environment.GetEnvironmentVariable(processName);
            Environment.SetEnvironmentVariable(processName, "process-value");
            try
            {
                var provider = new EnvironmentSecretCollectionProvider();
                var result = await provider.ResolveCollectionAsync(
                    new SecretCollectionRequest(
                        "application",
                        "env",
                        null,
                        null,
                        FileEnvironment: new Dictionary<string, string> { [fileName] = "file-value" },
                        Include: [fileName]),
                    CancellationToken.None);

                Assert.True(result.Success);
                Assert.Equal("process-value", Assert.Single(result.Members!).Value);
            }
            finally
            {
                Environment.SetEnvironmentVariable(processName, original);
            }
        }

        [Fact]
        public async Task UnixCaseDistinctSourceNamesCollideInLogicalNamespace()
        {
            if (OperatingSystem.IsWindows())
            {
                return;
            }

            const string upperName = "REXO_COLLECTION_CASE_LOGICAL";
            const string lowerName = "rexo_collection_case_logical";
            var originalUpper = Environment.GetEnvironmentVariable(upperName);
            var originalLower = Environment.GetEnvironmentVariable(lowerName);
            Environment.SetEnvironmentVariable(upperName, "upper-value");
            Environment.SetEnvironmentVariable(lowerName, "lower-value");
            try
            {
                var environmentProvider = new EnvironmentSecretCollectionProvider();
                var sourceResult = await environmentProvider.ResolveCollectionAsync(
                    new SecretCollectionRequest(
                        "application",
                        "env",
                        null,
                        null,
                        Include: [upperName, lowerName]),
                    CancellationToken.None);
                Assert.True(sourceResult.Success);
                var sourceMembers = sourceResult.Members!;
                Assert.Equal(2, sourceMembers.Count);

                var collectionProvider = new FakeCollectionProvider("custom", sourceMembers);
                var registry = SecretProviderRegistry.CreateDefault();
                registry.Register(collectionProvider);
                var config = new RepoConfig("collections", [], [])
                {
                    Secrets = new RepoSecretsConfig
                    {
                        Collections = new Dictionary<string, RepoSecretCollectionConfig>
                        {
                            ["application"] = new() { Provider = "custom" },
                        },
                    },
                };
                using var resolver = new ConfigSecretResolver(
                    config,
                    new Dictionary<string, string>(),
                    registry);

                var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

                Assert.False(preflight.Success);
                Assert.Equal(
                    SecretCollectionFailureKind.UnsafeMapping,
                    resolver.CollectionResolutions["application"].FailureKind);
                var collision = Assert.Single(preflight.Errors, error =>
                    error.Code == ErrorCodes.SecretResolutionFailed &&
                    error.Message.Contains("duplicate logical member", StringComparison.Ordinal));
                Assert.Contains("REXO_COLLECTION_CASE_LOGICAL", collision.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("upper-value", collision.Message, StringComparison.Ordinal);
                Assert.DoesNotContain("lower-value", collision.Message, StringComparison.Ordinal);
            }
            finally
            {
                Environment.SetEnvironmentVariable(upperName, originalUpper);
                Environment.SetEnvironmentVariable(lowerName, originalLower);
            }
        }

        [Fact]
        public async Task LateOptionalCollectionSafetyFailuresAreStructuredAndFatal()
        {
            var provider = new FakeCollectionProvider("custom",
                new Dictionary<string, string> { ["unsafe\nname"] = "sensitive-value" });
            var registry = SecretProviderRegistry.CreateDefault();
            registry.Register(provider);
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["optional"] = new() { Provider = "custom", Required = false },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

            var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);
            var error = await Assert.ThrowsAsync<SecretResolutionException>(
                () => resolver.GetSecretValueAsync("API_KEY", CancellationToken.None));

            Assert.True(preflight.Success);
            Assert.Contains(error.Errors, item => item.Code == ErrorCodes.SecretResolutionFailed);
            Assert.DoesNotContain("sensitive-value", error.ToString(), StringComparison.Ordinal);
        }

        [Fact]
        public async Task OptionalAvailabilityFailureIsToleratedWithoutARequiredConsumer()
        {
            var registry = SecretProviderRegistry.CreateDefault();
            registry.Register(new FailingCollectionProvider("custom"));
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["optional"] = new() { Provider = "custom", Required = false },
                    },
                },
            };
            using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

            var preflight = await resolver.PreflightRequiredAsync(
                Array.Empty<string>(),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                Array.Empty<string>(),
                activateEnvironmentCollections: true,
                cancellationToken: CancellationToken.None,
                activateOptionalCollections: true);

            Assert.True(preflight.Success);
            Assert.False(resolver.CollectionResolutions["optional"].Success);
            Assert.DoesNotContain("provider-secret-error", resolver.CollectionResolutions["optional"].Error ?? string.Empty, StringComparison.Ordinal);
            Assert.Contains("provider is unavailable", resolver.CollectionResolutions["optional"].Error ?? string.Empty, StringComparison.Ordinal);
        }

        [Fact]
        public async Task LateLookupDiscoversHigherPriorityEnvironmentCollectionBeforeReturning()
        {
            var registry = SecretProviderRegistry.CreateDefault();
            registry.Register(new FakeCollectionProvider("repository",
                new Dictionary<string, string> { ["API_KEY"] = "repository-value" }));
            registry.Register(new FakeCollectionProvider("environment-provider",
                new Dictionary<string, string> { ["API_KEY"] = "environment-value" }));
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["repository"] = new() { Provider = "repository", Required = true },
                        ["production"] = new() { Provider = "environment-provider", Required = false },
                    },
                },
                EnvironmentSpecificSecretCollectionNames = new HashSet<string>(["production"], StringComparer.OrdinalIgnoreCase),
            };
            using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

            var preflight = await resolver.PreflightRequiredAsync(
                Array.Empty<string>(),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                Array.Empty<string>(),
                activateEnvironmentCollections: true,
                cancellationToken: CancellationToken.None);
            var first = await resolver.GetSecretValueAsync("API_KEY", CancellationToken.None);
            var second = await resolver.GetSecretValueAsync("API_KEY", CancellationToken.None);

            Assert.True(preflight.Success);
            Assert.Equal("environment-value", first);
            Assert.Equal(first, second);
        }

        [Fact]
        public async Task LateEnvironmentCollectionDoesNotReplacePublishedRepositoryValue()
        {
            var registry = SecretProviderRegistry.CreateDefault();
            registry.Register(new FakeCollectionProvider("repository",
                new Dictionary<string, string> { ["API_KEY"] = "repository-value" }));
            registry.Register(new FakeCollectionProvider("environment-provider",
                new Dictionary<string, string> { ["API_KEY"] = "environment-value" }));
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["repository"] = new()
                        {
                            Provider = "repository",
                            Required = true,
                            MapToEnv = true,
                        },
                        ["production"] = new()
                        {
                            Provider = "environment-provider",
                            Required = false,
                        },
                    },
                },
                EnvironmentSpecificSecretCollectionNames = new HashSet<string>(["production"], StringComparer.OrdinalIgnoreCase),
            };
            using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

            var preflight = await resolver.PreflightRequiredAsync(
                Array.Empty<string>(),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                Array.Empty<string>(),
                activateEnvironmentCollections: true,
                cancellationToken: CancellationToken.None);
            var error = await Assert.ThrowsAsync<SecretResolutionException>(
                () => resolver.GetSecretValueAsync("API_KEY", CancellationToken.None));

            Assert.True(preflight.Success);
            Assert.Contains(error.Errors, item =>
                item.Message.Contains("cannot replace already-published repository member 'API_KEY'", StringComparison.Ordinal));
            Assert.Equal("repository-value", resolver.MappedEnvironment["API_KEY"]);
        }

        [Fact]
        public async Task UnavailableOptionalEnvironmentCollectionFallsBackToRepositoryMember()
        {
            var registry = SecretProviderRegistry.CreateDefault();
            registry.Register(new FakeCollectionProvider("repository",
                new Dictionary<string, string> { ["API_KEY"] = "repository-value" }));
            registry.Register(new FailingCollectionProvider("environment-provider"));
            var config = new RepoConfig("collections", [], [])
            {
                Secrets = new RepoSecretsConfig
                {
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["repository"] = new() { Provider = "repository", Required = true },
                        ["production"] = new() { Provider = "environment-provider", Required = false },
                    },
                },
                EnvironmentSpecificSecretCollectionNames = new HashSet<string>(["production"], StringComparer.OrdinalIgnoreCase),
            };
            using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

            var preflight = await resolver.PreflightRequiredAsync(
                Array.Empty<string>(),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                Array.Empty<string>(),
                activateEnvironmentCollections: true,
                cancellationToken: CancellationToken.None);
            var value = await resolver.GetSecretValueAsync("API_KEY", CancellationToken.None);

            Assert.True(preflight.Success);
            Assert.Equal("repository-value", value);
        }

        [Fact]
        public async Task LateIndividualMappingConflictsWithRegisteredCollectionMapping()
        {
            var originalCredential = Environment.GetEnvironmentVariable("REXO_TEST_SECRET_MAPPING_CREDENTIAL");
            Environment.SetEnvironmentVariable("REXO_TEST_SECRET_MAPPING_CREDENTIAL", "credential-value");
            try
            {
                var registry = SecretProviderRegistry.CreateDefault();
                registry.Register(new FakeCollectionProvider("custom",
                    new Dictionary<string, string> { ["API_KEY"] = "collection-value" }));
                var config = new RepoConfig("collections", [], [])
                {
                    Secrets = new RepoSecretsConfig
                    {
                        Collections = new Dictionary<string, RepoSecretCollectionConfig>
                        {
                            ["application"] = new() { Provider = "custom", Include = ["API_KEY"], MapToEnv = true },
                        },
                        Items = new Dictionary<string, RepoSecretConfig>
                        {
                            ["credential"] = new()
                            {
                                Provider = "env",
                                Env = "REXO_TEST_SECRET_MAPPING_CREDENTIAL",
                                Required = false,
                                ExposeInTemplates = false,
                                MapToEnv = "API_KEY",
                            },
                        },
                    },
                };
                using var resolver = new ConfigSecretResolver(config, new Dictionary<string, string>(), registry);

                var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);
                var error = await Assert.ThrowsAsync<SecretResolutionException>(
                    () => resolver.GetSecretValueAsync("credential", CancellationToken.None));

                Assert.True(preflight.Success);
                Assert.Contains(error.Errors, item => item.Message.Contains("both map to runtime environment variable 'API_KEY'", StringComparison.Ordinal));
                Assert.Equal("collection-value", resolver.MappedEnvironment["API_KEY"]);
            }
            finally
            {
                Environment.SetEnvironmentVariable("REXO_TEST_SECRET_MAPPING_CREDENTIAL", originalCredential);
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
    public void OnePasswordCollectionJsonParsingAcceptsVerifiedLiveSyntheticResponse()
    {
        // Observed from an authenticated 1Password Developer Environment
        // using CLI 2.43.0 on 15 December 2026. All values are synthetic.
        var result = OnePasswordSecretProvider.ParseEnvironmentJson(
            """[{"name":"API_KEY","value":"synthetic-api-key-123","concealed":true},{"name":"USERNAME","value":"rexo-test-user","concealed":true},{"name":"WHITESPACE","value":"synthetic value","concealed":true},{"name":"SPECIAL","value":"abc=123!\"xyz","concealed":true},{"name":"MULTILINE","value":"Two lines: line-one and line-two","concealed":true}]""",
            "1password");

        Assert.True(result.Success);
        Assert.Equal(5, result.Members!.Count);
        Assert.Equal("synthetic-api-key-123", result.Members["API_KEY"]);
        Assert.Equal("rexo-test-user", result.Members["USERNAME"]);
        Assert.Equal("synthetic value", result.Members["WHITESPACE"]);
        Assert.Equal("abc=123!\"xyz", result.Members["SPECIAL"]);
        Assert.Equal("Two lines: line-one and line-two", result.Members["MULTILINE"]);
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

    [Fact]
    public void OnePasswordCollectionJsonParsingRejectsDuplicateProperties()
    {
        var result = OnePasswordSecretProvider.ParseEnvironmentJson(
            """[{"name":"API_KEY","name":"OTHER_KEY","value":"secret"}]""",
            "1password");

        Assert.False(result.Success);
        Assert.Null(result.Members);
        Assert.DoesNotContain("secret", result.Error ?? string.Empty, StringComparison.Ordinal);
    }

    private sealed class FakeCollectionProvider(
        string type,
        IReadOnlyDictionary<string, string> members) : ISecretProvider, ISecretCollectionProvider
    {
        public string Type => type;
        public int Calls { get; private set; }

        public Task<SecretResolution> ResolveAsync(SecretRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new SecretResolution(request.Name, false, null, Type, "test", "Not supported."));

        public Task<SecretCollectionResolution> ResolveCollectionAsync(
            SecretCollectionRequest request,
            CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new SecretCollectionResolution(true, Type, "test", members));
        }
    }

    private sealed class FailingCollectionProvider(string type) : ISecretProvider, ISecretCollectionProvider
    {
        public string Type => type;

        public Task<SecretResolution> ResolveAsync(SecretRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new SecretResolution(request.Name, false, null, Type, "test"));

        public Task<SecretCollectionResolution> ResolveCollectionAsync(
            SecretCollectionRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new SecretCollectionResolution(
                false,
                Type,
                "test",
                error: "provider-secret-error",
                failureKind: SecretCollectionFailureKind.ProviderUnavailable,
                safeDiagnostic: true));
    }
}
