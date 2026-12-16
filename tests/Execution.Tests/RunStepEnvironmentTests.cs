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
            NativeFileEnvironment = new Dictionary<string, string>(StringComparer.Ordinal)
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
    public void ContainerMaterializationKeepsCaseSensitiveNamesBeforeHostTransport()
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

    [Fact]
    public void WindowsContainerTransportRejectsDifferentValuesForCaseCollidingNames()
    {
        var collision = StepExecutor.GetWindowsContainerEnvironmentCollision(
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                ["APP_VALUE"] = "first",
                ["app_value"] = "second",
            });

        if (OperatingSystem.IsWindows())
        {
            Assert.Contains("cannot transport case-colliding container environment names", collision, StringComparison.Ordinal);
            Assert.Null(StepExecutor.GetWindowsContainerEnvironmentCollision(
                new Dictionary<string, string?>(StringComparer.Ordinal)
                {
                    ["APP_VALUE"] = "same",
                    ["app_value"] = "same",
                }));
        }
        else
        {
            Assert.Null(collision);
        }
    }

    [Fact]
    public async Task WindowsProcessBoundaryCannotCarryDifferentCaseCollidingValues()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var name = $"REXO_TRANSPORT_{Guid.NewGuid():N}".ToUpperInvariant();
        var lowerName = name.ToLowerInvariant();
        var command = Environment.GetEnvironmentVariable("COMSPEC")
            ?? Path.Join(Environment.SystemDirectory, "cmd.exe");
        var result = await ShellRunner.RunProcessAsync(
            command,
            ["/d", "/c", "set", name],
            Environment.CurrentDirectory,
            new Dictionary<string, string?>(StringComparer.Ordinal)
            {
                [name] = "first",
                [lowerName] = "second",
            },
            cancellationToken: CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        var lines = result.Stdout.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.EndsWith("=second", lines[0], StringComparison.OrdinalIgnoreCase);
    }
}
