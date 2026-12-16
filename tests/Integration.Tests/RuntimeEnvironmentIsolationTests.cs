namespace Rexo.Integration.Tests;

using Rexo.Cli;
using Rexo.Configuration;

[Collection("IntegrationSequential")]
public sealed class RuntimeEnvironmentIsolationTests
{
    [Fact]
    public async Task NativeWindowsRunPreservesDotenvFileLayerPrecedenceAcrossCaseVariants()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Join(Path.GetTempPath(), $"rexo-windows-dotenv-precedence-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(root, ".rexo"));
        var oldDirectory = Environment.CurrentDirectory;
        var previous = Environment.GetEnvironmentVariable("APP_VALUE");
        try
        {
            Environment.SetEnvironmentVariable("APP_VALUE", null);
            await File.WriteAllTextAsync(Path.Join(root, ".env"), "APP_VALUE=root-upper\napp_value=root-lower\n");
            await File.WriteAllTextAsync(Path.Join(root, ".rexo", ".env"), "APP_VALUE=nested-upper\n");
            var configPath = Path.Join(root, "rexo.yaml");
            await File.WriteAllTextAsync(configPath, """
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: windows-dotenv-precedence
                commands:
                  probe:
                    steps:
                      - run: set APP_VALUE > observed.txt
                """);
            Environment.CurrentDirectory = root;

            var exitCode = await Program.ExecuteAsync(["run", "probe"], CancellationToken.None);

            Assert.Equal(0, exitCode);
            Assert.Equal("APP_VALUE=nested-upper", (await File.ReadAllTextAsync(Path.Join(root, "observed.txt"))).Trim());
        }
        finally
        {
            Environment.CurrentDirectory = oldDirectory;
            Environment.SetEnvironmentVariable("APP_VALUE", previous);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task WindowsContainerCaseCollisionFailsBeforeDockerReceivesTheEnvironment()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var root = Path.Join(Path.GetTempPath(), $"rexo-windows-docker-case-collision-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(root, ".rexo"));
        var oldDirectory = Environment.CurrentDirectory;
        const string dockerCommandName = "REXO_DOCKER_COMMAND";
        const string markerName = "APP_FAKE_DOCKER_MARKER";
        var previousDocker = Environment.GetEnvironmentVariable(dockerCommandName);
        var previousMarker = Environment.GetEnvironmentVariable(markerName);
        try
        {
            var marker = Path.Join(root, "docker-invoked.txt");
            var fakeDocker = Path.Join(root, "docker.cmd");
            await File.WriteAllTextAsync(fakeDocker, "@echo off\r\necho invoked > \"%APP_FAKE_DOCKER_MARKER%\"\r\n");
            Environment.SetEnvironmentVariable(dockerCommandName, fakeDocker);
            Environment.SetEnvironmentVariable(markerName, marker);
            var configPath = Path.Join(root, "rexo.yaml");
            await File.WriteAllTextAsync(configPath, """
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: windows-docker-case-collision
                commands:
                  probe:
                    steps:
                      - run: echo ok
                        container:
                          image: test-image
                          env:
                            APP_VALUE: first
                            app_value: second
                """);
            var parsedConfig = await RepoConfigurationLoader.LoadAsync(configPath, CancellationToken.None);
            Assert.Equal(2, parsedConfig.Commands!["probe"].Steps[0].Container!.Env!.Count);
            Environment.CurrentDirectory = root;

            var exitCode = await Program.ExecuteAsync(["run", "probe"], CancellationToken.None);

            Assert.NotEqual(0, exitCode);
            Assert.False(File.Exists(marker));
        }
        finally
        {
            Environment.CurrentDirectory = oldDirectory;
            Environment.SetEnvironmentVariable(dockerCommandName, previousDocker);
            Environment.SetEnvironmentVariable(markerName, previousMarker);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task FileLoadingAndAmbientInheritanceCanBeDisabledIndependently()
    {
        var root = Path.Join(Path.GetTempPath(), $"rexo-independent-env-controls-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var oldDirectory = Environment.CurrentDirectory;
        const string ambientName = "APP_CONTROL_AMBIENT";
        const string dotenvName = "APP_CONTROL_DOTENV";
        const string nestedName = "APP_CONTROL_NESTED";
        var names = new[] { ambientName, dotenvName, nestedName };
        var previous = names.ToDictionary(name => name, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
        var command = OperatingSystem.IsWindows() ? "set > observed.txt" : "env > observed.txt";
        try
        {
            Environment.SetEnvironmentVariable(ambientName, "ambient-value");
            Environment.SetEnvironmentVariable(dotenvName, null);
            Environment.SetEnvironmentVariable(nestedName, null);
            var scenarios = new[]
            {
                (Name: "files-off", LoadFiles: false, Inherit: true, Ambient: true, Dotenv: false),
                (Name: "inheritance-off", LoadFiles: true, Inherit: false, Ambient: false, Dotenv: true),
            };
            foreach (var scenario in scenarios)
            {
                var scenarioRoot = Path.Join(root, scenario.Name);
                Directory.CreateDirectory(Path.Join(scenarioRoot, ".rexo"));
                await File.WriteAllTextAsync(Path.Join(scenarioRoot, ".env"), "APP_CONTROL_DOTENV=from-root-file\n");
                await File.WriteAllTextAsync(Path.Join(scenarioRoot, ".rexo", ".env"), "APP_CONTROL_NESTED=from-nested-file\n");
                await File.WriteAllTextAsync(Path.Join(scenarioRoot, "rexo.yaml"), $$"""
                    $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                    schemaVersion: "1.0"
                    name: independent-env-controls
                    runtime:
                      environment:
                        loadFiles: {{scenario.LoadFiles.ToString().ToLowerInvariant()}}
                        inherit: {{scenario.Inherit.ToString().ToLowerInvariant()}}
                    commands:
                      probe:
                        steps:
                          - run: {{command}}
                    """);

                Environment.CurrentDirectory = scenarioRoot;
                Assert.Equal(0, await Program.ExecuteAsync(["run", "probe"], CancellationToken.None));
                var observed = await File.ReadAllTextAsync(Path.Join(scenarioRoot, "observed.txt"));
                Assert.Equal(scenario.Ambient, observed.Contains($"{ambientName}=", StringComparison.OrdinalIgnoreCase));
                Assert.Equal(scenario.Dotenv, observed.Contains("APP_CONTROL_DOTENV=", StringComparison.OrdinalIgnoreCase));
                Assert.Equal(scenario.Dotenv, observed.Contains("APP_CONTROL_NESTED=", StringComparison.OrdinalIgnoreCase));
            }
        }
        finally
        {
            Environment.CurrentDirectory = oldDirectory;
            foreach (var (name, value) in previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task NativeRunDotenvOverridesInheritedAmbientValue()
    {
        var root = Path.Join(Path.GetTempPath(), $"rexo-env-precedence-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var oldDirectory = Environment.CurrentDirectory;
        const string name = "REXO_RUNTIME_PRECEDENCE_VALUE";
        var previous = Environment.GetEnvironmentVariable(name);
        var command = OperatingSystem.IsWindows()
            ? $"set {name} > observed.txt"
            : $"printf '%s' \"${name}\" > observed.txt";
        try
        {
            Environment.SetEnvironmentVariable(name, "ambient-value");
            await File.WriteAllTextAsync(Path.Join(root, ".env"), $"{name}=dotenv-value\n");
            await File.WriteAllTextAsync(Path.Join(root, "rexo.yaml"), $$"""
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: environment-precedence
                commands:
                  probe:
                    steps:
                      - run: {{command}}
                """);
            Environment.CurrentDirectory = root;

            var exitCode = await Program.ExecuteAsync(["run", "probe"], CancellationToken.None);

            Assert.Equal(0, exitCode);
            var expected = OperatingSystem.IsWindows() ? $"{name}=dotenv-value" : "dotenv-value";
            Assert.Equal(expected, (await File.ReadAllTextAsync(Path.Join(root, "observed.txt"))).Trim());
        }
        finally
        {
            Environment.CurrentDirectory = oldDirectory;
            Environment.SetEnvironmentVariable(name, previous);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task LegacyRunStillInheritsAmbientAndBothEnvironmentFiles()
    {
        var root = Path.Join(Path.GetTempPath(), $"rexo-legacy-env-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(root, ".rexo"));
        var oldDirectory = Environment.CurrentDirectory;
        var previous = Environment.GetEnvironmentVariable("APP_LEGACY_AMBIENT");
        try
        {
            Environment.SetEnvironmentVariable("APP_LEGACY_AMBIENT", "ambient");
            await File.WriteAllTextAsync(Path.Join(root, ".env"), "APP_LEGACY_ROOT=root\n");
            await File.WriteAllTextAsync(Path.Join(root, ".rexo", ".env"), "APP_LEGACY_NESTED=nested\n");
            var command = OperatingSystem.IsWindows() ? "set > observed.txt" : "env > observed.txt";
            await File.WriteAllTextAsync(Path.Join(root, "rexo.yaml"), $$"""
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: legacy
                commands:
                  probe:
                    steps:
                      - run: {{command}}
                """);
            Environment.CurrentDirectory = root;
            Assert.Equal(0, await Program.ExecuteAsync(["run", "probe"], CancellationToken.None));
            var observed = await File.ReadAllTextAsync(Path.Join(root, "observed.txt"));
            Assert.Contains("APP_LEGACY_AMBIENT=ambient", observed, StringComparison.Ordinal);
            Assert.Contains("APP_LEGACY_ROOT=root", observed, StringComparison.Ordinal);
            Assert.Contains("APP_LEGACY_NESTED=nested", observed, StringComparison.Ordinal);
        }
        finally
        {
            Environment.CurrentDirectory = oldDirectory;
            Environment.SetEnvironmentVariable("APP_LEGACY_AMBIENT", previous);
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task DockerRunForwardsOnlySelectedNamesWithoutValuesInArguments()
    {
        var root = Path.Join(Path.GetTempPath(), $"rexo-docker-isolation-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(root, ".rexo"));
        var oldDirectory = Environment.CurrentDirectory;
        var names = new[] { "REXO_DOCKER_COMMAND", "APP_FAKE_ARGS", "APP_FAKE_ENV", "APP_TEST_REQUIRED", "APP_TEST_OPTIONAL", "APP_TEST_ALLOWED", "APP_REMOTE", "OP_SERVICE_ACCOUNT_TOKEN" };
        var previous = names.ToDictionary(name => name, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
        try
        {
            var docker = Path.Join(root, OperatingSystem.IsWindows() ? "docker.cmd" : "docker");
            var argsFile = Path.Join(root, "args.txt");
            var envFile = Path.Join(root, "env.txt");
            await File.WriteAllTextAsync(docker, OperatingSystem.IsWindows()
                ? "@echo off\r\necho %* > \"%APP_FAKE_ARGS%\"\r\nset > \"%APP_FAKE_ENV%\"\r\n"
                : "#!/bin/sh\nprintf '%s\\n' \"$*\" > \"$APP_FAKE_ARGS\"\nenv > \"$APP_FAKE_ENV\"\n");
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(docker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            Environment.SetEnvironmentVariable("REXO_DOCKER_COMMAND", docker);
            Environment.SetEnvironmentVariable("APP_FAKE_ARGS", argsFile);
            Environment.SetEnvironmentVariable("APP_FAKE_ENV", envFile);
            Environment.SetEnvironmentVariable("APP_TEST_REQUIRED", "special $!% & value");
            Environment.SetEnvironmentVariable("APP_TEST_OPTIONAL", null);
            Environment.SetEnvironmentVariable("APP_REMOTE", null);
            Environment.SetEnvironmentVariable("APP_TEST_ALLOWED", "approved");
            Environment.SetEnvironmentVariable("OP_SERVICE_ACCOUNT_TOKEN", "provider-bootstrap");
            await File.WriteAllTextAsync(Path.Join(root, ".env"), "APP_FILE_SECRET=file-value\nAPP_TEST_OPTIONAL=file-value\n");
            await File.WriteAllTextAsync(Path.Join(root, ".rexo", ".env"), "APP_OTHER_FILE_SECRET=file-value\n");
            var provider = await CreateFakeProviderAsync(root);
            await File.WriteAllTextAsync(Path.Join(root, "rexo.yaml"), $$"""
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: docker-isolation
                runtime:
                  environment:
                    loadFiles: false
                    inherit: false
                    allow: [APP_TEST_ALLOWED]
                secrets:
                  collections:
                    application:
                      provider: env
                      include: [APP_TEST_REQUIRED, APP_TEST_OPTIONAL]
                      optional: [APP_TEST_OPTIONAL]
                      mapToEnv: true
                    remote:
                      provider: 1password
                      selector: example
                      include: [APP_REMOTE]
                      mapToEnv: true
                      settings:
                        command: '{{provider}}'
                commands:
                  probe:
                    steps:
                      - run: echo ok
                        container:
                          image: test-image
                """);
            Environment.CurrentDirectory = root;
            Assert.Equal(0, await Program.ExecuteAsync(["run", "probe"], CancellationToken.None));
            var args = await File.ReadAllTextAsync(argsFile);
            var env = await File.ReadAllTextAsync(envFile);
            Assert.Contains("--env APP_TEST_ALLOWED", args, StringComparison.Ordinal);
            Assert.Contains("--env APP_TEST_REQUIRED", args, StringComparison.Ordinal);
            Assert.Contains("--env APP_REMOTE", args, StringComparison.Ordinal);
            Assert.DoesNotContain("OP_SERVICE_ACCOUNT_TOKEN", args, StringComparison.Ordinal);
            Assert.DoesNotContain("APP_FILE_SECRET", args, StringComparison.Ordinal);
            Assert.DoesNotContain("APP_OTHER_FILE_SECRET", args, StringComparison.Ordinal);
            Assert.DoesNotContain("APP_TEST_OPTIONAL", args, StringComparison.Ordinal);
            Assert.DoesNotContain("special $!% & value", args, StringComparison.Ordinal);
            Assert.Contains("APP_TEST_REQUIRED=special $!% & value", env, StringComparison.Ordinal);
            Assert.Contains("APP_REMOTE=provider-value", env, StringComparison.Ordinal);

            File.Delete(argsFile);
            Environment.SetEnvironmentVariable("APP_TEST_REQUIRED", null);
            Assert.NotEqual(0, await Program.ExecuteAsync(["run", "probe"], CancellationToken.None));
            Assert.False(File.Exists(argsFile));
        }
        finally
        {
            Environment.CurrentDirectory = oldDirectory;
            foreach (var (name, value) in previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task IsolatedRunImportsOnlyApprovedValuesAndRejectsMissingRequiredMembers()
    {
        var root = Path.Join(Path.GetTempPath(), $"rexo-isolation-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path.Join(root, ".rexo"));
        var oldDirectory = Environment.CurrentDirectory;
        var names = new[] { "APP_TEST_REQUIRED", "APP_TEST_OPTIONAL", "APP_TEST_ALLOWED", "APP_REMOTE", "OP_SERVICE_ACCOUNT_TOKEN" };
        var previous = names.ToDictionary(name => name, Environment.GetEnvironmentVariable, StringComparer.Ordinal);
        try
        {
            Environment.SetEnvironmentVariable("APP_TEST_REQUIRED", "special $!% & value");
            Environment.SetEnvironmentVariable("APP_TEST_OPTIONAL", null);
            Environment.SetEnvironmentVariable("APP_REMOTE", null);
            Environment.SetEnvironmentVariable("APP_TEST_ALLOWED", "approved");
            Environment.SetEnvironmentVariable("OP_SERVICE_ACCOUNT_TOKEN", "provider-bootstrap");
            await File.WriteAllTextAsync(Path.Join(root, ".env"), "APP_TEST_ROOT_FILE=from-root\nAPP_TEST_OPTIONAL=from-file\n");
            await File.WriteAllTextAsync(Path.Join(root, ".rexo", ".env"), "APP_TEST_NESTED_FILE=from-nested\n");
            var command = OperatingSystem.IsWindows() ? "set > observed.txt" : "env > observed.txt";
            var provider = await CreateFakeProviderAsync(root);
            await File.WriteAllTextAsync(Path.Join(root, "rexo.yaml"), $$"""
                $schema: https://raw.githubusercontent.com/agile-north/rexo/schema/v1.0/rexo.schema.json
                schemaVersion: "1.0"
                name: isolation
                runtime:
                  environment:
                    loadFiles: false
                    inherit: false
                    allow: [APP_TEST_ALLOWED]
                secrets:
                  collections:
                    application:
                      provider: env
                      include: [APP_TEST_REQUIRED, APP_TEST_OPTIONAL]
                      optional: [APP_TEST_OPTIONAL]
                      mapToEnv: true
                    remote:
                      provider: 1password
                      selector: example
                      include: [APP_REMOTE]
                      mapToEnv: true
                      settings:
                        command: '{{provider}}'
                commands:
                  probe:
                    steps:
                      - run: {{command}}
                """);
            Environment.CurrentDirectory = root;

            var exitCode = await Program.ExecuteAsync(["run", "probe"], CancellationToken.None);

            Assert.Equal(0, exitCode);
            var observed = await File.ReadAllTextAsync(Path.Join(root, "observed.txt"));
            Assert.Contains("APP_TEST_REQUIRED=special $!% & value", observed, StringComparison.Ordinal);
            Assert.Contains("APP_TEST_ALLOWED=approved", observed, StringComparison.Ordinal);
            Assert.Contains("APP_REMOTE=provider-value", observed, StringComparison.Ordinal);
            Assert.DoesNotContain("APP_TEST_OPTIONAL=", observed, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("APP_TEST_ROOT_FILE=", observed, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("APP_TEST_NESTED_FILE=", observed, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("OP_SERVICE_ACCOUNT_TOKEN=", observed, StringComparison.OrdinalIgnoreCase);

            File.Delete(Path.Join(root, "observed.txt"));
            Environment.SetEnvironmentVariable("APP_TEST_REQUIRED", null);
            exitCode = await Program.ExecuteAsync(["run", "probe"], CancellationToken.None);
            Assert.NotEqual(0, exitCode);
            Assert.False(File.Exists(Path.Join(root, "observed.txt")));
        }
        finally
        {
            Environment.CurrentDirectory = oldDirectory;
            foreach (var (name, value) in previous)
            {
                Environment.SetEnvironmentVariable(name, value);
            }
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<string> CreateFakeProviderAsync(string root)
    {
        var path = Path.Join(root, OperatingSystem.IsWindows() ? "fake-provider.cmd" : "fake-provider");
        await File.WriteAllTextAsync(path, OperatingSystem.IsWindows()
            ? "@echo off\r\nif not \"%OP_SERVICE_ACCOUNT_TOKEN%\"==\"provider-bootstrap\" exit /b 1\r\necho [{\"name\":\"APP_REMOTE\",\"value\":\"provider-value\"}]\r\n"
            : "#!/bin/sh\n[ \"$OP_SERVICE_ACCOUNT_TOKEN\" = provider-bootstrap ] || exit 1\nprintf '%s\\n' '[{\"name\":\"APP_REMOTE\",\"value\":\"provider-value\"}]'\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path.Replace("'", "''", StringComparison.Ordinal);
    }
}
