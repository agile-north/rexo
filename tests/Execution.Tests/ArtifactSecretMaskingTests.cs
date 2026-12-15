namespace Rexo.Execution.Tests;

using Rexo.Artifacts;

public sealed class ArtifactSecretMaskingTests
{
    [Fact]
    public async Task ToolRunnerMasksEnvironmentCredentialsFromOutput()
    {
        const string secret = "artifact-secret-value";
        var tool = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh";
        IReadOnlyList<string> args = OperatingSystem.IsWindows()
            ? ["/c", "echo %REXO_TOOL_RUNNER_TOKEN%"]
            : ["-c", "printf '%s\\n' \"$REXO_TOOL_RUNNER_TOKEN\""];

        var result = await ToolRunner.RunProcessAsync(
            tool,
            args,
            Environment.CurrentDirectory,
            CancellationToken.None,
            envOverrides: new Dictionary<string, string?> { ["REXO_TOOL_RUNNER_TOKEN"] = secret });

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain(secret, result.Output, StringComparison.Ordinal);
        Assert.Contains("***", result.Output, StringComparison.Ordinal);
    }
}
