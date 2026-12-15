namespace Rexo.Execution.Tests;

using System.Text.Json;
using Rexo.Core.Models;

public sealed class SecretModelRedactionTests
{
    [Fact]
    public void SensitiveSecretValuesAreExcludedFromSerializationAndToString()
    {
        const string secret = "sensitive-model-value";
        var resolution = new SecretResolution("key", true, secret, "env", "test");
        var preflight = new SecretPreflightResult(
            true,
            [],
            new Dictionary<string, string> { ["key"] = secret },
            new Dictionary<string, SecretResolutionMetadata>(),
            new Dictionary<string, string> { ["KEY"] = secret },
            new Dictionary<string, string> { ["key"] = secret });
        var context = ExecutionContext.Empty("repo") with
        {
            ResolvedSecrets = new Dictionary<string, string> { ["key"] = secret },
            SecretMaskingValues = new Dictionary<string, string> { ["key"] = secret },
            MappedSecretEnvironment = new Dictionary<string, string> { ["KEY"] = secret },
            FileEnvironment = new Dictionary<string, string> { ["KEY"] = secret },
        };

        Assert.DoesNotContain(secret, JsonSerializer.Serialize(resolution), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, resolution.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(preflight), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, preflight.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(context), StringComparison.Ordinal);
        Assert.DoesNotContain(secret, context.ToString(), StringComparison.Ordinal);
    }
}
