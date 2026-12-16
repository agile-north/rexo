namespace Rexo.Integration.Tests;

using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Rexo.Cli;
using Rexo.Core.Models;

[Collection("IntegrationSequential")]
public sealed class AutomationContextCliTests
{
    private const string SyntheticIndividualAwx = "synthetic-awx-individual";
    private const string SyntheticIndividualAnsible = "synthetic-ansible-individual";
    private const string SyntheticCiOrder = "synthetic-ci-order";
    private const string SyntheticLocalOrder = "synthetic-local-order";
    private const string SyntheticAwxFallback = "synthetic-awx-fallback";
    private const string SyntheticAnsibleFallback = "synthetic-ansible-fallback";
    private const string SyntheticPartialFallback = "synthetic-partial-fallback";

    private static readonly string[] EnvironmentNames =
    [
        "CI",
        "GITHUB_ACTIONS",
        "GITHUB_EVENT_NAME",
        "GITHUB_REF",
        "GITHUB_REF_NAME",
        "GITHUB_REF_TYPE",
        "GITHUB_ENV",
        "GITHUB_OUTPUT",
        "TF_BUILD",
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
        "APP_API_KEY",
        "APP_INDIVIDUAL_KEY",
        "APP_INDIVIDUAL_DOTENV_SECRET",
        "REXO_TEST_ITEM_AWX",
        "REXO_TEST_ITEM_ANSIBLE",
        "REXO_TEST_RUNTIME_AWX_RUNTIME_KEY",
        "REXO_TEST_RUNTIME_ANSIBLE_RUNTIME_KEY",
        "REXO_TEST_ORDER_CI_ORDERED_KEY",
        "REXO_TEST_ORDER_AWX_ORDERED_KEY",
        "REXO_TEST_ORDER_LOCAL_ORDERED_KEY",
        "REXO_TEST_ORDER_ANSIBLE_ORDERED_KEY",
        "REXO_TEST_FALLBACK_CI_API_KEY",
        "REXO_TEST_FALLBACK_CI_MISSING",
        "REXO_TEST_FALLBACK_AWX_API_KEY",
        "REXO_TEST_FALLBACK_AWX_MISSING",
        "REXO_TEST_FALLBACK_LOCAL_API_KEY",
        "REXO_TEST_FALLBACK_LOCAL_MISSING",
        "REXO_TEST_FALLBACK_ANSIBLE_API_KEY",
        "REXO_TEST_FALLBACK_ANSIBLE_MISSING",
        "APP_OPTIONAL_TOKEN",
        "REXO_FILE_ONLY_UNRELATED",
        "APP_REGION",
        "REXO_UNRELATED_AMBIENT",
        "REXO_TEST_PROVIDER_BOOTSTRAP",
    ];

    [Theory]
    [InlineData("awx", true, "awx")]
    [InlineData("ansible", false, "ansible")]
    public async Task CliPipelineDetectsAutomationContextResolvesSecretsAndWritesRunManifest(
        string context,
        bool expectedIsCi,
        string expectedProvider)
    {
        using var environment = new TestEnvironmentScope(EnvironmentNames);
        var repository = await CreateRepositoryAsync(BuildAutomationConfig(), CreateVerificationScript(context, sentinel: false));
        var originalDirectory = Environment.CurrentDirectory;
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var resultPath = Path.Join(repository, "artifacts", "result.json");

        try
        {
            SetAutomationEnvironment(context, includeCompleteFallback: true);
            Environment.CurrentDirectory = repository;
            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            using var stderr = new StringWriter(CultureInfo.InvariantCulture);
            Console.SetOut(stdout);
            Console.SetError(stderr);

            var exitCode = await Program.ExecuteAsync(
                ["--quiet", "--json-file", resultPath, "test-automation"],
                CancellationToken.None);

            Assert.Equal(0, exitCode);
            Assert.True(string.IsNullOrWhiteSpace(stderr.ToString()));

            var resultJson = await File.ReadAllTextAsync(resultPath);
            var manifestPath = resultPath.Replace(".json", "-manifest.json", StringComparison.OrdinalIgnoreCase);
            var manifestJson = await File.ReadAllTextAsync(manifestPath);
            using var result = JsonDocument.Parse(resultJson);
            using var manifest = JsonDocument.Parse(manifestJson);
            var resultRoot = result.RootElement;
            var manifestRoot = manifest.RootElement;

            Assert.True(resultRoot.GetProperty("Success").GetBoolean());
            Assert.Equal(0, resultRoot.GetProperty("ExitCode").GetInt32());
            if (context == "awx")
            {
                Assert.Contains("REXO_CI_PROVIDER=awx", stdout.ToString(), StringComparison.Ordinal);
            }
            else
            {
                Assert.DoesNotContain("REXO_CI_PROVIDER=", stdout.ToString(), StringComparison.Ordinal);
            }
            Assert.Equal(expectedProvider, manifestRoot.GetProperty("CiProvider").GetString());
            Assert.Equal(expectedIsCi, manifestRoot.GetProperty("IsCi").GetBoolean());
            Assert.Equal("1234", manifestRoot.GetProperty("CiBuildId").GetString());
            Assert.Equal("run-override", manifestRoot.GetProperty("CiRunNumber").GetString());
            Assert.Equal("Explicit Rexo Workflow", manifestRoot.GetProperty("CiWorkflowName").GetString());
            Assert.Equal("integration-test-user", manifestRoot.GetProperty("CiActor").GetString());
            Assert.Equal("https://controller.example/jobs/1234#details", manifestRoot.GetProperty("CiBuildUrl").GetString());
            Assert.Equal("integration-test", manifestRoot.GetProperty("Branch").GetString());
            Assert.Equal(await RunGitAsync(repository, "rev-parse", "HEAD"), manifestRoot.GetProperty("CommitSha").GetString());
            Assert.True(manifestRoot.GetProperty("Success").GetBoolean());
            Assert.Single(manifestRoot.GetProperty("Steps").EnumerateArray());
            Assert.Contains("PASS: synthetic credentials verified.", stdout.ToString(), StringComparison.Ordinal);

            foreach (var secret in SyntheticCredentialValues)
            {
                Assert.DoesNotContain(secret, stdout.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain(secret, resultJson, StringComparison.Ordinal);
                Assert.DoesNotContain(secret, manifestJson, StringComparison.Ordinal);
            }

        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            Environment.CurrentDirectory = originalDirectory;
            DeleteRepository(repository);
        }
    }

    [Theory]
    [InlineData("awx", true)]
    [InlineData("ansible", false)]
    public async Task AutomaticSecretsOptionalMembersAndRuntimeIsolationWorkTogether(
        string context,
        bool expectedIsCi)
    {
        using var environment = new TestEnvironmentScope(EnvironmentNames);
        var repository = await CreateRepositoryAsync(
            BuildCombinedConfig(),
            CreateIsolationVerificationScript(context));
        var originalDirectory = Environment.CurrentDirectory;
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var resultPath = Path.Join(repository, "artifacts", "combined.json");

        try
        {
            SetCombinedAutomationEnvironment(context);
            await File.WriteAllTextAsync(
                Path.Join(repository, ".env"),
                """
                APP_INDIVIDUAL_KEY=synthetic-dotenv-individual-root
                APP_API_KEY=synthetic-dotenv-api-root
                APP_OPTIONAL_TOKEN=synthetic-dotenv-optional-root
                REXO_FILE_ONLY_UNRELATED=synthetic-dotenv-unrelated-root
                """);
            await File.WriteAllTextAsync(
                Path.Join(repository, ".rexo", ".env"),
                """
                APP_INDIVIDUAL_KEY=synthetic-dotenv-individual-rexo
                APP_API_KEY=synthetic-dotenv-api-rexo
                APP_OPTIONAL_TOKEN=synthetic-dotenv-optional-rexo
                REXO_FILE_ONLY_UNRELATED=synthetic-dotenv-unrelated-rexo
                """);
            Environment.CurrentDirectory = repository;
            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            using var stderr = new StringWriter(CultureInfo.InvariantCulture);
            Console.SetOut(stdout);
            Console.SetError(stderr);

            var exitCode = await Program.ExecuteAsync(
                ["--quiet", "--json-file", resultPath, "test-combined"],
                CancellationToken.None);

            Assert.Equal(0, exitCode);
            Assert.True(string.IsNullOrWhiteSpace(stderr.ToString()));

            var resultJson = await File.ReadAllTextAsync(resultPath);
            var manifestJson = await File.ReadAllTextAsync(
                resultPath.Replace(".json", "-manifest.json", StringComparison.OrdinalIgnoreCase));
            using var result = JsonDocument.Parse(resultJson);
            using var manifest = JsonDocument.Parse(manifestJson);

            Assert.True(result.RootElement.GetProperty("Success").GetBoolean());
            Assert.Equal(context, manifest.RootElement.GetProperty("CiProvider").GetString());
            Assert.Equal(expectedIsCi, manifest.RootElement.GetProperty("IsCi").GetBoolean());
            Assert.Equal("integration-test", manifest.RootElement.GetProperty("Branch").GetString());
            Assert.Equal(
                await RunGitAsync(repository, "rev-parse", "HEAD"),
                manifest.RootElement.GetProperty("CommitSha").GetString());
            Assert.Contains("PASS: isolated automatic secret verified.", stdout.ToString(), StringComparison.Ordinal);

            foreach (var secret in new[]
            {
                "synthetic-combined-api-key",
                "synthetic-combined-individual-secret",
                "synthetic-provider-bootstrap",
                "synthetic-dotenv-individual-root",
                "synthetic-dotenv-individual-rexo",
                "synthetic-dotenv-api-root",
                "synthetic-dotenv-api-rexo",
                "synthetic-dotenv-optional-root",
                "synthetic-dotenv-optional-rexo",
                "synthetic-dotenv-unrelated-root",
                "synthetic-dotenv-unrelated-rexo",
            })
            {
                Assert.DoesNotContain(secret, stdout.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain(secret, stderr.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain(secret, resultJson, StringComparison.Ordinal);
                Assert.DoesNotContain(secret, manifestJson, StringComparison.Ordinal);
            }
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            Environment.CurrentDirectory = originalDirectory;
            DeleteRepository(repository);
        }
    }

    [Fact]
    public async Task MissingRequiredCollectionMemberFailsCliBeforeNativeExecutionWithoutLeakingValues()
    {
        using var environment = new TestEnvironmentScope(EnvironmentNames);
        var repository = await CreateRepositoryAsync(BuildAutomationConfig(), CreateVerificationScript("awx", sentinel: true));
        var originalDirectory = Environment.CurrentDirectory;
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var resultPath = Path.Join(repository, "artifacts", "failure.json");

        try
        {
            SetAutomationEnvironment("awx", includeCompleteFallback: false);
            Environment.CurrentDirectory = repository;
            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            using var stderr = new StringWriter(CultureInfo.InvariantCulture);
            Console.SetOut(stdout);
            Console.SetError(stderr);

            var exitCode = await Program.ExecuteAsync(
                ["--quiet", "--json-file", resultPath, "test-automation"],
                CancellationToken.None);

            Assert.NotEqual(0, exitCode);
            Assert.False(File.Exists(Path.Join(repository, "child-ran.txt")));
            var resultJson = await File.ReadAllTextAsync(resultPath);
            var manifestJson = await File.ReadAllTextAsync(
                resultPath.Replace(".json", "-manifest.json", StringComparison.OrdinalIgnoreCase));
            using var result = JsonDocument.Parse(resultJson);
            using var manifest = JsonDocument.Parse(manifestJson);

            Assert.False(result.RootElement.GetProperty("Success").GetBoolean());
            Assert.NotEqual(0, result.RootElement.GetProperty("ExitCode").GetInt32());
            Assert.False(manifest.RootElement.GetProperty("Success").GetBoolean());
            Assert.Equal("awx", manifest.RootElement.GetProperty("CiProvider").GetString());
            Assert.Contains("MISSING", resultJson, StringComparison.Ordinal);
            var consoleOutput = $"{stdout}{stderr}";
            foreach (var secret in SyntheticCredentialValues)
            {
                Assert.DoesNotContain(secret, consoleOutput, StringComparison.Ordinal);
                Assert.DoesNotContain(secret, resultJson, StringComparison.Ordinal);
                Assert.DoesNotContain(secret, manifestJson, StringComparison.Ordinal);
            }
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            Environment.CurrentDirectory = originalDirectory;
            DeleteRepository(repository);
        }
    }

    [Fact]
    public async Task RepositoryDotEnvCannotActivateAutomationContextButStillProvidesSecretFallback()
    {
        using var environment = new TestEnvironmentScope(EnvironmentNames);
        var repository = await CreateRepositoryAsync(BuildDotEnvConfig(), CreateDotEnvVerificationScript());
        var originalDirectory = Environment.CurrentDirectory;
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var resultPath = Path.Join(repository, "artifacts", "dotenv.json");

        try
        {
            await File.WriteAllTextAsync(
                Path.Join(repository, ".env"),
                "REXO_AUTOMATION_CONTEXT=awx\nAPP_API_KEY=synthetic-dotenv-secret\n");
            Environment.CurrentDirectory = repository;
            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            using var stderr = new StringWriter(CultureInfo.InvariantCulture);
            Console.SetOut(stdout);
            Console.SetError(stderr);

            var exitCode = await Program.ExecuteAsync(
                ["--quiet", "--json-file", resultPath, "test-dotenv"],
                CancellationToken.None);

            Assert.Equal(0, exitCode);
            Assert.True(string.IsNullOrWhiteSpace(stderr.ToString()));
            var resultJson = await File.ReadAllTextAsync(resultPath);
            var manifestJson = await File.ReadAllTextAsync(
                resultPath.Replace(".json", "-manifest.json", StringComparison.OrdinalIgnoreCase));
            using var manifest = JsonDocument.Parse(manifestJson);

            Assert.Null(manifest.RootElement.GetProperty("CiProvider").GetString());
            Assert.False(manifest.RootElement.GetProperty("IsCi").GetBoolean());
            Assert.DoesNotContain("REXO_CI_PROVIDER=", stdout.ToString(), StringComparison.Ordinal);
            Assert.Contains("PASS: dotenv secret verified.", stdout.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-dotenv-secret", stdout.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-dotenv-secret", stderr.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-dotenv-secret", resultJson, StringComparison.Ordinal);
            Assert.DoesNotContain("synthetic-dotenv-secret", manifestJson, StringComparison.Ordinal);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            Environment.CurrentDirectory = originalDirectory;
            DeleteRepository(repository);
        }
    }

    [Fact]
    public async Task DisabledRepositoryDotEnvDoesNotResolveRequiredIndividualSecret()
    {
        using var environment = new TestEnvironmentScope(EnvironmentNames);
        var repository = await CreateRepositoryAsync(
            BuildDotEnvConfig(loadFiles: false, requireIndividualFromDotEnv: true),
            CreateDotEnvVerificationScript(sentinel: true));
        var originalDirectory = Environment.CurrentDirectory;
        var originalOut = Console.Out;
        var originalError = Console.Error;
        var resultPath = Path.Join(repository, "artifacts", "dotenv-disabled.json");

        try
        {
            await File.WriteAllTextAsync(
                Path.Join(repository, ".env"),
                """
                REXO_AUTOMATION_CONTEXT=awx
                APP_INDIVIDUAL_DOTENV_SECRET=synthetic-individual-dotenv-secret
                """);
            await File.WriteAllTextAsync(
                Path.Join(repository, ".rexo", ".env"),
                "APP_INDIVIDUAL_DOTENV_SECRET=synthetic-nested-individual-dotenv-secret\n");
            Environment.CurrentDirectory = repository;
            using var stdout = new StringWriter(CultureInfo.InvariantCulture);
            using var stderr = new StringWriter(CultureInfo.InvariantCulture);
            Console.SetOut(stdout);
            Console.SetError(stderr);

            var exitCode = await Program.ExecuteAsync(
                ["--quiet", "--json-file", resultPath, "test-dotenv"],
                CancellationToken.None);

            Assert.NotEqual(0, exitCode);
            Assert.False(File.Exists(Path.Join(repository, "child-ran.txt")));
            var resultJson = await File.ReadAllTextAsync(resultPath);
            var manifestJson = await File.ReadAllTextAsync(
                resultPath.Replace(".json", "-manifest.json", StringComparison.OrdinalIgnoreCase));
            using var result = JsonDocument.Parse(resultJson);
            using var manifest = JsonDocument.Parse(manifestJson);

            Assert.False(result.RootElement.GetProperty("Success").GetBoolean());
            Assert.Equal(9, result.RootElement.GetProperty("ExitCode").GetInt32());
            Assert.Equal(
                ErrorCodes.SecretResolutionFailed,
                result.RootElement.GetProperty("Outputs").GetProperty("errorCode").GetString());
            var structuredError = Assert.Single(
                result.RootElement.GetProperty("StructuredErrors").EnumerateArray());
            Assert.Equal(ErrorCodes.SecretResolutionFailed, structuredError.GetProperty("Code").GetString());
            Assert.Equal(
                "secrets.items.individualFromDotEnv",
                structuredError.GetProperty("Source").GetString());
            Assert.Contains(
                "individualFromDotEnv",
                structuredError.GetProperty("Message").GetString() ?? string.Empty,
                StringComparison.Ordinal);
            Assert.Equal(0, result.RootElement.GetProperty("Steps").GetArrayLength());
            Assert.Null(manifest.RootElement.GetProperty("CiProvider").GetString());
            Assert.False(manifest.RootElement.GetProperty("IsCi").GetBoolean());
            foreach (var value in new[]
            {
                "synthetic-individual-dotenv-secret",
                "synthetic-nested-individual-dotenv-secret",
            })
            {
                Assert.DoesNotContain(value, stdout.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain(value, stderr.ToString(), StringComparison.Ordinal);
                Assert.DoesNotContain(value, resultJson, StringComparison.Ordinal);
                Assert.DoesNotContain(value, manifestJson, StringComparison.Ordinal);
            }
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
            Environment.CurrentDirectory = originalDirectory;
            DeleteRepository(repository);
        }
    }

    private static IReadOnlyList<string> SyntheticCredentialValues =>
    [
        SyntheticIndividualAwx,
        SyntheticIndividualAnsible,
        "synthetic-awx-runtime",
        "synthetic-ansible-runtime",
        SyntheticCiOrder,
        "synthetic-awx-order",
        SyntheticLocalOrder,
        "synthetic-ansible-order",
        SyntheticAwxFallback,
        SyntheticAnsibleFallback,
        SyntheticPartialFallback,
        "synthetic-local-partial",
        "synthetic-ci-missing",
        "synthetic-awx-missing",
        "synthetic-local-missing",
        "synthetic-ansible-missing",
    ];

    private static string BuildAutomationConfig() =>
        $$"""
        $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
        schemaVersion: "1.0"
        name: automation-context-cli-test
        outputs:
          ci:
            emit: true
        secrets:
          items:
            individual:
              providerChain:
                - provider: awx
                  runtime: awx
                  selector: REXO_TEST_ITEM_AWX
                - provider: ansible
                  runtime: ansible
                  selector: REXO_TEST_ITEM_ANSIBLE
              mapToEnv: INDIVIDUAL_KEY
          collections:
            runtime:
              required: true
              mapToEnv: true
              providerChain:
                - provider: awx
                  runtime: awx
                  prefix: REXO_TEST_RUNTIME_AWX_
                  stripPrefix: true
                  include: [REXO_TEST_RUNTIME_AWX_RUNTIME_KEY]
                - provider: ansible
                  runtime: ansible
                  prefix: REXO_TEST_RUNTIME_ANSIBLE_
                  stripPrefix: true
                  include: [REXO_TEST_RUNTIME_ANSIBLE_RUNTIME_KEY]
            ordered:
              required: true
              mapToEnv: true
              providerChain:
                - provider: env
                  runtime: ci
                  prefix: REXO_TEST_ORDER_CI_
                  stripPrefix: true
                  include: [REXO_TEST_ORDER_CI_ORDERED_KEY]
                - provider: awx
                  runtime: awx
                  prefix: REXO_TEST_ORDER_AWX_
                  stripPrefix: true
                  include: [REXO_TEST_ORDER_AWX_ORDERED_KEY]
                - provider: env
                  runtime: local
                  prefix: REXO_TEST_ORDER_LOCAL_
                  stripPrefix: true
                  include: [REXO_TEST_ORDER_LOCAL_ORDERED_KEY]
                - provider: ansible
                  runtime: ansible
                  prefix: REXO_TEST_ORDER_ANSIBLE_
                  stripPrefix: true
                  include: [REXO_TEST_ORDER_ANSIBLE_ORDERED_KEY]
            fallback:
              required: true
              mapToEnv: true
              providerChain:
                - provider: env
                  runtime: ci
                  prefix: REXO_TEST_FALLBACK_CI_
                  stripPrefix: true
                  include: [REXO_TEST_FALLBACK_CI_API_KEY, REXO_TEST_FALLBACK_CI_MISSING]
                - provider: awx
                  runtime: awx
                  prefix: REXO_TEST_FALLBACK_AWX_
                  stripPrefix: true
                  include: [REXO_TEST_FALLBACK_AWX_API_KEY, REXO_TEST_FALLBACK_AWX_MISSING]
                - provider: env
                  runtime: local
                  prefix: REXO_TEST_FALLBACK_LOCAL_
                  stripPrefix: true
                  include: [REXO_TEST_FALLBACK_LOCAL_API_KEY, REXO_TEST_FALLBACK_LOCAL_MISSING]
                - provider: ansible
                  runtime: ansible
                  prefix: REXO_TEST_FALLBACK_ANSIBLE_
                  stripPrefix: true
                  include: [REXO_TEST_FALLBACK_ANSIBLE_API_KEY, REXO_TEST_FALLBACK_ANSIBLE_MISSING]
        commands:
          test-automation:
            requiredSecrets: [individual, RUNTIME_KEY, ORDERED_KEY, API_KEY, MISSING]
            steps:
              - run: {{(OperatingSystem.IsWindows() ? "verify.cmd" : "sh verify.sh")}}
        """;

    private static string BuildDotEnvConfig(
        bool loadFiles = true,
        bool requireIndividualFromDotEnv = false) =>
        $$"""
        $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
        schemaVersion: "1.0"
        name: dotenv-context-cli-test
        runtime:
          environment:
            loadFiles: {{loadFiles.ToString().ToLowerInvariant()}}
        outputs:
          ci:
            emit: true
        secrets:
          collections:
            application:
              required: {{(!requireIndividualFromDotEnv).ToString().ToLowerInvariant()}}
              providerChain:
                - provider: env
                  runtime: local
                  prefix: APP_
                  stripPrefix: true
                  include: [APP_API_KEY]
              mapToEnv: true
          items:
            individualFromDotEnv:
              env: APP_INDIVIDUAL_DOTENV_SECRET
              required: false
              mapToEnv: INDIVIDUAL_DOTENV_SECRET
        commands:
          test-dotenv:
            requiredSecrets: {{(requireIndividualFromDotEnv ? "[individualFromDotEnv]" : "[API_KEY]")}}
            steps:
              - run: {{(OperatingSystem.IsWindows() ? "verify-dotenv.cmd" : "sh verify-dotenv.sh")}}
        """;

    private static string BuildCombinedConfig() =>
        $$"""
        $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
        schemaVersion: "1.0"
        name: combined-runtime-secrets-test
        runtime:
          environment:
            loadFiles: false
            inherit: false
            allow: [REXO_AUTOMATION_CONTEXT, APP_REGION]
        secrets:
          defaults:
            provider: auto
          collections:
            application:
              prefix: APP_
              stripPrefix: true
              include: [APP_API_KEY, APP_OPTIONAL_TOKEN]
              optional: [APP_OPTIONAL_TOKEN]
              mapToEnv: true
          items:
            individualApiKey:
              env: APP_INDIVIDUAL_KEY
              mapToEnv: INDIVIDUAL_API_KEY
        commands:
          test-combined:
            requiredSecrets: [API_KEY, individualApiKey]
            steps:
              - run: {{(OperatingSystem.IsWindows() ? "verify.cmd" : "sh verify.sh")}}
        """;

    private static string CreateVerificationScript(string context, bool sentinel)
    {
        if (OperatingSystem.IsWindows())
        {
            return $$"""
            @echo off
            {{(sentinel ? "echo ran>child-ran.txt" : string.Empty)}}
            if not "%REXO_AUTOMATION_CONTEXT%"=="{{context}}" exit /b 30
            if not "%INDIVIDUAL_KEY%"=="{{(context == "awx" ? SyntheticIndividualAwx : SyntheticIndividualAnsible)}}" exit /b 31
            if not "%RUNTIME_KEY%"=="{{(context == "awx" ? "synthetic-awx-runtime" : "synthetic-ansible-runtime")}}" exit /b 32
            if not "%ORDERED_KEY%"=="{{(context == "awx" ? SyntheticCiOrder : SyntheticLocalOrder)}}" exit /b 33
            if not "%API_KEY%"=="{{(context == "awx" ? SyntheticAwxFallback : SyntheticAnsibleFallback)}}" exit /b 34
            if not "%MISSING%"=="{{(context == "awx" ? "synthetic-awx-missing" : "synthetic-ansible-missing")}}" exit /b 35
            echo PASS: synthetic credentials verified.
            """;
        }

        return $$"""
            #!/bin/sh
            set -eu
            {{(sentinel ? "printf '%s\\n' ran > child-ran.txt" : string.Empty)}}
            [ "${REXO_AUTOMATION_CONTEXT:-}" = "{{context}}" ]
            [ "${INDIVIDUAL_KEY:-}" = "{{(context == "awx" ? SyntheticIndividualAwx : SyntheticIndividualAnsible)}}" ]
            [ "${RUNTIME_KEY:-}" = "{{(context == "awx" ? "synthetic-awx-runtime" : "synthetic-ansible-runtime")}}" ]
            [ "${ORDERED_KEY:-}" = "{{(context == "awx" ? SyntheticCiOrder : SyntheticLocalOrder)}}" ]
            [ "${API_KEY:-}" = "{{(context == "awx" ? SyntheticAwxFallback : SyntheticAnsibleFallback)}}" ]
            [ "${MISSING:-}" = "{{(context == "awx" ? "synthetic-awx-missing" : "synthetic-ansible-missing")}}" ]
            printf '%s\n' 'PASS: synthetic credentials verified.'
            """;
    }

    private static string CreateIsolationVerificationScript(string context)
    {
        if (OperatingSystem.IsWindows())
        {
            return $$"""
            @echo off
            if not "%REXO_AUTOMATION_CONTEXT%"=="{{context}}" exit /b 30
            if not "%API_KEY%"=="synthetic-combined-api-key" exit /b 31
            if not "%APP_REGION%"=="synthetic-allowed-region" exit /b 32
            if not "%INDIVIDUAL_API_KEY%"=="synthetic-combined-individual-secret" exit /b 33
            if defined APP_API_KEY exit /b 34
            if defined APP_INDIVIDUAL_KEY exit /b 35
            if defined OPTIONAL_TOKEN exit /b 36
            if defined APP_OPTIONAL_TOKEN exit /b 37
            if defined REXO_FILE_ONLY_UNRELATED exit /b 38
            if defined REXO_UNRELATED_AMBIENT exit /b 39
            if defined REXO_TEST_PROVIDER_BOOTSTRAP exit /b 40
            echo PASS: isolated automatic secret verified.
            """;
        }

        return $$"""
            #!/bin/sh
            set -eu
            [ "${REXO_AUTOMATION_CONTEXT:-}" = "{{context}}" ]
            [ "${API_KEY:-}" = "synthetic-combined-api-key" ]
            [ "${APP_REGION:-}" = "synthetic-allowed-region" ]
            [ "${INDIVIDUAL_API_KEY:-}" = "synthetic-combined-individual-secret" ]
            [ -z "${APP_API_KEY+x}" ]
            [ -z "${APP_INDIVIDUAL_KEY+x}" ]
            [ -z "${OPTIONAL_TOKEN+x}" ]
            [ -z "${APP_OPTIONAL_TOKEN+x}" ]
            [ -z "${REXO_FILE_ONLY_UNRELATED+x}" ]
            [ -z "${REXO_UNRELATED_AMBIENT+x}" ]
            [ -z "${REXO_TEST_PROVIDER_BOOTSTRAP+x}" ]
            printf '%s\n' 'PASS: isolated automatic secret verified.'
            """;
    }

    private static string CreateDotEnvVerificationScript(bool sentinel = false) =>
        OperatingSystem.IsWindows()
            ? $$"""
              @echo off
              {{(sentinel ? "echo ran>child-ran.txt" : string.Empty)}}
              if not "%REXO_AUTOMATION_CONTEXT%"=="awx" exit /b 30
              if not "%API_KEY%"=="synthetic-dotenv-secret" exit /b 31
              echo PASS: dotenv secret verified.
              """
            : $$"""
              #!/bin/sh
              set -eu
              {{(sentinel ? "printf '%s\\n' ran > child-ran.txt" : string.Empty)}}
              [ "${REXO_AUTOMATION_CONTEXT:-}" = "awx" ]
              [ "${API_KEY:-}" = "synthetic-dotenv-secret" ]
              printf '%s\n' 'PASS: dotenv secret verified.'
              """;

    private static void SetAutomationEnvironment(string context, bool includeCompleteFallback)
    {
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", context);
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_ID", "1234");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_RUN_NUMBER", "run-override");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_NAME", "Rexo Integration Test");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_WORKFLOW_NAME", "Explicit Rexo Workflow");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_ACTOR", "integration-test-user");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_URL", "https://controller.example/jobs/1234#details");
        Environment.SetEnvironmentVariable("REXO_TEST_ITEM_AWX", SyntheticIndividualAwx);
        Environment.SetEnvironmentVariable("REXO_TEST_ITEM_ANSIBLE", SyntheticIndividualAnsible);
        Environment.SetEnvironmentVariable("REXO_TEST_RUNTIME_AWX_RUNTIME_KEY", "synthetic-awx-runtime");
        Environment.SetEnvironmentVariable("REXO_TEST_RUNTIME_ANSIBLE_RUNTIME_KEY", "synthetic-ansible-runtime");
        Environment.SetEnvironmentVariable("REXO_TEST_ORDER_CI_ORDERED_KEY", SyntheticCiOrder);
        Environment.SetEnvironmentVariable("REXO_TEST_ORDER_AWX_ORDERED_KEY", "synthetic-awx-order");
        Environment.SetEnvironmentVariable("REXO_TEST_ORDER_LOCAL_ORDERED_KEY", SyntheticLocalOrder);
        Environment.SetEnvironmentVariable("REXO_TEST_ORDER_ANSIBLE_ORDERED_KEY", "synthetic-ansible-order");
        Environment.SetEnvironmentVariable("REXO_TEST_FALLBACK_CI_API_KEY", SyntheticPartialFallback);
        Environment.SetEnvironmentVariable("REXO_TEST_FALLBACK_CI_MISSING", null);
        Environment.SetEnvironmentVariable(
            "REXO_TEST_FALLBACK_AWX_API_KEY",
            includeCompleteFallback ? SyntheticAwxFallback : null);
        Environment.SetEnvironmentVariable(
            "REXO_TEST_FALLBACK_AWX_MISSING",
            includeCompleteFallback ? "synthetic-awx-missing" : null);
        Environment.SetEnvironmentVariable("REXO_TEST_FALLBACK_LOCAL_API_KEY", "synthetic-local-partial");
        Environment.SetEnvironmentVariable("REXO_TEST_FALLBACK_LOCAL_MISSING", null);
        Environment.SetEnvironmentVariable(
            "REXO_TEST_FALLBACK_ANSIBLE_API_KEY",
            includeCompleteFallback ? SyntheticAnsibleFallback : null);
        Environment.SetEnvironmentVariable(
            "REXO_TEST_FALLBACK_ANSIBLE_MISSING",
            includeCompleteFallback ? "synthetic-ansible-missing" : null);
    }

    private static void SetCombinedAutomationEnvironment(string context)
    {
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", context);
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_ID", "5678");
        Environment.SetEnvironmentVariable("APP_API_KEY", "synthetic-combined-api-key");
        Environment.SetEnvironmentVariable("APP_INDIVIDUAL_KEY", "synthetic-combined-individual-secret");
        Environment.SetEnvironmentVariable("APP_OPTIONAL_TOKEN", null);
        Environment.SetEnvironmentVariable("APP_REGION", "synthetic-allowed-region");
        Environment.SetEnvironmentVariable("REXO_UNRELATED_AMBIENT", "synthetic-unrelated-value");
        Environment.SetEnvironmentVariable("REXO_TEST_PROVIDER_BOOTSTRAP", "synthetic-provider-bootstrap");
    }

    private static async Task<string> CreateRepositoryAsync(string config, string script)
    {
        var repository = Path.Join(Path.GetTempPath(), $"rexo-automation-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(repository, ".rexo"));
        await File.WriteAllTextAsync(Path.Join(repository, ".rexo", "rexo.yaml"), config);

        var scriptName = config.Contains("test-dotenv", StringComparison.Ordinal)
            ? (OperatingSystem.IsWindows() ? "verify-dotenv.cmd" : "verify-dotenv.sh")
            : (OperatingSystem.IsWindows() ? "verify.cmd" : "verify.sh");
        await File.WriteAllTextAsync(Path.Join(repository, scriptName), script);
        await RunGitAsync(repository, "init", "--quiet");
        await RunGitAsync(repository, "config", "user.name", "Rexo Integration Test");
        await RunGitAsync(repository, "config", "user.email", "rexo-integration@example.invalid");
        await RunGitAsync(repository, "config", "commit.gpgsign", "false");
        await RunGitAsync(repository, "add", "-A");
        await RunGitAsync(repository, "commit", "--quiet", "-m", "Add synthetic Rexo fixture");
        await RunGitAsync(repository, "branch", "-M", "integration-test");
        return repository;
    }

    private static async Task<string> RunGitAsync(string workingDirectory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start Git for the synthetic repository.");
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Git failed while creating a synthetic repository: {stderr}");
        }

        return stdout.Trim();
    }

    private static void DeleteRepository(string repository)
    {
        if (Directory.Exists(repository))
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(repository, "*", SearchOption.AllDirectories))
            {
                var attributes = File.GetAttributes(path);
                if (attributes.HasFlag(FileAttributes.ReadOnly))
                {
                    File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
                }
            }

            Directory.Delete(repository, recursive: true);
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
