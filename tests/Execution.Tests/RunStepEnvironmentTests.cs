namespace Rexo.Execution.Tests;

using Rexo.Core.Models;

[Collection("EnvVar Mutation Sequential")]
public sealed class RunStepEnvironmentTests
{
    [Fact]
    public void MissingAllowedVariablesAndUnapprovedAmbientVariablesAreNotMaterialized()
    {
        const string missingName = "APP_MISSING_ALLOWED_VALUE";
        const string unapprovedName = "APP_UNAPPROVED_VALUE";
        var previousMissing = Environment.GetEnvironmentVariable(missingName);
        var previousUnapproved = Environment.GetEnvironmentVariable(unapprovedName);
        try
        {
            Environment.SetEnvironmentVariable(missingName, null);
            Environment.SetEnvironmentVariable(unapprovedName, "must-not-inherit");
            var context = ExecutionContext.Empty(Path.GetTempPath()) with
            {
                InheritRuntimeEnvironment = false,
                AllowedRuntimeEnvironment = [missingName],
                LoadEnvironmentFiles = false,
            };

            var allowedEnvironment = StepExecutor.BuildNativeRunEnvironment(context);

            Assert.DoesNotContain(missingName, allowedEnvironment.Keys, OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);
            Assert.DoesNotContain(unapprovedName, allowedEnvironment.Keys, OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);

            var emptyEnvironment = StepExecutor.BuildNativeRunEnvironment(context with
            {
                AllowedRuntimeEnvironment = [],
            });
            Assert.DoesNotContain(unapprovedName, emptyEnvironment.Keys, OperatingSystem.IsWindows()
                ? StringComparer.OrdinalIgnoreCase
                : StringComparer.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(missingName, previousMissing);
            Environment.SetEnvironmentVariable(unapprovedName, previousUnapproved);
        }
    }

    [Fact]
    public void NativeMaterializationUsesWindowsNameComparison()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var context = ExecutionContext.Empty(Path.GetTempPath()) with
        {
            InheritRuntimeEnvironment = false,
            FileEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["PATH"] = "root-path",
                ["Path"] = "nested-path",
                ["path"] = "last-path",
            },
        };

        var environment = StepExecutor.BuildNativeRunEnvironment(context);

        var pathEntries = environment.Where(pair => pair.Key.Equals("PATH", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Single(pathEntries);
        Assert.Equal("last-path", pathEntries[0].Value);
    }

    [Fact]
    public void ContainerMaterializationKeepsCaseSensitiveNamesEvenOnWindows()
    {
        var context = ExecutionContext.Empty(Path.GetTempPath()) with
        {
            InheritRuntimeEnvironment = false,
            FileEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["APP_VALUE"] = "file-upper",
                ["app_value"] = "file-lower",
            },
            MappedSecretEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["APP_VALUE"] = "secret-upper",
                ["app_value"] = "secret-lower",
            },
        };

        var container = new StepContainerDefinition(
            "test-image",
            Env: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["APP_VALUE"] = "container-upper",
                ["app_value"] = "container-lower",
            });

        var withoutOverrides = StepExecutor.BuildContainerEnvironment(
            context,
            new StepContainerDefinition("test-image"));
        Assert.Equal("secret-upper", withoutOverrides["APP_VALUE"]);
        Assert.Equal("secret-lower", withoutOverrides["app_value"]);

        var environment = StepExecutor.BuildContainerEnvironment(context, container);

        Assert.Equal("container-upper", environment["APP_VALUE"]);
        Assert.Equal("container-lower", environment["app_value"]);
        Assert.Equal(2, environment.Keys.Count(key => key.Equals("APP_VALUE", StringComparison.OrdinalIgnoreCase)));
    }
}
