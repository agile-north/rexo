namespace Rexo.Execution.Tests;

using Rexo.Core.Models;
using Rexo.Execution.Secrets;

public sealed class OnePasswordSecretCollectionProcessTests
{
    [Fact]
    public async Task UsesEnvironmentSecretListCommandAndAuthenticationOverride()
    {
        string? invokedCommand = null;
        IReadOnlyList<string>? invokedArguments = null;
        IReadOnlyDictionary<string, string>? invokedEnvironment = null;
        var provider = new OnePasswordSecretProvider((command, arguments, environment, _) =>
        {
            invokedCommand = command;
            invokedArguments = arguments;
            invokedEnvironment = environment;
            return Task.FromResult(new PrivateSecretProcess.Result(
                true,
                0,
                """[{"name":"API_KEY","value":"sample-value","concealed":true}]""",
                false,
                false));
        });
        var request = new SecretCollectionRequest(
            "application",
            "1password",
            null,
            "environment-id",
            Auth: new Dictionary<string, string> { ["serviceAccountToken"] = "test-token" });

        var result = await provider.ResolveCollectionAsync(request, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("op", invokedCommand);
        Assert.Equal(
            ["environment", "secret", "list", "environment-id", "--reveal", "--format=json"],
            invokedArguments);
        Assert.Equal("test-token", invokedEnvironment!["OP_SERVICE_ACCOUNT_TOKEN"]);
        Assert.Equal("sample-value", result.Members!["API_KEY"]);
    }

    [Fact]
    public async Task ClassifiesAuthenticationAndUnsupportedCommandFailuresWithoutRawOutput()
    {
        var authenticationProvider = new OnePasswordSecretProvider((_, _, _, _) =>
            Task.FromResult(new PrivateSecretProcess.Result(true, 1, null, false, true)));
        var unsupportedProvider = new OnePasswordSecretProvider((_, _, _, _) =>
            Task.FromResult(new PrivateSecretProcess.Result(true, 2, null, false, false)));
        var request = new SecretCollectionRequest("application", "1password", null, "environment-id");

        var authenticationResult = await authenticationProvider.ResolveCollectionAsync(request, CancellationToken.None);
        var unsupportedResult = await unsupportedProvider.ResolveCollectionAsync(request, CancellationToken.None);

        Assert.Equal(SecretCollectionFailureKind.Authentication, authenticationResult.FailureKind);
        Assert.Equal(SecretCollectionFailureKind.ProviderUnavailable, unsupportedResult.FailureKind);
        Assert.DoesNotContain("sensitive", authenticationResult.Error ?? string.Empty, StringComparison.Ordinal);
        Assert.DoesNotContain("sensitive", unsupportedResult.Error ?? string.Empty, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PropagatesCancellationAndRejectsOversizedResponse()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelledProvider = new OnePasswordSecretProvider((_, _, _, token) =>
            Task.FromCanceled<PrivateSecretProcess.Result>(token));
        var oversizedProvider = new OnePasswordSecretProvider((_, _, _, _) =>
            Task.FromResult(new PrivateSecretProcess.Result(true, 0, null, true, false)));
        var request = new SecretCollectionRequest("application", "1password", null, "environment-id");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => cancelledProvider.ResolveCollectionAsync(request, cancellation.Token));
        var oversizedResult = await oversizedProvider.ResolveCollectionAsync(request, CancellationToken.None);

        Assert.False(oversizedResult.Success);
        Assert.Equal(SecretCollectionFailureKind.MalformedResponse, oversizedResult.FailureKind);
    }
}
