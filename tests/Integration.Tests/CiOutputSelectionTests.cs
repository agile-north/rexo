namespace Rexo.Integration.Tests;

using System.Globalization;
using System.Text.Json;
using Rexo.Cli;

[Collection("IntegrationSequential")]
public sealed class CiOutputSelectionTests
{
    private static readonly string[] EnvironmentNames =
    [
        "CI",
        "GITHUB_ACTIONS",
        "GITHUB_EVENT_NAME",
        "GITHUB_REPOSITORY",
        "GITHUB_REF",
        "GITHUB_REF_NAME",
        "GITHUB_REF_TYPE",
        "GITHUB_RUN_ID",
        "GITHUB_ENV",
        "GITHUB_OUTPUT",
        "TF_BUILD",
        "BUILD_BUILDID",
        "BUILD_SOURCEBRANCH",
        "BUILD_REASON",
        "GITLAB_CI",
        "BITBUCKET_BUILD_NUMBER",
        "REXO_AUTOMATION_CONTEXT",
        "REXO_AUTOMATION_JOB_ID",
        "REXO_AUTOMATION_RUN_NUMBER",
        "REXO_AUTOMATION_JOB_NAME",
        "REXO_AUTOMATION_WORKFLOW_NAME",
        "REXO_AUTOMATION_ACTOR",
        "REXO_AUTOMATION_JOB_URL",
    ];

    [Theory]
    [InlineData("awx", null, true, "stdout")]
    [InlineData("ansible", null, true, "silent")]
    [InlineData("ansible", "auto", true, "silent")]
    [InlineData("local", null, true, "silent")]
    [InlineData("awx", null, false, "silent")]
    [InlineData("ansible", "generic", true, "stdout")]
    [InlineData("github-actions", null, true, "github-file")]
    [InlineData("azure-devops", null, true, "azure-stdout")]
    public async Task CliSelectsAndEmitsConfiguredAutomaticOrExplicitCiOutput(
        string context,
        string? configuredProvider,
        bool emit,
        string expectedEmission)
    {
        using var environment = new TestEnvironmentScope(EnvironmentNames);
        var repository = Path.Join(Path.GetTempPath(), $"rexo-ci-output-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repository);
        var originalDirectory = Environment.CurrentDirectory;
        var originalOut = Console.Out;
        var originalError = Console.Error;

        try
        {
            await WriteConfigurationAsync(repository, configuredProvider, emit);
            Environment.CurrentDirectory = repository;
            SetContextEnvironment(context);
            string? githubEnv = null;
            if (context == "github-actions")
            {
                githubEnv = Path.Join(repository, "github.env");
                await File.WriteAllTextAsync(githubEnv, string.Empty);
                Environment.SetEnvironmentVariable("GITHUB_ENV", githubEnv);
            }

            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            using var stderr = new StringWriter(CultureInfo.InvariantCulture);
            Console.SetOut(stdout);
            Console.SetError(stderr);

            var resultPath = Path.Join(repository, "artifacts", "result.json");
            var exitCode = await Program.ExecuteAsync(
                ["--quiet", "--json-file", resultPath, "version"],
                CancellationToken.None);

            Assert.Equal(0, exitCode);
            Assert.True(string.IsNullOrWhiteSpace(stderr.ToString()));
            Assert.True(File.Exists(resultPath));
            Assert.True(File.Exists(resultPath.Replace(".json", "-manifest.json", StringComparison.OrdinalIgnoreCase)));

            switch (expectedEmission)
            {
                case "stdout":
                    Assert.Contains("REXO_CI_PROVIDER=", stdout.ToString(), StringComparison.Ordinal);
                    break;
                case "azure-stdout":
                    Assert.Contains("##vso[task.setvariable variable=REXO_CI_PROVIDER]azure-devops",
                        stdout.ToString(), StringComparison.Ordinal);
                    break;
                case "github-file":
                    Assert.NotNull(githubEnv);
                    var githubContents = await File.ReadAllTextAsync(githubEnv);
                    Assert.Contains("REXO_CI_PROVIDER=github-actions", githubContents, StringComparison.Ordinal);
                    Assert.True(string.IsNullOrWhiteSpace(stdout.ToString()));
                    break;
                default:
                    Assert.True(string.IsNullOrWhiteSpace(stdout.ToString()));
                    break;
            }

            if (context == "awx" && emit)
            {
                Assert.Contains("REXO_CI_PROVIDER=awx", stdout.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain("[warn]", stdout.ToString(), StringComparison.OrdinalIgnoreCase);
            }

            if (context == "ansible" && configuredProvider is null)
            {
                Assert.True(string.IsNullOrWhiteSpace(stdout.ToString()));
            }
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            Environment.CurrentDirectory = originalDirectory;
            DeleteDirectory(repository);
        }
    }

    [Fact]
    public async Task UnsafeAutomationMetadataCannotInjectCiOutputLinesOrTerminalControls()
    {
        using var environment = new TestEnvironmentScope(EnvironmentNames);
        var repository = Path.Join(Path.GetTempPath(), $"rexo-unsafe-ci-output-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repository);
        var originalDirectory = Environment.CurrentDirectory;
        var originalOut = Console.Out;
        var originalError = Console.Error;

        try
        {
            await WriteConfigurationAsync(repository, configuredProvider: null, emit: true);
            Environment.CurrentDirectory = repository;
            Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "awx");
            Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_ID", "1234");
            Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_NAME", "unsafe\nINJECTED=1");
            Environment.SetEnvironmentVariable("REXO_AUTOMATION_WORKFLOW_NAME", "unsafe\u2028INJECTED=2");
            Environment.SetEnvironmentVariable("REXO_AUTOMATION_ACTOR", "unsafe\u001bcontrol");
            Environment.SetEnvironmentVariable("REXO_AUTOMATION_RUN_NUMBER", "unsafe\rINJECTED=3");

            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            using var stderr = new StringWriter(CultureInfo.InvariantCulture);
            Console.SetOut(stdout);
            Console.SetError(stderr);

            var resultPath = Path.Join(repository, "artifacts", "result.json");
            var exitCode = await Program.ExecuteAsync(
                ["--quiet", "--json-file", resultPath, "version"],
                CancellationToken.None);

            Assert.Equal(0, exitCode);
            Assert.True(string.IsNullOrWhiteSpace(stderr.ToString()));
            Assert.Contains("REXO_CI_PROVIDER=awx", stdout.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("INJECTED=", stdout.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("\u001b", stdout.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("\u2028", stdout.ToString(), StringComparison.Ordinal);

            var manifestPath = resultPath.Replace(".json", "-manifest.json", StringComparison.OrdinalIgnoreCase);
            using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath));
            Assert.Null(manifest.RootElement.GetProperty("CiWorkflowName").GetString());
            Assert.Null(manifest.RootElement.GetProperty("CiActor").GetString());
            Assert.Equal("1234", manifest.RootElement.GetProperty("CiRunNumber").GetString());
            Assert.All(stdout.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries),
                line => Assert.StartsWith("REXO_", line, StringComparison.Ordinal));
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            Environment.CurrentDirectory = originalDirectory;
            DeleteDirectory(repository);
        }
    }

    private static async Task WriteConfigurationAsync(
        string repository,
        string? configuredProvider,
        bool emit)
    {
        var providerProperty = configuredProvider is null
            ? string.Empty
            : $"\"provider\": \"{configuredProvider}\",";
        var config = $$"""
            {
              "$schema": "https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json",
              "schemaVersion": "1.0",
              "name": "ci-output-selection-test",
              "outputs": {
                "command": { "stdout": false },
                "ci": {
                  {{providerProperty}}
                  "emit": {{emit.ToString().ToLowerInvariant()}},
                  "scope": "safe"
                }
              }
            }
            """;
        await File.WriteAllTextAsync(Path.Join(repository, "rexo.json"), config);
    }

    private static void SetContextEnvironment(string context)
    {
        switch (context)
        {
            case "awx":
                Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "awx");
                break;
            case "ansible":
                Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "ansible");
                break;
            case "github-actions":
                Environment.SetEnvironmentVariable("GITHUB_ACTIONS", "true");
                Environment.SetEnvironmentVariable("GITHUB_RUN_ID", "1234");
                Environment.SetEnvironmentVariable("GITHUB_REPOSITORY", "agile-north/rexo");
                break;
            case "azure-devops":
                Environment.SetEnvironmentVariable("TF_BUILD", "True");
                Environment.SetEnvironmentVariable("BUILD_BUILDID", "1234");
                break;
            case "local":
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(context));
        }
    }

    private static void DeleteDirectory(string path)
    {
        if (Directory.Exists(path))
        {
            Directory.Delete(path, recursive: true);
        }
    }

    private sealed class TestEnvironmentScope : IDisposable
    {
        private readonly Dictionary<string, string?> _originalValues = new(StringComparer.OrdinalIgnoreCase);

        public TestEnvironmentScope(IEnumerable<string> names)
        {
            foreach (var name in names)
            {
                _originalValues[name] = Environment.GetEnvironmentVariable(name);
                Environment.SetEnvironmentVariable(name, null);
            }
        }

        public void Dispose()
        {
            foreach (var (name, value) in _originalValues)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
        }
    }
}
