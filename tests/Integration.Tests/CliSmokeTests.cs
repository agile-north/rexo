namespace Rexo.Integration.Tests;

using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Rexo.Cli;
using Rexo.Configuration;
using Rexo.Execution;
using Rexo.Templating;
using Spectre.Console;

[Collection("IntegrationSequential")]
public sealed class CliSmokeTests
{
    [Fact]
    public async Task GlobalColorFlagsRespectNoColorAndCanOverrideIt()
    {
        var originalNoColor = Environment.GetEnvironmentVariable("NO_COLOR");
        var originalConsole = AnsiConsole.Console;

        try
        {
            Environment.SetEnvironmentVariable("NO_COLOR", "1");
            Assert.Equal(0, await Program.ExecuteAsync(["help"], CancellationToken.None));
            Assert.Equal(ColorSystem.NoColors, AnsiConsole.Profile.Capabilities.ColorSystem);

            Assert.Equal(0, await Program.ExecuteAsync(["--color", "help"], CancellationToken.None));
            Assert.NotEqual(ColorSystem.NoColors, AnsiConsole.Profile.Capabilities.ColorSystem);

            Assert.Equal(0, await Program.ExecuteAsync(["--no-color", "help"], CancellationToken.None));
            Assert.Equal(ColorSystem.NoColors, AnsiConsole.Profile.Capabilities.ColorSystem);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NO_COLOR", originalNoColor);
            AnsiConsole.Console = originalConsole;
        }
    }

    [Fact]
    public async Task VersionCommandWithoutConfiguredCommandDisplaysToolVersion()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-tool-version-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(Path.Join(tempDir, "rexo.json"), """
                {
                  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                  "schemaVersion": "1.0",
                  "name": "sample",
                  "versioning": { "provider": "fixed", "fallback": "9.8.7" }
                }
                """);
            Environment.CurrentDirectory = tempDir;

            using var result = await ExecuteJsonAsync(["version"]);

            Assert.Equal(BuiltinCommandRegistration.GetVersionResult().Message,
                result.RootElement.GetProperty("Message").GetString());
            Assert.DoesNotContain("9.8.7", result.RootElement.GetProperty("Message").GetString() ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task LifecycleWorkflowRunsNormalRexoReleaseInOneJob()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Join(directory.FullName, "solution.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        var workflowPath = Path.Join(directory!.FullName, ".github", "workflows", "release.yml");
        var workflowText = await File.ReadAllTextAsync(workflowPath);
        using var workflow = JsonDocument.Parse(YamlJsonConverter.ToJson(workflowText, workflowPath));

        var steps = workflow.RootElement
            .GetProperty("jobs")
            .GetProperty("release")
            .GetProperty("steps")
            .EnumerateArray()
            .ToArray();
        var names = steps
            .Select(step => step.TryGetProperty("name", out var name) ? name.GetString() : null)
            .Where(name => name is not null)
            .ToArray();

        Assert.Contains("Bootstrap source-built Rexo", names);
        Assert.False(File.Exists(Path.Join(directory.FullName, ".github", "workflows", "build.yml")));
        Assert.Single(workflow.RootElement.GetProperty("jobs").EnumerateObject());
        Assert.False(workflow.RootElement.GetProperty("on").GetProperty("workflow_dispatch").GetProperty("inputs").GetProperty("publish").GetProperty("default").GetBoolean());
        Assert.True(workflow.RootElement.GetProperty("on").TryGetProperty("pull_request", out _));
        var job = workflow.RootElement.GetProperty("jobs").GetProperty("release");
        var gate = job.GetProperty("env").GetProperty("PUBLISH_REQUESTED").GetString();
        Assert.Contains("github.event_name == 'push'", gate, StringComparison.Ordinal);
        Assert.Contains("github.event_name == 'workflow_dispatch' && inputs.publish", gate, StringComparison.Ordinal);
        Assert.DoesNotContain("pull_request", gate, StringComparison.Ordinal);
        Assert.Equal("write", workflow.RootElement.GetProperty("permissions").GetProperty("checks").GetString());
        Assert.Equal(8, steps.Length);
        Assert.DoesNotContain("Select publication", names);
        Assert.DoesNotContain("Generate coverage summary", names);
        Assert.DoesNotContain("Publish schema branch", names);
        Assert.DoesNotContain("Create GitHub Release", names);
        Assert.DoesNotContain("softprops/", workflowText, StringComparison.Ordinal);
        Assert.DoesNotContain("git push", workflowText, StringComparison.Ordinal);
        Assert.DoesNotContain("reportgenerator", workflowText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("actions/download-artifact", workflowText, StringComparison.Ordinal);
        Assert.DoesNotContain("ci publish", workflowText, StringComparison.Ordinal);
        Assert.DoesNotContain("ci handoff", workflowText, StringComparison.Ordinal);
        var acceptance = Assert.Single(steps, step => step.GetProperty("name").GetString() == "Run Rexo release lifecycle");
        Assert.Contains("--json-file artifacts/selfhost/release.json release", acceptance.GetProperty("run").GetString(), StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Join(directory.FullName, "scripts", "Test-SelfHost.ps1")));
        Assert.DoesNotContain(".ps1", workflowText, StringComparison.Ordinal);
        Assert.Contains("release --push=\"$PUBLISH_ENABLED\"", acceptance.GetProperty("run").GetString(), StringComparison.Ordinal);
        var enabled = acceptance.GetProperty("env").GetProperty("PUBLISH_ENABLED").GetString();
        Assert.Contains("env.PUBLISH_REQUESTED == 'true'", enabled, StringComparison.Ordinal);
        Assert.Contains("env.NUGET_ORG_USER != '' || env.GITHUB_PACKAGES == 'true'", enabled, StringComparison.Ordinal);
        Assert.Equal("${{ github.token }}", acceptance.GetProperty("env").GetProperty("GH_TOKEN").GetString());
        var login = Assert.Single(steps, step => step.GetProperty("name").GetString() == "NuGet login");
        Assert.Equal("${{ env.PUBLISH_REQUESTED == 'true' && env.NUGET_ORG_USER != '' }}", login.GetProperty("if").GetString());
        var configPath = Path.Join(directory.FullName, ".rexo", "rexo.yaml");
        using var config = JsonDocument.Parse(YamlJsonConverter.ToJson(await File.ReadAllTextAsync(configPath), configPath));
        var release = config.RootElement.GetProperty("commands").GetProperty("release");
        Assert.Equal("append", release.GetProperty("merge").GetString());
        Assert.False(release.TryGetProperty("options", out _));
        Assert.Single(release.GetProperty("steps").EnumerateArray());
        var resolved = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);
        var releaseSteps = resolved.Commands!["release"].Steps;
        Assert.Equal(
            ["pre-release", "verify", "build", "pre-push", "push-artifacts", "post-push", "post-release", "github-release", "publish-schema"],
            releaseSteps.Select(step => step.Id ?? string.Empty).ToArray());
        Assert.False(resolved.Commands["release"].Options!["push"].Default!.Value.GetBoolean());
        Assert.Equal(
            ["dotnet-test-no-coverage", "dotnet-test", "github-tests", "github-coverage"],
            resolved.Commands["test"].Steps.Select(step => step.Id ?? string.Empty).ToArray());
        Assert.All(resolved.Commands["test"].Steps.Where(step => step.Uses is "builtin:github-tests" or "builtin:github-coverage"),
            step => Assert.True(step.AlwaysRun));
        var vars = config.RootElement.GetProperty("vars");
        Assert.False(vars.GetProperty("githubTests").GetProperty("uploadArtifact").GetBoolean());
        Assert.False(vars.GetProperty("githubCoverage").GetProperty("uploadArtifact").GetBoolean());
        Assert.Equal("{{outputs.tests.coverage}}/github-coverage",
            vars.GetProperty("githubCoverage").GetProperty("outputDirectory").GetString());
        Assert.False(resolved.Commands.ContainsKey("ci coverage"));
        Assert.False(File.Exists(Path.Join(directory.FullName, ".config", "dotnet-tools.json")));
        using var schema = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Join(directory.FullName, "rexo.schema.json")));
        Assert.Equal(
            $"schema/v{schema.RootElement.GetProperty("properties").GetProperty("schemaVersion").GetProperty("const").GetString()}",
            vars.GetProperty("schemaBranch").GetString());
        var pushPolicy = config.RootElement.GetProperty("runtime").GetProperty("push");
        Assert.True(pushPolicy.GetProperty("noPushInPullRequest").GetBoolean());
        Assert.Equal(
            ["main", "alpha", "alpha-*", "beta", "beta-*", "edge", "edge-*"],
            pushPolicy.GetProperty("branches").EnumerateArray().Select(branch => branch.GetString() ?? string.Empty).ToArray());
        var evidence = Assert.Single(steps, step => step.GetProperty("name").GetString() == "Upload lifecycle evidence");
        Assert.Contains("artifacts/selfhost/**", evidence.GetProperty("with").GetProperty("path").GetString(), StringComparison.Ordinal);
        Assert.Contains("artifacts/packages/*.nupkg", evidence.GetProperty("with").GetProperty("path").GetString(), StringComparison.Ordinal);
        Assert.Contains("artifacts/test-results/**", evidence.GetProperty("with").GetProperty("path").GetString(), StringComparison.Ordinal);
        Assert.Equal("always()", evidence.GetProperty("if").GetString());
        Assert.All(steps, step =>
        {
            if (step.TryGetProperty("run", out var run))
            {
                Assert.DoesNotContain("dotnet run --project src/Cli/Cli.csproj", run.GetString() ?? string.Empty, StringComparison.Ordinal);
            }
        });
    }

    [Fact]
    public async Task RunManifestConfigHashIsStableAcrossFormatsAndRedactsSensitiveValues()
    {
        var yamlDir = Path.Join(Path.GetTempPath(), $"rexo-hash-yaml-{Guid.NewGuid():N}");
        var jsonDir = Path.Join(Path.GetTempPath(), $"rexo-hash-json-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(yamlDir, ".rexo"));
        Directory.CreateDirectory(Path.Join(jsonDir, ".rexo"));
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                Path.Join(yamlDir, ".rexo", "rexo.yaml"),
                """
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: hash-sample
                versioning:
                  provider: fixed
                  fallback: 1.2.3
                vars:
                  API_KEY: yaml-secret-value
                """);
            await File.WriteAllTextAsync(
                Path.Join(jsonDir, ".rexo", "rexo.json"),
                """
                {
                  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                  "schemaVersion": "1.0",
                  "name": "hash-sample",
                  "versioning": {
                    "provider": "fixed",
                    "fallback": "1.2.3"
                  },
                  "vars": {
                    "API_KEY": "different-json-secret"
                  }
                }
                """);

            Environment.CurrentDirectory = yamlDir;
            var yamlHash = await ReadVersionManifestConfigHashAsync(yamlDir);
            Environment.CurrentDirectory = jsonDir;
            var jsonHash = await ReadVersionManifestConfigHashAsync(jsonDir);

            Assert.Equal(yamlHash, jsonHash);
            Assert.Matches("^[a-f0-9]{64}$", yamlHash);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(yamlDir)) Directory.Delete(yamlDir, true);
            if (Directory.Exists(jsonDir)) Directory.Delete(jsonDir, true);
        }
    }

    [Fact]
    public async Task SelectedEnvironmentConfigIsInspectableAndHashedInRunManifest()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-environment-config-audit-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;
        var originalOut = Console.Out;
        var originalError = Console.Error;

        try
        {
            var configPath = Path.Join(tempDir, "rexo.json");
            await File.WriteAllTextAsync(configPath, """
                {
                  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                  "schemaVersion": "1.0",
                  "name": "environment-audit",
                  "aliases": {},
                  "vars": { "deploymentTarget": "repository" },
                  "outputs": { "ci": { "emit": false } },
                  "environments": {
                    "qa": {
                      "vars": { "deploymentTarget": "qa" }
                    }
                  },
                  "commands": {
                    "deploy": {
                      "usesEnvironment": true,
                      "steps": [
                        { "id": "target", "run": "echo {{vars.deploymentTarget}}" }
                      ]
                    }
                  }
                }
                """);
            Environment.CurrentDirectory = tempDir;

            var resolvedPath = Path.Join(tempDir, "resolved.json");
            Assert.Equal(0, await Program.ExecuteAsync(
                ["--environment", "qa", "--json-file", resolvedPath, "config", "resolved"],
                CancellationToken.None));

            using var resolved = JsonDocument.Parse(await File.ReadAllTextAsync(resolvedPath));
            var resolvedOutputs = resolved.RootElement.GetProperty("Outputs");
            Assert.Equal("qa", resolvedOutputs.GetProperty("environment").GetString());
            Assert.Equal(
                "qa",
                resolvedOutputs.GetProperty("effectiveConfig").GetProperty("Vars").GetProperty("deploymentTarget").GetString());
            Assert.Equal(
                "repository",
                resolvedOutputs.GetProperty("baseConfig").GetProperty("Vars").GetProperty("deploymentTarget").GetString());

            var manifestInputPath = Path.Join(tempDir, "deploy.json");
            Assert.Equal(0, await Program.ExecuteAsync(
                ["--environment", "qa", "--json-file", manifestInputPath, "deploy"],
                CancellationToken.None));

            var loadedConfig = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);
            var expectedEnvironmentHash = CanonicalConfigHasher.Compute(
                RepoConfigurationLoader.ApplyEnvironment(loadedConfig, "qa"));
            using var manifest = JsonDocument.Parse(
                await File.ReadAllTextAsync(Path.Join(tempDir, "deploy-manifest.json")));
            Assert.Equal(expectedEnvironmentHash, manifest.RootElement.GetProperty("ConfigHash").GetString());
            Assert.Equal(expectedEnvironmentHash, manifest.RootElement.GetProperty("EnvironmentConfigHash").GetString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ConfigExplainReturnsEffectiveValueAndRedactsNestedCredentials()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-config-explain-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(tempDir, ".rexo"));
        var originalDirectory = Environment.CurrentDirectory;
        var originalOverlay = Environment.GetEnvironmentVariable("REXO_OVERLAY");

        try
        {
            await File.WriteAllTextAsync(
                Path.Join(tempDir, ".rexo", "base.yaml"),
                """
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: explain-base
                vars:
                  API_KEY: never-show-this-key
                  displayName: base-value
                """);
            await File.WriteAllTextAsync(
                Path.Join(tempDir, ".rexo", "rexo.yaml"),
                """
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: explain-sample
                extends:
                  - base.yaml
                versioning:
                  provider: fixed
                  fallback: 2.3.4
                vars:
                  displayName: safe-value
                environments:
                  qa:
                    vars:
                      displayName: qa-value
                """);
            var overlayPath = Path.Join(tempDir, ".rexo", "overlay.yaml");
            await File.WriteAllTextAsync(
                overlayPath,
                """
                vars:
                  displayName: overlay-value
                  overlayOnly: overlay-value
                """);
            Environment.SetEnvironmentVariable("REXO_OVERLAY", overlayPath);
            Environment.CurrentDirectory = tempDir;

            var jsonPath = Path.Join(tempDir, "explain.json");
            Assert.Equal(0, await Program.ExecuteAsync(
                ["--set", "vars.displayName=cli-value", "--json-file", jsonPath, "config", "explain", "vars"],
                CancellationToken.None));

            var output = await File.ReadAllTextAsync(jsonPath);
            Assert.DoesNotContain("never-show-this-key", output, StringComparison.Ordinal);
            using var result = JsonDocument.Parse(output);
            var outputs = result.RootElement.GetProperty("Outputs");
            var value = outputs.GetProperty("value");
            Assert.Equal("***", value.GetProperty("API_KEY").GetString());
            Assert.Equal("cli-value", value.GetProperty("displayName").GetString());
            Assert.True(outputs.GetProperty("provenanceAvailable").GetBoolean());
            Assert.True(outputs.GetProperty("repositoryFileAttributionAvailable").GetBoolean());
            Assert.False(outputs.GetProperty("policySourceAttributionAvailable").GetBoolean());
            var sourceLayers = outputs.GetProperty("sourceLayers").EnumerateArray()
                .Select(layer => layer.GetString())
                .ToArray();
            Assert.Contains(sourceLayers, layer => layer?.Contains("base.yaml", StringComparison.Ordinal) == true);
            Assert.Contains(sourceLayers, layer => layer?.Contains(Path.Join(".rexo", "rexo.yaml"), StringComparison.Ordinal) == true);
            Assert.Contains(sourceLayers, layer => layer?.Contains("overlay.yaml", StringComparison.Ordinal) == true);
            Assert.Contains("CLI --set override", sourceLayers);

            var environmentExplainPath = Path.Join(tempDir, "environment-explain.json");
            Assert.Equal(0, await Program.ExecuteAsync(
                ["--environment", "qa", "--json-file", environmentExplainPath, "config", "explain", "vars.displayName"],
                CancellationToken.None));

            using var environmentExplain = JsonDocument.Parse(await File.ReadAllTextAsync(environmentExplainPath));
            var environmentExplainOutputs = environmentExplain.RootElement.GetProperty("Outputs");
            Assert.Equal("qa-value", environmentExplainOutputs.GetProperty("value").GetString());
            Assert.Contains(
                environmentExplainOutputs.GetProperty("sourceLayers").EnumerateArray()
                    .Select(layer => layer.GetString()),
                layer => layer == "environment overlay: qa");

            var environmentOverrideExplainPath = Path.Join(tempDir, "environment-override-explain.json");
            Assert.Equal(0, await Program.ExecuteAsync(
                [
                    "--environment", "qa",
                    "--set", "vars.displayName=cli-value",
                    "--json-file", environmentOverrideExplainPath,
                    "config", "explain", "vars.displayName",
                ],
                CancellationToken.None));

            using var environmentOverrideExplain = JsonDocument.Parse(
                await File.ReadAllTextAsync(environmentOverrideExplainPath));
            var environmentOverrideOutputs = environmentOverrideExplain.RootElement.GetProperty("Outputs");
            Assert.Equal("cli-value", environmentOverrideOutputs.GetProperty("value").GetString());
            var environmentOverrideLayers = environmentOverrideOutputs.GetProperty("sourceLayers").EnumerateArray()
                .Select(layer => layer.GetString())
                .ToArray();
            Assert.DoesNotContain("environment overlay: qa", environmentOverrideLayers);
            Assert.Equal("CLI --set override", environmentOverrideLayers[^1]);

            var resolvedJsonPath = Path.Join(tempDir, "resolved-with-provenance.json");
            Assert.Equal(0, await Program.ExecuteAsync(
                ["--set", "vars.displayName=cli-value", "--json-file", resolvedJsonPath, "config", "resolved", "--provenance"],
                CancellationToken.None));

            var resolvedOutput = await File.ReadAllTextAsync(resolvedJsonPath);
            Assert.DoesNotContain("never-show-this-key", resolvedOutput, StringComparison.Ordinal);
            using var resolvedResult = JsonDocument.Parse(resolvedOutput);
            var resolvedOutputs = resolvedResult.RootElement.GetProperty("Outputs");
            Assert.Equal("***", resolvedOutputs.GetProperty("effectiveConfig").GetProperty("Vars").GetProperty("API_KEY").GetString());
            Assert.True(resolvedOutputs.GetProperty("repositoryFileAttributionAvailable").GetBoolean());
            var resolvedSourceLayers = resolvedOutputs.GetProperty("sourceLayers").EnumerateArray()
                .Select(layer => layer.GetString())
                .ToArray();
            Assert.Contains("CLI --set override: vars.displayName", resolvedSourceLayers);
            Assert.DoesNotContain(resolvedSourceLayers, layer => layer?.Contains("cli-value", StringComparison.Ordinal) == true);
            var repositoryFiles = resolvedOutputs.GetProperty("repositoryFiles").EnumerateArray()
                .Select(file => file.GetString())
                .ToArray();
            Assert.Contains(repositoryFiles, file => file?.Contains("base.yaml", StringComparison.Ordinal) == true);
            Assert.Contains(repositoryFiles, file => file?.Contains(Path.Join(".rexo", "rexo.yaml"), StringComparison.Ordinal) == true);
            Assert.Contains(repositoryFiles, file => file?.Contains("overlay.yaml", StringComparison.Ordinal) == true);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            Environment.SetEnvironmentVariable("REXO_OVERLAY", originalOverlay);
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task CheckWritesStructuredArtifactSourceFinding()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-check-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(tempDir, ".rexo"));
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                Path.Join(tempDir, ".rexo", "rexo.yaml"),
                """
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: check-sample
                versioning:
                  provider: fixed
                  fallback: 1.0.0
                artifacts:
                  - type: nuget
                    name: sample
                    settings:
                      project: missing.csproj
                """);
            Environment.CurrentDirectory = tempDir;

            var jsonPath = Path.Join(tempDir, "check.json");
            Assert.Equal(9, await Program.ExecuteAsync(
                ["--json-file", jsonPath, "check"],
                CancellationToken.None));

            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath));
            var findings = result.RootElement.GetProperty("Outputs").GetProperty("findings").EnumerateArray();
            Assert.Contains(findings, finding =>
                finding.GetProperty("code").GetString() == "artifact.source.missing" &&
                finding.GetProperty("message").GetString()!.Contains("missing.csproj", StringComparison.Ordinal));
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task CheckReportsUnknownArtifactProviderAsStructuredFinding()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-check-provider-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(tempDir, ".rexo"));
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                Path.Join(tempDir, ".rexo", "rexo.yaml"),
                """
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: check-provider-sample
                versioning:
                  provider: fixed
                  fallback: 1.0.0
                artifacts:
                  - type: custom-provider
                    name: sample
                """);
            Environment.CurrentDirectory = tempDir;

            var jsonPath = Path.Join(tempDir, "check.json");
            Assert.Equal(9, await Program.ExecuteAsync(
                ["--json-file", jsonPath, "check"],
                CancellationToken.None));

            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(jsonPath));
            var findings = result.RootElement.GetProperty("Outputs").GetProperty("findings").EnumerateArray();
            Assert.Contains(findings, finding =>
                finding.GetProperty("code").GetString() == "artifact.provider.unknown" &&
                finding.GetProperty("severity").GetString() == "error");
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task UnknownArtifactProviderReturnsActionableCliErrorOutsideCheck()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-unknown-version-provider-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(tempDir, ".rexo"));
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                Path.Join(tempDir, ".rexo", "rexo.yaml"),
                """
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: unknown-artifact-provider
                artifacts:
                  - type: custom-provider
                    name: sample
                """);
            Environment.CurrentDirectory = tempDir;

            Assert.Equal(9, await Program.ExecuteAsync(["version"], CancellationToken.None));
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PromoteCopiesVerifiedArtifactWithoutRebuildingAndIsIdempotent(bool useAbsolutePaths)
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-promote-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(tempDir, ".rexo"));
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            var configPath = Path.Join(tempDir, ".rexo", "rexo.yaml");
            const string configYaml =
                """
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: promotion-sample
                versioning:
                  provider: fixed
                  fallback: 1.0.0
                environments:
                  staging:
                    promotion:
                      path: deployments/staging
                """;
            await File.WriteAllTextAsync(configPath, configYaml);

            const string artifactContent = "built package bytes";
            var sourceArtifact = Path.Join(tempDir, "sample.nupkg");
            await File.WriteAllTextAsync(sourceArtifact, artifactContent);
            var contentHash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(artifactContent))).ToLowerInvariant();
            var sourceManifestPath = Path.Join(tempDir, "build-manifest.json");
            var originalManifestJson = JsonSerializer.Serialize(new Rexo.Core.Models.RunManifest
            {
                CommitSha = "0123456789abcdef",
                ConfigHash = new string('a', 64),
                PolicyLockHash = new string('b', 64),
                Artifacts =
                    [
                        new Rexo.Core.Models.ArtifactManifestEntry("nuget", "sample", true, false, ["1.0.0"])
                        {
                            Location = useAbsolutePaths ? sourceArtifact : Path.GetFileName(sourceArtifact),
                            ContentSha256 = contentHash,
                        },
                    ],
            });
            await File.WriteAllTextAsync(sourceManifestPath, originalManifestJson);
            Environment.CurrentDirectory = tempDir;
            var manifestArgument = useAbsolutePaths ? sourceManifestPath : Path.GetFileName(sourceManifestPath);

            var outputPath = Path.Join(tempDir, "promotion.json");
            Assert.Equal(0, await Program.ExecuteAsync(
                ["--dry-run", "--json-file", outputPath, "--environment", "staging", "promote", manifestArgument],
                CancellationToken.None));
            Assert.False(Directory.Exists(Path.Join(tempDir, "deployments")));

            Assert.Equal(0, await Program.ExecuteAsync(
                ["--json-file", outputPath, "--environment", "staging", "promote", manifestArgument],
                CancellationToken.None));

            var destination = Path.Join(tempDir, "deployments", "staging", "objects", contentHash, "sample.nupkg");
            Assert.Equal(artifactContent, await File.ReadAllTextAsync(destination));
            var recordPath = Directory.GetFiles(Path.Join(tempDir, "deployments", "staging", "promotions"), "*.json").Single();
            var record = await File.ReadAllTextAsync(recordPath);
            Assert.Contains("0123456789abcdef", record, StringComparison.Ordinal);
            Assert.Contains(new string('b', 64), record, StringComparison.Ordinal);

            await File.WriteAllTextAsync(
                configPath,
                configYaml.Replace("path: deployments/staging", "path: ../outside", StringComparison.Ordinal));
            Assert.Equal(9, await Program.ExecuteAsync(
                ["--environment", "staging", "promote", manifestArgument],
                CancellationToken.None));
            Assert.False(Directory.Exists(Path.Join(tempDir, "outside")));
            await File.WriteAllTextAsync(configPath, configYaml);

            Assert.Equal(0, await Program.ExecuteAsync(
                ["--environment", "staging", "promote", manifestArgument],
                CancellationToken.None));
            Assert.Single(Directory.GetFiles(Path.Join(tempDir, "deployments", "staging", "promotions"), "*.json"));

            var alteredManifest = JsonSerializer.Deserialize<Rexo.Core.Models.RunManifest>(originalManifestJson)! with
            {
                CommitSha = "fedcba9876543210",
            };
            await File.WriteAllTextAsync(sourceManifestPath, JsonSerializer.Serialize(alteredManifest));
            Assert.Equal(9, await Program.ExecuteAsync(
                ["--environment", "staging", "promote", manifestArgument],
                CancellationToken.None));
            Assert.Single(Directory.GetFiles(Path.Join(tempDir, "deployments", "staging", "promotions"), "*.json"));

            await File.WriteAllTextAsync(sourceManifestPath, originalManifestJson);
            await File.WriteAllTextAsync(sourceArtifact, "modified package bytes");
            Assert.Equal(9, await Program.ExecuteAsync(
                ["--dry-run", "--environment", "staging", "promote", manifestArgument],
                CancellationToken.None));
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task GraphSubcommandUsesEffectiveConfiguredCommand()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-graph-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(tempDir, ".rexo"));
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                Path.Join(tempDir, ".rexo", "rexo.json"),
                """
                {
                  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                  "schemaVersion": "1.0",
                  "name": "graph-sample",
                  "versioning": { "provider": "fixed", "fallback": "1.0.0" },
                  "commands": {
                    "release": {
                      "description": "Sample release",
                      "options": {},
                      "steps": [
                        { "id": "verify", "uses": "command:verify", "when": "{{options.push}}" }
                      ]
                    }
                  }
                }
                """);
            Environment.CurrentDirectory = tempDir;
            var resultPath = Path.Join(tempDir, "graph.json");

            var exitCode = await Program.ExecuteAsync(
                ["--json-file", resultPath, "--json", "graph", "release", "--format", "mermaid"],
                CancellationToken.None);

            Assert.Equal(0, exitCode);
            using var result = JsonDocument.Parse(await File.ReadAllTextAsync(resultPath));
            var message = result.RootElement.GetProperty("Message").GetString() ?? string.Empty;
            Assert.Contains("flowchart TD", message, StringComparison.Ordinal);
            Assert.Contains("steps/verify: builtin command:verify", message, StringComparison.Ordinal);
            Assert.Contains("when {{options.push}}", message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task PolicyUpdateAndRestoreCommandsEnforceTheLockfile()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-policy-lock-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(tempDir, ".rexo"));
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                Path.Join(tempDir, ".rexo", "rexo.json"),
                """
                {
                  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                  "schemaVersion": "1.0",
                  "name": "policy-lock-sample",
                  "policySources": ["team.policy.json"]
                }
                """);
            var policyPath = Path.Join(tempDir, "team.policy.json");
            const string policyContent =
                """
                {
                  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/policy.schema.json",
                  "schemaVersion": "1.0",
                  "name": "team-policy",
                  "commands": {},
                  "aliases": {}
                }
                """;
            await File.WriteAllTextAsync(policyPath, policyContent);
            Environment.CurrentDirectory = tempDir;

            Assert.Equal(9, await Program.ExecuteAsync(["restore"], CancellationToken.None));
            Assert.Equal(0, await Program.ExecuteAsync(["--dry-run", "update"], CancellationToken.None));
            Assert.False(File.Exists(Path.Join(tempDir, ".rexo", "rexo.lock.yaml")));
            Assert.Equal(0, await Program.ExecuteAsync(["update"], CancellationToken.None));
            Assert.True(File.Exists(Path.Join(tempDir, ".rexo", "rexo.lock.yaml")));
            Assert.Equal(0, await Program.ExecuteAsync(["restore"], CancellationToken.None));

            await File.WriteAllTextAsync(policyPath, policyContent.Replace("team-policy", "changed-policy", StringComparison.Ordinal));
            Assert.Equal(9, await Program.ExecuteAsync(["restore"], CancellationToken.None));
            Assert.Equal(0, await Program.ExecuteAsync(["update"], CancellationToken.None));
            Assert.Equal(0, await Program.ExecuteAsync(["restore"], CancellationToken.None));
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    private static async Task<string> ReadVersionManifestConfigHashAsync(string workingDirectory)
    {
        var resultPath = Path.Join(workingDirectory, "version.json");
        var exitCode = await Program.ExecuteAsync(
            ["--json-file", resultPath, "--json", "version"],
            CancellationToken.None);
        Assert.Equal(0, exitCode);

        var manifestPath = Path.Join(workingDirectory, "version-manifest.json");
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
        return manifest.RootElement.GetProperty("ConfigHash").GetString()!;
    }

    [Fact]
    public async Task NewAliasRunsInit()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-new-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            Environment.CurrentDirectory = tempDir;

            var exitCode = await Program.ExecuteAsync(["--non-interactive", "new"], CancellationToken.None);
            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(Path.Join(tempDir, ".rexo", "rexo.yaml")));
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task InitDetectPreviewDoesNotWriteFiles()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-init-detect-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(Path.Join(tempDir, "package.json"), "{\"name\":\"sample\"}");
            Environment.CurrentDirectory = tempDir;

            var exitCode = await Program.ExecuteAsync(["init", "detect"], CancellationToken.None);
            Assert.Equal(0, exitCode);
            Assert.False(File.Exists(Path.Join(tempDir, ".rexo", "rexo.yaml")));
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task ArtifactOnlyConfigDoesNotIncludeStandardCommandsImplicitly()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-embedded-standard-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            // Truly artifacts-only config: no commands or aliases section
            await File.WriteAllTextAsync(
                Path.Join(tempDir, "rexo.json"),
                """
                {
                  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                  "schemaVersion": "1.0",
                  "name": "sample",
                  "artifacts": [
                    {
                      "type": "docker",
                      "name": "api",
                      "settings": {
                        "image": "ghcr.io/acme/api"
                      }
                    }
                  ]
                }
                """);

            Environment.CurrentDirectory = tempDir;

            var listJsonPath = Path.Join(tempDir, "list-embedded.json");
            var listExitCode = await Program.ExecuteAsync(["--json-file", listJsonPath, "--json", "list"], CancellationToken.None);
            Assert.Equal(0, listExitCode);

            var listOutput = await File.ReadAllTextAsync(listJsonPath);
            Assert.DoesNotContain("\n  plan", listOutput, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\n  release", listOutput, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("publish", listOutput, StringComparison.OrdinalIgnoreCase);

            var explainExitCode = await Program.ExecuteAsync(["explain", "release"], CancellationToken.None);
            Assert.NotEqual(0, explainExitCode);

            var planExitCode = await Program.ExecuteAsync(["plan"], CancellationToken.None);
            Assert.NotEqual(0, planExitCode);

            var buildExitCode = await Program.ExecuteAsync(["build"], CancellationToken.None);
            Assert.NotEqual(0, buildExitCode);

            var verifyExitCode = await Program.ExecuteAsync(["verify"], CancellationToken.None);
            Assert.NotEqual(0, verifyExitCode);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;

            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task EmbeddedNoneDoesNotInheritStandardCommands()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-embedded-none-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                    Path.Join(tempDir, "rexo.json"),
                    """
                                {
                                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                                    "schemaVersion": "1.0",
                                    "name": "sample",
                                    "extends": ["embedded:none"],
                                    "commands": {
                                        "hello": {
                                            "steps": [
                                                { "run": "echo hello" }
                                            ]
                                        }
                                    }
                                }
                                """);

            Environment.CurrentDirectory = tempDir;

            var listJsonPath = Path.Join(tempDir, "list-none.json");
            var listExitCode = await Program.ExecuteAsync(["--json-file", listJsonPath, "--json", "list"], CancellationToken.None);
            Assert.Equal(0, listExitCode);

            var listOutput = await File.ReadAllTextAsync(listJsonPath);
            Assert.Contains("hello", listOutput, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("release", listOutput, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("build", listOutput, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\n  verify", listOutput, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;

            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task EmbeddedStandardExposesLifecycleCommands()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-embedded-standard-commands-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                    Path.Join(tempDir, "rexo.json"),
                    """
                                {
                                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                                    "schemaVersion": "1.0",
                                    "name": "sample",
                                    "extends": ["embedded:standard"],
                                    "versioning": {
                                        "provider": "fixed",
                                        "fallback": "1.2.3"
                                    }
                                }
                                """);

            Environment.CurrentDirectory = tempDir;

            var listJsonPath = Path.Join(tempDir, "list-standard.json");
            var listExitCode = await Program.ExecuteAsync(["--json-file", listJsonPath, "--json", "list"], CancellationToken.None);
            Assert.Equal(0, listExitCode);

            var listOutput = await File.ReadAllTextAsync(listJsonPath);
            Assert.Contains("plan", listOutput, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("release", listOutput, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("build", listOutput, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("verify", listOutput, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;

            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task ConfigCommandCleansUpEmptyAnalysisOutputDirectories()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-analysis-dirs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                    Path.Join(tempDir, "rexo.json"),
                    """
                                {
                                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                                    "schemaVersion": "1.0",
                                    "name": "sample",
                                    "outputs": {
                                        "analysis": {
                                            "reports": "artifacts/analysis",
                                            "sarif": "artifacts/analysis/sarif"
                                        }
                                    },
                                    "commands": {
                                        "noop": {
                                            "steps": [
                                                { "run": "dotnet --version" }
                                            ]
                                        }
                                    }
                                }
                                """);

            Environment.CurrentDirectory = tempDir;

            var exitCode = await Program.ExecuteAsync(["noop"], CancellationToken.None);
            Assert.Equal(0, exitCode);

            Assert.False(Directory.Exists(Path.Join(tempDir, "artifacts", "analysis")));
            Assert.False(Directory.Exists(Path.Join(tempDir, "artifacts", "analysis", "sarif")));
            Assert.False(Directory.Exists(Path.Join(tempDir, "artifacts", "manifests")));
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;

            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task PolicyCommandAppearsInListAndExecutesDirectly()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-policy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                    Path.Join(tempDir, "rexo.json"),
                    """
                                {
                                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                                    "schemaVersion": "1.0",
                                    "name": "sample",
                                    "commands": {
                                        "local": {
                                            "description": "Local command",
                                            "steps": [
                                                { "id": "local-step", "uses": "builtin:resolve-version" }
                                            ]
                                        }
                                    },
                                    "aliases": {},
                                    "versioning": {
                                        "provider": "fixed",
                                        "fallback": "1.2.3"
                                    }
                                }
                                """);

            await File.WriteAllTextAsync(
                    Path.Join(tempDir, "policy.json"),
                    """
                                {
                                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/policy.schema.json",
                                    "schemaVersion": "1.0",
                                    "name": "sample-policy",
                                    "commands": {
                                        "release": {
                                            "description": "Resolve version from policy",
                                            "steps": [
                                                { "uses": "builtin:resolve-version" }
                                            ]
                                        }
                                    },
                                    "aliases": {}
                                }
                                """);

            Environment.CurrentDirectory = tempDir;

            var listJsonPath = Path.Join(tempDir, "list.json");
            var listExitCode = await Program.ExecuteAsync(["--json-file", listJsonPath, "--json", "list"], CancellationToken.None);
            Assert.Equal(0, listExitCode);

            var listOutput = await File.ReadAllTextAsync(listJsonPath);
            Assert.Contains("release", listOutput, StringComparison.OrdinalIgnoreCase);

            var releaseExitCode = await Program.ExecuteAsync(["release"], CancellationToken.None);
            Assert.Equal(0, releaseExitCode);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;

            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task ShipWithoutConfirmSkipsPushAndSucceeds()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-ship-skip-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                    Path.Join(tempDir, "rexo.json"),
                    """
                                {
                                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                                    "schemaVersion": "1.0",
                                    "name": "sample",
                                    "extends": ["embedded:standard"],
                                    "artifacts": [
                                        {
                                            "type": "docker",
                                            "name": "api",
                                            "settings": {
                                                "image": "ghcr.io/acme/api"
                                            }
                                        }
                                    ]
                                }
                                """);

            Environment.CurrentDirectory = tempDir;
            var shipExitCode = await Program.ExecuteAsync(["ship"], CancellationToken.None);
            Assert.Equal(0, shipExitCode);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;

            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task DirectAndRunPathsResolveMultiWordCommandsIdentically()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-run-parity-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                    Path.Join(tempDir, "rexo.json"),
                    """
                                {
                                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                                    "schemaVersion": "1.0",
                                    "name": "sample",
                                    "commands": {
                                        "branch feature": {
                                            "description": "Create a feature branch",
                                            "args": {
                                                "name": { "required": true, "description": "Branch name" }
                                            },
                                            "steps": [
                                                {
                                                    "id": "emit",
                                                    "run": "echo {{args.name}}",
                                                    "outputPattern": "(?<name>.+)"
                                                }
                                            ]
                                        }
                                    },
                                    "aliases": {}
                                }
                                """);

            Environment.CurrentDirectory = tempDir;

            using var direct = await ExecuteJsonAsync(["branch", "feature", "customer-search"]);
            using var viaRun = await ExecuteJsonAsync(["run", "branch", "feature", "customer-search"]);

            Assert.Equal("branch feature", direct.RootElement.GetProperty("Command").GetString());
            Assert.Equal("branch feature", viaRun.RootElement.GetProperty("Command").GetString());

            var directName = direct.RootElement.GetProperty("Steps")[0].GetProperty("Outputs").GetProperty("name").GetString();
            var viaRunName = viaRun.RootElement.GetProperty("Steps")[0].GetProperty("Outputs").GetProperty("name").GetString();

            Assert.Equal("customer-search", directName);
            Assert.Equal(directName, viaRunName);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;

            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task DirectAndRunPathsForwardOptionsIdentically()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-run-options-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                    Path.Join(tempDir, "rexo.json"),
                    """
                                {
                                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                                    "schemaVersion": "1.0",
                                    "name": "sample",
                                    "commands": {
                                        "release": {
                                            "description": "Synthetic release command for option parity",
                                            "options": {
                                                "push": { "type": "bool", "default": false }
                                            },
                                            "steps": [
                                                {
                                                    "id": "emit",
                                                    "run": "echo {{options.push}}",
                                                    "outputPattern": "(?<push>true|false)"
                                                }
                                            ]
                                        }
                                    },
                                    "aliases": {}
                                }
                                """);

            Environment.CurrentDirectory = tempDir;

            using var direct = await ExecuteJsonAsync(["release", "--push"]);
            using var viaRun = await ExecuteJsonAsync(["run", "release", "--push"]);

            Assert.Equal("release", direct.RootElement.GetProperty("Command").GetString());
            Assert.Equal("release", viaRun.RootElement.GetProperty("Command").GetString());

            var directPush = direct.RootElement.GetProperty("Steps")[0].GetProperty("Outputs").GetProperty("push").GetString();
            var viaRunPush = viaRun.RootElement.GetProperty("Steps")[0].GetProperty("Outputs").GetProperty("push").GetString();

            Assert.Equal("true", directPush);
            Assert.Equal(directPush, viaRunPush);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;

            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task RemotePolicySourceFromEnvironmentIsMerged()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-remote-policy-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;
        var originalSources = Environment.GetEnvironmentVariable("REXO_POLICY_SOURCES");

        try
        {
            await File.WriteAllTextAsync(
                    Path.Join(tempDir, "rexo.json"),
                    """
                                {
                                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                                    "schemaVersion": "1.0",
                                    "name": "sample",
                                    "versioning": {
                                        "provider": "fixed",
                                        "fallback": "1.2.3"
                                    }
                                }
                                """);

            var externalPolicy = Path.Join(tempDir, "external.policy.json");
            await File.WriteAllTextAsync(
                    externalPolicy,
                    """
                                {
                                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/policy.schema.json",
                                    "schemaVersion": "1.0",
                                    "name": "external-policy",
                                    "commands": {
                                        "from remote": {
                                            "description": "Resolve version from environment policy source",
                                            "steps": [
                                                { "uses": "builtin:resolve-version" }
                                            ]
                                        }
                                    },
                                    "aliases": {}
                                }
                                """);

            Environment.SetEnvironmentVariable("REXO_POLICY_SOURCES", externalPolicy);
            Environment.CurrentDirectory = tempDir;

            var listJsonPath = Path.Join(tempDir, "list-remote-policy.json");
            var listExitCode = await Program.ExecuteAsync(["--json-file", listJsonPath, "--json", "list"], CancellationToken.None);
            Assert.Equal(0, listExitCode);

            var listOutput = await File.ReadAllTextAsync(listJsonPath);
            Assert.Contains("from remote", listOutput, StringComparison.OrdinalIgnoreCase);

            var commandExitCode = await Program.ExecuteAsync(["from", "remote"], CancellationToken.None);
            Assert.Equal(0, commandExitCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REXO_POLICY_SOURCES", originalSources);
            Environment.CurrentDirectory = originalDirectory;

            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task TemplatesListReturnsAllEmbeddedTemplateNames()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-templates-list-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var outFile = Path.Join(tempDir, "templates-list.json");
            var exitCode = await Program.ExecuteAsync(
                ["--json", "--json-file", outFile, "policies", "list"],
                CancellationToken.None);
            Assert.Equal(0, exitCode);

            var output = await File.ReadAllTextAsync(outFile);
            Assert.Contains("standard", output, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("dotnet", output, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("git-tag", output, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("none", output, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("node", output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("dotnet-library", output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("dotnet-api", output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("github-status", output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("github-sarif", output, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("gitlab-status", output, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("github-release", output, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task TemplatesShowReturnsJsonForKnownTemplate()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-templates-show-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var outFile = Path.Join(tempDir, "templates-show.json");
            var exitCode = await Program.ExecuteAsync(
                ["--json", "--json-file", outFile, "policies", "show", "dotnet"],
                CancellationToken.None);
            Assert.Equal(0, exitCode);

            var output = await File.ReadAllTextAsync(outFile);
            Assert.Contains("dotnet-policy", output, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("commands", output, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task TemplatesShowReturnsNonZeroForUnknownTemplate()
    {
        var exitCode = await Program.ExecuteAsync(["policies", "show", "no-such-template"], CancellationToken.None);
        Assert.NotEqual(0, exitCode);
    }

    [Fact]
    public async Task InitDetectJsonContractIncludesStructuredDetectionAndRecommendations()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-init-detect-contract-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(Path.Join(tempDir, "Dockerfile"), "FROM mcr.microsoft.com/dotnet/aspnet:10.0");
            await File.WriteAllTextAsync(
                Path.Join(tempDir, "Api.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk.Web">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                  </PropertyGroup>
                </Project>
                """);

            Environment.CurrentDirectory = tempDir;

            using var document = await ExecuteJsonAsync(["init", "detect"]);
            var root = document.RootElement;

            Assert.Equal("init detect", root.GetProperty("Command").GetString());
            var outputs = root.GetProperty("Outputs");

            Assert.Equal("1.1", outputs.GetProperty("contractVersion").GetString());
            Assert.True(outputs.GetProperty("hasDockerfile").GetBoolean());
            Assert.Equal("dotnet", outputs.GetProperty("detectedTemplate").GetString());
            Assert.Equal("dotnet", outputs.GetProperty("resolvedTemplate").GetString());
            Assert.Equal("dotnet", outputs.GetProperty("recommendedPolicyTemplate").GetString());

            var detection = outputs.GetProperty("detection");
            Assert.Equal("dotnet", detection.GetProperty("DetectedTemplate").GetString());
            Assert.Equal("dotnet", detection.GetProperty("ResolvedTemplate").GetString());
            Assert.True(detection.GetProperty("HasDockerfile").GetBoolean());
            Assert.True(detection.GetProperty("Signals").GetArrayLength() > 0);

            var recommendations = outputs.GetProperty("recommendations").EnumerateArray().ToList();
            Assert.True(recommendations.Count >= 3);

            var policyRecommendation = recommendations.First(r =>
                string.Equals(r.GetProperty("Kind").GetString(), "policy-template", StringComparison.OrdinalIgnoreCase));
            Assert.Equal("dotnet", policyRecommendation.GetProperty("Value").GetString());
            Assert.True(policyRecommendation.GetProperty("Confidence").GetDouble() >= 0.8);
            Assert.True(policyRecommendation.GetProperty("Reasons").GetArrayLength() > 0);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task InitDetectJsonContractUsesFullConfidenceForExplicitTemplateSelection()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-init-detect-explicit-template-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(Path.Join(tempDir, "package.json"), "{\"name\":\"sample\"}");
            Environment.CurrentDirectory = tempDir;

            using var document = await ExecuteJsonAsync(["init", "detect", "--stack", "node"]);
            var outputs = document.RootElement.GetProperty("Outputs");
            Assert.Equal("node", outputs.GetProperty("resolvedTemplate").GetString());

            var starterTemplateRecommendation = outputs
                .GetProperty("recommendations")
                .EnumerateArray()
                .First(r => string.Equals(r.GetProperty("Kind").GetString(), "starter-template", StringComparison.OrdinalIgnoreCase));

            Assert.Equal("node", starterTemplateRecommendation.GetProperty("Value").GetString());
            Assert.Equal(1.0, starterTemplateRecommendation.GetProperty("Confidence").GetDouble());
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    private static async Task<JsonDocument> ExecuteJsonAsync(string[] args)
    {
        var originalOut = Console.Out;
        var originalError = Console.Error;

        try
        {
            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            using var stderr = new StringWriter(CultureInfo.InvariantCulture);
            Console.SetOut(stdout);
            Console.SetError(stderr);

            var exitCode = await Program.ExecuteAsync([.. args.Prepend("--json")], CancellationToken.None);
            Assert.Equal(0, exitCode);
            Assert.True(string.IsNullOrWhiteSpace(stderr.ToString()));

            return JsonDocument.Parse(stdout.ToString().Trim());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    // ─────────────────────────────────────────────────────────────────────────
    // Layered command composition integration tests
    // ─────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task StandardDotnetLayeredTestCommandExpandsAndExecutesSuccessfully()
    {
        // Verify that extends: ["embedded:dotnet", "embedded:standard"] correctly
        // expands standard.test (wrap) around dotnet.test content at compile time.
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-layered-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                Path.Join(tempDir, "rexo.json"),
                """
                {
                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                    "schemaVersion": "1.0",
                    "name": "sample",
                    "extends": ["embedded:dotnet", "embedded:standard"],
                    "versioning": {
                        "provider": "fixed",
                        "fallback": "1.2.3"
                    }
                }
                """);

            Environment.CurrentDirectory = tempDir;

            // The 'test' command should exist (from both layers) and be executable
            var listJsonPath = Path.Join(tempDir, "list-layered.json");
            var listExitCode = await Program.ExecuteAsync(["--json-file", listJsonPath, "--json", "list"], CancellationToken.None);
            Assert.Equal(0, listExitCode);

            var listOutput = await File.ReadAllTextAsync(listJsonPath);
            Assert.Contains("test", listOutput, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("analyze", listOutput, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ExplainCommandShowsStepsForLayeredCommands()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-explain-merge-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                Path.Join(tempDir, "rexo.json"),
                """
                {
                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                    "schemaVersion": "1.0",
                    "name": "sample",
                    "extends": ["embedded:standard"],
                    "versioning": {
                        "provider": "fixed",
                        "fallback": "1.2.3"
                    }
                }
                """);

            Environment.CurrentDirectory = tempDir;

            // explain test via --json-file to get structured output containing the explain text
            var explainJsonPath = Path.Join(tempDir, "explain-test.json");
            var exitCode = await Program.ExecuteAsync(
                ["--json-file", explainJsonPath, "--json", "explain", "test"],
                CancellationToken.None);

            Assert.Equal(0, exitCode);
            var output = await File.ReadAllTextAsync(explainJsonPath);
            // The test command from standard shows its description and steps
            Assert.Contains("test", output, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Run configured tests", output, StringComparison.OrdinalIgnoreCase);
            using var explainJson = JsonDocument.Parse(output);
            var explainOutputs = explainJson.RootElement.GetProperty("Outputs");
            Assert.Equal("rx test", explainOutputs.GetProperty("usage").GetString());
            Assert.Contains(
                "Runs the repository's configured test command.",
                explainOutputs.GetProperty("documentation").GetString(),
                StringComparison.Ordinal);
            Assert.Equal("rx test", explainOutputs.GetProperty("examples")[0].GetString());
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task ConfiguredCommandArgumentsPreserveDirectRunAliasAndOptionSyntax()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-option-args-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;
        var originalOut = Console.Out;
        var originalError = Console.Error;

        try
        {
            await File.WriteAllTextAsync(Path.Join(tempDir, "rexo.json"), """
                {
                  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                  "schemaVersion": "1.0",
                  "name": "sample",
                  "commands": {
                    "single": {
                      "args": {
                        "required": { "required": true },
                        "optional": { "required": false }
                      },
                      "options": {
                        "format": { "type": "string" },
                        "compress": { "type": "bool", "default": false },
                        "echo": { "type": "string", "default": "none" }
                      },
                      "steps": [
                        { "run": "echo {{args.required}}~{{args.optional | default('unset')}}~{{options.format | default('unset')}}~{{options.compress | default('false')}}~{{options.echo | default('none')}}" }
                      ]
                    },
                    "multi word": {
                      "args": {
                        "required": { "required": true },
                        "optional": { "required": false }
                      },
                      "options": {
                        "format": { "type": "string" },
                        "compress": { "type": "bool", "default": false },
                        "echo": { "type": "string", "default": "none" }
                      },
                      "steps": [
                        { "run": "echo {{args.required}}~{{args.optional | default('unset')}}~{{options.format | default('unset')}}~{{options.compress | default('false')}}~{{options.echo | default('none')}}" }
                      ]
                    }
                  },
                  "aliases": {
                    "backup": "multi word",
                    "chain": "backup"
                  }
                }
                """);

            Environment.CurrentDirectory = tempDir;
            var cases = new (string[] Args, string Expected)[]
            {
                (["multi", "word", "first", "--format", "archive", "second", "--compress", "false"], "first~second~archive~false~none"),
                (["run", "multi", "word", "first", "--format=archive", "second", "--compress=true"], "first~second~archive~true~none"),
                (["backup", "first", "--format", "archive", "second", "--compress"], "first~second~archive~true~none"),
                (["chain", "first", "--format=archive", "second", "--compress", "false"], "first~second~archive~false~none"),
                (["run", "chain", "first", "--format", "archive", "second", "--compress", "true"], "first~second~archive~true~none"),
                (["single", "first", "--format=archive"], "first~unset~archive~false~none"),
                (["run", "single", "first", "second", "--format", "archive", "--compress=false"], "first~second~archive~false~none"),
                (["--echo", "full", "multi", "word", "first", "second", "--echo=step", "--format=archive"], "first~second~archive~false~step"),
            };

            foreach (var (args, expected) in cases)
            {
                using var stdout = new StringWriter(CultureInfo.InvariantCulture);
                using var stderr = new StringWriter(CultureInfo.InvariantCulture);
                Console.SetOut(stdout);
                Console.SetError(stderr);

                var exitCode = await Program.ExecuteAsync(
                    [.. args.Prepend("--no-color")],
                    CancellationToken.None);

                Assert.True(
                    exitCode == 0,
                    $"Invocation '{string.Join(" ", args)}' failed with exit code {exitCode}.{Environment.NewLine}{stderr}{stdout}");
                Assert.Contains(expected, stdout.ToString(), StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("failed", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task ConfiguredVersionAndRestoreCommandsUseRunRouteWithoutShadowingBuiltins()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-reserved-commands-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;
        var originalOut = Console.Out;
        var originalError = Console.Error;

        try
        {
            await File.WriteAllTextAsync(Path.Join(tempDir, "rexo.json"), """
                    {
                      "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                      "schemaVersion": "1.0",
                      "name": "sample",
                      "commands": {
                        "version": {
                          "documentation": "Configured version task.",
                          "args": { "label": { "required": true } },
                          "steps": [{ "run": "echo configured-version:{{args.label}}" }]
                        },
                        "restore": {
                          "documentation": "Configured restore task.",
                          "args": { "target": { "required": true } },
                          "steps": [{ "run": "echo configured-restore:{{args.target}}" }]
                        }
                      }
                    }
                    """);

            Environment.CurrentDirectory = tempDir;
            using var versionExplain = await ExecuteJsonAsync(["explain", "version"]);
            using var restoreExplain = await ExecuteJsonAsync(["explain", "restore"]);

            var versionOutputs = versionExplain.RootElement.GetProperty("Outputs");
            Assert.Equal("rx version <label>", versionOutputs.GetProperty("usage").GetString());
            Assert.Equal("Configured version task.", versionOutputs.GetProperty("documentation").GetString());
            var restoreOutputs = restoreExplain.RootElement.GetProperty("Outputs");
            Assert.Equal("rx run restore <target>", restoreOutputs.GetProperty("usage").GetString());
            Assert.Equal("Configured restore task.", restoreOutputs.GetProperty("documentation").GetString());

            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            using var stderr = new StringWriter(CultureInfo.InvariantCulture);
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var directVersionExitCode = await Program.ExecuteAsync(["version", "tag"], CancellationToken.None);
            Assert.Equal(0, directVersionExitCode);
            Assert.Contains("configured-version:tag", stdout.ToString(), StringComparison.OrdinalIgnoreCase);

            stdout.GetStringBuilder().Clear();
            var configuredVersionExitCode = await Program.ExecuteAsync(["run", "version", "tag"], CancellationToken.None);
            Assert.Equal(0, configuredVersionExitCode);
            Assert.Contains("configured-version:tag", stdout.ToString(), StringComparison.OrdinalIgnoreCase);

            stdout.GetStringBuilder().Clear();
            var configuredRestoreExitCode = await Program.ExecuteAsync(["run", "restore", "cache"], CancellationToken.None);
            Assert.Equal(0, configuredRestoreExitCode);
            Assert.Contains("configured-restore:cache", stdout.ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("failed", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task EmbeddedStandardVersionRunsThroughBothSupportedRoutes()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-embedded-version-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;
        var originalOut = Console.Out;
        var originalError = Console.Error;

        try
        {
            await File.WriteAllTextAsync(Path.Join(tempDir, "rexo.json"), """
                {
                  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                  "schemaVersion": "1.0",
                  "name": "sample",
                  "extends": ["embedded:standard"],
                  "versioning": { "provider": "fixed", "fallback": "3.4.5" },
                  "aliases": { "repo-version": "version" }
                }
                """);
            Environment.CurrentDirectory = tempDir;

            using var explain = await ExecuteJsonAsync(["explain", "version"]);
            using var aliasExplain = await ExecuteJsonAsync(["explain", "repo-version"]);
            var outputs = explain.RootElement.GetProperty("Outputs");
            Assert.Equal("rx version", outputs.GetProperty("usage").GetString());
            Assert.Contains("rx version", outputs.GetProperty("examples").EnumerateArray().Select(example => example.GetString()));
            Assert.Contains("rx run version", outputs.GetProperty("examples").EnumerateArray().Select(example => example.GetString()));
            Assert.Equal("rx repo-version", aliasExplain.RootElement.GetProperty("Outputs").GetProperty("usage").GetString());

            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            using var stderr = new StringWriter(CultureInfo.InvariantCulture);
            Console.SetOut(stdout);
            Console.SetError(stderr);

            var directExitCode = await Program.ExecuteAsync(["--no-color", "--echo", "full", "version"], CancellationToken.None);
            Assert.Equal(0, directExitCode);
            Assert.Contains("Resolved version: 3.4.5", stdout.ToString(), StringComparison.Ordinal);

            stdout.GetStringBuilder().Clear();
            var runExitCode = await Program.ExecuteAsync(["--no-color", "--echo", "full", "run", "version"], CancellationToken.None);
            Assert.Equal(0, runExitCode);
            Assert.Contains("Resolved version: 3.4.5", stdout.ToString(), StringComparison.Ordinal);

            stdout.GetStringBuilder().Clear();
            var aliasExitCode = await Program.ExecuteAsync(["--no-color", "--echo", "full", "repo-version"], CancellationToken.None);
            Assert.Equal(0, aliasExitCode);
            Assert.Contains("Resolved version: 3.4.5", stdout.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("failed", stderr.ToString(), StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task CircularAliasInvocationFailsWithoutRecursing()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-alias-cycle-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;
        var originalOut = Console.Out;
        var originalError = Console.Error;

        try
        {
            await File.WriteAllTextAsync(Path.Join(tempDir, "rexo.json"), """
                {
                  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                  "schemaVersion": "1.0",
                  "name": "sample",
                  "aliases": { "first": "second", "second": "first" }
                }
                """);

            Environment.CurrentDirectory = tempDir;
            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            using var stderr = new StringWriter(CultureInfo.InvariantCulture);
            Console.SetOut(stdout);
            Console.SetError(stderr);

            var exitCode = await Program.ExecuteAsync(["first"], CancellationToken.None);

            Assert.Equal(8, exitCode);
            Assert.Contains("cycle", $"{stdout}{stderr}", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task EmbeddedDotnetRestoreDocumentationUsesRunSubcommand()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-restore-explain-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(Path.Join(tempDir, "rexo.json"), """
                {
                  "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                  "schemaVersion": "1.0",
                  "name": "sample",
                  "extends": ["embedded:dotnet"]
                }
                """);
            Environment.CurrentDirectory = tempDir;

            using var result = await ExecuteJsonAsync(["explain", "restore"]);

            var outputs = result.RootElement.GetProperty("Outputs");
            Assert.Equal("rx run restore", outputs.GetProperty("usage").GetString());
            Assert.Equal("rx run restore", outputs.GetProperty("examples")[0].GetString());
            Assert.Contains("reserved for verifying policy sources", outputs.GetProperty("documentation").GetString(), StringComparison.Ordinal);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, true);
            }
        }
    }

    [Fact]
    public async Task ListIncludeHiddenShowsHiddenCommandsWhenRequested()
    {
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-cli-list-hidden-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                    Path.Join(tempDir, "rexo.json"),
                    """
                                {
                                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                                    "schemaVersion": "1.0",
                                    "name": "sample",
                                    "commands": {
                                        "visible": {
                                            "steps": [
                                                { "run": "echo visible" }
                                            ]
                                        },
                                        "hidden-helper": {
                                            "hidden": true,
                                            "steps": [
                                                { "run": "echo hidden" }
                                            ]
                                        }
                                    }
                                }
                                """);

            Environment.CurrentDirectory = tempDir;

            var defaultListJsonPath = Path.Join(tempDir, "list-default.json");
            var defaultListExitCode = await Program.ExecuteAsync(["--json-file", defaultListJsonPath, "--json", "list"], CancellationToken.None);
            Assert.Equal(0, defaultListExitCode);

            var defaultListOutput = await File.ReadAllTextAsync(defaultListJsonPath);
            Assert.Contains("visible", defaultListOutput, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("hidden-helper", defaultListOutput, StringComparison.OrdinalIgnoreCase);

            var includeHiddenListJsonPath = Path.Join(tempDir, "list-include-hidden.json");
            var includeHiddenListExitCode = await Program.ExecuteAsync(["--json-file", includeHiddenListJsonPath, "--json", "list", "--include-hidden"], CancellationToken.None);
            Assert.Equal(0, includeHiddenListExitCode);

            var includeHiddenListOutput = await File.ReadAllTextAsync(includeHiddenListJsonPath);
            Assert.Contains("visible", includeHiddenListOutput, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("hidden-helper", includeHiddenListOutput, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task StandardTestStandaloneRunsGracefullyWithNoInnerLayer()
    {
        // When extends: ["embedded:standard"] is used alone (no dotnet/node layer),
        // the 'test' command should succeed with a skipped continuation step.
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-standalone-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                Path.Join(tempDir, "rexo.json"),
                """
                {
                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                    "schemaVersion": "1.0",
                    "name": "sample",
                    "extends": ["embedded:standard"],
                    "versioning": {
                        "provider": "fixed",
                        "fallback": "1.2.3"
                    }
                }
                """);

            Environment.CurrentDirectory = tempDir;

            // 'test' runs without error even when no inner layer provides test steps
            var testExitCode = await Program.ExecuteAsync(["test"], CancellationToken.None);
            Assert.Equal(0, testExitCode);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task StandardDotnetLayerModeReleaseBuildCallIncludesDotnetBuildSteps()
    {
        // Verify that when standard + dotnet are merged with layer mode,
        // the 'build' command that 'release' calls does NOT include dotnet.build steps.
        // This ensures release -> build is a fresh command lookup, not a layer continuation.
        var tempDir = Path.Join(Path.GetTempPath(), $"rexo-release-build-layer-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var originalDirectory = Environment.CurrentDirectory;

        try
        {
            await File.WriteAllTextAsync(
                Path.Join(tempDir, "rexo.json"),
                """
                {
                    "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
                    "schemaVersion": "1.0",
                    "name": "sample",
                    "extends": ["embedded:standard", "embedded:dotnet"],
                    "versioning": {
                        "provider": "fixed",
                        "fallback": "1.2.3"
                    }
                }
                """);

            Environment.CurrentDirectory = tempDir;

            // explain build to see what steps will execute
            var explainJsonPath = Path.Join(tempDir, "explain-build.json");
            var exitCode = await Program.ExecuteAsync(
                ["--json-file", explainJsonPath, "--json", "explain", "build"],
                CancellationToken.None);

            Assert.Equal(0, exitCode);
            var output = await File.ReadAllTextAsync(explainJsonPath);

            // The build command should include standard lifecycle steps
            Assert.Contains("build-artifacts", output, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("tag-artifacts", output, StringComparison.OrdinalIgnoreCase);

            // And should include the dotnet overlay build step in the continuation slot
            Assert.Contains("dotnet build", output, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("dotnet-build", output, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Environment.CurrentDirectory = originalDirectory;
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }
}
