namespace Rexo.Execution.Tests;

using Rexo.Ci;
using Rexo.Core.Models;
using Rexo.Execution;

[Collection("EnvVar Mutation Sequential")]
public sealed class CiDetectorTests
{
    [Fact]
    public void DetectMapsAwxMetadataIntoExistingCiInfo()
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", " awX ");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_ID", "1234");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_NAME", "Infrastructure Maintenance");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_ACTOR", "automation-user");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_URL", "https://controller.example/jobs/1234#details");

        var result = CiDetector.Detect();

        Assert.True(result.IsCi);
        Assert.Equal("awx", result.Provider);
        Assert.Equal("1234", result.BuildId);
        Assert.Equal("1234", result.RunNumber);
        Assert.Equal("Infrastructure Maintenance", result.WorkflowName);
        Assert.Equal("Infrastructure Maintenance", result.JobName);
        Assert.Equal("automation-user", result.Actor);
        Assert.Equal("https://controller.example/jobs/1234#details", result.BuildUrl);
        Assert.Null(result.Branch);
        Assert.Null(result.Tag);
        Assert.False(result.IsPullRequest);
        Assert.Null(result.RunAttempt);
    }

    [Fact]
    public void DetectMapsStandaloneAnsibleMetadataWithoutCiClassification()
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "Ansible");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_ID", "run-7");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_RUN_NUMBER", "7");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_NAME", "Verify application");

        var result = CiDetector.Detect();

        Assert.False(result.IsCi);
        Assert.Equal("ansible", result.Provider);
        Assert.Equal("run-7", result.BuildId);
        Assert.Equal("7", result.RunNumber);
        Assert.Equal("Verify application", result.JobName);
        Assert.Equal("Verify application", result.WorkflowName);
        Assert.Null(result.Branch);
        Assert.False(result.IsPullRequest);
    }

    [Fact]
    public void DetectUsesExplicitAwxWorkflowAndRunNumberBeforeFallbacks()
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "awx");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_ID", "job-1234");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_RUN_NUMBER", "42");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_NAME", "Fallback job name");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_WORKFLOW_NAME", "Explicit workflow");

        var result = CiDetector.Detect();

        Assert.Equal("job-1234", result.BuildId);
        Assert.Equal("42", result.RunNumber);
        Assert.Equal("Explicit workflow", result.WorkflowName);
        Assert.Equal("Fallback job name", result.JobName);
    }

    [Fact]
    public void DetectAcceptsAutomationContextWithoutOptionalMetadata()
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "ansible");

        var result = CiDetector.Detect();

        Assert.False(result.IsCi);
        Assert.Equal("ansible", result.Provider);
        Assert.Null(result.BuildId);
        Assert.Null(result.RunNumber);
        Assert.Null(result.WorkflowName);
        Assert.Null(result.JobName);
        Assert.Null(result.Actor);
        Assert.Null(result.BuildUrl);
    }

    [Theory]
    [InlineData("GITHUB_ACTIONS", "true", "github-actions")]
    [InlineData("TF_BUILD", "True", "azure-devops")]
    [InlineData("GITLAB_CI", "true", "gitlab-ci")]
    [InlineData("BITBUCKET_BUILD_NUMBER", "52", "bitbucket-pipelines")]
    public void DetectPreservesNamedCiPrecedenceOverAwxMarker(
        string ciVariable,
        string ciValue,
        string expectedProvider)
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "awx");
        Environment.SetEnvironmentVariable(ciVariable, ciValue);

        var result = CiDetector.Detect();

        Assert.True(result.IsCi);
        Assert.Equal(expectedProvider, result.Provider);
    }

    [Fact]
    public void DetectPreservesNamedCiTagContextOverAnsibleMarker()
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "ansible");
        Environment.SetEnvironmentVariable("TF_BUILD", "True");
        Environment.SetEnvironmentVariable("BUILD_SOURCEBRANCH", "refs/tags/v1.2.3");

        var result = CiDetector.Detect();

        Assert.True(result.IsCi);
        Assert.Equal("azure-devops", result.Provider);
        Assert.Equal("v1.2.3", result.Tag);
    }

    [Fact]
    public void DetectLetsAwxRefineGenericCi()
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable("CI", "true");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "awx");

        var result = CiDetector.Detect();

        Assert.True(result.IsCi);
        Assert.Equal("awx", result.Provider);
    }

    [Fact]
    public void DetectKeepsGenericCiWhenAnsibleMarkerIsPresent()
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable("CI", "true");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "ansible");

        var result = CiDetector.Detect();

        Assert.True(result.IsCi);
        Assert.Equal("unknown", result.Provider);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not-a-runtime")]
    public void DetectIgnoresBlankOrUnsupportedAutomationMarker(string marker)
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", marker);
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_ID", "1234");

        var result = CiDetector.Detect();

        Assert.False(result.IsCi);
        Assert.Null(result.Provider);
        Assert.Null(result.BuildId);
    }

    [Fact]
    public void DetectDoesNotInferAutomationContextFromMetadataAlone()
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_ID", "1234");

        var result = CiDetector.Detect();

        Assert.False(result.IsCi);
        Assert.Null(result.Provider);
    }

    [Theory]
    [InlineData("https://user:password@controller.example/jobs/1234")]
    [InlineData("https://controller.example/jobs/1234?token=secret")]
    [InlineData("https://controller.example/jobs/1234#?token=secret")]
    [InlineData("ftp://controller.example/jobs/1234")]
    [InlineData("https://controller.example/jobs/release%2Gverification")]
    [InlineData("https://controller.example/jobs/release%0Averification")]
    [InlineData("not a url")]
    public void DetectOmitsUnsafeAutomationJobUrl(string jobUrl)
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "awx");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_URL", jobUrl);

        var result = CiDetector.Detect();

        Assert.Equal("awx", result.Provider);
        Assert.Null(result.BuildUrl);
    }

    [Fact]
    public void DetectAcceptsEmailActorAndPercentEncodedJobUrl()
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        const string jobName = "Nightly application verification";
        const string actor = "build-bot@example.invalid";
        const string jobUrl = "https://controller.example/jobs/release%20verification#details";
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "awx");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_NAME", jobName);
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_ACTOR", actor);
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_URL", jobUrl);

        var result = CiDetector.Detect();

        Assert.Equal(jobName, result.JobName);
        Assert.Equal(actor, result.Actor);
        Assert.Equal(jobUrl, result.BuildUrl);
    }

    [Fact]
    public void DetectOmitsInvalidOptionalMetadataWithoutRejectingContext()
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "ansible");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_JOB_NAME", "invalid\njob");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_ACTOR", new string('a', 4097));

        var result = CiDetector.Detect();

        Assert.Equal("ansible", result.Provider);
        Assert.Null(result.JobName);
        Assert.Null(result.WorkflowName);
        Assert.Null(result.Actor);
    }

    [Theory]
    [InlineData("carriage\rreturn")]
    [InlineData("terminal\u001bescape")]
    [InlineData("other\u0001control")]
    [InlineData("next\u0085line")]
    [InlineData("line\u2028separator")]
    [InlineData("paragraph\u2029separator")]
    [InlineData("first\nsecond")]
    public void DetectOmitsMetadataContainingUnsafeLineOrControlCharacters(string value)
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "awx");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_WORKFLOW_NAME", value);

        var result = CiDetector.Detect();

        Assert.Equal("awx", result.Provider);
        Assert.Null(result.WorkflowName);
    }

    [Theory]
    [InlineData("workflow;whoami")]
    [InlineData("workflow$(whoami)")]
    [InlineData("workflow`whoami`")]
    [InlineData("workflow&whoami")]
    [InlineData("%COMSPEC%")]
    [InlineData("@(whoami)")]
    [InlineData("Release (staging)")]
    [InlineData("Release's verification")]
    public void DetectOmitsAutomationMetadataContainingShellSyntax(string value)
    {
        using var environment = CiEnvironmentVariableScope.CreateIsolatedCiScope();
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_CONTEXT", "awx");
        Environment.SetEnvironmentVariable("REXO_AUTOMATION_WORKFLOW_NAME", value);

        var result = CiDetector.Detect();

        Assert.Equal("awx", result.Provider);
        Assert.Null(result.WorkflowName);
    }

    [Theory]
    [InlineData(true, "awx")]
    [InlineData(false, "ansible")]
    public async Task RunManifestUsesExistingAutomationContextFields(bool isCi, string provider)
    {
        var workingDirectory = Path.Join(Path.GetTempPath(), $"rexo-ci-manifest-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workingDirectory);

        try
        {
            var startedAt = DateTimeOffset.UtcNow;
            var manifest = await RunManifestFactory.CreateAsync(
                CommandResult.Ok("verify"),
                "verify",
                workingDirectory,
                startedAt,
                startedAt.AddSeconds(1),
                null,
                null,
                null,
                new CiInfo(isCi, provider, "run-42", null, false)
                {
                    RunNumber = "42",
                    WorkflowName = "Verification",
                    Actor = "automation-user",
                    BuildUrl = "https://controller.example/jobs/42",
                },
                "1.0.0",
                CancellationToken.None);

            Assert.Equal(isCi, manifest.IsCi);
            Assert.Equal(provider, manifest.CiProvider);
            Assert.Equal("run-42", manifest.CiBuildId);
            Assert.Equal("42", manifest.CiRunNumber);
            Assert.Equal("Verification", manifest.CiWorkflowName);
            Assert.Equal("automation-user", manifest.CiActor);
            Assert.Equal("https://controller.example/jobs/42", manifest.CiBuildUrl);
        }
        finally
        {
            Directory.Delete(workingDirectory, recursive: true);
        }
    }
}
