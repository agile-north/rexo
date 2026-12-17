namespace Rexo.Execution.Tests;

using System.Text.Json;
using Rexo.Configuration;
using Rexo.Configuration.Models;
using Rexo.Core.Models;
using Rexo.Templating;
using Rexo.Versioning;

[Collection("EnvVar Mutation Sequential")]
public sealed class SecretsExecutionTests
{
    [Fact]
    public async Task RequiredSecretPreflightFailsWhenMissing()
    {
        var config = CreateConfig(
            runCommand: "echo should-not-run",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig { Provider = "env", Required = true },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["apiKey"] = new RepoSecretConfig { Env = "REXO_TEST_REQUIRED_SECRET", Required = true },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var original = Environment.GetEnvironmentVariable("REXO_TEST_REQUIRED_SECRET");
        try
        {
            Environment.SetEnvironmentVariable("REXO_TEST_REQUIRED_SECRET", null);

            var result = await ExecuteConfigCommandAsync(config, tempRoot);

            Assert.False(result.Success);
            Assert.Equal(9, result.ExitCode);
            Assert.Contains("secret", result.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("errorCode", result.Outputs.Keys, StringComparer.OrdinalIgnoreCase);
            Assert.NotEmpty(result.StructuredErrors);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REXO_TEST_REQUIRED_SECRET", original);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task CommandRequiredSecretsFailWhenUndefined()
    {
        var config = CreateConfig(
            runCommand: "echo should-not-run",
            secrets: new RepoSecretsConfig())
            with
            {
                Commands = new Dictionary<string, RepoCommandConfig>
                {
                    ["run"] = new RepoCommandConfig(
                        "run",
                        new Dictionary<string, RepoOptionConfig>(),
                        [new RepoStepConfig(Id: "run", Run: "echo should-not-run")])
                    {
                        RequiredSecrets = ["missingSecret"],
                    },
                },
            };
        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var result = await ExecuteConfigCommandAsync(config, tempRoot);

            Assert.False(result.Success);
            Assert.Equal(9, result.ExitCode);
            Assert.Contains("missingSecret", result.Message ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task CommandRequiredSecretsResolveDefinitionsMarkedOptional()
    {
        var secretEnvironmentVariable = $"REXO_TEST_OPTIONAL_REQUIRED_{Guid.NewGuid():N}";
        var original = Environment.GetEnvironmentVariable(secretEnvironmentVariable);
        Environment.SetEnvironmentVariable(secretEnvironmentVariable, "required-secret-value");
        var config = CreateConfig(
            runCommand: "echo {{secrets.apiKey}}",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig { Provider = "env", Required = false },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["apiKey"] = new()
                    {
                        Env = secretEnvironmentVariable,
                        Required = false,
                    },
                },
            })
            with
            {
                Commands = new Dictionary<string, RepoCommandConfig>
                {
                    ["run"] = new RepoCommandConfig(
                        "run",
                        new Dictionary<string, RepoOptionConfig>(),
                        [new RepoStepConfig(Id: "run", Run: "echo {{secrets.apiKey}}")])
                    {
                        RequiredSecrets = ["apiKey"],
                    },
                },
            };
        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var result = await ExecuteConfigCommandAsync(config, tempRoot);

            Assert.True(result.Success, result.Message);
            Assert.Contains("***", Assert.IsType<string>(result.Steps[0].Outputs["stdout"]), StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretEnvironmentVariable, original);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task EnvironmentOverrideDoesNotSuppressGloballyRequiredSecret()
    {
        var secretEnvironmentVariable = $"REXO_TEST_GLOBAL_REQUIRED_{Guid.NewGuid():N}";
        var original = Environment.GetEnvironmentVariable(secretEnvironmentVariable);
        Environment.SetEnvironmentVariable(secretEnvironmentVariable, null);
        var baseConfig = CreateConfig(
            runCommand: "echo should-not-run",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig { Provider = "env", Required = true },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["apiKey"] = new()
                    {
                        Env = secretEnvironmentVariable,
                        Required = true,
                    },
                },
            })
            with
            {
                Environments = new Dictionary<string, RepoEnvironmentConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["qa"] = new()
                    {
                        Secrets = new RepoSecretsConfig
                        {
                            Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["apiKey"] = new()
                                {
                                    Env = secretEnvironmentVariable,
                                    Required = false,
                                },
                            },
                        },
                    },
                },
            };
        var config = RepoConfigurationLoader.ApplyEnvironment(baseConfig, "qa");
        var selection = new EnvironmentSelectionResult
        {
            EnvironmentName = "qa",
            SelectionSource = "cli",
            IsExplicit = true,
            IsResolved = true,
        };
        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var result = await ExecuteConfigCommandAsync(config, tempRoot, environmentSelection: selection);

            Assert.False(result.Success);
            Assert.Equal(9, result.ExitCode);
            Assert.Contains("apiKey", result.Message ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(secretEnvironmentVariable, original);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task CommandCanRequireAnEnvironment()
    {
        var config = CreateConfig(
            runCommand: "echo should-not-run",
            secrets: new RepoSecretsConfig())
            with
            {
                Commands = new Dictionary<string, RepoCommandConfig>
                {
                    ["run"] = new RepoCommandConfig(
                        "run",
                        new Dictionary<string, RepoOptionConfig>(),
                        [new RepoStepConfig(Id: "run", Run: "echo should-not-run")])
                    {
                        RequiresEnvironment = true,
                    },
                },
            };
        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-environment-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var result = await ExecuteConfigCommandAsync(config, tempRoot);

            Assert.False(result.Success);
            Assert.Equal(9, result.ExitCode);
            Assert.Contains("requires a selected execution environment", result.Message ?? string.Empty, StringComparison.Ordinal);
            Assert.Empty(result.Steps);
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task SecretMountsArePreflightedBeforeAnyCommandStepRuns()
    {
        var config = CreateConfig(
            runCommand: "echo should-not-run",
            secrets: new RepoSecretsConfig())
            with
            {
                Commands = new Dictionary<string, RepoCommandConfig>
                {
                    ["run"] = new RepoCommandConfig(
                        "run",
                        new Dictionary<string, RepoOptionConfig>(),
                        [
                            new RepoStepConfig(Id: "side-effect", Run: "echo side-effect"),
                            new RepoStepConfig(
                                Id: "container",
                                Run: "echo container-step",
                                Container: new RepoStepContainerConfig(Image: "example/deployer:latest")
                                {
                                    Mounts =
                                    [
                                        new RepoStepContainerMountConfig
                                        {
                                            Secret = "missingMountSecret",
                                            Target = "/run/secrets/deploy",
                                        },
                                    ],
                                }),
                        ]),
                },
            };
        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secret-mount-preflight-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var result = await ExecuteConfigCommandAsync(config, tempRoot);

            Assert.False(result.Success);
            Assert.Equal(9, result.ExitCode);
            Assert.Contains("missingMountSecret", result.Message ?? string.Empty, StringComparison.Ordinal);
            Assert.Empty(result.Steps);
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task EnvironmentOverlayIsAppliedOnlyToCommandsThatUseIt()
    {
        var baseConfig = CreateConfig(
            runCommand: "echo {{vars.deployTarget}}",
            secrets: new RepoSecretsConfig())
            with
            {
                Vars = ParseSettings("""{"deployTarget":"repository"}"""),
                Commands = new Dictionary<string, RepoCommandConfig>
                {
                    ["build"] = new RepoCommandConfig(
                        "build",
                        new Dictionary<string, RepoOptionConfig>(),
                        [new RepoStepConfig(Id: "run", Run: "echo {{vars.deployTarget}}")]),
                    ["deploy"] = new RepoCommandConfig(
                        "deploy",
                        new Dictionary<string, RepoOptionConfig>(),
                        [new RepoStepConfig(Id: "run", Run: "echo {{vars.deployTarget}}")])
                    {
                        UsesEnvironment = true,
                    },
                },
                Environments = new Dictionary<string, RepoEnvironmentConfig>
                {
                    ["qa"] = new()
                    {
                        Vars = ParseSettings("""{"deployTarget":"qa"}"""),
                    },
                },
            };
        var environmentConfig = RepoConfigurationLoader.ApplyEnvironment(baseConfig, "qa");
        var selection = new EnvironmentSelectionResult
        {
            EnvironmentName = "qa",
            SelectionSource = "cli",
            IsExplicit = true,
            IsResolved = true,
        };
        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-environment-overlay-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var buildResult = await ExecuteConfigCommandAsync(
                baseConfig,
                tempRoot,
                commandName: "build",
                environmentSelection: selection,
                environmentConfig: environmentConfig);
            var deployResult = await ExecuteConfigCommandAsync(
                baseConfig,
                tempRoot,
                commandName: "deploy",
                environmentSelection: selection,
                environmentConfig: environmentConfig);

            Assert.True(buildResult.Success, buildResult.Message);
            Assert.True(deployResult.Success, deployResult.Message);
            Assert.Contains("repository", buildResult.Steps[0].Outputs["stdout"]?.ToString(), StringComparison.Ordinal);
            Assert.Contains("qa", deployResult.Steps[0].Outputs["stdout"]?.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task EnvironmentRequiredMappedSecretIsInjectedBeforeUsingCommandRuns()
    {
        var sourceVariable = $"REXO_TEST_ENV_SECRET_SOURCE_{Guid.NewGuid():N}";
        var originalSourceValue = Environment.GetEnvironmentVariable(sourceVariable);
        Environment.SetEnvironmentVariable(sourceVariable, "qa-api-key");
        var config = CreateConfig(
            runCommand: "echo should-not-run",
            secrets: new RepoSecretsConfig())
            with
            {
                Commands = new Dictionary<string, RepoCommandConfig>
                {
                    ["run"] = new RepoCommandConfig(
                        "run",
                        new Dictionary<string, RepoOptionConfig>(),
                        [new RepoStepConfig(Id: "run", Run: "pwsh -NoProfile -Command \"if ([Environment]::GetEnvironmentVariable('REXO_TEST_ENV_API_KEY') -eq 'qa-api-key') { Write-Output injected } else { Write-Output missing; exit 7 }\"")])
                    {
                        UsesEnvironment = true,
                        RequiresEnvironment = true,
                    },
                },
                Environments = new Dictionary<string, RepoEnvironmentConfig>
                {
                    ["qa"] = new()
                    {
                        Secrets = new RepoSecretsConfig
                        {
                            Defaults = new RepoSecretDefaultsConfig { Provider = "env", Required = true },
                            Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["apiKey"] = new()
                                {
                                    Env = sourceVariable,
                                    MapToEnv = "REXO_TEST_ENV_API_KEY",
                                    Required = true,
                                    ExposeInTemplates = false,
                                },
                            },
                        },
                    },
                },
            };
        var environmentConfig = RepoConfigurationLoader.ApplyEnvironment(config, "qa");
        var selection = new EnvironmentSelectionResult
        {
            EnvironmentName = "qa",
            SelectionSource = "cli",
            IsExplicit = true,
            IsResolved = true,
        };
        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-environment-secret-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var result = await ExecuteConfigCommandAsync(
                config,
                tempRoot,
                environmentSelection: selection,
                environmentConfig: environmentConfig);

            Assert.True(result.Success, result.Message);
            Assert.Contains(
                "injected",
                Assert.IsType<string>(result.Steps[0].Outputs["stdout"]),
                StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(sourceVariable, originalSourceValue);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task OptionalEnvironmentMappedSecretDoesNotFailWhenUnresolved()
    {
        var sourceVariable = $"REXO_TEST_OPTIONAL_SECRET_SOURCE_{Guid.NewGuid():N}";
        var targetVariable = $"REXO_TEST_OPTIONAL_SECRET_TARGET_{Guid.NewGuid():N}";
        var originalSourceValue = Environment.GetEnvironmentVariable(sourceVariable);
        var originalTargetValue = Environment.GetEnvironmentVariable(targetVariable);
        Environment.SetEnvironmentVariable(sourceVariable, null);
        Environment.SetEnvironmentVariable(targetVariable, null);
        var verifyMissingMapping = OperatingSystem.IsWindows()
            ? $"pwsh -NoProfile -Command \"if ([Environment]::GetEnvironmentVariable('{targetVariable}') -eq $null) {{ Write-Output missing-optional }} else {{ Write-Output unexpectedly-injected; exit 7 }}\""
            : $"test -z \"${targetVariable}\" && printf missing-optional";
        var config = CreateConfig(
            runCommand: "echo should-not-run",
            secrets: new RepoSecretsConfig())
            with
            {
                Commands = new Dictionary<string, RepoCommandConfig>
                {
                    ["run"] = new RepoCommandConfig(
                        "run",
                        new Dictionary<string, RepoOptionConfig>(),
                        [new RepoStepConfig(Id: "run", Run: verifyMissingMapping)])
                    {
                        UsesEnvironment = true,
                        RequiresEnvironment = true,
                    },
                },
                Environments = new Dictionary<string, RepoEnvironmentConfig>
                {
                    ["qa"] = new()
                    {
                        Secrets = new RepoSecretsConfig
                        {
                            Defaults = new RepoSecretDefaultsConfig { Provider = "env", Required = true },
                            Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                            {
                                ["optionalToken"] = new()
                                {
                                    Env = sourceVariable,
                                    MapToEnv = targetVariable,
                                    Required = false,
                                    ExposeInTemplates = false,
                                },
                            },
                        },
                    },
                },
            };
        var environmentConfig = RepoConfigurationLoader.ApplyEnvironment(config, "qa");
        var selection = new EnvironmentSelectionResult
        {
            EnvironmentName = "qa",
            SelectionSource = "cli",
            IsExplicit = true,
            IsResolved = true,
        };
        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-optional-environment-secret-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var result = await ExecuteConfigCommandAsync(
                config,
                tempRoot,
                environmentSelection: selection,
                environmentConfig: environmentConfig);

            Assert.True(result.Success, result.Message);
            Assert.Contains(
                "missing-optional",
                Assert.IsType<string>(result.Steps[0].Outputs["stdout"]),
                StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(sourceVariable, originalSourceValue);
            Environment.SetEnvironmentVariable(targetVariable, originalTargetValue);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task ExecProviderResolvesSecretViaCommand()
    {
        var config = CreateConfig(
            runCommand: "echo {{secrets.execSecret}}",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig { Provider = "exec", Required = true },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["execSecret"] = new RepoSecretConfig
                    {
                        Selector = "exec-provider-value",
                        Required = true,
                        Settings = ParseSettings(
                            """
                            {
                              "command": "pwsh",
                              "args": "-NoProfile -Command \"Write-Output {selector}\"",
                              "mode": "raw"
                            }
                            """)
                    },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var result = await ExecuteConfigCommandAsync(config, tempRoot);

            Assert.True(result.Success);
            var step = Assert.Single(result.Steps);
            Assert.True(step.Outputs.TryGetValue("stdout", out var stdoutObj));
            var stdout = Assert.IsType<string>(stdoutObj);
            Assert.Contains("***", stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("exec-provider-value", stdout, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task OnePasswordProviderResolvesSecretViaCommandOverride()
    {
        var config = CreateConfig(
            runCommand: "echo {{secrets.onePassSecret}}",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig { Provider = "1password", Required = true },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["onePassSecret"] = new RepoSecretConfig
                    {
                        Selector = "onepass-selector",
                        Required = true,
                        Settings = ParseSettings(
                            """
                            {
                              "command": "pwsh",
                              "subcommand": "",
                              "args": "-NoProfile -Command \"Write-Output onepass-{selector}\""
                            }
                            """)
                    },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var result = await ExecuteConfigCommandAsync(config, tempRoot);

            Assert.True(result.Success);
            var step = Assert.Single(result.Steps);
            Assert.True(step.Outputs.TryGetValue("stdout", out var stdoutObj));
            var stdout = Assert.IsType<string>(stdoutObj);
            Assert.Contains("***", stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("onepass-onepass-selector", stdout, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task OnePasswordProviderUsesServiceAccountTokenFromProviderAuth()
    {
        var tokenEnvName = $"REXO_TEST_OP_TOKEN_{Guid.NewGuid():N}";
        var original = Environment.GetEnvironmentVariable(tokenEnvName);
        Environment.SetEnvironmentVariable(tokenEnvName, "svc-token-value");

        var config = CreateConfig(
            runCommand: "echo {{secrets.onePassSecret}}",
            secrets: new RepoSecretsConfig
            {
                Providers = new Dictionary<string, RepoSecretProviderConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["op"] = new RepoSecretProviderConfig
                    {
                        Type = "1password",
                        Auth = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                        {
                            ["serviceAccountTokenEnv"] = tokenEnvName,
                        },
                        Settings = ParseSettings(
                            """
                            {
                              "command": "pwsh",
                              "subcommand": "",
                              "args": ["-NoProfile", "-Command", "Write-Output ($env:OP_SERVICE_ACCOUNT_TOKEN + '-' + '{selector}')"]
                            }
                            """)
                    },
                },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["onePassSecret"] = new RepoSecretConfig
                    {
                        ProviderRef = "op",
                        Selector = "onepass-selector",
                        Required = true,
                    },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var result = await ExecuteConfigCommandAsync(config, tempRoot);

            Assert.True(result.Success);
            var step = Assert.Single(result.Steps);
            var stdout = Assert.IsType<string>(step.Outputs["stdout"]);
            Assert.Contains("***", stdout, StringComparison.Ordinal);
            Assert.DoesNotContain("svc-token-value", stdout, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(tokenEnvName, original);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task OnePasswordProviderFailsWithHelpfulMessageWhenOpMissing()
    {
        var config = CreateConfig(
            runCommand: "echo {{secrets.onePassSecret}}",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig { Provider = "1password", Required = true },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["onePassSecret"] = new RepoSecretConfig
                    {
                        Selector = "onepass-selector",
                        Required = true,
                        Settings = ParseSettings(
                            """
                            {
                              "command": "rexo-definitely-missing-op-binary"
                            }
                            """)
                    },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var result = await ExecuteConfigCommandAsync(config, tempRoot);

            Assert.False(result.Success);
            Assert.Contains("not found", result.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(ErrorCodes.SecretResolutionFailed, result.StructuredErrors[0].Code);
            Assert.Contains("not found", result.StructuredErrors[0].Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task OnePasswordProviderFailsWithHelpfulMessageWhenNotSignedIn()
    {
        var config = CreateConfig(
            runCommand: "echo {{secrets.onePassSecret}}",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig { Provider = "1password", Required = true },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["onePassSecret"] = new RepoSecretConfig
                    {
                        Selector = "onepass-selector",
                        Required = true,
                        Settings = ParseSettings(
                            """
                            {
                              "command": "pwsh",
                              "subcommand": "",
                              "args": ["-NoProfile", "-Command", "Write-Error 'You are not currently signed in. Run op signin.'; exit 1"]
                            }
                            """)
                    },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        try
        {
            var result = await ExecuteConfigCommandAsync(config, tempRoot);

            Assert.False(result.Success);
            Assert.Contains("signed in", result.StructuredErrors[0].Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task EnvProviderCanDereferenceOnePasswordSelectors()
    {
        var envName = $"REXO_TEST_OP_ENV_{Guid.NewGuid():N}";
        var selectorValue = "op://vault/item/field";
        var config = CreateConfig(
            runCommand: "echo hi",
            secrets: new RepoSecretsConfig
            {
                Providers = new Dictionary<string, RepoSecretProviderConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["op"] = new RepoSecretProviderConfig
                    {
                        Type = "1password",
                        Settings = ParseSettings(
                            """
                            {
                              "command": "pwsh",
                              "subcommand": "",
                              "args": ["-NoProfile", "-Command", "Write-Output indirect-secret-value"]
                            }
                            """)
                    },
                },
                Defaults = new RepoSecretDefaultsConfig { Provider = "env", Required = true },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["apiKey"] = new RepoSecretConfig
                    {
                        Env = envName,
                        Required = true,
                        ExposeInTemplates = false,
                    },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var originalSecret = Environment.GetEnvironmentVariable(envName);
        try
        {
            Environment.SetEnvironmentVariable(envName, selectorValue);

            var result = await ExecuteBuiltinCommandAsync(config, tempRoot, "secrets preflight");

            Assert.True(result.Success);
            Assert.Contains("provider=1password", result.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("source=1password", result.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, originalSecret);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task SecretIsAvailableInTemplateContext()
    {
        var config = CreateConfig(
            runCommand: "echo {{secrets.apiKey}}",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig { Provider = "env", Required = true },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["apiKey"] = new RepoSecretConfig { Env = "REXO_TEST_TEMPLATE_SECRET", Required = true },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var original = Environment.GetEnvironmentVariable("REXO_TEST_TEMPLATE_SECRET");
        try
        {
            Environment.SetEnvironmentVariable("REXO_TEST_TEMPLATE_SECRET", "hello-template-secret");

            var result = await ExecuteConfigCommandAsync(config, tempRoot);

            Assert.True(result.Success);
            var step = Assert.Single(result.Steps);
            Assert.True(step.Outputs.TryGetValue("stdout", out var stdoutObj));
            var stdout = Assert.IsType<string>(stdoutObj);
            Assert.Contains("***", stdout, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REXO_TEST_TEMPLATE_SECRET", original);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task SecretMapToEnvIsInjectedForRunStepEnvironment()
    {
        var config = CreateConfig(
            runCommand: "pwsh -NoProfile -Command \"if ([Environment]::GetEnvironmentVariable('REXO_MAPPED_SECRET') -eq 'mapped-value') { Write-Output ok } else { Write-Output bad; exit 7 }\"",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig { Provider = "env", Required = true },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["mappedSecret"] = new RepoSecretConfig
                    {
                        Env = "REXO_TEST_MAPPED_SECRET",
                        MapToEnv = "REXO_MAPPED_SECRET",
                        Required = true,
                        ExposeInTemplates = false,
                    },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var original = Environment.GetEnvironmentVariable("REXO_TEST_MAPPED_SECRET");
        try
        {
            Environment.SetEnvironmentVariable("REXO_TEST_MAPPED_SECRET", "mapped-value");

            var result = await ExecuteConfigCommandAsync(config, tempRoot);

            Assert.True(result.Success);
            var step = Assert.Single(result.Steps);
            Assert.Equal(0, step.ExitCode);
            Assert.True(step.Outputs.TryGetValue("stdout", out var stdoutObj));
            Assert.Contains("ok", Assert.IsType<string>(stdoutObj), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REXO_TEST_MAPPED_SECRET", original);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task SecretMapToEnvAliasesAreInjectedForRunStepEnvironment()
    {
        var config = CreateConfig(
            runCommand: "pwsh -NoProfile -Command \"if ([Environment]::GetEnvironmentVariable('REXO_MAPPED_SECRET_PRIMARY') -eq 'mapped-value' -and [Environment]::GetEnvironmentVariable('REXO_MAPPED_SECRET_SECONDARY') -eq 'mapped-value' -and [Environment]::GetEnvironmentVariable('REXO_MAPPED_SECRET_TERTIARY') -eq 'mapped-value') { Write-Output ok } else { Write-Output bad; exit 7 }\"",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig { Provider = "env", Required = true },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["mappedSecret"] = new RepoSecretConfig
                    {
                        Env = "REXO_TEST_MAPPED_SECRET_ALIASES",
                        MapToEnv = "REXO_MAPPED_SECRET_PRIMARY",
                        MapToEnvs = ["REXO_MAPPED_SECRET_SECONDARY", "REXO_MAPPED_SECRET_TERTIARY"],
                        Required = true,
                        ExposeInTemplates = false,
                    },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var original = Environment.GetEnvironmentVariable("REXO_TEST_MAPPED_SECRET_ALIASES");
        try
        {
            Environment.SetEnvironmentVariable("REXO_TEST_MAPPED_SECRET_ALIASES", "mapped-value");

            var result = await ExecuteConfigCommandAsync(config, tempRoot);

            Assert.True(result.Success);
            var step = Assert.Single(result.Steps);
            Assert.Equal(0, step.ExitCode);
            Assert.True(step.Outputs.TryGetValue("stdout", out var stdoutObj));
            Assert.Contains("ok", Assert.IsType<string>(stdoutObj), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REXO_TEST_MAPPED_SECRET_ALIASES", original);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task SecretsDoctorUsesLocalRuntimeProviderChainWhenNotInCi()
    {
        var config = CreateConfig(
            runCommand: "echo hi",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig
                {
                    ProviderChain =
                    [
                        new RepoSecretProviderRouteConfig { ProviderRef = "localExec", Runtime = "local", Selector = "local-chain-value" },
                        new RepoSecretProviderRouteConfig { Provider = "env", Runtime = "ci", Env = "REXO_TEST_CHAIN_SECRET" },
                    ]
                },
                Providers = new Dictionary<string, RepoSecretProviderConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["localExec"] = new RepoSecretProviderConfig
                    {
                        Type = "exec",
                        Settings = ParseSettings(
                            """
                            {
                              "command": "pwsh",
                              "args": "-NoProfile -Command \"Write-Output local-chain-value\"",
                              "mode": "raw"
                            }
                            """)
                    }
                },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["runtimeSecret"] = new RepoSecretConfig
                    {
                        Required = true,
                        ExposeInTemplates = false,
                    },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var originalCi = Environment.GetEnvironmentVariable("GITHUB_ACTIONS");
        var originalGenericCi = Environment.GetEnvironmentVariable("CI");
        try
        {
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", null);
            Environment.SetEnvironmentVariable("CI", null);

            var result = await ExecuteBuiltinCommandAsync(config, tempRoot, "secrets preflight");

            Assert.True(result.Success);
            Assert.Contains("provider=exec", result.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", originalCi);
            Environment.SetEnvironmentVariable("CI", originalGenericCi);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task SecretsDoctorUsesCiRuntimeProviderChainWhenInCi()
    {
        var config = CreateConfig(
            runCommand: "echo hi",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig
                {
                    ProviderChain =
                    [
                        new RepoSecretProviderRouteConfig { ProviderRef = "localExec", Runtime = "local", Selector = "local-chain-value" },
                        new RepoSecretProviderRouteConfig { Provider = "env", Runtime = "ci", Env = "REXO_TEST_CHAIN_SECRET" },
                    ]
                },
                Providers = new Dictionary<string, RepoSecretProviderConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["localExec"] = new RepoSecretProviderConfig
                    {
                        Type = "exec",
                        Settings = ParseSettings(
                            """
                            {
                              "command": "pwsh",
                              "args": "-NoProfile -Command \"Write-Output local-chain-value\"",
                              "mode": "raw"
                            }
                            """)
                    }
                },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["runtimeSecret"] = new RepoSecretConfig
                    {
                        Required = true,
                        ExposeInTemplates = false,
                    },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var originalCi = Environment.GetEnvironmentVariable("GITHUB_ACTIONS");
        var originalGenericCi = Environment.GetEnvironmentVariable("CI");
        var originalSecret = Environment.GetEnvironmentVariable("REXO_TEST_CHAIN_SECRET");
        try
        {
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", "true");
            Environment.SetEnvironmentVariable("CI", "true");
            Environment.SetEnvironmentVariable("REXO_TEST_CHAIN_SECRET", "ci-chain-value");

            var result = await ExecuteBuiltinCommandAsync(config, tempRoot, "secrets preflight");

            Assert.True(result.Success);
            Assert.Contains("provider=env", result.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", originalCi);
            Environment.SetEnvironmentVariable("CI", originalGenericCi);
            Environment.SetEnvironmentVariable("REXO_TEST_CHAIN_SECRET", originalSecret);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task SecretsDoctorUsesGitHubActionsProviderWhenSelectedByCiChain()
    {
        var envName = $"REXO_TEST_GHA_SECRET_{Guid.NewGuid():N}";
        var config = CreateConfig(
            runCommand: "echo hi",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig
                {
                    ProviderChain =
                    [
                        new RepoSecretProviderRouteConfig { Provider = "github-actions", Runtime = "github-actions" },
                    ]
                },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["runtimeSecret"] = new RepoSecretConfig
                    {
                        Env = envName,
                        Required = true,
                        ExposeInTemplates = false,
                    },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var originalCi = Environment.GetEnvironmentVariable("GITHUB_ACTIONS");
        var originalGenericCi = Environment.GetEnvironmentVariable("CI");
        var originalSecret = Environment.GetEnvironmentVariable(envName);
        try
        {
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", "true");
            Environment.SetEnvironmentVariable("CI", "true");
            Environment.SetEnvironmentVariable(envName, "gha-chain-value");

            var result = await ExecuteBuiltinCommandAsync(config, tempRoot, "secrets preflight");

            Assert.True(result.Success);
            Assert.Contains("provider=github-actions", result.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", originalCi);
            Environment.SetEnvironmentVariable("CI", originalGenericCi);
            Environment.SetEnvironmentVariable(envName, originalSecret);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task SecretsDoctorUsesAzureDevOpsProviderWhenSelectedByCiChain()
    {
        var envName = $"REXO_TEST_ADO_SECRET_{Guid.NewGuid():N}";
        var config = CreateConfig(
            runCommand: "echo hi",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig
                {
                    ProviderChain =
                    [
                        new RepoSecretProviderRouteConfig { Provider = "azure-devops", Runtime = "azure-devops", Env = envName },
                    ]
                },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["runtimeSecret"] = new RepoSecretConfig
                    {
                        Required = true,
                        ExposeInTemplates = false,
                    },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var originalCi = Environment.GetEnvironmentVariable("TF_BUILD");
        var originalGithubActions = Environment.GetEnvironmentVariable("GITHUB_ACTIONS");
        var originalGenericCi = Environment.GetEnvironmentVariable("CI");
        var originalSecret = Environment.GetEnvironmentVariable(envName);
        try
        {
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", null);
            Environment.SetEnvironmentVariable("CI", null);
            Environment.SetEnvironmentVariable("TF_BUILD", "True");
            Environment.SetEnvironmentVariable(envName, "ado-chain-value");

            var result = await ExecuteBuiltinCommandAsync(config, tempRoot, "secrets preflight");

            Assert.True(result.Success);
            Assert.Contains("provider=azure-devops", result.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("TF_BUILD", originalCi);
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", originalGithubActions);
            Environment.SetEnvironmentVariable("CI", originalGenericCi);
            Environment.SetEnvironmentVariable(envName, originalSecret);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task SecretsDoctorUsesGitLabProviderWhenSelectedByCiChain()
    {
        var envName = $"REXO_TEST_GITLAB_SECRET_{Guid.NewGuid():N}";
        var config = CreateConfig(
            runCommand: "echo hi",
            secrets: new RepoSecretsConfig
            {
                Defaults = new RepoSecretDefaultsConfig
                {
                    ProviderChain =
                    [
                        new RepoSecretProviderRouteConfig { Provider = "gitlab-ci", Runtime = "gitlab-ci", Env = envName },
                    ]
                },
                Items = new Dictionary<string, RepoSecretConfig>(StringComparer.OrdinalIgnoreCase)
                {
                    ["runtimeSecret"] = new RepoSecretConfig
                    {
                        Required = true,
                        ExposeInTemplates = false,
                    },
                },
            });

        var tempRoot = Path.Join(Path.GetTempPath(), $"rexo-secrets-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var originalGitlabCi = Environment.GetEnvironmentVariable("GITLAB_CI");
        var originalGithubActions = Environment.GetEnvironmentVariable("GITHUB_ACTIONS");
        var originalAzureDevOps = Environment.GetEnvironmentVariable("TF_BUILD");
        var originalGenericCi = Environment.GetEnvironmentVariable("CI");
        var originalSecret = Environment.GetEnvironmentVariable(envName);
        try
        {
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", null);
            Environment.SetEnvironmentVariable("TF_BUILD", null);
            Environment.SetEnvironmentVariable("GITLAB_CI", "true");
            Environment.SetEnvironmentVariable("CI", "true");
            Environment.SetEnvironmentVariable(envName, "gitlab-chain-value");

            var result = await ExecuteBuiltinCommandAsync(config, tempRoot, "secrets preflight");

            Assert.True(result.Success);
            Assert.Contains("provider=gitlab-ci", result.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITLAB_CI", originalGitlabCi);
            Environment.SetEnvironmentVariable("GITHUB_ACTIONS", originalGithubActions);
            Environment.SetEnvironmentVariable("TF_BUILD", originalAzureDevOps);
            Environment.SetEnvironmentVariable("CI", originalGenericCi);
            Environment.SetEnvironmentVariable(envName, originalSecret);
            Directory.Delete(tempRoot, true);
        }
    }

    [Fact]
    public async Task CheckReportsInvalidAutomaticCollectionWithoutResolvingIt()
    {
        var root = Path.Join(Path.GetTempPath(), $"rexo-auto-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Join(root, "rexo.yaml"), "schemaVersion: \"1.0\"");
            var config = CreateConfig("echo unused", new RepoSecretsConfig
            {
                Collections = new Dictionary<string, RepoSecretCollectionConfig>
                {
                    ["application"] = new() { Provider = "auto" },
                },
            });

            var result = await ExecuteBuiltinCommandAsync(config, root, "check");

            Assert.False(result.Success);
            Assert.Contains("prefix or include", result.Message ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("{{env.REXO_CHECK_MISSING}}", true)]
    [InlineData("{{secrets.invalid}}", false)]
    [InlineData("{{env.INVALID | upper}}", false)]
    public async Task CheckValidatesSelectorSyntaxWithoutResolvingInputs(string selector, bool valid)
    {
        var root = Path.Join(Path.GetTempPath(), $"rexo-selector-check-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Join(root, "rexo.yaml"), "schemaVersion: \"1.0\"");
            var config = CreateConfig("echo unused", new RepoSecretsConfig
            {
                Items = new Dictionary<string, RepoSecretConfig>
                {
                    ["token"] = new() { Provider = "1password", Selector = selector },
                },
            });

            var result = await ExecuteBuiltinCommandAsync(config, root, "check");

            Assert.Equal(valid, result.Success);
            if (!valid)
            {
                Assert.Contains("secrets.items.token.selector", result.Message ?? string.Empty, StringComparison.Ordinal);
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("secrets doctor")]
    [InlineData("secrets preflight")]
    public async Task ActiveSecretDiagnosticsResolveSelectorsFromRepositoryEnvironment(string command)
    {
        var root = Path.Join(Path.GetTempPath(), $"rexo-selector-diagnostics-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Join(root, ".env"),
                "REXO_DIAGNOSTIC_SELECTOR_INPUT=REXO_DIAGNOSTIC_SELECTED_NAME\nREXO_DIAGNOSTIC_SELECTED_NAME=synthetic-secret");
            var config = CreateConfig("echo unused", new RepoSecretsConfig
            {
                Items = new Dictionary<string, RepoSecretConfig>
                {
                    ["token"] = new()
                    {
                        Provider = "env",
                        Selector = "{{env.REXO_DIAGNOSTIC_SELECTOR_INPUT}}",
                    },
                },
            });

            var result = await ExecuteBuiltinCommandAsync(config, root, command);

            Assert.True(result.Success, result.Message);
            Assert.DoesNotContain("REXO_DIAGNOSTIC_SELECTED_NAME", result.Message ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-secret", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData("local", "env")]
    [InlineData("github", "github-actions")]
    [InlineData("azure", "azure-devops")]
    [InlineData("gitlab", "gitlab-ci")]
    [InlineData("unknown", "env")]
    public async Task AutomaticSecretsAreConsumedByTheSameCommandAcrossRuntimes(string runtime, string expectedProvider)
    {
        var variables = new Dictionary<string, string?>
        {
            ["GITHUB_ACTIONS"] = runtime == "github" ? "true" : null,
            ["TF_BUILD"] = runtime == "azure" ? "True" : null,
            ["GITLAB_CI"] = runtime == "gitlab" ? "true" : null,
            ["BITBUCKET_BUILD_NUMBER"] = null,
            ["CI"] = runtime == "unknown" ? "true" : null,
            ["REXO_AUTO_E2E_PUBLISHING"] = "synthetic-publishing",
            ["REXO_AUTO_E2E_APP_API_KEY"] = "synthetic-api",
            ["REXO_AUTO_E2E_APP_DATABASE_PASSWORD"] = "synthetic-database",
        };
        var originals = variables.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
        var root = Path.Join(Path.GetTempPath(), $"rexo-auto-e2e-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            foreach (var (name, value) in variables)
            {
                Environment.SetEnvironmentVariable(name, value);
            }

            await File.WriteAllTextAsync(Path.Join(root, "verify-secrets.ps1"), """
                if ($env:PUBLISHING_KEY -cne 'synthetic-publishing' -or
                    $env:API_KEY -cne 'synthetic-api' -or
                    $env:DATABASE_PASSWORD -cne 'synthetic-database') {
                    throw 'Secret mapping did not match.'
                }
                Write-Output 'verified'
                """);
            var config = CreateConfig(
                "pwsh -NoProfile -File verify-secrets.ps1",
                new RepoSecretsConfig
                {
                    Defaults = new() { Provider = "auto" },
                    Items = new Dictionary<string, RepoSecretConfig>
                    {
                        ["publishingKey"] = new() { Env = "REXO_AUTO_E2E_PUBLISHING", MapToEnv = "PUBLISHING_KEY" },
                    },
                    Collections = new Dictionary<string, RepoSecretCollectionConfig>
                    {
                        ["application"] = new()
                        {
                            Prefix = "REXO_AUTO_E2E_APP_",
                            StripPrefix = true,
                            Include = ["REXO_AUTO_E2E_APP_API_KEY", "REXO_AUTO_E2E_APP_DATABASE_PASSWORD"],
                            MapToEnv = true,
                        },
                    },
                });
            config = config with
            {
                Commands = new Dictionary<string, RepoCommandConfig>
                {
                    ["run"] = config.Commands!["run"] with { RequiredSecrets = ["publishingKey", "API_KEY", "DATABASE_PASSWORD"] },
                },
            };

            var preflight = await ExecuteBuiltinCommandAsync(config, root, "secrets preflight");
            var result = await ExecuteConfigCommandAsync(config, root);

            Assert.True(preflight.Success, preflight.Message);
            Assert.Contains($"provider={expectedProvider}", preflight.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(result.Success, result.Message);
            var output = Assert.IsType<string>(result.Steps[0].Outputs["stdout"]);
            Assert.Contains("verified", output, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-", output, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-", preflight.Message, StringComparison.Ordinal);
        }
        finally
        {
            foreach (var (name, value) in originals)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<CommandResult> ExecuteConfigCommandAsync(
        RepoConfig config,
        string repositoryRoot,
        string commandName = "run",
        EnvironmentSelectionResult? environmentSelection = null,
        RepoConfig? environmentConfig = null)
    {
        var builtins = new BuiltinRegistry();
        var artifactProviders = new Artifacts.ArtifactProviderRegistry();
        var loader = new ConfigCommandLoader(
            builtins,
            new TemplateRenderer(),
            VersionProviderRegistry.CreateDefault(),
            artifactProviders);

        var registry = new CommandRegistry();
        var executor = new DefaultCommandExecutor(registry);
        loader.LoadInto(registry, config, repositoryRoot, executor, environmentConfig);

        var invocation = new CommandInvocation(
            new Dictionary<string, string>(),
            new Dictionary<string, string?>(),
            false,
            null,
            repositoryRoot)
        {
            EnvironmentSelection = environmentSelection,
        };

        return await executor.ExecuteAsync(commandName, invocation, CancellationToken.None);
    }

    private static async Task<CommandResult> ExecuteBuiltinCommandAsync(RepoConfig config, string repositoryRoot, string commandName)
    {
        var registry = BuiltinCommandRegistration.CreateDefault(config);
        var executor = new DefaultCommandExecutor(registry);

        var invocation = new CommandInvocation(
            new Dictionary<string, string>(),
            new Dictionary<string, string?>(),
            false,
            null,
            repositoryRoot);

        return await executor.ExecuteAsync(commandName, invocation, CancellationToken.None);
    }

    private static RepoConfig CreateConfig(string runCommand, RepoSecretsConfig secrets)
    {
        return new RepoConfig(
            Name: "secrets-test",
            Commands: new Dictionary<string, RepoCommandConfig>
            {
                ["run"] = new RepoCommandConfig(
                    Description: "run",
                    Options: new Dictionary<string, RepoOptionConfig>(),
                    Steps:
                    [
                        new RepoStepConfig(
                            Id: "run",
                            Run: runCommand),
                    ]),
            },
            Aliases: new Dictionary<string, string>())
        {
            Secrets = secrets,
        };
    }

    private static Dictionary<string, JsonElement> ParseSettings(string json)
    {
        return JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)
            ?? throw new InvalidOperationException("Failed to deserialize settings JSON.");
    }

}
