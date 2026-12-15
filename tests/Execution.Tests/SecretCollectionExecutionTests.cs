namespace Rexo.Execution.Tests;

using Rexo.Configuration.Models;
using Rexo.Core.Abstractions;
using Rexo.Core.Models;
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

    [Fact]
    public async Task EnvironmentCollectionRejectsUnrestrictedAmbientImport()
    {
        var config = new RepoConfig("collections", [], [])
        {
            Secrets = new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["everything"] = new() { Provider = "env", Required = false },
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

        [Fact]
        public async Task EnvironmentCollectionFallsBackToFileValueWhenProcessValueIsWhitespace()
        {
            const string name = "REXO_COLLECTION_FILE_FALLBACK";
            var original = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, "  ");
            try
            {
                var provider = new EnvironmentSecretCollectionProvider();
                var result = await provider.ResolveCollectionAsync(
                    new SecretCollectionRequest("application", "env", null, null,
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
                var config = new RepoConfig("collections", [], [])
                {
                    Secrets = new RepoSecretsConfig
                    {
                        Collections = new Dictionary<string, RepoSecretCollectionConfig>
                        {
                            ["application"] = new() { Provider = "env", Include = [upperName, lowerName] },
                        },
                    },
                };
                using var resolver = new ConfigSecretResolver(
                    config,
                    new Dictionary<string, string>(),
                    SecretProviderRegistry.CreateDefault());

                var preflight = await resolver.PreflightRequiredAsync(CancellationToken.None);

                Assert.False(preflight.Success);
                Assert.Contains(preflight.Errors, error => error.Message.Contains("duplicate logical member", StringComparison.Ordinal));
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

        public Task<SecretResolution> ResolveAsync(SecretRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new SecretResolution(request.Name, false, null, Type, "test", "Not supported."));

        public Task<SecretCollectionResolution> ResolveCollectionAsync(
            SecretCollectionRequest request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new SecretCollectionResolution(true, Type, "test", members));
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
                failureKind: SecretCollectionFailureKind.ProviderUnavailable));
    }
}
