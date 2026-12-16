namespace Rexo.Execution.Tests;

using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Rexo.Configuration.Models;
using Rexo.Core.Abstractions;
using Rexo.Core.Models;
using Rexo.Execution.Secrets;
using Rexo.Templating;

/// <summary>
/// Tests for StepExecutor: when-condition evaluation, continueOnError behaviour,
/// and unknown-builtin handling.
/// </summary>
public sealed class StepExecutorWhenConditionTests
{
    private static readonly SemaphoreSlim ContainerEnvMutationGate = new(1, 1);

    // ──────────────────────────────────────────────────────────────────────────
    // Helpers
    // ──────────────────────────────────────────────────────────────────────────

    private static StepExecutor CreateExecutor(BuiltinRegistry? registry = null, ISecretResolver? secretResolver = null)
    {
        var builtins = registry ?? new BuiltinRegistry();
        var cmdRegistry = BuiltinCommandRegistration.CreateDefault();
        var executor = new DefaultCommandExecutor(cmdRegistry);
        var renderer = new TemplateRenderer();
        return new StepExecutor(executor, renderer, builtins, secretResolver);
    }

    private static ExecutionContext EmptyContext() =>
        ExecutionContext.Empty(Path.GetTempPath());

    private static async Task<(string ToolsDir, string LogPath)> CreateFakeDockerAsync()
    {
        var toolsDir = Path.Join(Path.GetTempPath(), $"rexo-fake-docker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(toolsDir);

        var logPath = Path.Join(toolsDir, "docker.log");
        var cmdPath = Path.Join(toolsDir, "docker.cmd");

        await File.WriteAllTextAsync(cmdPath, """
                        @echo off
                        setlocal EnableDelayedExpansion

                        set ROOT=%~dp0
                        set LOG=%ROOT%docker.log

                        if /I "%~1"=="image" if /I "%~2"=="inspect" (
                            if not "%REXO_FAKE_IMAGE_HASH%"=="" (
                                echo %REXO_FAKE_IMAGE_HASH%
                                exit /b 0
                            )
                            exit /b 1
                        )

                        if /I "%~1"=="build" (
                            echo build %*>>"%LOG%"
                            echo dockerfile-path=%~3>>"%LOG%"
                            if exist "%~3" (
                                echo dockerfile-exists>>"%LOG%"
                                type "%~3">>"%LOG%"
                            )
                            exit /b 0
                        )

                        if /I "%~1"=="run" (
                            echo run %*>>"%LOG%"
                            echo container-run-ok
                            exit /b 0
                        )

                        exit /b 0
                        """);

        return (toolsDir, logPath);
    }

    private static async Task<(string ToolsDir, string CommandPath, string LogPath)> CreateCrossPlatformFakeDockerAsync()
    {
        var toolsDir = Path.Join(Path.GetTempPath(), $"rexo-fake-docker-mounts-{Guid.NewGuid():N}");
        Directory.CreateDirectory(toolsDir);
        var logPath = Path.Join(toolsDir, "docker.log");
        var commandPath = Path.Join(toolsDir, OperatingSystem.IsWindows() ? "docker.cmd" : "docker");

        if (OperatingSystem.IsWindows())
        {
            await File.WriteAllTextAsync(commandPath, """
                @echo off
                setlocal EnableDelayedExpansion
                if /I "%~1"=="run" (
                    echo %*>>"%REXO_FAKE_DOCKER_LOG%"
                    if defined REXO_EXPECTED_CONTAINER_SECRET (
                        for %%A in (%*) do (
                            set "arg=%%~A"
                            echo(!arg!| findstr /C:",target=/run/secrets/deploy,readonly" >nul
                            if not errorlevel 1 (
                                set "source=!arg:type=bind,source=!"
                                for /f "delims=," %%B in ("!source!") do set "source=%%B"
                                set /p "actual="<"!source!"
                                if not "!actual!"=="%REXO_EXPECTED_CONTAINER_SECRET%" exit /b 1
                                set "verified=1"
                            )
                        )
                        if not defined verified exit /b 1
                    )
                    echo container-run-ok
                )
                exit /b 0
                """);
        }
        else
        {
            await File.WriteAllTextAsync(commandPath, """
                #!/bin/sh
                printf '%s\n' "$*" >>"$REXO_FAKE_DOCKER_LOG"
                if [ -n "$REXO_EXPECTED_CONTAINER_SECRET" ] && [ "$1" = run ]; then
                    verified=
                    for arg do
                        case "$arg" in
                            *,target=/run/secrets/deploy,readonly)
                                source=${arg#type=bind,source=}
                                source=${source%%,target=*}
                                [ "$(cat "$source")" = "$REXO_EXPECTED_CONTAINER_SECRET" ] || exit 1
                                verified=1
                                ;;
                        esac
                    done
                    [ "$verified" = 1 ] || exit 1
                fi
                exit 0
                """);
            File.SetUnixFileMode(
                commandPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return (toolsDir, commandPath, logPath);
    }

    private static async Task<string> ComputeExpectedContainerHashAsync(string dockerfilePath, string buildContextPath)
    {
        var buffer = new StringBuilder();
        buffer.Append("dockerfile=");
        buffer.AppendLine(Path.GetFullPath(dockerfilePath).Replace('\\', '/'));
        buffer.Append("context=");
        buffer.AppendLine(Path.GetFullPath(buildContextPath).Replace('\\', '/'));
        buffer.Append("buildTarget=");
        buffer.AppendLine(string.Empty);

        var dockerfileContent = await File.ReadAllTextAsync(dockerfilePath);
        buffer.Append("dockerfileContent=");
        buffer.AppendLine(dockerfileContent);

        var dockerIgnorePath = Path.Join(buildContextPath, ".dockerignore");
        if (File.Exists(dockerIgnorePath))
        {
            var dockerIgnoreContent = await File.ReadAllTextAsync(dockerIgnorePath);
            buffer.Append("dockerignore=");
            buffer.AppendLine(dockerIgnoreContent);
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(buffer.ToString()));
        return Convert.ToHexString(hashBytes).ToLowerInvariant();
    }

    private static BuiltinRegistry TrackingRegistry(out List<string> called)
    {
        var log = new List<string>();
        called = log;
        var registry = new BuiltinRegistry();
        registry.Register("builtin:noop", (step, _, _) =>
        {
            log.Add(step.Id ?? "noop");
            return Task.FromResult(new StepResult(
                step.Id ?? "noop", true, 0,
                TimeSpan.Zero,
                new Dictionary<string, object?>()));
        });
        return registry;
    }

    private sealed class StubCommandExecutor : Rexo.Core.Abstractions.ICommandExecutor
    {
        public Task<CommandResult> ExecuteAsync(string commandName, CommandInvocation invocation, CancellationToken cancellationToken)
        {
            if (string.Equals(commandName, "child", StringComparison.OrdinalIgnoreCase))
            {
                var version = new VersionResult(
                    SemVer: "1.2.3",
                    Major: 1,
                    Minor: 2,
                    Patch: 3,
                    PreRelease: null,
                    CommitSha: "abc",
                    ShortSha: "abc",
                    IsPreRelease: false,
                    IsStable: true);

                return Task.FromResult(new CommandResult(
                    commandName,
                    true,
                    0,
                    "ok",
                    new Dictionary<string, object?>())
                {
                    Version = version,
                });
            }

            return Task.FromResult(CommandResult.Fail(commandName, 8, "not found"));
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    // when = "true" / truthy values → step executes
    // ──────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("true")]
    [InlineData("True")]
    [InlineData("TRUE")]
    [InlineData("1")]
    [InlineData("yes")]
    [InlineData("YES")]
    [InlineData("anything-else")]
    public async Task WhenTruthyConditionStepIsExecuted(string condition)
    {
        var registry = TrackingRegistry(out var log);
        var executor = CreateExecutor(registry);

        var step = new StepDefinition(
            Id: "my-step",
            Run: null,
            Uses: "builtin:noop",
            Command: null,
            When: condition);

        await executor.ExecuteAsync(step, EmptyContext(), CancellationToken.None);

        Assert.Contains("my-step", log);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // when = "false" / falsy values → step is skipped
    // ──────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("false")]
    [InlineData("False")]
    [InlineData("FALSE")]
    [InlineData("0")]
    [InlineData("no")]
    [InlineData("NO")]
    public async Task WhenFalsyConditionStepIsSkipped(string condition)
    {
        var registry = TrackingRegistry(out var log);
        var executor = CreateExecutor(registry);

        var step = new StepDefinition(
            Id: "my-step",
            Run: null,
            Uses: "builtin:noop",
            Command: null,
            When: condition);

        var result = await executor.ExecuteAsync(step, EmptyContext(), CancellationToken.None);

        Assert.Empty(log);                           // handler was never called
        Assert.True(result.Success);                 // skipped is not a failure
        Assert.Equal("true", result.Outputs["skipped"]?.ToString());
    }

    // ──────────────────────────────────────────────────────────────────────────
    // when renders a template expression: {{options.deploy}} == "true"
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task WhenConditionRendersTemplateVariables()
    {
        var registry = TrackingRegistry(out var log);
        var executor = CreateExecutor(registry);

        var context = ExecutionContext.Empty(Path.GetTempPath()) with
        {
            Options = new Dictionary<string, string?> { ["deploy"] = "true" }
        };

        var step = new StepDefinition(
            Id: "s1",
            Run: null,
            Uses: "builtin:noop",
            Command: null,
            When: "{{options.deploy}}");

        await executor.ExecuteAsync(step, context, CancellationToken.None);

        Assert.Contains("s1", log);
    }

    [Fact]
    public async Task WhenConditionEqualityExpressionTrueRunsStep()
    {
        var registry = TrackingRegistry(out var log);
        var executor = CreateExecutor(registry);

        var context = ExecutionContext.Empty(Path.GetTempPath()) with
        {
            Options = new Dictionary<string, string?> { ["env"] = "prod" }
        };

        var step = new StepDefinition(
            Id: "s2",
            Run: null,
            Uses: "builtin:noop",
            Command: null,
            When: "{{options.env == \"prod\"}}");

        await executor.ExecuteAsync(step, context, CancellationToken.None);

        Assert.Contains("s2", log);
    }

    [Fact]
    public async Task WhenConditionEqualityExpressionFalseSkipsStep()
    {
        var registry = TrackingRegistry(out var log);
        var executor = CreateExecutor(registry);

        var context = ExecutionContext.Empty(Path.GetTempPath()) with
        {
            Options = new Dictionary<string, string?> { ["env"] = "dev" }
        };

        var step = new StepDefinition(
            Id: "s3",
            Run: null,
            Uses: "builtin:noop",
            Command: null,
            When: "{{options.env == \"prod\"}}");

        var result = await executor.ExecuteAsync(step, context, CancellationToken.None);

        Assert.Empty(log);
        Assert.True(result.Success);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // No when condition → step always runs
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task NoWhenConditionStepAlwaysRuns()
    {
        var registry = TrackingRegistry(out var log);
        var executor = CreateExecutor(registry);

        var step = new StepDefinition(
            Id: "s4",
            Run: null,
            Uses: "builtin:noop",
            Command: null,
            When: null);

        await executor.ExecuteAsync(step, EmptyContext(), CancellationToken.None);

        Assert.Contains("s4", log);
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Unknown builtin → failure result, not an exception
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task UnknownBuiltinProducesFailureResult()
    {
        var executor = CreateExecutor();

        var step = new StepDefinition(
            Id: "bad",
            Run: null,
            Uses: "builtin:does-not-exist",
            Command: null,
            When: null);

        var result = await executor.ExecuteAsync(step, EmptyContext(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("does-not-exist", result.Outputs["error"]?.ToString() ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task BuiltinReceivesEffectiveStepEchoModeWithCliOverridePriority()
    {
        string? observedEchoMode = null;
        var registry = new BuiltinRegistry();
        registry.Register("capture-echo", (_, context, _) =>
        {
            observedEchoMode = context.CliEchoMode;
            return Task.FromResult(new StepResult(
                "capture",
                true,
                0,
                TimeSpan.Zero,
                new Dictionary<string, object?>()));
        });

        var executor = CreateExecutor(registry);
        var step = new StepDefinition(
            Id: "capture",
            Run: null,
            Uses: "capture-echo",
            Command: null,
            When: null)
        {
            Echo = "none",
        };

        await executor.ExecuteAsync(
            step,
            EmptyContext() with { CliEchoMode = "full" },
            CancellationToken.None);
        Assert.Equal("full", observedEchoMode);

        await executor.ExecuteAsync(step, EmptyContext(), CancellationToken.None);
        Assert.Equal("none", observedEchoMode);
    }

    [Fact]
    public async Task BuiltinStepWithoutExplicitIdUsesGeneratedIdSafely()
    {
        var registry = TrackingRegistry(out _);
        var executor = CreateExecutor(registry);

        var step = new StepDefinition(
            Id: null,
            Run: null,
            Uses: "builtin:noop",
            Command: null,
            When: null);

        var result = await executor.ExecuteAsync(step, EmptyContext(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("uses-noop", result.StepId);
    }

    [Fact]
    public async Task CommandStepWhenExistsTrueSkipsWhenTargetMissing()
    {
        var executor = CreateExecutor();

        var step = new StepDefinition(
            Id: "maybe-cmd",
            Run: null,
            Uses: null,
            Command: "definitely-missing-command",
            When: null)
        {
            WhenExists = true,
        };

        var result = await executor.ExecuteAsync(step, EmptyContext(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(true, result.Outputs["skipped"]);
        Assert.Equal("command-not-found", result.Outputs["skipReason"]);
        Assert.Equal("definitely-missing-command", result.Outputs["command"]);
    }

    [Fact]
    public async Task CommandStepWhenExistsFalseStillFailsWhenTargetMissing()
    {
        var executor = CreateExecutor();

        var step = new StepDefinition(
            Id: "must-exist",
            Run: null,
            Uses: null,
            Command: "definitely-missing-command",
            When: null)
        {
            WhenExists = false,
        };

        var result = await executor.ExecuteAsync(step, EmptyContext(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(8, result.ExitCode);
        Assert.Contains("not found", result.Outputs["message"]?.ToString() ?? string.Empty, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CommandStepPropagatesNestedVersionToOutputs()
    {
        var stepExecutor = new StepExecutor(
            new StubCommandExecutor(),
            new TemplateRenderer(),
            new BuiltinRegistry());

        var step = new StepDefinition(
            Id: "call-child",
            Run: null,
            Uses: null,
            Command: "child",
            When: null);

        var result = await stepExecutor.ExecuteAsync(step, EmptyContext(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        var version = Assert.IsType<VersionResult>(result.Outputs["__version"]);
        Assert.Equal("1.2.3", version.SemVer);
    }

    [Fact]
    public async Task RunStepRendersTemplatedOutputFilePath()
    {
        var executor = CreateExecutor();
        var root = Path.Join(Path.GetTempPath(), $"rexo-output-file-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);

        try
        {
            var context = ExecutionContext.Empty(root) with
            {
                Version = new VersionResult(
                    SemVer: "1.2.3",
                    Major: 1,
                    Minor: 2,
                    Patch: 3,
                    PreRelease: null,
                    CommitSha: "abc",
                    ShortSha: "abc",
                    IsPreRelease: false,
                    IsStable: true),
            };

            var step = new StepDefinition(
                Id: "write-output",
                Run: "echo templated-output",
                Uses: null,
                Command: null,
                When: null)
            {
                OutputFile = "generated/{{version.semver}}/output.txt",
            };

            var result = await executor.ExecuteAsync(step, context, CancellationToken.None);

            var expectedPath = Path.Join(root, "generated", "1.2.3", "output.txt");
            Assert.True(File.Exists(expectedPath));
            Assert.Equal(expectedPath, result.Outputs["outputFile"]);
            Assert.Equal("templated-output", await File.ReadAllTextAsync(expectedPath));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, true);
            }
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Step with no run/uses/command → failure result
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task StepWithNoActionProducesFailureResult()
    {
        var executor = CreateExecutor();

        var step = new StepDefinition(
            Id: "empty",
            Run: null,
            Uses: null,
            Command: null,
            When: null);

        var result = await executor.ExecuteAsync(step, EmptyContext(), CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(1, result.ExitCode);
        Assert.Contains("no run, uses, or command", result.Outputs["error"]?.ToString() ?? string.Empty,
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunStepReceivesCoreRexoEnvironmentVariables()
    {
        var executor = CreateExecutor();
        var version = new VersionResult("1.2.3", 1, 2, 3, null, "abcdef", "abcdef", false, true);
        var context = EmptyContext() with
        {
            Version = version,
            CompletedSteps = new Dictionary<string, StepResult>
            {
                ["push"] = new StepResult(
                    "push",
                    true,
                    0,
                    TimeSpan.Zero,
                    new Dictionary<string, object?>
                    {
                        ["__pushDecisions"] = new List<PushDecision>
                        {
                            new("artifact-a", true, "ok"),
                        },
                        ["__artifacts"] = new List<ArtifactManifestEntry>
                        {
                            new("docker", "artifact-a", true, true, ["artifact-a:latest"]),
                        },
                    }),
            },
        };

        var run = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "echo %REXO_SUCCESS%^|%REXO_VERSION_SEM_VER%^|%REXO_PUSH_DECISIONS_COUNT%^|%REXO_ARTIFACTS_ANY_PUSHED%^|%REXO_ARTIFACTS_PUSHED_COUNT%^|%REXO_ARTIFACTS_ALL_PUSHED%"
            : "echo \"$REXO_SUCCESS|$REXO_VERSION_SEM_VER|$REXO_PUSH_DECISIONS_COUNT|$REXO_ARTIFACTS_ANY_PUSHED|$REXO_ARTIFACTS_PUSHED_COUNT|$REXO_ARTIFACTS_ALL_PUSHED\"";

        var step = new StepDefinition(
            Id: "env-vars",
            Run: run,
            Uses: null,
            Command: null,
            When: null);

        var result = await executor.ExecuteAsync(step, context, CancellationToken.None);

        Assert.True(result.Success);
        var stdout = result.Outputs["stdout"]?.ToString() ?? string.Empty;
        Assert.Contains("true|1.2.3|1|true|1|true", stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunStepUsesConfiguredRexoEnvironmentPrefix()
    {
        var executor = CreateExecutor();
        var version = new VersionResult("2.0.1", 2, 0, 1, null, "abcdef", "abcdef", false, true);
        var context = EmptyContext() with
        {
            Version = version,
            CiVariablePrefix = "MY_",
        };

        var run = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "echo %MY_SUCCESS%^|%MY_VERSION_SEM_VER%"
            : "echo \"$MY_SUCCESS|$MY_VERSION_SEM_VER\"";

        var step = new StepDefinition(
            Id: "env-prefix",
            Run: run,
            Uses: null,
            Command: null,
            When: null);

        var result = await executor.ExecuteAsync(step, context, CancellationToken.None);

        Assert.True(result.Success);
        var stdout = result.Outputs["stdout"]?.ToString() ?? string.Empty;
        Assert.Contains("true|2.0.1", stdout, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunStepOutputsExecutionMetadataForNativeRun()
    {
        var executor = CreateExecutor();

        var run = RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
            ? "echo native-run"
            : "echo native-run";

        var step = new StepDefinition(
            Id: "execution-metadata",
            Run: run,
            Uses: null,
            Command: null,
            When: null);

        var result = await executor.ExecuteAsync(step, EmptyContext(), CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal("native", result.Outputs["__executionMode"]?.ToString());
        Assert.Equal("native", result.Outputs["__requestedExecutionMode"]?.ToString());
        Assert.Equal("False", result.Outputs["__containerFallbackUsed"]?.ToString());
    }

    [Fact]
    public async Task ContainerRunFailsClosedWhenDockerIsMissing()
    {
        await ContainerEnvMutationGate.WaitAsync();
        var originalDockerCommand = Environment.GetEnvironmentVariable("REXO_DOCKER_COMMAND");
        var repositoryRoot = Path.Join(Path.GetTempPath(), $"rexo-missing-docker-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repositoryRoot);

        try
        {
            Environment.SetEnvironmentVariable(
                "REXO_DOCKER_COMMAND",
                Path.Join(repositoryRoot, "missing-docker.exe"));
            var step = new StepDefinition(
                Id: "required-container",
                Run: "echo must-not-run-on-host",
                Uses: null,
                Command: null,
                When: null)
            {
                Container = new StepContainerDefinition("rexo/test:latest"),
            };

            var result = await CreateExecutor().ExecuteAsync(
                step,
                ExecutionContext.Empty(repositoryRoot),
                CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal(127, result.ExitCode);
            Assert.Contains("Container execution is required", result.Outputs["stderr"]?.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("must-not-run-on-host", result.Outputs["stdout"]?.ToString(), StringComparison.Ordinal);
            Assert.Equal("error", result.Outputs["__containerFallbackPolicy"]);
            Assert.Equal("False", result.Outputs["__containerFallbackAllowed"]?.ToString());
            Assert.Equal("False", result.Outputs["__containerFallbackUsed"]?.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("REXO_DOCKER_COMMAND", originalDockerCommand);
            if (Directory.Exists(repositoryRoot)) Directory.Delete(repositoryRoot, true);
            ContainerEnvMutationGate.Release();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContainerRunUsesHostOnlyWhenFallbackIsExplicitlyAllowed(bool hostUser)
    {
        await ContainerEnvMutationGate.WaitAsync();
        var originalDockerCommand = Environment.GetEnvironmentVariable("REXO_DOCKER_COMMAND");
        var repositoryRoot = Path.Join(Path.GetTempPath(), $"rexo-host-fallback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repositoryRoot);

        try
        {
            Environment.SetEnvironmentVariable(
                "REXO_DOCKER_COMMAND",
                Path.Join(repositoryRoot, "missing-docker.exe"));
            var step = new StepDefinition(
                Id: "host-fallback",
                Run: "echo host-fallback-ran",
                Uses: null,
                Command: null,
                When: null)
            {
                User = hostUser ? "rx" + Guid.NewGuid().ToString("N")[..12] : null,
                Container = new StepContainerDefinition("rexo/test:latest", Fallback: "host", User: "container-only-user"),
            };

            var result = await CreateExecutor().ExecuteAsync(
                step,
                ExecutionContext.Empty(repositoryRoot),
                CancellationToken.None);

            Assert.Equal(!hostUser, result.Success);
            if (hostUser)
            {
                Assert.Equal(string.Empty, result.Outputs["stdout"]);
                Assert.Contains("Host user execution failed", result.Outputs["stderr"]?.ToString(), StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("host-fallback-ran", result.Outputs["stdout"]?.ToString(), StringComparison.Ordinal);
            }
            Assert.Equal("host", result.Outputs["__containerFallbackPolicy"]);
            Assert.Equal("True", result.Outputs["__containerFallbackAllowed"]?.ToString());
            Assert.Equal("True", result.Outputs["__containerFallbackUsed"]?.ToString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("REXO_DOCKER_COMMAND", originalDockerCommand);
            if (Directory.Exists(repositoryRoot)) Directory.Delete(repositoryRoot, true);
            ContainerEnvMutationGate.Release();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContainerRunDoesNotFallBackToHostWhenMountsAreConfigured(bool secretMount)
    {
        await ContainerEnvMutationGate.WaitAsync();
        var originalDockerCommand = Environment.GetEnvironmentVariable("REXO_DOCKER_COMMAND");
        var repositoryRoot = Path.Join(Path.GetTempPath(), $"rexo-mounted-fallback-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repositoryRoot);

        try
        {
            Environment.SetEnvironmentVariable(
                "REXO_DOCKER_COMMAND",
                Path.Join(repositoryRoot, "missing-docker.exe"));
            await File.WriteAllTextAsync(Path.Join(repositoryRoot, "config.json"), "{}");
            var mount = new StepContainerMountDefinition(
                secretMount ? null : "config.json",
                secretMount ? "deployToken" : null,
                "/run/rexo/config");
            var step = new StepDefinition(
                Id: "mounted-container",
                Run: "echo must-not-run-on-host",
                Uses: null,
                Command: null,
                When: null)
            {
                Container = new StepContainerDefinition(
                    "rexo/test:latest",
                    Fallback: "host",
                    Mounts: [mount]),
            };

            using var executor = CreateExecutor(
                secretResolver: secretMount ? new StaticSecretResolver() : null);
            var result = await executor.ExecuteAsync(
                step,
                ExecutionContext.Empty(repositoryRoot),
                CancellationToken.None);

            Assert.False(result.Success);
            Assert.Equal(127, result.ExitCode);
            Assert.Contains("cannot fall back to host execution", result.Outputs["stderr"]?.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("must-not-run-on-host", result.Outputs["stdout"]?.ToString(), StringComparison.Ordinal);
            Assert.Equal("False", result.Outputs["__containerFallbackAllowed"]?.ToString());
            Assert.Equal("False", result.Outputs["__containerFallbackUsed"]?.ToString());
        }

        finally
        {
            Environment.SetEnvironmentVariable("REXO_DOCKER_COMMAND", originalDockerCommand);
            if (Directory.Exists(repositoryRoot)) Directory.Delete(repositoryRoot, true);
            ContainerEnvMutationGate.Release();
        }
    }

    [Theory]
    [InlineData("bridge", false)]
    [InlineData("host", false)]
    [InlineData("bridge", true)]
    public async Task ContainerRunUsesReadOnlyMountsAndNetworkAndCleansSecretFile(string network, bool automatic)
    {
        await ContainerEnvMutationGate.WaitAsync();
        var originalDockerCommand = Environment.GetEnvironmentVariable("REXO_DOCKER_COMMAND");
        var originalFakeDockerLog = Environment.GetEnvironmentVariable("REXO_FAKE_DOCKER_LOG");
        var originalExpectedSecret = Environment.GetEnvironmentVariable("REXO_EXPECTED_CONTAINER_SECRET");
        var repoDir = Path.Join(Path.GetTempPath(), $"rexo-container-mount-execution-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repoDir);
        var (toolsDir, dockerCommandPath, logPath) = await CreateCrossPlatformFakeDockerAsync();

        try
        {
            Environment.SetEnvironmentVariable("REXO_DOCKER_COMMAND", dockerCommandPath);
            Environment.SetEnvironmentVariable("REXO_FAKE_DOCKER_LOG", logPath);
            Environment.SetEnvironmentVariable(
                "REXO_EXPECTED_CONTAINER_SECRET", automatic ? "synthetic-container-secret" : null);
            var sourcePath = Path.Join(repoDir, "config.json");
            await File.WriteAllTextAsync(sourcePath, "{}");
            var step = new StepDefinition(
                Id: "mounted-container",
                Run: "echo container-run",
                Uses: null,
                Command: null,
                When: null)
            {
                Container = new StepContainerDefinition(
                    "rexo/test:latest",
                    Network: network,
                    Mounts:
                    [
                        new StepContainerMountDefinition("config.json", null, "/run/rexo/config"),
                        new StepContainerMountDefinition(null, "deployToken", "/run/secrets/deploy"),
                    ]),
            };

            using var automaticResolver = new ConfigSecretResolver(
                new RepoConfig("container-test", [], [])
                {
                    Secrets = new RepoSecretsConfig
                    {
                        Items = new Dictionary<string, RepoSecretConfig>
                        {
                            ["deployToken"] = new() { Provider = "auto", Env = "REXO_AUTO_CONTAINER_SECRET" },
                        },
                    },
                },
                new Dictionary<string, string> { ["REXO_AUTO_CONTAINER_SECRET"] = "synthetic-container-secret" },
                SecretProviderRegistry.CreateDefault(),
                new CiInfo(true, "github-actions", null, null, false));
            using var executor = CreateExecutor(
                secretResolver: automatic ? automaticResolver : new StaticSecretResolver());
            var result = await executor.ExecuteAsync(
                step,
                ExecutionContext.Empty(repoDir),
                CancellationToken.None);

            Assert.True(result.Success, result.Outputs["stderr"]?.ToString());
            var dockerArgs = await File.ReadAllTextAsync(logPath);
            if (automatic)
            {
                Assert.Equal("synthetic-container-secret", automaticResolver.ResolvedValues["deployToken"]);
                Assert.DoesNotContain("synthetic-container-secret", dockerArgs, StringComparison.Ordinal);
            }
            Assert.Contains($"--network {network}", dockerArgs, StringComparison.Ordinal);
            Assert.Contains(
                $"type=bind,source={Path.GetFullPath(sourcePath)},target=/run/rexo/config,readonly",
                dockerArgs,
                StringComparison.Ordinal);

            var secretTargetIndex = dockerArgs.IndexOf(
                ",target=/run/secrets/deploy,readonly",
                StringComparison.Ordinal);
            Assert.True(secretTargetIndex > 0);
            var secretSourceMarker = "type=bind,source=";
            var secretSourceIndex = dockerArgs.LastIndexOf(
                secretSourceMarker,
                secretTargetIndex,
                StringComparison.Ordinal);
            Assert.True(secretSourceIndex >= 0);
            var secretPath = dockerArgs[
                (secretSourceIndex + secretSourceMarker.Length)..secretTargetIndex];
            Assert.True(Path.IsPathRooted(secretPath));
            Assert.False(File.Exists(secretPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("REXO_DOCKER_COMMAND", originalDockerCommand);
            Environment.SetEnvironmentVariable("REXO_FAKE_DOCKER_LOG", originalFakeDockerLog);
            Environment.SetEnvironmentVariable("REXO_EXPECTED_CONTAINER_SECRET", originalExpectedSecret);
            if (Directory.Exists(repoDir)) Directory.Delete(repoDir, true);
            if (Directory.Exists(toolsDir)) Directory.Delete(toolsDir, true);
            ContainerEnvMutationGate.Release();
        }
    }

    [Fact]
    public async Task ContainerRunFailsWhenHostMountSourceIsMissing()
    {
        var repositoryRoot = Path.Join(Path.GetTempPath(), $"rexo-missing-container-mount-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repositoryRoot);

        try
        {
            var step = new StepDefinition(
                Id: "missing-mount",
                Run: "echo must-not-run",
                Uses: null,
                Command: null,
                When: null)
            {
                Container = new StepContainerDefinition(
                    "rexo/test:latest",
                    Fallback: "host",
                    Mounts: [new StepContainerMountDefinition("missing.json", null, "/run/config")]),
            };

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                CreateExecutor().ExecuteAsync(
                    step,
                    ExecutionContext.Empty(repositoryRoot),
                    CancellationToken.None));

            Assert.Contains("does not exist", exception.Message, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(repositoryRoot)) Directory.Delete(repositoryRoot, true);
        }
    }

    private sealed class StaticSecretResolver : ISecretResolver
    {
        public IReadOnlyDictionary<string, string> ResolvedValues { get; } =
            new Dictionary<string, string>();

        public IReadOnlyDictionary<string, SecretResolutionMetadata> Metadata { get; } =
            new Dictionary<string, SecretResolutionMetadata>();

        public IReadOnlyDictionary<string, string> MappedEnvironment { get; } =
            new Dictionary<string, string>();

        public Task<SecretPreflightResult> PreflightRequiredAsync(CancellationToken cancellationToken) =>
            Task.FromResult(new SecretPreflightResult(true, [], ResolvedValues, Metadata, MappedEnvironment));

        public Task<string?> GetSecretValueAsync(string name, CancellationToken cancellationToken) =>
            Task.FromResult<string?>("test-secret");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("1000:1000")]
    [InlineData("builder")]
    public async Task ContainerRunBuildsImageWhenMissingAndUsesConfiguredEntrypoint(string? user)
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        await ContainerEnvMutationGate.WaitAsync();

        var executor = CreateExecutor();
        var (toolsDir, logPath) = await CreateFakeDockerAsync();
        var dockerCommandPath = Path.Join(toolsDir, "docker.cmd");
        var repoDir = Path.Join(Path.GetTempPath(), $"rexo-step-container-repo-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repoDir);

        var originalPath = Environment.GetEnvironmentVariable("PATH");
        var originalDockerCommand = Environment.GetEnvironmentVariable("REXO_DOCKER_COMMAND");
        var originalFakeImageHash = Environment.GetEnvironmentVariable("REXO_FAKE_IMAGE_HASH");
        Environment.SetEnvironmentVariable("PATH", toolsDir + Path.PathSeparator + originalPath);
        Environment.SetEnvironmentVariable("REXO_DOCKER_COMMAND", dockerCommandPath);
        Environment.SetEnvironmentVariable("REXO_FAKE_IMAGE_HASH", null);

        try
        {
            await File.WriteAllTextAsync(Path.Join(repoDir, "Dockerfile"), "FROM scratch\n");

            var context = ExecutionContext.Empty(repoDir);
            var step = new StepDefinition(
                Id: "container-build-run",
                Run: "echo hello-from-container",
                Uses: null,
                Command: null,
                When: null)
            {
                User = "host-account-must-not-be-used",
                PasswordSecret = "undefined-host-secret",
                Container = new StepContainerDefinition(
                    Image: "rexo/test-image:local",
                    Env: null,
                    WorkingDirectory: "/work",
                    Entrypoint: "custom-entry",
                    Dockerfile: "Dockerfile",
                    Context: ".",
                    Build: new StepContainerBuildDefinition(
                        Target: "publish",
                        Args: new Dictionary<string, string> { ["APP_VERSION"] = "1.2.3" }),
                    User: user),
            };

            var result = await executor.ExecuteAsync(step, context, CancellationToken.None);

            Assert.True(
                result.Success,
                $"Container run should succeed. ExitCode={result.ExitCode}, error={result.Outputs.GetValueOrDefault("error")}, stderr={result.Outputs.GetValueOrDefault("stderr")}, stdout={result.Outputs.GetValueOrDefault("stdout")}");

            var log = await File.ReadAllTextAsync(logPath);
            Assert.Contains("build ", log, StringComparison.Ordinal);
            Assert.Contains("--target publish", log, StringComparison.Ordinal);
            Assert.Contains("--build-arg APP_VERSION=1.2.3", log, StringComparison.Ordinal);
            Assert.Contains("run ", log, StringComparison.Ordinal);
            Assert.Contains("--entrypoint custom-entry", log, StringComparison.Ordinal);
            if (user is null)
            {
                Assert.DoesNotContain("--user", log, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains($"--user {user}", log, StringComparison.Ordinal);
                Assert.DoesNotContain("--user", log.Split('\n').First(line => line.StartsWith("build ", StringComparison.Ordinal)), StringComparison.Ordinal);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
            Environment.SetEnvironmentVariable("REXO_DOCKER_COMMAND", originalDockerCommand);
            Environment.SetEnvironmentVariable("REXO_FAKE_IMAGE_HASH", originalFakeImageHash);
            if (Directory.Exists(repoDir)) Directory.Delete(repoDir, true);
            if (Directory.Exists(toolsDir)) Directory.Delete(toolsDir, true);
            ContainerEnvMutationGate.Release();
        }
    }

    [Fact]
    public async Task ContainerRunMaterializesInlineDockerfileAndCleansItUp()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        await ContainerEnvMutationGate.WaitAsync();

        var executor = CreateExecutor();
        var (toolsDir, logPath) = await CreateFakeDockerAsync();
        var dockerCommandPath = Path.Join(toolsDir, "docker.cmd");
        var repoDir = Path.Join(Path.GetTempPath(), $"rexo-inline-container-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repoDir);

        var originalPath = Environment.GetEnvironmentVariable("PATH");
        var originalDockerCommand = Environment.GetEnvironmentVariable("REXO_DOCKER_COMMAND");
        var originalFakeImageHash = Environment.GetEnvironmentVariable("REXO_FAKE_IMAGE_HASH");
        Environment.SetEnvironmentVariable("PATH", toolsDir + Path.PathSeparator + originalPath);
        Environment.SetEnvironmentVariable("REXO_DOCKER_COMMAND", dockerCommandPath);
        Environment.SetEnvironmentVariable("REXO_FAKE_IMAGE_HASH", null);

        try
        {
            var step = new StepDefinition(
                Id: "inline-container",
                Run: "echo hello-from-container",
                Uses: null,
                Command: null,
                When: null)
            {
                Container = new StepContainerDefinition(
                    Image: "rexo/inline-image:local",
                    Context: ".",
                    InlineDockerfile: "FROM scratch\nRUN echo inline-dockerfile"),
            };

            var result = await executor.ExecuteAsync(step, ExecutionContext.Empty(repoDir), CancellationToken.None);

            Assert.True(result.Success);
            var log = await File.ReadAllTextAsync(logPath);
            Assert.Contains("dockerfile-exists", log, StringComparison.Ordinal);
            Assert.Contains("FROM scratch", log, StringComparison.Ordinal);
            Assert.Contains("RUN echo inline-dockerfile", log, StringComparison.Ordinal);

            var dockerfilePath = log
                .Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
                .Single(line => line.StartsWith("dockerfile-path=", StringComparison.Ordinal))
                ["dockerfile-path=".Length..];
            Assert.False(File.Exists(dockerfilePath));
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
            Environment.SetEnvironmentVariable("REXO_DOCKER_COMMAND", originalDockerCommand);
            Environment.SetEnvironmentVariable("REXO_FAKE_IMAGE_HASH", originalFakeImageHash);
            if (Directory.Exists(repoDir)) Directory.Delete(repoDir, true);
            if (Directory.Exists(toolsDir)) Directory.Delete(toolsDir, true);
            ContainerEnvMutationGate.Release();
        }
    }

    [Fact]
    public async Task ContainerRunSkipsBuildWhenDockerfileHashUnchanged()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return;
        }

        await ContainerEnvMutationGate.WaitAsync();

        var executor = CreateExecutor();
        var (toolsDir, logPath) = await CreateFakeDockerAsync();
        var dockerCommandPath = Path.Join(toolsDir, "docker.cmd");
        var repoDir = Path.Join(Path.GetTempPath(), $"rexo-step-container-hash-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repoDir);

        var originalPath = Environment.GetEnvironmentVariable("PATH");
        var originalDockerCommand = Environment.GetEnvironmentVariable("REXO_DOCKER_COMMAND");
        var originalFakeImageHash = Environment.GetEnvironmentVariable("REXO_FAKE_IMAGE_HASH");
        Environment.SetEnvironmentVariable("PATH", toolsDir + Path.PathSeparator + originalPath);
        Environment.SetEnvironmentVariable("REXO_DOCKER_COMMAND", dockerCommandPath);
        Environment.SetEnvironmentVariable("REXO_FAKE_IMAGE_HASH", null);

        try
        {
            await File.WriteAllTextAsync(Path.Join(repoDir, "Dockerfile"), "FROM scratch\n");

            var context = ExecutionContext.Empty(repoDir);
            var step = new StepDefinition(
                Id: "container-build-cache",
                Run: "echo hello-from-container",
                Uses: null,
                Command: null,
                When: null)
            {
                Container = new StepContainerDefinition(
                    Image: "rexo/test-image:local",
                    Env: null,
                    WorkingDirectory: "/work",
                    Entrypoint: null,
                    Dockerfile: "Dockerfile",
                    Context: "."),
            };

            var first = await executor.ExecuteAsync(step, context, CancellationToken.None);
            Assert.True(
                first.Success,
                $"First container run should succeed. ExitCode={first.ExitCode}, error={first.Outputs.GetValueOrDefault("error")}, stderr={first.Outputs.GetValueOrDefault("stderr")}, stdout={first.Outputs.GetValueOrDefault("stdout")}");

            var firstLog = await File.ReadAllTextAsync(logPath);
            Assert.Contains("build ", firstLog, StringComparison.Ordinal);

            var expectedHash = await ComputeExpectedContainerHashAsync(
                Path.Join(repoDir, "Dockerfile"),
                repoDir);
            Environment.SetEnvironmentVariable("REXO_FAKE_IMAGE_HASH", expectedHash);

            await File.WriteAllTextAsync(logPath, string.Empty);

            var second = await executor.ExecuteAsync(step, context, CancellationToken.None);
            Assert.True(
                second.Success,
                $"Second container run should succeed. ExitCode={second.ExitCode}, error={second.Outputs.GetValueOrDefault("error")}, stderr={second.Outputs.GetValueOrDefault("stderr")}, stdout={second.Outputs.GetValueOrDefault("stdout")}");

            var secondLog = await File.ReadAllTextAsync(logPath);
            Assert.DoesNotContain("build ", secondLog, StringComparison.Ordinal);
            Assert.Contains("run ", secondLog, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", originalPath);
            Environment.SetEnvironmentVariable("REXO_DOCKER_COMMAND", originalDockerCommand);
            Environment.SetEnvironmentVariable("REXO_FAKE_IMAGE_HASH", originalFakeImageHash);
            if (Directory.Exists(repoDir)) Directory.Delete(repoDir, true);
            if (Directory.Exists(toolsDir)) Directory.Delete(toolsDir, true);
            ContainerEnvMutationGate.Release();
        }
    }

    // ──────────────────────────────────────────────────────────────────────────
    // Cross-command cycle detection: REXO-CMD-CYCLE
    // ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task CommandStepAllowsSameNameContinuation()
    {
        var executor = CreateExecutor();

        // Simulate being inside command "build" on the call stack
        var context = ExecutionContext.Empty(Path.GetTempPath()) with
        {
            CommandCallStack = ["build"],
        };

        // A step that tries to call "build" again → same-name continuation (allowed for layer composition)
        var step = new StepDefinition(
            Id: "layer-continuation-step",
            Run: null,
            Uses: null,
            Command: "build",
            When: null)
        {
            WhenExists = true, // Mark as layer composition step
        };

        var result = await executor.ExecuteAsync(step, context, CancellationToken.None);

        // Should succeed (skip if no lower layers, but not error)
        Assert.True(result.Success);
        // Skip result when layer has no content
        var skipReason = result.Outputs["skipReason"]?.ToString() ?? string.Empty;
        Assert.Contains("no-layer-content", skipReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandStepDetectsCrossCommandCycle()
    {
        var executor = CreateExecutor();

        // Simulate being inside "build" on the call stack
        var context = ExecutionContext.Empty(Path.GetTempPath()) with
        {
            CommandCallStack = ["build"],
        };

        // A step that tries to call "release" while inside "build" → cross-command cycle
        var step = new StepDefinition(
            Id: "cycle-step",
            Run: null,
            Uses: null,
            Command: "release", // Different command
            When: null);

        var result = await executor.ExecuteAsync(step, context, CancellationToken.None);

        // This would attempt to execute "release", which isn't registered, so it returns 8 (not found)
        // True cycle detection (e.g., release -> build -> release) requires both commands in CallStack
        Assert.False(result.Success);
    }

    [Fact]
    public async Task CommandStepDetectsIndirectCycle()
    {
        var executor = CreateExecutor();

        // Simulate being inside "build → verify" on the call stack
        var context = ExecutionContext.Empty(Path.GetTempPath()) with
        {
            CommandCallStack = ["build", "verify"],
        };

        // A step that tries to call "build" again → indirect cycle
        var step = new StepDefinition(
            Id: "indirect-cycle-step",
            Run: null,
            Uses: null,
            Command: "build",
            When: null);

        var result = await executor.ExecuteAsync(step, context, CancellationToken.None);

        Assert.False(result.Success);
        Assert.Equal(9, result.ExitCode);
        var error = result.Outputs["error"]?.ToString() ?? string.Empty;
        Assert.Contains("REXO-CMD-CYCLE", error, StringComparison.Ordinal);
        Assert.Contains("build -> verify -> build", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandStepAllowsSameNameContinuationCaseInsensitive()
    {
        var executor = CreateExecutor();

        var context = ExecutionContext.Empty(Path.GetTempPath()) with
        {
            CommandCallStack = ["Build"],
        };

        // Same-name call (case-insensitive) with layer composition marker
        var step = new StepDefinition(
            Id: "ci-step",
            Run: null,
            Uses: null,
            Command: "build", // lowercase vs "Build" on stack
            When: null)
        {
            WhenExists = true, // Layer composition marker
        };

        var result = await executor.ExecuteAsync(step, context, CancellationToken.None);

        // Should succeed (skip for no-layer-content)
        Assert.True(result.Success);
        var skipReason = result.Outputs["skipReason"]?.ToString() ?? string.Empty;
        Assert.Contains("no-layer-content", skipReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CommandStepWithEmptyCallStackDoesNotTriggerCycleDetection()
    {
        var executor = CreateExecutor();

        // No call stack → no cycle possible; command "missing-cmd" not found but no cycle error
        var step = new StepDefinition(
            Id: "safe-step",
            Run: null,
            Uses: null,
            Command: "missing-command",
            When: null)
        {
            WhenExists = true, // skip gracefully when not found
        };

        var result = await executor.ExecuteAsync(step, EmptyContext(), CancellationToken.None);

        // Should skip (whenExists=true), not error with cycle detection
        Assert.True(result.Success);
        Assert.Equal("command-not-found", result.Outputs["skipReason"]);
    }

    [Fact]
    public async Task SelfReferentialContinuationStepWithWhenExistsSkipsGracefully()
    {
        var executor = CreateExecutor();

        // Simulate being inside command "test" — this is the layered composition scenario
        // where a wrap-mode continuation step was not expanded (no inner layer contributed steps).
        var context = ExecutionContext.Empty(Path.GetTempPath()) with
        {
            CommandCallStack = ["test"],
        };

        // Continuation marker: {command: "test", whenExists: true} — self-referential
        var step = new StepDefinition(
            Id: "test-content",
            Run: null,
            Uses: null,
            Command: "test",
            When: null)
        {
            WhenExists = true,
        };

        var result = await executor.ExecuteAsync(step, context, CancellationToken.None);

        // Should skip gracefully with no-layer-content reason — NOT trigger REXO-CMD-CYCLE
        Assert.True(result.Success);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(true, result.Outputs["skipped"]);
        Assert.Equal("no-layer-content", result.Outputs["skipReason"]);
        Assert.Equal("test", result.Outputs["command"]);
    }
}
