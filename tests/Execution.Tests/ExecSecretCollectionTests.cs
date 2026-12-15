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
}
