namespace Rexo.Execution.Tests;

using System.Text.Json;
using Rexo.Core.Abstractions;
using Rexo.Core.Models;
using Rexo.Execution.Secrets;

public sealed class ExecSecretCollectionTests
{
    [Fact]
    public void ExecProviderExposesOptionalCollectionCapability()
    {
        var registry = SecretProviderRegistry.CreateDefault();
        Assert.True(registry.TryResolve("exec", out var provider));
        Assert.IsAssignableFrom<ISecretCollectionProvider>(provider);
    }

    [Fact]
    public void ParsesNestedObjectWithoutChangingValues()
    {
        var result = ExecSecretProvider.ParseCollection(
            """{"data":{"data":{"A":"  text  ","B":"line 1\nline 2"}}}""",
            "data.data");

        Assert.True(result.Success);
        Assert.Equal("  text  ", result.Members!["A"]);
        Assert.Equal("line 1\nline 2", result.Members["B"]);
        Assert.DoesNotContain("text", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.DoesNotContain("text", result.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"A\":\"sensitive\",", null)]
    [InlineData("{\"A\":\"sensitive\",\"a\":\"other\"}", null)]
    [InlineData("{\"A\":\"sensitive\",\"nested\":{\"key\":\"one\",\"key\":\"two\"}}", null)]
    [InlineData("{\"A\":\"sensitive\",\"B\":{}}", null)]
    [InlineData("{\"A\":\"sensitive\"}", "missing")]
    [InlineData("[\"sensitive\"]", null)]
    public void RejectsInvalidResponseWithoutReturningPartialValues(string json, string? path)
    {
        var result = ExecSecretProvider.ParseCollection(json, path);

        Assert.False(result.Success);
        Assert.Null(result.Members);
        Assert.DoesNotContain("sensitive", JsonSerializer.Serialize(result), StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive", result.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingCommandDoesNotExposeSettings()
    {
        var provider = new ExecSecretProvider();
        var request = new SecretCollectionRequest("application", "exec", null, null,
            Auth: new Dictionary<string, string> { ["token"] = "sensitive" },
            Settings: new Dictionary<string, string>
            {
                ["args"] = "sensitive",
            });
        var result = await provider.ResolveCollectionAsync(request, CancellationToken.None);

        Assert.False(result.Success);
        Assert.DoesNotContain("sensitive", result.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive", JsonSerializer.Serialize(request), StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive", request.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecutesCollectionCommandWithMaterializedArgumentsAndValuePath()
    {
        string? invokedCommand = null;
        IReadOnlyList<string>? invokedArguments = null;
        var provider = new ExecSecretProvider((command, args, _, _) =>
        {
            invokedCommand = command;
            invokedArguments = args;
            return Task.FromResult(new PrivateSecretProcess.Result(
                true,
                0,
                """{"data":{"API_KEY":"value"}}""",
                false,
                false));
        });
        var request = new SecretCollectionRequest(
            "application",
            "exec",
            null,
            "production",
            Settings: new Dictionary<string, string>
            {
                ["command"] = "fake-secrets",
                ["args"] = """["--selector","{selector}","--label","two words"]""",
                ["valuePath"] = "data",
            });

        var result = await provider.ResolveCollectionAsync(request, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("fake-secrets", invokedCommand);
        Assert.Equal(["--selector", "production", "--label", "two words"], invokedArguments);
        Assert.Equal("value", result.Members!["API_KEY"]);
    }

    [Fact]
    public async Task RejectsMalformedArgumentArrayAndPathBeforeInvokingCommand()
    {
        var invoked = false;
        var provider = new ExecSecretProvider((_, _, _, _) =>
        {
            invoked = true;
            return Task.FromResult(new PrivateSecretProcess.Result(true, 0, "{}", false, false));
        });

        var malformedArguments = await provider.ResolveCollectionAsync(
            new SecretCollectionRequest("application", "exec", null, null,
                Settings: new Dictionary<string, string>
                {
                    ["command"] = "fake-secrets",
                    ["args"] = """["unterminated]""",
                }),
            CancellationToken.None);
        var malformedPath = await provider.ResolveCollectionAsync(
            new SecretCollectionRequest("application", "exec", null, null,
                Settings: new Dictionary<string, string>
                {
                    ["command"] = "fake-secrets",
                    ["valuePath"] = "data..secrets",
                }),
            CancellationToken.None);

        Assert.False(malformedArguments.Success);
        Assert.False(malformedPath.Success);
        Assert.False(invoked);
    }

    [Fact]
    public async Task ProviderProcessFailuresDoNotExposeProcessOutput()
    {
        var provider = new ExecSecretProvider((_, _, _, _) =>
            Task.FromResult(new PrivateSecretProcess.Result(false, 1, null, false, false)));
        var result = await provider.ResolveCollectionAsync(
            new SecretCollectionRequest("application", "exec", null, null,
                Settings: new Dictionary<string, string> { ["command"] = "fake-secrets" }),
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(SecretCollectionFailureKind.ProviderUnavailable, result.FailureKind);
        Assert.DoesNotContain("sensitive", JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrivateProcessCapturesStdoutButDoesNotReturnStderr()
    {
        var (command, args) = OperatingSystem.IsWindows()
            ? ("powershell", new[] { "-NoProfile", "-NonInteractive", "-Command", "[Console]::Out.Write('safe-output'); [Console]::Error.WriteLine('synthetic-stderr-secret')" })
            : ("/bin/sh", new[] { "-c", "printf safe-output; printf synthetic-stderr-secret >&2" });

        var result = await PrivateSecretProcess.RunAsync(command, args, null, CancellationToken.None);

        Assert.True(result.Started);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("safe-output", result.StandardOutput);
        Assert.False(result.OutputLimitExceeded);
        Assert.False(result.AuthenticationFailure);
    }

    [Fact]
    public async Task PrivateProcessTerminatesWhenCancelled()
    {
        var (command, args) = OperatingSystem.IsWindows()
            ? ("powershell", new[] { "-NoProfile", "-NonInteractive", "-Command", "Start-Sleep -Seconds 30" })
            : ("/bin/sh", new[] { "-c", "sleep 30" });
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => PrivateSecretProcess.RunAsync(command, args, null, cancellation.Token));
    }
}
