namespace Rexo.Configuration.Tests;

using System.Text.Json;
using Rexo.Configuration;
using Rexo.Configuration.Models;
using Rexo.Policies;

[Collection("EnvironmentVariableSensitive")]
public sealed class RepoConfigurationLoaderTests
{
    private static readonly JsonSerializerOptions CamelCaseJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    [Fact]
    public async Task RuntimeEnvironmentMergesFieldByFieldAcrossLayers()
    {
        var root = Path.Join(Path.GetTempPath(), $"rexo-runtime-env-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Join(root, "base.json"), """
                {
                  "$schema": "rexo.schema.json",
                  "schemaVersion": "1.0",
                  "name": "base",
                  "runtime": { "environment": { "loadFiles": false, "inherit": false, "allow": ["APP_BASE"] } }
                }
                """);
            var child = Path.Join(root, "child.json");
            await File.WriteAllTextAsync(child, """
                {
                  "$schema": "rexo.schema.json",
                  "schemaVersion": "1.0",
                  "name": "child",
                  "extends": ["base.json"],
                  "runtime": { "environment": { "allow": ["APP_CHILD"] } }
                }
                """);
            var config = await RepoConfigurationLoader.LoadAsync(child, CancellationToken.None);
            Assert.False(config.Runtime!.Environment!.LoadFiles);
            Assert.False(config.Runtime.Environment.Inherit);
            Assert.Equal(["APP_CHILD"], config.Runtime.Environment.Allow);
            EnvironmentConfigurationValidator.Validate(config);

            var emptyAllow = await File.ReadAllTextAsync(child);
            await File.WriteAllTextAsync(child, emptyAllow.Replace(
                "[\"APP_CHILD\"]",
                "[]",
                StringComparison.Ordinal));
            config = await RepoConfigurationLoader.LoadAsync(child, CancellationToken.None);
            Assert.Empty(config.Runtime!.Environment!.Allow!);
            EnvironmentConfigurationValidator.Validate(config);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task ReEnablingInheritanceClearsInheritedAllowlistButExplicitContradictionFails()
    {
        var root = Path.Join(Path.GetTempPath(), $"rexo-runtime-env-reenable-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Join(root, "base.json"), """
                {
                  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                  "schemaVersion": "1.0",
                  "name": "base",
                  "runtime": { "environment": { "inherit": false, "allow": ["APP_BASE"] } }
                }
                """);
            var child = Path.Join(root, "child.json");
            await File.WriteAllTextAsync(child, """
                {
                  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                  "schemaVersion": "1.0",
                  "name": "child",
                  "extends": ["base.json"],
                  "runtime": { "environment": { "inherit": true } }
                }
                """);
            var config = await RepoConfigurationLoader.LoadAsync(child, CancellationToken.None);
            Assert.True(config.Runtime!.Environment!.Inherit);
            Assert.Null(config.Runtime.Environment.Allow);
            EnvironmentConfigurationValidator.Validate(config);

            var explicitConflict = await File.ReadAllTextAsync(child);
            await File.WriteAllTextAsync(child, explicitConflict.Replace(
                "\"inherit\": true",
                "\"inherit\": true, \"allow\": [\"APP_CHILD\"]",
                StringComparison.Ordinal));
            config = await RepoConfigurationLoader.LoadAsync(child, CancellationToken.None);
            Assert.Throws<FormatException>(() => EnvironmentConfigurationValidator.Validate(config));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task RuntimeEnvironmentYamlAndPolicySchemasAcceptControlsAndOptionalMembers()
    {
        var root = Path.Join(Path.GetTempPath(), $"rexo-runtime-env-policy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var configPath = Path.Join(root, "rexo.yaml");
            await File.WriteAllTextAsync(configPath, """
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: yaml-config
                runtime:
                  environment:
                    loadFiles: false
                    inherit: false
                    allow: []
                secrets:
                  collections:
                    app:
                      include: [APP_REQUIRED, APP_OPTIONAL]
                      optional: [APP_OPTIONAL]
                      providerChain:
                        - provider: env
                          include: [APP_REQUIRED, APP_OPTIONAL]
                          optional: []
                """);
            var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);
            Assert.False(config.Runtime!.Environment!.LoadFiles);
            Assert.Empty(config.Runtime.Environment.Allow!);
            Assert.Equal(["APP_OPTIONAL"], config.Secrets!.Collections!["app"].Optional);
            Assert.Empty(config.Secrets.Collections["app"].ProviderChain![0].Optional!);

            var policyPath = Path.Join(root, "policy.yaml");
            await File.WriteAllTextAsync(policyPath, """
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/policy.schema.json
                schemaVersion: "1.0"
                name: env-policy
                runtime:
                  environment:
                    loadFiles: false
                    inherit: false
                    allow: [APP_REGION]
                secrets:
                  collections:
                    policy-app:
                      include: [APP_REQUIRED, APP_OPTIONAL]
                      optional: [APP_OPTIONAL]
                      providerChain:
                        - provider: env
                          optional: [APP_OPTIONAL]
                """);
            var policy = await RepoConfigurationLoader.LoadPolicyAsync(policyPath, CancellationToken.None);
            Assert.NotNull(policy);
            Assert.False(policy!.Runtime!.Environment!.LoadFiles);
            Assert.Equal(["APP_REGION"], policy.Runtime.Environment.Allow);
            Assert.Equal(["APP_OPTIONAL"], policy.Secrets!.Collections!["policy-app"].Optional);
            Assert.Equal(["APP_OPTIONAL"], policy.Secrets.Collections["policy-app"].ProviderChain![0].Optional);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void RuntimeEnvironmentAllowRequiresDisabledInheritance()
    {
        var config = new RepoConfig("test", [], [])
        {
            Runtime = new RepoRuntimeConfig
            {
                Environment = new RepoRuntimeEnvironmentConfig(Allow: ["APP_ALLOWED"]),
            },
        };
        Assert.Throws<FormatException>(() => EnvironmentConfigurationValidator.Validate(config));
    }

    [Theory]
    [InlineData("APP-NAME")]
    [InlineData("APP NAME")]
    public void RuntimeEnvironmentAllowRejectsInvalidNames(string name)
    {
        var config = new RepoConfig("test", [], [])
        {
            Runtime = new RepoRuntimeConfig
            {
                Environment = new RepoRuntimeEnvironmentConfig(Inherit: false, Allow: [name]),
            },
        };

        Assert.Throws<FormatException>(() => EnvironmentConfigurationValidator.Validate(config));
    }

    [Fact]
    public void RuntimeEnvironmentAllowRejectsDuplicateNamesUsingHostComparison()
    {
        string[] duplicateNames = OperatingSystem.IsWindows()
            ? new[] { "APP_VALUE", "app_value" }
            : ["APP_VALUE", "APP_VALUE"];
        var config = new RepoConfig("test", [], [])
        {
            Runtime = new RepoRuntimeConfig
            {
                Environment = new RepoRuntimeEnvironmentConfig(Inherit: false, Allow: duplicateNames),
            },
        };

        Assert.Throws<FormatException>(() => EnvironmentConfigurationValidator.Validate(config));
    }

    [Fact]
    public async Task LoadAsyncParsesMinimalConfig()
    {
        var path = Path.Join(Path.GetTempPath(), $"repo-{Guid.NewGuid():N}.json");
        var root = Path.GetDirectoryName(path)!;
    Directory.CreateDirectory(root);
    await File.WriteAllTextAsync(
          Path.Join(root, "rexo.schema.json"),
            """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "type": "object",
              "required": ["$schema", "schemaVersion", "name", "commands", "aliases"],
              "properties": {
                "$schema": { "type": "string" },
                "schemaVersion": { "type": "string" },
                "name": { "type": "string" },
                "commands": { "type": "object" },
                "aliases": { "type": "object" }
              }
            }
            """);

        await File.WriteAllTextAsync(path, """
        {
          "$schema": "rexo.schema.json",
          "schemaVersion": "1.0",
          "name": "sample",
          "commands": {
            "release": {
              "description": "Release",
              "documentation": "Builds and publishes the release.",
              "examples": ["rx release --push"],
              "options": {
                "push": {
                  "type": "bool",
                  "description": "Publish artifacts."
                }
              },
              "steps": []
            },
            "cleared": {
              "documentation": "",
              "examples": [],
              "steps": []
            }
          },
          "aliases": {}
        }
        """);

        try
        {
            var config = await RepoConfigurationLoader.LoadAsync(path, CancellationToken.None);

            Assert.Equal("sample", config.Name);
            var command = config.Commands!["release"];
            Assert.Equal("Builds and publishes the release.", command.Documentation);
            Assert.Equal(["rx release --push"], command.Examples!);
            Assert.Equal("Publish artifacts.", command.Options["push"].Description);

            using var serialized = JsonDocument.Parse(JsonSerializer.Serialize(
                config,
                CamelCaseJsonOptions));
            var serializedCommand = serialized.RootElement.GetProperty("commands").GetProperty("release");
            Assert.Equal(command.Documentation, serializedCommand.GetProperty("documentation").GetString());
            Assert.Equal("Publish artifacts.", serializedCommand.GetProperty("options").GetProperty("push").GetProperty("description").GetString());
            var cleared = config.Commands["cleared"];
            Assert.Equal(string.Empty, cleared.Documentation);
            Assert.Empty(cleared.Examples!);
            var serializedCleared = serialized.RootElement.GetProperty("commands").GetProperty("cleared");
            Assert.True(serializedCleared.TryGetProperty("documentation", out var emptyDocumentation));
            Assert.Equal(string.Empty, emptyDocumentation.GetString());
            Assert.True(serializedCleared.TryGetProperty("examples", out var emptyExamples));
            Assert.Empty(emptyExamples.EnumerateArray());
    }
    finally
    {
            File.Delete(path);
      var schemaPath = Path.Join(root, "rexo.schema.json");
      if (File.Exists(schemaPath)) File.Delete(schemaPath);
    }
  }

  [Fact]
  public async Task LoadAsyncParsesConfigUsingEmbeddedSchemaWhenNoLocalSchemaExists()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-embedded-schema-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var configPath = Path.Join(dir, "rexo.json");
    await File.WriteAllTextAsync(configPath, """
        {
          "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
          "schemaVersion": "1.0",
          "name": "sample",
          "commands": {
            "build": {
              "description": "Build",
              "documentation": "Builds using the configured solution.",
              "examples": ["rx build"],
              "options": {
                "configuration": {
                  "type": "string",
                  "description": "Select the build configuration."
                }
              },
              "steps": [
                { "run": "echo hello" }
              ]
            }
          },
          "aliases": {}
        }
        """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);

      Assert.Equal("sample", config.Name);
      Assert.Equal("Builds using the configured solution.", config.Commands!["build"].Documentation);
      Assert.Equal(["rx build"], config.Commands["build"].Examples!);
      Assert.Equal("Select the build configuration.", config.Commands["build"].Options["configuration"].Description);
    }
    finally
    {
      if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncParsesRuntimeOutputSettings()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-output-settings-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var configPath = Path.Join(dir, "rexo.json");
    await File.WriteAllTextAsync(configPath, """
          {
            "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
            "schemaVersion": "1.0",
            "name": "sample",
            "commands": {
              "build": {
                "description": "Build",
                "options": {},
                "steps": [
                  { "run": "echo hello" }
                ]
              }
            },
            "aliases": {},
            "outputs": {
              "emit": false,
              "root": "build-output"
            }
          }
          """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);

      Assert.False(config.Outputs?.Emit);
      Assert.Equal("build-output", config.Outputs?.Root);
    }
    finally
    {
      if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
  }

    [Fact]
    public async Task LoadAsyncParsesStructuredCiScopeSelectors()
    {
        var dir = Path.Join(Path.GetTempPath(), $"rexo-ci-scope-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var configPath = Path.Join(dir, "rexo.json");
        await File.WriteAllTextAsync(configPath, """
          {
            "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
            "schemaVersion": "1.0",
            "name": "sample",
            "commands": {
              "build": {
                "description": "Build",
                "options": {},
                "steps": [
                  { "run": "echo hello" }
                ]
              }
            },
            "aliases": {},
            "outputs": {
              "ci": {
                "emit": true,
                "github-actions": {
                  "scope": "output"
                },
                "emitEmptyValues": true,
                "scope": {
                  "mode": "full",
                  "include": ["repoName", "version.*"],
                  "exclude": ["regex:^version\\.secret.*"]
                }
              }
            }
          }
          """);

        try
        {
            var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);

            Assert.True(config.Outputs?.Ci?.Emit);
            Assert.Equal("output", config.Outputs?.Ci?.GitHubActions?.Scope);
            Assert.True(config.Outputs?.Ci?.EmitEmptyValues);
            Assert.Equal(JsonValueKind.Object, config.Outputs?.Ci?.Scope?.ValueKind);
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    [Fact]
  public async Task LoadAsyncParsesStructuredPushRules()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-push-rules-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var configPath = Path.Join(dir, "rexo.json");
    await File.WriteAllTextAsync(configPath, """
          {
            "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
            "schemaVersion": "1.0",
            "name": "sample",
            "commands": {
              "build": {
                "description": "Build",
                "options": {},
                "steps": [
                  { "run": "echo hello" }
                ]
              }
            },
            "aliases": {},
            "runtime": {
              "push": {
                "enabled": true,
                "noPushInPullRequest": true,
                "requireCleanWorkingTree": true,
                "branches": ["main", "release/*"]
              }
            }
          }
          """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);

      Assert.NotNull(config.Runtime?.Push);
      Assert.True(config.Runtime!.Push!.Enabled);
      Assert.True(config.Runtime.Push.NoPushInPullRequest);
      Assert.True(config.Runtime.Push.RequireCleanWorkingTree);
      Assert.Equal(2, config.Runtime.Push.Branches!.Length);
    }
    finally
    {
      if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncParsesRuntimeOutput()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-artifacts-output-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var configPath = Path.Join(dir, "rexo.json");
    await File.WriteAllTextAsync(configPath, """
          {
            "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
            "schemaVersion": "1.0",
            "name": "sample",
            "commands": {
              "build": {
                "description": "Build",
                "options": {},
                "steps": [
                  { "run": "echo hello" }
                ]
              }
            },
            "aliases": {},
            "outputs": {
              "emit": false,
              "root": "runtime-output"
            }
          }
          """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);

      Assert.False(config.Outputs?.Emit);
      Assert.Equal("runtime-output", config.Outputs?.Root);
    }
    finally
    {
      if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
  }

    [Fact]
    public async Task LoadAsyncThrowsWhenSchemaVersionMissing()
    {
        var path = Path.Join(Path.GetTempPath(), $"repo-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, """
        {
          "$schema": "rexo.schema.json",
          "name": "sample",
          "commands": {
            "release": {
              "options": {},
              "steps": [
                { "run": "echo hi" }
              ]
            }
          },
          "aliases": {}
        }
        """);

        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RepoConfigurationLoader.LoadAsync(path, CancellationToken.None));

            Assert.Contains("schemaVersion", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task LoadAsyncThrowsWhenSchemaVersionUnsupported()
    {
        var path = Path.Join(Path.GetTempPath(), $"repo-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, """
        {
          "$schema": "rexo.schema.json",
          "schemaVersion": "2.0",
          "name": "sample",
          "commands": {
            "release": {
              "options": {},
              "steps": [
                { "run": "echo hi" }
              ]
            }
          },
          "aliases": {}
        }
        """);

        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RepoConfigurationLoader.LoadAsync(path, CancellationToken.None));

            Assert.Contains("Unsupported schemaVersion", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task LoadAsyncThrowsWhenSchemaUriUnsupported()
    {
        var path = Path.Join(Path.GetTempPath(), $"repo-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, """
        {
          "$schema": "https://example.com/repo.schema.json",
          "schemaVersion": "1.0",
          "name": "sample",
          "commands": {
            "release": {
              "options": {},
              "steps": [
                { "run": "echo hi" }
              ]
            }
          },
          "aliases": {}
        }
        """);

        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RepoConfigurationLoader.LoadAsync(path, CancellationToken.None));

            Assert.Contains("$schema", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task LoadAsyncSkipsSchemaValidationWhenEnvVarEnabled()
    {
        var path = Path.Join(Path.GetTempPath(), $"repo-{Guid.NewGuid():N}.json");
        var previous = Environment.GetEnvironmentVariable(RepoConfigurationLoader.DisableSchemaValidationEnvVar);
        await File.WriteAllTextAsync(path, """
        {
          "$schema": "https://example.com/repo.schema.json",
          "schemaVersion": "2.0",
          "name": "sample",
          "commands": {
            "release": {
              "options": {},
              "steps": [
                { "run": "echo hi" }
              ]
            }
          },
          "aliases": {}
        }
        """);

        try
        {
            Environment.SetEnvironmentVariable(RepoConfigurationLoader.DisableSchemaValidationEnvVar, "true");
            var config = await RepoConfigurationLoader.LoadAsync(path, CancellationToken.None);

            Assert.Equal("sample", config.Name);
            Assert.True(config.Commands!.ContainsKey("release"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(RepoConfigurationLoader.DisableSchemaValidationEnvVar, previous);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task LoadAsyncThrowsWhenRequiredCapabilityIsUnsupported()
    {
        var path = Path.Join(Path.GetTempPath(), $"repo-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, """
        {
          "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
          "schemaVersion": "1.0",
          "name": "sample",
          "commands": {
            "release": {
              "options": {},
              "steps": [
                { "run": "echo hi" }
              ]
            }
          },
          "aliases": {},
          "capabilities": {
            "required": ["capability.not.supported"]
          }
        }
        """);

        try
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                RepoConfigurationLoader.LoadAsync(path, CancellationToken.None));

            Assert.Contains("CAP-001", ex.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("capability.not.supported", ex.Message, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task LoadAsyncAcceptsKnownRequiredCapability()
    {
        var path = Path.Join(Path.GetTempPath(), $"repo-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(path, """
        {
          "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
          "schemaVersion": "1.0",
          "name": "sample",
          "commands": {
            "release": {
              "options": {},
              "steps": [
                { "run": "echo hi" }
              ]
            }
          },
          "aliases": {},
          "capabilities": {
            "contractVersion": "1.0",
            "required": ["outputs.contract.v1"]
          }
        }
        """);

        try
        {
            var config = await RepoConfigurationLoader.LoadAsync(path, CancellationToken.None);

            Assert.NotNull(config.Capabilities);
            Assert.Contains("outputs.contract.v1", config.Capabilities!.Required!);
        }
        finally
        {
            File.Delete(path);
        }
    }

  [Fact]
  public async Task LoadAsyncMergesExtendsConfig()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-extends-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var minimalSchema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "type": "object",
              "required": ["$schema", "schemaVersion", "name", "commands", "aliases"],
              "properties": {
                "$schema": { "type": "string" },
                "schemaVersion": { "type": "string" },
                "name": { "type": "string" },
                "commands": { "type": "object" },
                "aliases": { "type": "object" },
                "extends": { "type": "array" }
              }
            }
            """;

    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), minimalSchema);

    var basePath = Path.Join(dir, "base.json");
    await File.WriteAllTextAsync(basePath, """
            {
              "$schema": "rexo.schema.json",
              "schemaVersion": "1.0",
              "name": "base",
              "commands": {
                "shared": { "options": {}, "steps": [] }
              },
              "aliases": {}
            }
            """);

    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, $$"""
            {
              "$schema": "rexo.schema.json",
              "schemaVersion": "1.0",
              "name": "child",
              "extends": ["./base.json"],
              "commands": {
                "child-cmd": { "options": {}, "steps": [] }
              },
              "aliases": {}
            }
            """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);

      Assert.Equal("child", config.Name);
      Assert.True(config.Commands!.ContainsKey("shared"), "Should inherit base command 'shared'");
      Assert.True(config.Commands!.ContainsKey("child-cmd"), "Should have own command 'child-cmd'");
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Theory]
  [InlineData("", true)]
  [InlineData("\"precreateDirectories\": false,", false)]
  [InlineData("\"precreateDirectories\": true,", true)]
  public async Task LoadAsyncMergesOutputsSettingsAndVarsAcrossExtends(string precreateSetting, bool expectedPrecreate)
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-extends-outputs-settings-vars-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var basePath = Path.Join(dir, "base.json");
    await File.WriteAllTextAsync(basePath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "base",
        "commands": {},
        "aliases": {},
        "outputs": {
          "root": "artifacts/base",
          "precreateDirectories": true,
          "tests": {
            "results": "artifacts/base-tests"
          },
          "packages": "artifacts/base-packages"
        },
        "settings": {
          "quality": "strict",
          "source": "base-source"
        },
        "vars": {
          "target": "base",
          "region": "eus"
        }
      }
      """);

    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, $$"""
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "child",
        "extends": ["./base.json"],
        "commands": {},
        "aliases": {},
        "outputs": {
          {{precreateSetting}}
          "analysis": {
            "sarif": "artifacts/analysis/sarif"
          }
        },
        "settings": {
          "quality": "relaxed",
          "signing": true
        },
        "vars": {
          "target": "child",
          "channel": "preview"
        }
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);

      Assert.Equal("artifacts/base", config.Outputs?.Root);
      Assert.Equal(expectedPrecreate, config.Outputs?.PrecreateDirectories);
      Assert.Equal("artifacts/base-tests", config.Outputs?.Tests?.Results);
      Assert.Equal("artifacts/analysis/sarif", config.Outputs?.Analysis?.Sarif);
      Assert.Equal("artifacts/base-packages", config.Outputs?.Packages);

      Assert.NotNull(config.Settings);
      Assert.Equal("relaxed", config.Settings!["quality"].GetString());
      Assert.Equal("base-source", config.Settings["source"].GetString());
      Assert.True(config.Settings["signing"].GetBoolean());

      Assert.NotNull(config.Vars);
      Assert.Equal("child", config.Vars!["target"].GetString());
      Assert.Equal("eus", config.Vars["region"].GetString());
      Assert.Equal("preview", config.Vars["channel"].GetString());
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncMergesPolicySourcesAcrossExtends()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-extends-policy-sources-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var basePath = Path.Join(dir, "base.json");
    await File.WriteAllTextAsync(basePath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "base",
        "commands": {},
        "aliases": {},
        "policySources": ["embedded:standard"]
      }
      """);

    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "child",
        "extends": ["./base.json"],
        "commands": {},
        "aliases": {},
        "policySources": ["embedded:dotnet"]
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);

      Assert.Equal(2, config.PolicySources?.Count);
      Assert.Equal("embedded:standard", config.PolicySources?[0]);
      Assert.Equal("embedded:dotnet", config.PolicySources?[1]);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncThrowsOnCircularExtends()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-circular-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var minimalSchema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "type": "object",
              "required": ["$schema", "schemaVersion", "name", "commands", "aliases"],
              "properties": {
                "$schema": { "type": "string" },
                "schemaVersion": { "type": "string" },
                "name": { "type": "string" },
                "commands": { "type": "object" },
                "aliases": { "type": "object" },
                "extends": { "type": "array" }
              }
            }
            """;

    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), minimalSchema);

    var aPath = Path.Join(dir, "a.json");
    var bPath = Path.Join(dir, "b.json");

    await File.WriteAllTextAsync(aPath, $$"""
            {
              "$schema": "rexo.schema.json",
              "schemaVersion": "1.0",
              "name": "a",
              "extends": ["./b.json"],
              "commands": {},
              "aliases": {}
            }
            """);

    await File.WriteAllTextAsync(bPath, $$"""
            {
              "$schema": "rexo.schema.json",
              "schemaVersion": "1.0",
              "name": "b",
              "extends": ["./a.json"],
              "commands": {},
              "aliases": {}
            }
            """);

    try
    {
      var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
          RepoConfigurationLoader.LoadAsync(aPath, CancellationToken.None));

      Assert.Contains("Circular", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  // ─────────────────────────────────────────────────────────────────────────
  // REXO_OVERLAY environment variable overlay tests
  // ─────────────────────────────────────────────────────────────────────────

  [Fact]
  public async Task LoadAsyncAppliesEnvironmentOverlay()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-overlay-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var minimalSchema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "type": "object",
              "required": ["$schema", "schemaVersion", "name", "commands", "aliases"],
              "properties": {
                "$schema": { "type": "string" },
                "schemaVersion": { "type": "string" },
                "name": { "type": "string" },
                "description": { "type": "string" },
                "commands": { "type": "object" },
                "aliases": { "type": "object" }
              }
            }
            """;
    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), minimalSchema);

    var repoPath = Path.Join(dir, "repo.json");
    await File.WriteAllTextAsync(repoPath, """
            {
              "$schema": "rexo.schema.json",
              "schemaVersion": "1.0",
              "name": "base-name",
              "description": "base description",
              "commands": {},
              "aliases": {}
            }
            """);

    var overlayPath = Path.Join(dir, "overlay.json");
    await File.WriteAllTextAsync(overlayPath, """
            {
              "$schema": "rexo.schema.json",
              "schemaVersion": "1.0",
              "name": "base-name",
              "description": "overlay description",
              "commands": {},
              "aliases": {}
            }
            """);

    var previous = Environment.GetEnvironmentVariable("REXO_OVERLAY");
    try
    {
      Environment.SetEnvironmentVariable("REXO_OVERLAY", overlayPath);
      var config = await RepoConfigurationLoader.LoadAsync(repoPath, CancellationToken.None);

      Assert.Equal("overlay description", config.Description);
    }
    finally
    {
      Environment.SetEnvironmentVariable("REXO_OVERLAY", previous);
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncIgnoresOverlayWhenFileDoesNotExist()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-overlay-missing-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var minimalSchema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "type": "object",
              "required": ["$schema", "schemaVersion", "name", "commands", "aliases"],
              "properties": {
                "$schema": { "type": "string" },
                "schemaVersion": { "type": "string" },
                "name": { "type": "string" },
                "commands": { "type": "object" },
                "aliases": { "type": "object" }
              }
            }
            """;
    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), minimalSchema);

    var repoPath = Path.Join(dir, "repo.json");
    await File.WriteAllTextAsync(repoPath, """
            {
              "$schema": "rexo.schema.json",
              "schemaVersion": "1.0",
              "name": "base-repo",
              "commands": {},
              "aliases": {}
            }
            """);

    var previous = Environment.GetEnvironmentVariable("REXO_OVERLAY");
    try
    {
      Environment.SetEnvironmentVariable("REXO_OVERLAY", "/nonexistent/path/overlay.json");
      var config = await RepoConfigurationLoader.LoadAsync(repoPath, CancellationToken.None);

      Assert.Equal("base-repo", config.Name);
    }
    finally
    {
      Environment.SetEnvironmentVariable("REXO_OVERLAY", previous);
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncMergesCommandsDictionaryChildWins()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-cmdmerge-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var minimalSchema = """
            {
              "$schema": "https://json-schema.org/draft/2020-12/schema",
              "type": "object",
              "required": ["$schema", "schemaVersion", "name", "commands", "aliases"],
              "properties": {
                "$schema": { "type": "string" },
                "schemaVersion": { "type": "string" },
                "name": { "type": "string" },
                "commands": { "type": "object" },
                "aliases": { "type": "object" },
                "extends": { "type": "array" }
              }
            }
            """;
    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), minimalSchema);

    var basePath = Path.Join(dir, "base.json");
    await File.WriteAllTextAsync(basePath, """
            {
              "$schema": "rexo.schema.json",
              "schemaVersion": "1.0",
              "name": "base",
              "commands": {
                "shared": { "description": "from base", "steps": [] },
                "base-only": { "description": "base exclusive", "steps": [] }
              },
              "aliases": {}
            }
            """);

    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, $$"""
            {
              "$schema": "rexo.schema.json",
              "schemaVersion": "1.0",
              "name": "child",
              "extends": ["./base.json"],
              "commands": {
                "shared": { "description": "from child", "steps": [] },
                "child-only": { "description": "child exclusive", "steps": [] }
              },
              "aliases": {}
            }
            """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);

      Assert.Equal("from child", config.Commands!["shared"].Description);
      Assert.True(config.Commands!.ContainsKey("base-only"), "base-only should be inherited");
      Assert.True(config.Commands!.ContainsKey("child-only"), "child-only should exist");
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncPreservesCommandDocumentationPrecedenceWhenAppendingLayers()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-command-doc-merge-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), """
        {
          "$schema": "https://json-schema.org/draft/2020-12/schema",
          "type": "object",
          "required": ["$schema", "schemaVersion", "name"],
          "properties": {
            "$schema": { "type": "string" },
            "schemaVersion": { "type": "string" },
            "name": { "type": "string" },
            "commands": { "type": "object" },
            "aliases": { "type": "object" },
            "extends": { "type": "array" }
          }
        }
        """);
    await File.WriteAllTextAsync(Path.Join(dir, "base.json"), """
        {
          "$schema": "rexo.schema.json",
          "schemaVersion": "1.0",
          "name": "base",
          "commands": {
            "backup": {
              "description": "Base summary",
              "documentation": "Base documentation.",
              "examples": ["rx backup --compress"],
              "options": {
                "compress": { "type": "bool", "description": "Base option description." }
              },
              "steps": [{ "run": "echo base" }]
            }
          },
          "aliases": {}
        }
        """);
    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, """
        {
          "$schema": "rexo.schema.json",
          "schemaVersion": "1.0",
          "name": "child",
          "extends": ["./base.json"],
          "commands": {
            "backup": {
              "merge": "append",
              "description": "Child summary",
              "documentation": "Child documentation.",
              "examples": ["rx backup"],
              "options": {
                "compress": { "type": "bool", "description": "Child option description." }
              },
              "steps": [{ "run": "echo child" }]
            }
          },
          "aliases": {}
        }
        """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);
      var command = config.Commands!["backup"];

      Assert.Equal("Base summary", command.Description);
      Assert.Equal("Base documentation.", command.Documentation);
      Assert.Equal(["rx backup --compress"], command.Examples!);
      Assert.Equal("Child option description.", command.Options["compress"].Description);
      Assert.Equal(2, command.Steps.Count);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncEmbeddedExtendsMergesStandardCommands()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-embedded-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var configPath = Path.Join(dir, "rexo.json");
    await File.WriteAllTextAsync(configPath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "extended-sample",
        "extends": ["embedded:standard"],
        "artifacts": [
          { "type": "docker", "name": "api", "settings": { "image": "ghcr.io/acme/api" } }
        ]
      }
      """);

    // Provide a local schema that does not require commands (relaxed)
    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), """
      {
        "$schema": "https://json-schema.org/draft/2020-12/schema",
        "type": "object",
        "required": ["$schema", "schemaVersion", "name"]
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);

      Assert.Equal("extended-sample", config.Name);
      // Commands from embedded:standard should be inherited
      Assert.NotNull(config.Commands);
      Assert.True(config.Commands!.ContainsKey("plan"), "Should inherit 'plan' from embedded:standard");
      Assert.True(config.Commands!.ContainsKey("release"), "Should inherit 'release' from embedded:standard");
      Assert.Contains("Validates the repository configuration", config.Commands["plan"].Documentation, StringComparison.Ordinal);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

    [Fact]
    public async Task LoadAsyncGitTagPolicyAddsPostPushCommand()
    {
        var dir = Path.Join(Path.GetTempPath(), $"rexo-git-tag-post-push-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var configPath = Path.Join(dir, "rexo.json");
        await File.WriteAllTextAsync(configPath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "extended-sample",
        "extends": ["embedded:git-tag"]
      }
      """);

        await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), """
      {
        "$schema": "https://json-schema.org/draft/2020-12/schema",
        "type": "object",
        "required": ["$schema", "schemaVersion", "name"]
      }
      """);

        try
        {
            var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);
            var postPush = config.Commands!["post-push"];
            var before = postPush.Before ?? [];
            var stepIds = postPush.Steps.Select(step => step.Id).ToArray();

            Assert.Contains("remote", postPush.Options.Keys);
            Assert.Contains("force", postPush.Options.Keys);
            Assert.Single(before);
            Assert.Equal("resolve-version", before[0].Id);
            Assert.Equal(1, stepIds.Count(id => string.Equals(id, "tag-exists", StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(1, stepIds.Count(id => string.Equals(id, "delete-existing-tag", StringComparison.OrdinalIgnoreCase)));
            Assert.Equal(1, stepIds.Count(id => string.Equals(id, "create-tag", StringComparison.OrdinalIgnoreCase)));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task LoadAsyncEmbeddedStandardThenDotnetComposesBuildViaStandardContinuation()
    {
        // standard.build includes a same-name continuation step, so dotnet.build is
        // inlined between version resolution and artifact tagging.
        var dir = Path.Join(Path.GetTempPath(), $"rexo-embedded-standard-dotnet-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var configPath = Path.Join(dir, "rexo.json");
        await File.WriteAllTextAsync(configPath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "extended-sample",
        "extends": ["embedded:standard", "embedded:dotnet"]
      }
      """);

    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), """
      {
        "$schema": "https://json-schema.org/draft/2020-12/schema",
        "type": "object",
        "required": ["$schema", "schemaVersion", "name"]
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);
      var build = config.Commands!["build"];

            Assert.Equal(7, build.Steps.Count);
            Assert.Equal("validate", build.Steps[0].Id);
            Assert.Equal("version", build.Steps[1].Id);
            Assert.Equal("dotnet-build", build.Steps[2].Id);
            Assert.Equal("pre-build", build.Steps[3].Id);
            Assert.Equal("build-artifacts", build.Steps[4].Id);
            Assert.Equal("tag-artifacts", build.Steps[5].Id);
            Assert.Equal("post-build", build.Steps[6].Id);
        }
        finally
        {
            Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncEmbeddedStandardThenDotnetIncludesDotnetTestViaStandardContinuation()
  {
    // standard.test has a same-name continuation step, so dotnet.test steps ARE inlined.
    var dir = Path.Join(Path.GetTempPath(), $"rexo-embedded-standard-dotnet-test-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var configPath = Path.Join(dir, "rexo.json");
    await File.WriteAllTextAsync(configPath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "extended-sample",
        "extends": ["embedded:standard", "embedded:dotnet"]
      }
      """);

    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), """
      {
        "$schema": "https://json-schema.org/draft/2020-12/schema",
        "type": "object",
        "required": ["$schema", "schemaVersion", "name"]
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);
      var test = config.Commands!["test"];

      // dotnet-test must be present — standard.test has a same-name continuation step
      Assert.True(
          test.Steps.Exists(s => string.Equals(s.Id, "dotnet-test", StringComparison.OrdinalIgnoreCase)),
          "dotnet-test should be included: standard.test has a same-name continuation step");
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncEmbeddedStandardThenDotnetReleaseCallsBuildNotDotnetBuild()
  {
        // When release -> build (cross-command call), it should execute the resolved build command,
        // including the dotnet overlay inserted into the standard continuation point.
        var dir = Path.Join(Path.GetTempPath(), $"rexo-embedded-standard-dotnet-release-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        var configPath = Path.Join(dir, "rexo.json");
        await File.WriteAllTextAsync(configPath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "release-test",
        "extends": ["embedded:standard", "embedded:dotnet"]
      }
      """);

    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), """
      {
        "$schema": "https://json-schema.org/draft/2020-12/schema",
        "type": "object",
        "required": ["$schema", "schemaVersion", "name"]
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);
      var build = config.Commands!["build"];
      var release = config.Commands!["release"];

            Assert.True(
              build.Steps.Exists(s => string.Equals(s.Id, "dotnet-build", StringComparison.OrdinalIgnoreCase)),
              "build should include dotnet-build when standard exposes a continuation step");

            // verify release exists with build step
            Assert.True(
          release.Steps.Exists(s => string.Equals(s.Id, "build", StringComparison.OrdinalIgnoreCase) && s.Command == "build"),
          "release should have a build command step");

      // verify build step is a command call (not expanded in-place)
      var buildStep = release.Steps.FirstOrDefault(s => string.Equals(s.Id, "build", StringComparison.OrdinalIgnoreCase));
      Assert.NotNull(buildStep);
      Assert.Equal("build", buildStep.Command);
      Assert.Null(buildStep.Run); // should be command call, not run
      Assert.Null(buildStep.Uses); // should be command call, not builtin
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncArtifactOnlyConfigDoesNotApplyStandardTemplateImplicitly()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-implicit-standard-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var configPath = Path.Join(dir, "rexo.json");
    await File.WriteAllTextAsync(configPath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "artifact-only",
        "artifacts": [
          { "type": "docker", "name": "api", "settings": { "image": "ghcr.io/acme/api" } }
        ]
      }
      """);

    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), """
      {
        "$schema": "https://json-schema.org/draft/2020-12/schema",
        "type": "object",
        "required": ["$schema", "schemaVersion", "name"],
        "properties": {
          "$schema": { "type": "string" },
          "schemaVersion": { "type": "string" },
          "name": { "type": "string" },
          "artifacts": { "type": "array" }
        }
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);

      Assert.True(config.Commands is null || config.Commands.Count == 0);
      Assert.True(config.Aliases is null || config.Aliases.Count == 0);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncParsesBooleanOptionDefault()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-bool-default-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var configPath = Path.Join(dir, "rexo.json");
    await File.WriteAllTextAsync(configPath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "sample",
        "commands": {
          "push": {
            "description": "Push",
            "options": {
              "confirm": {
                "type": "bool",
                "default": false
              }
            },
            "steps": [
              { "uses": "builtin:push-artifacts" }
            ]
          }
        },
        "aliases": {}
      }
      """);

    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), """
      {
        "$schema": "https://json-schema.org/draft/2020-12/schema",
        "type": "object",
        "required": ["$schema", "schemaVersion", "name", "commands", "aliases"],
        "properties": {
          "$schema": { "type": "string" },
          "schemaVersion": { "type": "string" },
          "name": { "type": "string" },
          "commands": { "type": "object" },
          "aliases": { "type": "object" }
        }
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);
      var confirm = config.Commands!["push"].Options["confirm"].Default;
      Assert.True(confirm.HasValue);
      Assert.Equal(System.Text.Json.JsonValueKind.False, confirm.Value.ValueKind);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncParsesCommandMergeAndWhenExists()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-merge-whenexists-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var configPath = Path.Join(dir, "rexo.json");
    await File.WriteAllTextAsync(configPath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "sample",
        "commands": {
          "build": {
            "description": "Build",
            "merge": "append",
            "steps": [
              { "id": "continue", "command": "build", "whenExists": true }
            ]
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);
      var build = config.Commands!["build"];

      Assert.Equal("append", build.Merge);
      Assert.Single(build.Steps);
      Assert.True(build.Steps[0].WhenExists);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncParsesCommandHooksAndMaxDepth()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-hooks-depth-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var configPath = Path.Join(dir, "rexo.json");
    await File.WriteAllTextAsync(configPath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "sample",
        "runtime": {
          "commands": {
            "maxDepth": 7
          }
        },
        "commands": {
          "release": {
            "hidden": true,
            "maxDepth": 3,
            "before": "gh",
            "after": [
              { "id": "post-release", "command": "notify" }
            ],
            "steps": [
              { "id": "main", "uses": "builtin:resolve-version" }
            ]
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);
      var release = config.Commands!["release"];

      Assert.Equal(7, config.Runtime?.Commands?.MaxDepth);
      Assert.True(release.Hidden);
      Assert.Equal(3, release.MaxDepth);

      var before = Assert.Single(release.Before ?? []);
      Assert.Equal("gh", before.Command);

      var after = Assert.Single(release.After ?? []);
      Assert.Equal("post-release", after.Id);
      Assert.Equal("notify", after.Command);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

    [Fact]
    public async Task LoadAsyncAppliesRuntimeCommandDefaultMergeModeAppend()
    {
        var dir = Path.Join(Path.GetTempPath(), $"rexo-default-merge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);

        await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), """
      {
        "$schema": "https://json-schema.org/draft/2020-12/schema",
        "type": "object",
        "required": ["$schema", "schemaVersion", "name"]
      }
      """);

        await File.WriteAllTextAsync(Path.Join(dir, "base.json"), """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "base",
        "commands": {
          "build": {
            "steps": [
              { "id": "base-build", "run": "echo base" }
            ]
          }
        }
      }
      """);

        var childPath = Path.Join(dir, "repo.json");
        await File.WriteAllTextAsync(childPath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "child",
        "extends": ["base.json"],
        "runtime": {
          "commands": {
            "defaultMergeMode": "append"
          }
        },
        "commands": {
          "build": {
            "steps": [
              { "id": "child-build", "run": "echo child" }
            ]
          }
        }
      }
      """);

        try
        {
            var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);

            Assert.Equal("append", config.Runtime?.Commands?.DefaultMergeMode);
            Assert.True(config.Commands!.ContainsKey("build"));

            var build = config.Commands["build"];
            Assert.Equal(2, build.Steps.Count);
            Assert.Equal("base-build", build.Steps[0].Id);
            Assert.Equal("child-build", build.Steps[1].Id);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task LoadAsyncParsesRunStepContainer()
    {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-step-container-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var configPath = Path.Join(dir, "rexo.json");
    await File.WriteAllTextAsync(configPath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "sample",
        "commands": {
          "build": {
            "steps": [
              {
                "id": "container-step",
                "run": "dotnet --info",
                "container": {
                  "image": "mcr.microsoft.com/dotnet/sdk:10.0",
                  "workingDirectory": "/work",
                  "entrypoint": "dotnet",
                  "dockerfile": "Dockerfile",
                  "context": ".",
                  "build": {
                    "target": "publish",
                    "args": {
                      "APP_VERSION": "1.2.3"
                    }
                  },
                  "env": {
                    "DOTNET_CLI_TELEMETRY_OPTOUT": "1"
                  }
                }
              }
            ]
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);
      var step = Assert.Single(config.Commands!["build"].Steps);

      Assert.NotNull(step.Container);
      Assert.Equal("mcr.microsoft.com/dotnet/sdk:10.0", step.Container?.Image);
      Assert.Equal("/work", step.Container?.WorkingDirectory);
      Assert.Equal("dotnet", step.Container?.Entrypoint);
      Assert.Equal("Dockerfile", step.Container?.Dockerfile);
      Assert.Equal(".", step.Container?.Context);
      Assert.Equal("publish", step.Container?.Build?.Target);
      Assert.Equal("1.2.3", step.Container?.Build?.Args?["APP_VERSION"]);
      Assert.Equal("1", step.Container?.Env?["DOTNET_CLI_TELEMETRY_OPTOUT"]);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncParsesEchoPoliciesAndDockerfileSourceForms()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-echo-dockerfile-json-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    try
    {
      var configPath = Path.Join(dir, "rexo.json");
      await File.WriteAllTextAsync(configPath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "sample",
        "runtime": { "commands": { "echo": "summary" } },
        "outputs": { "manifests": { "emit": false } },
        "commands": {
          "path": {
            "echo": "full",
            "steps": [{ "id": "path", "echo": "none", "run": "echo path", "container": { "image": "test", "dockerfile": "Dockerfile" } }]
          },
          "multiline": {
            "steps": [{ "run": "echo multiline", "container": { "image": "test", "dockerfile": "FROM scratch\nRUN echo ok\n" } }]
          },
          "explicitPath": {
            "steps": [{ "run": "echo path", "container": { "image": "test", "dockerfile": { "path": "Dockerfile" } } }]
          },
          "explicitContent": {
            "steps": [{ "run": "echo content", "container": { "image": "test", "dockerfile": { "content": "FROM scratch" } } }]
          }
        }
      }
      """);

      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);

      Assert.Equal("summary", config.Runtime?.Commands?.Echo);
      Assert.Equal("full", config.Commands?["path"].Echo);
      Assert.Equal("none", config.Commands?["path"].Steps[0].Echo);
      Assert.False(config.Outputs?.Manifests?.Emit);
      Assert.Equal("Dockerfile", config.Commands?["path"].Steps[0].Container?.Dockerfile);
      Assert.Equal("FROM scratch\nRUN echo ok\n", config.Commands?["multiline"].Steps[0].Container?.InlineDockerfile);
      Assert.Equal("Dockerfile", config.Commands?["explicitPath"].Steps[0].Container?.Dockerfile);
      Assert.Equal("FROM scratch", config.Commands?["explicitContent"].Steps[0].Container?.InlineDockerfile);
    }
    finally
    {
      Directory.Delete(dir, recursive: true);
    }
  }

  [Fact]
  public async Task LoadAsyncParsesYamlBlockDockerfileAsInlineContent()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-inline-dockerfile-yaml-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    try
    {
      var configPath = Path.Join(dir, "rexo.yaml");
      await File.WriteAllTextAsync(configPath, """
      $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
      schemaVersion: "1.0"
      name: sample
      commands:
        build:
          steps:
            - id: run-container
              run: echo hello
              container:
                image: test
                dockerfile: |
                  FROM alpine:3.21
                  RUN echo hello
      """);

      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);

      Assert.Equal("FROM alpine:3.21\nRUN echo hello", config.Commands?["build"].Steps[0].Container?.InlineDockerfile);
    }
    finally
    {
      Directory.Delete(dir, recursive: true);
    }
  }

  [Fact]
  public void ContainerDockerfilePathWithNewlineRoundTripsAsPath()
  {
    const string dockerfilePath = "Dockerfile\n.production";
    var container = new RepoStepContainerConfig(Image: "test", Dockerfile: dockerfilePath);

    var json = JsonSerializer.Serialize(container);
    var reloaded = JsonSerializer.Deserialize<RepoStepContainerConfig>(json);

    Assert.Contains("\"path\"", json, StringComparison.Ordinal);
    Assert.Equal(dockerfilePath, reloaded?.Dockerfile);
    Assert.Null(reloaded?.InlineDockerfile);
  }

  [Fact]
  public async Task LoadAsyncMergesRuntimeEchoAcrossExtendsLayers()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-runtime-echo-merge-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    try
    {
      await File.WriteAllTextAsync(Path.Join(dir, "base.json"), """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "sample",
        "runtime": {
          "commands": {
            "maxDepth": 7,
            "defaultMergeMode": "append",
            "echo": "full"
          }
        },
        "commands": {}
      }
      """);
      var childPath = Path.Join(dir, "rexo.json");
      await File.WriteAllTextAsync(childPath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "sample",
        "extends": ["./base.json"],
        "runtime": { "commands": { "echo": "none" } },
        "commands": {}
      }
      """);

      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);

      Assert.Equal(7, config.Runtime?.Commands?.MaxDepth);
      Assert.Equal("append", config.Runtime?.Commands?.DefaultMergeMode);
      Assert.Equal("none", config.Runtime?.Commands?.Echo);
    }
    finally
    {
      Directory.Delete(dir, recursive: true);
    }
  }

  [Fact]
  public async Task LoadAsyncRejectsInvalidEchoAndDockerfileSourceObjects()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-invalid-output-controls-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    try
    {
      var invalidDocuments = new[]
      {
        """
        {
          "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
          "schemaVersion": "1.0",
          "name": "sample",
          "runtime": { "commands": { "echo": "verbose" } },
          "commands": {}
        }
        """,
        """
        {
          "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
          "schemaVersion": "1.0",
          "name": "sample",
          "commands": {
            "build": {
              "steps": [{
                "run": "echo hello",
                "container": { "image": "sample", "dockerfile": { "path": "Dockerfile", "content": "FROM scratch" } }
              }]
            }
          }
        }
        """,
        """
        {
          "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
          "schemaVersion": "1.0",
          "name": "sample",
          "commands": {
            "build": {
              "steps": [{
                "run": "echo hello",
                "container": { "image": "sample", "dockerfile": {} }
              }]
            }
          }
        }
        """,
      };
      var configPath = Path.Join(dir, "rexo.json");
      foreach (var invalidDocument in invalidDocuments)
      {
        await File.WriteAllTextAsync(configPath, invalidDocument);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
          RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None));
      }
    }
    finally
    {
      Directory.Delete(dir, recursive: true);
    }
  }

  [Fact]
  public async Task LoadAsyncRejectsContainerOnUsesStep()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-step-container-invalid-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var configPath = Path.Join(dir, "rexo.json");
    await File.WriteAllTextAsync(configPath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "sample",
        "commands": {
          "release": {
            "steps": [
              {
                "id": "invalid-container-uses",
                "uses": "builtin:resolve-version",
                "container": {
                  "image": "mcr.microsoft.com/dotnet/sdk:10.0"
                }
              }
            ]
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
          RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None));

      Assert.Contains("does not match", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task LoadAsyncRejectsInvalidCommandMergeValue()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-invalid-merge-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var configPath = Path.Join(dir, "rexo.json");
    await File.WriteAllTextAsync(configPath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "sample",
        "commands": {
          "build": {
            "merge": "invalid-mode",
            "steps": [
              { "run": "echo hi" }
            ]
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
          RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None));

      Assert.Contains("Validation errors", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public void EmbeddedDotnetTemplateCommandsHaveNoMergeAnnotation()
  {
    using var document = JsonDocument.Parse(EmbeddedPolicyTemplates.ReadTemplate("dotnet"));
    var commands = document.RootElement.GetProperty("commands");

    // Dotnet policy uses automatic layer-composition (no explicit merge annotations required).
    foreach (var name in new[] { "restore", "build", "test", "analyze", "format" })
    {
      Assert.True(commands.TryGetProperty(name, out var cmd), $"Should have '{name}'");
      Assert.False(cmd.TryGetProperty("merge", out _), $"'{name}' should have no merge annotation — composition is automatic");
    }
  }

  [Fact]
    public void EmbeddedTemplateNamesIncludesCurrentEmbeddedTemplates()
    {
        var names = EmbeddedPolicyTemplates.TemplateNames;

        Assert.Contains("standard", names);
        Assert.Contains("dotnet", names);
        Assert.Contains("git-tag", names);
        Assert.Contains("node", names);
        Assert.Contains("none", names);
        Assert.DoesNotContain("github-status", names);
        Assert.DoesNotContain("github-sarif", names);
        Assert.DoesNotContain("gitlab-status", names);
        Assert.Contains("github-release", names);
        Assert.DoesNotContain("dotnet-library", names);
        Assert.DoesNotContain("dotnet-api", names);
    }

    [Fact]
    public void EmbeddedGitTagTemplateProvidesPostPushCommand()
    {
        using var document = JsonDocument.Parse(EmbeddedPolicyTemplates.ReadTemplate("git-tag"));
        var root = document.RootElement;
        var commands = root.GetProperty("commands");

        Assert.True(commands.TryGetProperty("post-push", out var command));
        Assert.Equal("append", command.GetProperty("merge").GetString());

        var before = command.GetProperty("before");
        Assert.Equal(1, before.GetArrayLength());
        Assert.Equal("resolve-version", before[0].GetProperty("id").GetString());

        var steps = command.GetProperty("steps");
        Assert.Equal(3, steps.GetArrayLength());
        Assert.Equal("tag-exists", steps[0].GetProperty("id").GetString());
        Assert.Equal("delete-existing-tag", steps[1].GetProperty("id").GetString());
        Assert.Equal("create-tag", steps[2].GetProperty("id").GetString());
        Assert.Contains("git tag", steps[2].GetProperty("run").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedGitTagPostPushTemplatesUseAppendMerge()
    {
        string[] templates = ["git-tag"];

        foreach (var templateName in templates)
        {
            using var document = JsonDocument.Parse(EmbeddedPolicyTemplates.ReadTemplate(templateName));
            var command = document.RootElement.GetProperty("commands").GetProperty("post-push");

            Assert.Equal("append", command.GetProperty("merge").GetString());
        }
    }

    [Fact]
    public void EmbeddedNodeTemplateHasExpectedCommands()
    {
    using var document = JsonDocument.Parse(EmbeddedPolicyTemplates.ReadTemplate("node"));
    var root = document.RootElement;
    var commands = root.GetProperty("commands");

    Assert.True(root.GetProperty("outputs").GetProperty("precreateDirectories").GetBoolean());
    Assert.True(commands.TryGetProperty("restore", out _), "Should have 'restore'");
    Assert.True(commands.TryGetProperty("build", out _), "Should have 'build'");
    Assert.True(commands.TryGetProperty("test", out _), "Should have 'test'");
    Assert.True(commands.TryGetProperty("analyze", out _), "Should have 'analyze'");
    Assert.True(commands.TryGetProperty("security", out _), "Should have 'security'");
    Assert.False(commands.TryGetProperty("release", out _), "Should not have 'release' — lifecycle is provided by standard");

    Assert.False(root.TryGetProperty("aliases", out _), "Should have no aliases — node contributes commands, not shortcuts");
  }

  [Theory]
  [InlineData("", true)]
  [InlineData("outputs: { precreateDirectories: false }", false)]
  [InlineData("outputs: { precreateDirectories: true }", true)]
  public async Task NodePolicyPrecreationDefaultCanBeOverriddenByRepository(string outputs, bool expected)
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-node-output-defaults-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    try
    {
      var configPath = Path.Join(dir, "rexo.yaml");
      await File.WriteAllTextAsync(configPath, $$"""
        $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
        schemaVersion: "1.0"
        name: sample
        extends: [embedded:node]
        {{outputs}}
        """);
      var config = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);

      Assert.Equal(expected, config.Outputs?.PrecreateDirectories);
      Assert.Null(config.Outputs?.Manifests?.Emit);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public void EmbeddedNodeTemplateCommandsHaveNoMergeAnnotation()
  {
    using var document = JsonDocument.Parse(EmbeddedPolicyTemplates.ReadTemplate("node"));
    var commands = document.RootElement.GetProperty("commands");

    foreach (var name in new[] { "restore", "build", "test", "analyze", "security" })
    {
      Assert.True(commands.TryGetProperty(name, out var cmd), $"Should have '{name}'");
      Assert.False(cmd.TryGetProperty("merge", out _), $"'{name}' should have no merge annotation — composition is automatic");
    }
  }

  [Fact]
  public void EmbeddedDotnetTemplateHasExpectedCommands()
  {
    using var document = JsonDocument.Parse(EmbeddedPolicyTemplates.ReadTemplate("dotnet"));
    var root = document.RootElement;
    var commands = root.GetProperty("commands");

    Assert.True(commands.TryGetProperty("restore", out _), "Should have 'restore'");
    Assert.True(commands.TryGetProperty("build", out _), "Should have 'build'");
    Assert.True(commands.TryGetProperty("test", out _), "Should have 'test'");
    Assert.True(commands.TryGetProperty("analyze", out _), "Should have 'analyze'");
    Assert.True(commands.TryGetProperty("format", out _), "Should have 'format' — auto-formats source files");
    Assert.False(commands.TryGetProperty("pack", out _), "Should not have 'pack' — artifact lifecycle belongs to standard");
    Assert.False(commands.TryGetProperty("stage", out _), "Should not have 'stage' — artifact lifecycle belongs to standard");
    Assert.False(commands.TryGetProperty("ci", out _), "Should not have 'ci' — lifecycle is provided by standard");
    Assert.False(commands.TryGetProperty("release", out _), "Should not have 'release' — lifecycle is provided by standard");

    Assert.False(root.TryGetProperty("aliases", out _), "Should have no aliases — dotnet contributes commands, not shortcuts");
  }

    [Fact]
    public void EmbeddedDotnetTemplateTestCommandSupportsOptionalVarsContract()
    {
        using var document = JsonDocument.Parse(EmbeddedPolicyTemplates.ReadTemplate("dotnet"));
        var commands = document.RootElement.GetProperty("commands");
        var testCommand = commands.GetProperty("test");
        var steps = testCommand.GetProperty("steps");

        Assert.Equal(2, steps.GetArrayLength());

        var noCoverageStep = steps[0];
        Assert.Equal("dotnet-test-no-coverage", noCoverageStep.GetProperty("id").GetString());
        Assert.Equal("{{!(vars.dotnet.test.coverage.enabled && vars.dotnet.test.coverage.mode != 'none')}}", noCoverageStep.GetProperty("when").GetString());
        Assert.Contains("vars.dotnet.test.runsettings", noCoverageStep.GetProperty("run").GetString(), StringComparison.Ordinal);
        Assert.Contains("vars.dotnet.test.extraArgs", noCoverageStep.GetProperty("run").GetString(), StringComparison.Ordinal);

        var coverageStep = steps[1];
        Assert.Equal("dotnet-test", coverageStep.GetProperty("id").GetString());
        Assert.Equal("{{vars.dotnet.test.coverage.enabled && vars.dotnet.test.coverage.mode != 'none'}}", coverageStep.GetProperty("when").GetString());
        Assert.Contains("--collect \"XPlat Code Coverage\"", coverageStep.GetProperty("run").GetString(), StringComparison.Ordinal);
        Assert.Contains("vars.dotnet.test.runsettings", coverageStep.GetProperty("run").GetString(), StringComparison.Ordinal);
        Assert.Contains("vars.dotnet.test.extraArgs", coverageStep.GetProperty("run").GetString(), StringComparison.Ordinal);

        var buildRun = commands.GetProperty("build").GetProperty("steps")[0].GetProperty("run").GetString();
        Assert.Contains("vars.dotnet.build.extraArgs", buildRun, StringComparison.Ordinal);

        var restoreRun = commands.GetProperty("restore").GetProperty("steps")[0].GetProperty("run").GetString();
        Assert.Contains("vars.dotnet.restore.extraArgs", restoreRun, StringComparison.Ordinal);

        var formatRun = commands.GetProperty("format").GetProperty("steps")[0].GetProperty("run").GetString();
        Assert.Contains("vars.dotnet.format.extraArgs", formatRun, StringComparison.Ordinal);
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Layered command composition via extends: append / prepend / wrap
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
  public async Task ExtendsWithAppendMergeAppendsStepsAfterBase()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-append-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), MinimalSchema);

    var basePath = Path.Join(dir, "base.json");
    await File.WriteAllTextAsync(basePath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "base",
        "commands": {
          "build": {
            "documentation": "base documentation",
            "examples": ["rx build base"],
            "steps": [ { "id": "base-step", "run": "echo base" } ]
          }
        },
        "aliases": {}
      }
      """);

    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "child",
        "extends": ["./base.json"],
        "commands": {
          "build": {
            "merge": "append",
            "documentation": "child documentation",
            "examples": ["rx build child"],
            "steps": [ { "id": "child-step", "run": "echo child" } ]
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);
      var steps = config.Commands!["build"].Steps;

      Assert.Equal(2, steps.Count);
      Assert.Equal("base-step", steps[0].Id);
      Assert.Equal("child-step", steps[1].Id);
      Assert.Equal("base documentation", config.Commands["build"].Documentation);
      Assert.Equal(["rx build base"], config.Commands["build"].Examples!);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task ExtendsWithPrependMergeInsertsStepsBeforeBase()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-prepend-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), MinimalSchema);

    var basePath = Path.Join(dir, "base.json");
    await File.WriteAllTextAsync(basePath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "base",
        "commands": {
          "build": {
            "documentation": "base documentation",
            "examples": ["rx build base"],
            "steps": [ { "id": "base-step", "run": "echo base" } ]
          }
        },
        "aliases": {}
      }
      """);

    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "child",
        "extends": ["./base.json"],
        "commands": {
          "build": {
            "merge": "prepend",
            "documentation": "",
            "examples": [],
            "steps": [ { "id": "child-step", "run": "echo child" } ]
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);
      var steps = config.Commands!["build"].Steps;

      Assert.Equal(2, steps.Count);
      Assert.Equal("child-step", steps[0].Id);
      Assert.Equal("base-step", steps[1].Id);
      Assert.Equal(string.Empty, config.Commands["build"].Documentation);
      Assert.Empty(config.Commands["build"].Examples!);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task ExtendsWithWrapMergeExpandsContinuationStepWithBaseSteps()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-wrap-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), MinimalSchema);

    var basePath = Path.Join(dir, "base.json");
    await File.WriteAllTextAsync(basePath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "base",
        "commands": {
          "build": {
            "documentation": "base documentation",
            "examples": ["rx build base"],
            "steps": [ { "id": "content-step", "run": "echo content" } ]
          }
        },
        "aliases": {}
      }
      """);

    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "child",
        "extends": ["./base.json"],
        "commands": {
          "build": {
            "merge": "wrap",
            "documentation": "wrapper documentation",
            "examples": ["rx build wrapper"],
            "steps": [
              { "id": "before", "run": "echo before" },
              { "id": "continuation", "command": "build" },
              { "id": "after", "run": "echo after" }
            ]
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);
      var steps = config.Commands!["build"].Steps;

      Assert.Equal(3, steps.Count);
      Assert.Equal("before", steps[0].Id);
      Assert.Equal("content-step", steps[1].Id);   // base step injected at continuation point
      Assert.Equal("after", steps[2].Id);
      Assert.Equal("wrapper documentation", config.Commands["build"].Documentation);
      Assert.Equal(["rx build wrapper"], config.Commands["build"].Examples!);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task ExtendsWrapWithNoContinuationStepFallsBackToAppend()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-wrap-no-marker-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), MinimalSchema);

    var basePath = Path.Join(dir, "base.json");
    await File.WriteAllTextAsync(basePath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "base",
        "commands": {
          "build": {
            "documentation": "base documentation",
            "examples": ["rx build base"],
            "steps": [ { "id": "base-step", "run": "echo base" } ]
          }
        },
        "aliases": {}
      }
      """);

    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "child",
        "extends": ["./base.json"],
        "commands": {
          "build": {
            "merge": "wrap",
            "steps": [
              { "id": "wrap-step", "run": "echo wrap" }
            ]
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);
      var steps = config.Commands!["build"].Steps;

      // Fallback: no continuation marker → treat as append (wrap-step first, then base-step appended)
      Assert.Equal(2, steps.Count);
      Assert.Equal("wrap-step", steps[0].Id);
      Assert.Equal("base-step", steps[1].Id);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task ExtendsWithLayerModeBaseWins()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-layer-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), MinimalSchema);

    var basePath = Path.Join(dir, "base.json");
    await File.WriteAllTextAsync(basePath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "base",
        "commands": {
          "build": {
            "documentation": "base documentation",
            "examples": ["rx build base"],
            "steps": [ { "id": "base-step", "run": "echo base" } ]
          }
        },
        "aliases": {}
      }
      """);

    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "child",
        "extends": ["./base.json"],
        "commands": {
          "build": {
            "merge": "layer",
            "documentation": "child documentation",
            "examples": ["rx build child"],
            "steps": [ { "id": "child-step", "run": "echo child" } ]
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);
      var steps = config.Commands!["build"].Steps;

      // layer: base wins, child steps are not included (lower layer does not auto-continue)
      Assert.Single(steps);
      Assert.Equal("base-step", steps[0].Id);
      Assert.Equal("base documentation", config.Commands["build"].Documentation);
      Assert.Equal(["rx build base"], config.Commands["build"].Examples!);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task ExtendsWithReplaceModeDefaultChildWinsAsUsual()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-replace-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);
    await File.WriteAllTextAsync(Path.Join(dir, "rexo.schema.json"), MinimalSchema);

    var basePath = Path.Join(dir, "base.json");
    await File.WriteAllTextAsync(basePath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "base",
        "commands": {
          "build": {
            "documentation": "base documentation",
            "examples": ["rx build base"],
            "steps": [ { "id": "base-step", "run": "echo base" } ]
          }
        },
        "aliases": {}
      }
      """);

    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, """
      {
        "$schema": "rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "child",
        "extends": ["./base.json"],
        "commands": {
          "build": {
            "documentation": "child documentation",
            "examples": ["rx build child"],
            "steps": [ { "id": "child-step", "run": "echo child" } ]
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);
      var steps = config.Commands!["build"].Steps;

      // No merge field → replace (default): child wins entirely
      Assert.Single(steps);
      Assert.Equal("child-step", steps[0].Id);
      Assert.Equal("child documentation", config.Commands["build"].Documentation);
      Assert.Equal(["rx build child"], config.Commands["build"].Examples!);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task ExtendsWithStepOpsCanCombineRemoveReplacePrependAppendInDeterministicOrder()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-stepops-combined-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var basePath = Path.Join(dir, "base.json");
    await File.WriteAllTextAsync(basePath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "base",
        "commands": {
          "build": {
            "documentation": "base documentation",
            "examples": ["rx build base"],
            "steps": [
              { "id": "restore", "run": "echo restore" },
              { "id": "build", "run": "echo build" },
              { "id": "test", "run": "echo test" }
            ]
          }
        },
        "aliases": {}
      }
      """);

    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "child",
        "extends": ["./base.json"],
        "commands": {
          "build": {
            "documentation": "",
            "examples": [],
            "steps": [],
            "stepOps": {
              "remove": ["test"],
              "replace": [
                {
                  "id": "build",
                  "step": { "run": "echo build --no-restore" }
                }
              ],
              "prepend": [
                { "id": "setup", "run": "echo setup" }
              ],
              "append": [
                { "id": "notify", "run": "echo notify" }
              ]
            }
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);
      var steps = config.Commands!["build"].Steps;

      Assert.Equal(4, steps.Count);
      Assert.Equal("setup", steps[0].Id);
      Assert.Equal("restore", steps[1].Id);
      Assert.Equal("build", steps[2].Id);
      Assert.Equal("echo build --no-restore", steps[2].Run);
      Assert.Equal("notify", steps[3].Id);
      Assert.Equal(string.Empty, config.Commands["build"].Documentation);
      Assert.Empty(config.Commands["build"].Examples!);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task ExtendsWithStepOpsAndNoMatchDoesNotFail()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-stepops-no-match-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var basePath = Path.Join(dir, "base.json");
    await File.WriteAllTextAsync(basePath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "base",
        "commands": {
          "build": {
            "steps": [
              { "id": "restore", "run": "echo restore" }
            ]
          }
        },
        "aliases": {}
      }
      """);

    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "child",
        "extends": ["./base.json"],
        "commands": {
          "build": {
            "steps": [],
            "stepOps": {
              "remove": ["missing"],
              "replace": [
                { "id": "missing", "step": { "id": "x", "run": "echo x" } }
              ]
            }
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);
      var steps = config.Commands!["build"].Steps;

      Assert.Single(steps);
      Assert.Equal("restore", steps[0].Id);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task ExtendsWithMergeEnvelopeStepsCanCombineOperationsInDeterministicOrder()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-merge-envelope-ops-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var basePath = Path.Join(dir, "base.json");
    await File.WriteAllTextAsync(basePath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "base",
        "commands": {
          "build": {
            "steps": [
              { "id": "restore", "run": "echo restore" },
              { "id": "build", "run": "echo build" },
              { "id": "test", "run": "echo test" }
            ]
          }
        },
        "aliases": {}
      }
      """);

    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "child",
        "extends": ["./base.json"],
        "commands": {
          "build": {
            "steps": [],
            "merge": {
              "mode": "append",
              "steps": {
                "remove": ["test"],
                "replace": [
                  {
                    "id": "build",
                    "step": { "run": "echo build --no-restore" }
                  }
                ],
                "prepend": [
                  { "id": "setup", "run": "echo setup" }
                ],
                "append": [
                  { "id": "notify", "run": "echo notify" }
                ]
              }
            }
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);
      var steps = config.Commands!["build"].Steps;

      Assert.Equal(4, steps.Count);
      Assert.Equal("setup", steps[0].Id);
      Assert.Equal("restore", steps[1].Id);
      Assert.Equal("build", steps[2].Id);
      Assert.Equal("echo build --no-restore", steps[2].Run);
      Assert.Equal("notify", steps[3].Id);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  [Fact]
  public async Task MergeEnvelopeStepsTakePrecedenceOverLegacyStepOps()
  {
    var dir = Path.Join(Path.GetTempPath(), $"rexo-merge-envelope-precedence-{Guid.NewGuid():N}");
    Directory.CreateDirectory(dir);

    var basePath = Path.Join(dir, "base.json");
    await File.WriteAllTextAsync(basePath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "base",
        "commands": {
          "build": {
            "steps": [
              { "id": "restore", "run": "echo restore" }
            ]
          }
        },
        "aliases": {}
      }
      """);

    var childPath = Path.Join(dir, "child.json");
    await File.WriteAllTextAsync(childPath, """
      {
        "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
        "schemaVersion": "1.0",
        "name": "child",
        "extends": ["./base.json"],
        "commands": {
          "build": {
            "steps": [],
            "merge": {
              "steps": {
                "append": [
                  { "id": "notify", "run": "echo notify" }
                ]
              }
            },
            "stepOps": {
              "remove": ["restore"]
            }
          }
        },
        "aliases": {}
      }
      """);

    try
    {
      var config = await RepoConfigurationLoader.LoadAsync(childPath, CancellationToken.None);
      var steps = config.Commands!["build"].Steps;

      Assert.Equal(2, steps.Count);
      Assert.Equal("restore", steps[0].Id);
      Assert.Equal("notify", steps[1].Id);
    }
    finally
    {
      Directory.Delete(dir, true);
    }
  }

  private const string MinimalSchema = """
    {
      "$schema": "https://json-schema.org/draft/2020-12/schema",
      "type": "object",
      "required": ["$schema", "schemaVersion", "name"],
      "properties": {
        "$schema": { "type": "string" },
        "schemaVersion": { "type": "string" },
        "name": { "type": "string" },
        "commands": { "type": "object" },
        "aliases": { "type": "object" },
        "extends": { "type": "array" }
      }
    }
    """;
}
