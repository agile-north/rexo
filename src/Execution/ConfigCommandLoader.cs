namespace Rexo.Execution;

using System.Text.Json;
using System.Text.RegularExpressions;
using System.Security.Cryptography;
using Rexo.Ci;
using Rexo.Configuration.Models;
using Rexo.Core.Abstractions;
using Rexo.Core.Environment;
using Rexo.Core.Models;
using Rexo.Execution.Secrets;
using Rexo.Templating;
using Rexo.Versioning;

public sealed class ConfigCommandLoader
{
    private const string DefaultOutputRoot = "artifacts";
    private const int DefaultMaxCommandDepth = 5;
    internal static readonly System.Text.Json.JsonSerializerOptions IndentedJsonOptions =
        new() { WriteIndented = true };

    private readonly BuiltinRegistry _builtinRegistry;
    private readonly ITemplateRenderer _templateRenderer;
    private readonly VersionProviderRegistry _versionProviders;
    private readonly Artifacts.ArtifactProviderRegistry _artifactProviders;
    private readonly SecretProviderRegistry _secretProviders;

    internal VersionProviderRegistry VersionProviders => _versionProviders;
    internal Artifacts.ArtifactProviderRegistry ArtifactProviders => _artifactProviders;

    /// <summary>Per-invocation cache for idempotent builtins (builtin:validate, builtin:resolve-version).</summary>
    internal Dictionary<string, StepResult> RunCache { get; } = new(StringComparer.Ordinal);

    public ConfigCommandLoader(
        BuiltinRegistry builtinRegistry,
        ITemplateRenderer templateRenderer,
        VersionProviderRegistry versionProviders,
        Artifacts.ArtifactProviderRegistry artifactProviders,
        SecretProviderRegistry? secretProviders = null)
    {
        _builtinRegistry = builtinRegistry;
        _templateRenderer = templateRenderer;
        _versionProviders = versionProviders;
        _artifactProviders = artifactProviders;
        _secretProviders = secretProviders ?? SecretProviderRegistry.CreateDefault();
    }

    public void LoadInto(
        CommandRegistry registry,
        RepoConfig config,
        string repositoryRoot,
        ICommandExecutor commandExecutor,
        RepoConfig? environmentConfig = null)
    {
        RegisterBuiltins(config, repositoryRoot);

        foreach (var (commandName, commandConfig) in config.Commands ?? [])
        {
            var name = commandName;
            var executionConfig = commandConfig.UsesEnvironment == true && environmentConfig is not null
                ? environmentConfig
                : config;
            var cmd = executionConfig.Commands?.TryGetValue(name, out var environmentCommand) == true
                ? environmentCommand
                : commandConfig;

            registry.RegisterConfigured(name, (invocation, ct) =>
                ExecuteWithRunEvidenceAsync(name, cmd, executionConfig, environmentConfig, invocation, repositoryRoot, commandExecutor, ct));
        }

        var configuredAliases = CreateAliasMap(config.Aliases);
        foreach (var (alias, target) in configuredAliases)
        {
            var aliasName = alias;
            var targetName = target;

            registry.RegisterConfiguredAlias(
                aliasName,
                targetName,
                CreateAliasHandler(aliasName, targetName, configuredAliases, registry));
        }
    }

    /// <summary>
    /// Loads commands and aliases from a policy definition into the registry.
    /// Policy commands have lower priority than config commands: a policy command is only
    /// registered when no command with the same name already exists.
    /// </summary>
    public void LoadPolicyCommandsInto(
        CommandRegistry registry,
        PolicyConfig policy,
        RepoConfig config,
        string repositoryRoot,
        ICommandExecutor commandExecutor,
        RepoConfig? environmentConfig = null)
    {
        if (policy.Commands is { Count: > 0 })
        {
            foreach (var (commandName, commandConfig) in policy.Commands)
            {
                if (registry.TryResolve(commandName, out _)) continue; // repo.json wins

                var name = commandName;
                var executionConfig = commandConfig.UsesEnvironment == true && environmentConfig is not null
                    ? environmentConfig
                    : config;
                var cmd = executionConfig.Commands?.TryGetValue(name, out var environmentCommand) == true
                    ? environmentCommand
                    : commandConfig;
                registry.RegisterConfigured(name, (invocation, ct) =>
                    ExecuteWithRunEvidenceAsync(name, cmd, executionConfig, environmentConfig, invocation, repositoryRoot, commandExecutor, ct));
            }
        }

        if (policy.Aliases is { Count: > 0 })
        {
            var aliasTargets = CreateAliasMap(policy.Aliases);
            foreach (var (alias, target) in CreateAliasMap(config.Aliases))
            {
                aliasTargets[alias] = target;
            }

            foreach (var (alias, target) in policy.Aliases)
            {
                if (registry.TryResolve(alias, out _)) continue; // repo.json wins

                var aliasName = alias;
                var targetName = target;
                registry.RegisterConfiguredAlias(
                    aliasName,
                    targetName,
                    CreateAliasHandler(aliasName, targetName, aliasTargets, registry));
            }
        }
    }

    private static Dictionary<string, string> CreateAliasMap(IReadOnlyDictionary<string, string>? aliases)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (aliases is not null)
        {
            foreach (var (alias, target) in aliases)
            {
                result[alias] = target;
            }
        }

        return result;
    }

    private static Func<CommandInvocation, CancellationToken, Task<CommandResult>> CreateAliasHandler(
        string aliasName,
        string targetName,
        IReadOnlyDictionary<string, string>? aliases,
        CommandRegistry registry) =>
        (invocation, cancellationToken) =>
        {
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { aliasName };
            var current = targetName;
            while (true)
            {
                if (!visited.Add(current))
                {
                    return Task.FromResult(CommandResult.Fail(aliasName, 8, $"Alias cycle detected while resolving '{aliasName}'."));
                }

                if (aliases?.TryGetValue(current, out var nextTarget) == true)
                {
                    current = nextTarget;
                    continue;
                }

                return registry.TryResolve(current, out var handler) && handler is not null
                    ? handler(invocation, cancellationToken)
                    : Task.FromResult(CommandResult.Fail(aliasName, 8, $"Alias target '{current}' not found."));
            }
        };

    private void RegisterBuiltins(RepoConfig config, string repositoryRoot)
    {
        var context = new ConfigBuiltinModuleContext(this, config, repositoryRoot);
        IConfigBuiltinModule[] modules =
        [
            new VersionBuiltinModule(),
            new ArtifactBuiltinModule(),
            new GitHubReleaseBuiltinModule(),
            new GitHubReportBuiltinModule(),
            new DockerBuiltinModule(),
            new UtilityBuiltinModule(),
            new ConfigBuiltinModule(),
            new SarifBuiltinModule(),
        ];

        foreach (var module in modules)
        {
            module.Register(_builtinRegistry, context);
        }
    }

    private async Task<CommandResult> ExecuteWithRunEvidenceAsync(
        string commandName,
        RepoCommandConfig commandConfig,
        RepoConfig config,
        RepoConfig? environmentConfig,
        CommandInvocation invocation,
        string repositoryRoot,
        ICommandExecutor commandExecutor,
        CancellationToken cancellationToken)
    {
        if (invocation.CaptureRunManifest && commandName != "release")
        {
            return CommandResult.Fail(commandName, 9, "Run evidence can only be captured from the release command.");
        }

        var startedAt = DateTimeOffset.UtcNow;
        var result = await ExecuteConfigCommandAsync(
            commandName, commandConfig, config, invocation, repositoryRoot, commandExecutor, cancellationToken);
        if (!invocation.CaptureRunManifest)
        {
            return result;
        }

        var manifest = await RunManifestFactory.CreateAsync(
            result, commandName, repositoryRoot, startedAt, DateTimeOffset.UtcNow, config,
            environmentConfig, invocation.EnvironmentSelection, CiDetector.Detect(),
            typeof(ConfigCommandLoader).Assembly
                .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                .FirstOrDefault()?.InformationalVersion,
            cancellationToken);
        return result with { CompletedRunManifest = manifest };
    }

    private async Task<CommandResult> ExecuteConfigCommandAsync(
        string commandName,
        RepoCommandConfig commandConfig,
        RepoConfig config,
        CommandInvocation invocation,
        string repositoryRoot,
        ICommandExecutor commandExecutor,
        CancellationToken cancellationToken)
    {
        if (commandConfig.RequiresEnvironment == true &&
            invocation.EnvironmentSelection?.IsResolved != true)
        {
            return CommandResult.Fail(
                commandName,
                9,
                $"Command '{commandName}' requires a selected execution environment. Use --environment <name> or configure branch-based environment selection.");
        }

        var emitRuntimeFiles = ShouldEmitRuntimeFiles(config);
        var emitCommandManifest = ShouldEmitAutomaticManifests(config);
        var ciVariablePrefix = ResolveCiVariablePrefix(config);
        var normalizedCommandConfig = NormalizeCommandConfig(commandConfig);
        var globalMaxDepth = config.Runtime?.Commands?.MaxDepth ?? DefaultMaxCommandDepth;
        var invocationMaxDepth = invocation.MaxCommandDepth ?? int.MaxValue;
        var effectiveMaxDepth = Math.Min(
            invocationMaxDepth,
            normalizedCommandConfig.MaxDepth ?? globalMaxDepth);
        var gitInfo = await Git.GitDetector.DetectAsync(repositoryRoot, cancellationToken);
        var ciInfo = CiDetector.Detect();
        var fileEnvironmentLayers = RepositoryEnvironmentFiles.LoadLayers(
            repositoryRoot,
            config.Runtime?.Environment?.LoadFiles != false);
        var fileEnvironment = RepositoryEnvironmentFiles.MergeLayers(
            fileEnvironmentLayers,
            StringComparer.Ordinal);
        var nativeFileEnvironment = RepositoryEnvironmentFiles.MergeLayers(
            fileEnvironmentLayers,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var secretConfig = commandConfig.UsesEnvironment == true
            ? config
            : config with
            {
                Secrets = config.BaseSecrets ?? config.Secrets,
                EnvironmentSpecificSecretNames = null,
                EnvironmentSpecificSecretCollectionNames = null,
            };
        using var secretResolver = new ConfigSecretResolver(secretConfig, fileEnvironment, _secretProviders, ciInfo);
        var deferredEnvironmentSecretNames = secretConfig.EnvironmentSpecificSecretNames is { } environmentSecretNames
            ? new HashSet<string>(environmentSecretNames, StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var baseRequiredSecretNames = secretConfig.BaseRequiredSecretNames
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        deferredEnvironmentSecretNames.ExceptWith(baseRequiredSecretNames);

        IReadOnlyList<string> createdOutputDirectories = [];

        try
        {
            var context = new ExecutionContext(
                repositoryRoot,
                gitInfo.Branch,
                gitInfo.CommitSha,
                new Dictionary<string, object?>())
            {
                ShortSha = gitInfo.ShortSha,
                RemoteUrl = gitInfo.RemoteUrl,
                IsCi = ciInfo.IsCi,
                CiProvider = ciInfo.Provider,
                IsPullRequest = ciInfo.IsPullRequest,
                IsCleanWorkingTree = gitInfo.IsClean,
                CiBuildId = ciInfo.BuildId,
                CiRunNumber = ciInfo.RunNumber,
                CiWorkflowName = ciInfo.WorkflowName,
                CiActor = ciInfo.Actor,
                CiTag = ciInfo.Tag,
                CiBuildUrl = ciInfo.BuildUrl,
                Args = invocation.Args,
                Options = BuildOptionsWithDefaults(invocation.Options, normalizedCommandConfig),
                FileEnvironment = fileEnvironment,
                NativeFileEnvironment = nativeFileEnvironment,
                LoadEnvironmentFiles = config.Runtime?.Environment?.LoadFiles != false,
                InheritRuntimeEnvironment = config.Runtime?.Environment?.Inherit != false,
                AllowedRuntimeEnvironment = config.Runtime?.Environment?.Allow ?? [],
                ResolvedSecrets = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                SecretMaskingValues = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
                SecretMetadata = new Dictionary<string, SecretResolutionMetadata>(StringComparer.OrdinalIgnoreCase),
                MappedSecretEnvironment = new Dictionary<string, string>(StringComparer.Ordinal),
                CiVariablePrefix = ciVariablePrefix,
                IsDryRun = TryGetOptionBoolean(invocation.Options, "dry-run") == true,
                CliEchoMode = invocation.EchoMode,
                CommandEchoMode = normalizedCommandConfig.Echo,
                RuntimeEchoMode = config.Runtime?.Commands?.Echo,
                CommandCallStack = [.. invocation.CallStack, commandName],
                ResolvedOutputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase),
                ResolvedSettings = BuildSettingsContext(config),
                ResolvedVars = BuildVarsContext(config),
                EnvironmentSelection = invocation.EnvironmentSelection,
                MaxCommandDepth = effectiveMaxDepth,
                ArtifactDiscoveryCache = invocation.ArtifactDiscoveryCache,
            };

            using var stepExecutor = new StepExecutor(commandExecutor, _templateRenderer, _builtinRegistry, secretResolver);
            var stepResults = new List<StepResult>();
            var artifactEntries = new List<Core.Models.ArtifactManifestEntry>();
            var pushDecisionEntries = new List<Core.Models.PushDecision>();
            var hardFailureSeen = false;
            var firstFailureStepId = string.Empty;
            var firstFailureExitCode = 0;

            // Resolve container references (named registry, command default, 'none') once per invocation
            List<RepoStepConfig> resolvedSteps;
            try
            {
                resolvedSteps = normalizedCommandConfig.Steps
                    .Select(step => Rexo.Configuration.CommandUserResolver.ApplyDefaults(step, commandConfig))
                    .Select(step => step.Run is null && step.Container is null
                        ? step
                        : step with
                        {
                            Container = Rexo.Configuration.ContainerResolver.ResolveForStep(
                                step,
                                commandConfig.Container,
                                config.Containers,
                                name => _templateRenderer.Render(name, context)),
                        })
                    .ToList();
            }
            catch (InvalidOperationException ex)
            {
                return new CommandResult(
                    commandName,
                    false,
                    9,
                    ex.Message,
                    new Dictionary<string, object?>
                    {
                        ["error"] = ex.Message,
                        ["errorCode"] = ErrorCodes.ConfigSchemaInvalid,
                    });
            }

            var mountedSecrets = resolvedSteps
                .SelectMany(step => BuildStepDefinition(step, context, _templateRenderer).Container?.Mounts ?? [])
                .Select(mount => mount.Secret)
                .Where(secret => !string.IsNullOrWhiteSpace(secret))
                .Select(secret => secret!)
                .ToArray();
            var hostPasswordSecrets = OperatingSystem.IsWindows()
                ? resolvedSteps
                    .Where(step => !string.IsNullOrWhiteSpace(step.User) &&
                        !string.IsNullOrWhiteSpace(step.PasswordSecret))
                    .Select(step => _templateRenderer.Render(step.PasswordSecret!, context))
                    .Where(secret => !string.IsNullOrWhiteSpace(secret) &&
                        !secret.Contains("{{", StringComparison.Ordinal))
                    .ToArray()
                : [];
            var hostPasswordCollectionSecrets = hostPasswordSecrets
                .Where(name => secretConfig.Secrets?.Items is not { } configuredItems ||
                    !configuredItems.Keys.Contains(name, StringComparer.OrdinalIgnoreCase))
                .Where(secretResolver.MayBeProvidedByCollection)
                .ToArray();
            var environmentSecretsToPreflight = commandConfig.UsesEnvironment == true &&
                secretConfig.Secrets?.Items is { } secretItems
                    ? deferredEnvironmentSecretNames
                        .Where(name => secretItems.TryGetValue(name, out var definition) &&
                            (definition.Required ?? secretConfig.Secrets.Defaults?.Required ?? true))
                        .ToArray()
                    : [];
            var requiredSecrets = (normalizedCommandConfig.RequiredSecrets ?? [])
                .Concat(baseRequiredSecretNames)
                .Concat(mountedSecrets)
                .Concat(hostPasswordCollectionSecrets)
                .Concat(environmentSecretsToPreflight)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            var optionalEnvironmentSecretsToPreflight = commandConfig.UsesEnvironment == true &&
                secretConfig.Secrets?.Items is { } environmentSecretItems
                    ? deferredEnvironmentSecretNames
                        .Where(name => environmentSecretItems.TryGetValue(name, out var definition) &&
                            !(definition.Required ?? secretConfig.Secrets.Defaults?.Required ?? true) &&
                            (!string.IsNullOrWhiteSpace(definition.MapToEnv) ||
                             definition.MapToEnvs is { Count: > 0 }) &&
                            !requiredSecrets.Contains(name, StringComparer.OrdinalIgnoreCase))
                        .ToArray()
                    : [];
            var secretPreflight = await secretResolver.PreflightRequiredAsync(
                requiredSecrets,
                deferredEnvironmentSecretNames,
                optionalEnvironmentSecretsToPreflight,
                commandConfig.UsesEnvironment == true,
                cancellationToken);
            if (!secretPreflight.Success)
            {
                var firstError = secretPreflight.Errors.Count > 0
                    ? secretPreflight.Errors[0]
                    : null;
                return new CommandResult(
                    commandName,
                    false,
                    9,
                    firstError?.Message ?? "Secret preflight failed.",
                    new Dictionary<string, object?>
                    {
                        ["error"] = firstError?.Message ?? "Secret preflight failed.",
                        ["errorCode"] = firstError?.Code ?? ErrorCodes.ConfigSchemaInvalid,
                    })
                {
                    StructuredErrors = secretPreflight.Errors,
                };
            }

            context = context with
            {
                ResolvedSecrets = secretPreflight.ResolvedValues,
                SecretMaskingValues = secretPreflight.AllResolvedValues ?? secretPreflight.ResolvedValues,
                SecretMetadata = secretPreflight.Metadata,
                MappedSecretEnvironment = secretPreflight.MappedEnvironment,
            };
            var resolvedOutputs = BuildOutputsContext(config, context);
            context = context with { ResolvedOutputs = resolvedOutputs };
            var currentContext = context;
            var outputRoot = ResolveOutputRoot(config, context);
            createdOutputDirectories = emitRuntimeFiles && config.Outputs?.PrecreateDirectories == true
                ? EnsureConfiguredOutputDirectories(repositoryRoot, resolvedOutputs)
                : [];

            // Group consecutive parallel steps; sequential steps are singleton groups
            var stepGroups = GroupSteps(resolvedSteps);
            var structuredErrors = new List<RexoError>();

            foreach (var group in stepGroups)
            {
                var effectiveGroup = hardFailureSeen
                    ? group.Where(step => step.AlwaysRun == true).ToList()
                    : group;

                if (effectiveGroup.Count == 0)
                {
                    continue;
                }

                List<(RepoStepConfig Config, StepResult Result)> executed;

                if (effectiveGroup.Count == 1)
                {
                    var stepConfig = effectiveGroup[0];
                    var stepDef = BuildStepDefinition(stepConfig, currentContext, _templateRenderer);
                    var stepResult = await stepExecutor.ExecuteAsync(stepDef, currentContext, cancellationToken);
                    stepResult = EnrichWithFileOutputs(stepDef, stepResult, currentContext, repositoryRoot, _templateRenderer);
                    executed = [(stepConfig, stepResult)];
                }
                else
                {
                    executed = await ExecuteParallelGroupAsync(
                        effectiveGroup,
                        stepExecutor,
                        currentContext,
                        normalizedCommandConfig.MaxParallel,
                        cancellationToken);
                    // Enrich parallel results with file outputs
                    var enriched = new List<(RepoStepConfig Config, StepResult Result)>(executed.Count);
                    foreach (var (cfg, res) in executed)
                    {
                        var def = BuildStepDefinition(cfg, currentContext, _templateRenderer);
                        enriched.Add((cfg, EnrichWithFileOutputs(def, res, currentContext, repositoryRoot, _templateRenderer)));
                    }

                    executed = enriched;
                }

                foreach (var (stepConfig, stepResult) in executed)
                {
                    stepResults.Add(stepResult);
                    structuredErrors.AddRange(stepResult.StructuredErrors);
                    currentContext = currentContext.WithStep(stepResult);

                    if (stepResult.Outputs.TryGetValue("__version", out var versionObj) &&
                        versionObj is VersionResult versionResult)
                    {
                        currentContext = currentContext.WithVersion(versionResult);
                    }

                    if (stepResult.Outputs.TryGetValue("__artifacts", out var artifactsObj) &&
                        artifactsObj is List<Core.Models.ArtifactManifestEntry> stepArtifacts)
                    {
                        artifactEntries.AddRange(stepArtifacts);
                    }

                    if (stepResult.Outputs.TryGetValue("__pushDecisions", out var decisionsObj) &&
                        decisionsObj is List<Core.Models.PushDecision> stepDecisions)
                    {
                        pushDecisionEntries.AddRange(stepDecisions);
                    }

                    var hardFailure = !stepResult.Success && stepConfig.ContinueOnError != true;
                    if (!hardFailureSeen && hardFailure)
                    {
                        hardFailureSeen = true;
                        firstFailureStepId = stepResult.StepId;
                        firstFailureExitCode = stepResult.ExitCode;
                    }
                }
            }

            var commandResult = hardFailureSeen
                ? new CommandResult(
                    commandName,
                    false,
                    firstFailureExitCode,
                    $"Step '{firstFailureStepId}' failed with exit code {firstFailureExitCode}.",
                    new Dictionary<string, object?>())
                {
                    Steps = stepResults,
                    Version = currentContext.Version,
                    Artifacts = artifactEntries,
                    PushDecisions = pushDecisionEntries,
                    StructuredErrors = structuredErrors,
                }
                : new CommandResult(
                    commandName,
                    true,
                    0,
                    $"Command '{commandName}' completed successfully.",
                    new Dictionary<string, object?>())
                {
                    Steps = stepResults,
                    Version = currentContext.Version,
                    Artifacts = artifactEntries,
                    PushDecisions = pushDecisionEntries,
                    StructuredErrors = structuredErrors,
                };

            if (emitCommandManifest)
            {
                var manifestDirectory = ResolveOutputPath(resolvedOutputs, "manifests")
                    ?? Path.Join(outputRoot, "manifests");
                await WriteCommandManifestAsync(repositoryRoot, config, manifestDirectory, commandName, commandResult, cancellationToken);
            }

            return commandResult;
        }
        finally
        {
            if (emitRuntimeFiles)
            {
                CleanupConfiguredOutputDirectories(repositoryRoot, createdOutputDirectories);
            }
        }
    }

    internal async Task<StepResult> BuildArtifactsAsync(
        string stepId,
        RepoConfig config,
        ExecutionContext ctx,
        Func<RepoArtifactConfig, bool> includePredicate,
        string successMessage,
        string emptyMessage,
        CancellationToken cancellationToken)
    {
        List<RepoArtifactConfig> artifacts;
        try
        {
            artifacts = (await NuGetProjectDiscovery.ResolveAsync(config, ctx, includePredicate, cancellationToken)).ToList();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return ArtifactSelectionFailure(stepId, ex.Message);
        }

        if (artifacts.Count == 0)
        {
            return new StepResult(stepId, true, 0, TimeSpan.Zero,
                new Dictionary<string, object?> { ["message"] = emptyMessage });
        }

        var manifestEntries = new List<Core.Models.ArtifactManifestEntry>();
        foreach (var artifactCfg in artifacts)
        {
            var provider = _artifactProviders.Resolve(artifactCfg.Type);
            if (provider is null)
            {
                Console.Error.WriteLine($"  Warning: No provider found for artifact type '{artifactCfg.Type}'.");
                continue;
            }

            var artifactConfig = ToArtifactConfig(artifactCfg, config, ResolveOutputRoot(config, ctx));
            var result = await provider.BuildAsync(artifactConfig, ctx, cancellationToken);
            if (!result.Success)
            {
                var artifactName = ResolveArtifactName(artifactCfg, config);
                return new StepResult(stepId, false, 5, TimeSpan.Zero,
                    new Dictionary<string, object?> { ["error"] = $"Failed to build artifact '{artifactName}'." });
            }

            var artifactLocation = result.Location;
            var contentSha256 = artifactLocation is null
                ? null
                : await HashArtifactFileAsync(artifactLocation, ctx.RepositoryRoot, cancellationToken);
            var handoffOutputs = result.HandoffOutputs;
            if (handoffOutputs is null && artifactLocation is not null && contentSha256 is not null)
            {
                var fullPath = Path.GetFullPath(Path.IsPathRooted(artifactLocation)
                    ? artifactLocation : Path.Join(ctx.RepositoryRoot, artifactLocation));
                var reference = Path.GetRelativePath(ctx.RepositoryRoot, fullPath).Replace('\\', '/');
                handoffOutputs = [new PreparedArtifactOutput("file", reference, contentSha256)];
            }
            manifestEntries.Add(new Core.Models.ArtifactManifestEntry(
                artifactCfg.Type,
                ResolveArtifactName(artifactCfg, config),
                Built: true,
                Pushed: false,
                Tags: Array.Empty<string>())
            {
                Location = artifactLocation,
                ContentSha256 = contentSha256,
                SourceProject = artifactCfg.SourceProject,
                HandoffOutputs = handoffOutputs,
            });
        }

        return new StepResult(stepId, true, 0, TimeSpan.Zero,
            new Dictionary<string, object?>
            {
                ["message"] = successMessage,
                ["__artifacts"] = manifestEntries,
            });
    }

    private static async Task<string?> HashArtifactFileAsync(
        string path,
        string repositoryRoot,
        CancellationToken cancellationToken)
    {
        var resolvedPath = Path.IsPathRooted(path)
            ? path
            : Path.GetFullPath(Path.Join(repositoryRoot, path));
        if (!File.Exists(resolvedPath))
        {
            return null;
        }

        await using var stream = new FileStream(
            resolvedPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal async Task<StepResult> TagArtifactsAsync(
        string stepId,
        RepoConfig config,
        ExecutionContext ctx,
        Func<RepoArtifactConfig, bool> includePredicate,
        string successMessage,
        string emptyMessage,
        CancellationToken cancellationToken)
    {
        List<RepoArtifactConfig> artifacts;
        try
        {
            artifacts = (await NuGetProjectDiscovery.ResolveAsync(config, ctx, includePredicate, cancellationToken)).ToList();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return ArtifactSelectionFailure(stepId, ex.Message);
        }

        if (artifacts.Count == 0)
        {
            return new StepResult(stepId, true, 0, TimeSpan.Zero,
                new Dictionary<string, object?> { ["message"] = emptyMessage });
        }

        foreach (var artifactCfg in artifacts)
        {
            var provider = _artifactProviders.Resolve(artifactCfg.Type);
            if (provider is null)
            {
                continue;
            }

            await provider.TagAsync(ToArtifactConfig(artifactCfg, config, ResolveOutputRoot(config, ctx)), ctx, cancellationToken);
        }

        return new StepResult(stepId, true, 0, TimeSpan.Zero,
            new Dictionary<string, object?> { ["message"] = successMessage });
    }

    internal async Task<StepResult> PushArtifactsAsync(
        string stepId,
        RepoConfig config,
        string repositoryRoot,
        string outputRoot,
        bool emitRuntimeFiles,
        ExecutionContext ctx,
        Func<RepoArtifactConfig, bool> includePredicate,
        string successMessage,
        string emptyMessage,
        CancellationToken cancellationToken)
    {
        List<RepoArtifactConfig> artifacts;
        try
        {
            artifacts = (await NuGetProjectDiscovery.ResolveAsync(config, ctx, includePredicate, cancellationToken)).ToList();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return ArtifactSelectionFailure(stepId, ex.Message);
        }

        if (artifacts.Count == 0)
        {
            return new StepResult(stepId, true, 0, TimeSpan.Zero,
                new Dictionary<string, object?> { ["message"] = emptyMessage });
        }

        var manifestEntries = artifacts.Select(artifact => new Core.Models.ArtifactManifestEntry(
            artifact.Type, ResolveArtifactName(artifact, config), Built: true, Pushed: false,
            Tags: Array.Empty<string>()) { SourceProject = artifact.SourceProject }).ToList();
        var pushDecisions = artifacts.Select(artifact => new Core.Models.PushDecision(
            ResolveArtifactName(artifact, config), false, "Push not attempted.")).ToList();
        var globalPolicy = ParsePushPolicyRules(config);
        var confirmRequested = ResolveConfirmRequested(ctx.Options);
        var dryRun = ctx.IsDryRun;
        var emitArtifactManifest = emitRuntimeFiles && ShouldEmitAutomaticManifests(config);

        if (!confirmRequested && !dryRun)
        {
            for (var index = 0; index < artifacts.Count; index++)
            {
                var artifactCfg = artifacts[index];
                var artifactName = ResolveArtifactName(artifactCfg, config);
                pushDecisions[index] = new Core.Models.PushDecision(
                    artifactName,
                    false,
                    "Push skipped: use --confirm locally, or use release --push.");
            }

            if (emitArtifactManifest)
            {
                await WriteArtifactManifestAsync(repositoryRoot, outputRoot, manifestEntries, cancellationToken);
            }
            return new StepResult(stepId, true, 0, TimeSpan.Zero,
                new Dictionary<string, object?>
                {
                    ["message"] = "Push skipped: use --confirm locally, or use release --push.",
                    ["__artifacts"] = manifestEntries,
                    ["__pushDecisions"] = pushDecisions,
                });
        }

        try
        {
            foreach (var artifact in artifacts)
            {
                _artifactProviders.Resolve(artifact.Type)?.ValidatePush(
                    ToArtifactConfig(artifact, config, outputRoot), ctx);
            }
        }
        catch (InvalidOperationException ex)
        {
            return new StepResult(stepId, false, 6, TimeSpan.Zero,
                new Dictionary<string, object?> { ["error"] = ex.Message });
        }

        for (var index = 0; index < artifacts.Count; index++)
        {
            var artifactCfg = artifacts[index];
            var artifactName = ResolveArtifactName(artifactCfg, config);
            var provider = _artifactProviders.Resolve(artifactCfg.Type);
            if (provider is null)
            {
                var error = $"No provider found for artifact type '{artifactCfg.Type}'.";
                Console.Error.WriteLine($"  {error}");
                pushDecisions[index] = new Core.Models.PushDecision(artifactName, false, error);
                if (emitArtifactManifest)
                {
                    await WriteArtifactManifestAsync(repositoryRoot, outputRoot, manifestEntries, cancellationToken);
                }
                return new StepResult(stepId, false, 6, TimeSpan.Zero,
                    new Dictionary<string, object?>
                    {
                        ["error"] = error,
                        ["__artifacts"] = manifestEntries,
                        ["__pushDecisions"] = pushDecisions,
                    });
            }

            var effectivePolicy = BuildEffectivePushPolicy(globalPolicy, artifactCfg.Settings);
            if (!IsPushAllowed(effectivePolicy, ctx, out var gateReason))
            {
                pushDecisions[index] = new Core.Models.PushDecision(artifactName, false, gateReason);
                continue;
            }

            var artifactConfig = ToArtifactConfig(artifactCfg, config, outputRoot);
            ArtifactPushResult pushResult;
            if (dryRun)
            {
                Console.WriteLine($"  Dry run enabled: simulating push for '{artifactName}'.");
                var simulatedReferences = provider.GetPlannedTags(artifactConfig, ctx).ToList();
                if (simulatedReferences.Count == 0)
                {
                    simulatedReferences.Add($"{artifactName}:{ctx.Version?.SemVer ?? "latest"}");
                }

                pushResult = new ArtifactPushResult(artifactName, true, simulatedReferences);
            }
            else
            {
                if (ctx.PreparedArtifacts.Count > 0)
                {
                    var prepared = ctx.PreparedArtifacts.Single(entry => entry.Type == artifactCfg.Type && entry.Name == artifactName);
                    if (provider is not IPreparedArtifactPublisher preparedProvider)
                    {
                        throw new InvalidOperationException($"Provider '{artifactCfg.Type}' does not support prepared publication.");
                    }
                    pushResult = await preparedProvider.PushPreparedAsync(artifactConfig, prepared, ctx, cancellationToken);
                }
                else
                {
                    pushResult = await provider.PushAsync(artifactConfig, ctx, cancellationToken);
                }
            }

            var pushPerformed = !dryRun && pushResult.PublishedReferences.Count > 0;
            manifestEntries[index] = new Core.Models.ArtifactManifestEntry(
                artifactCfg.Type,
                artifactName,
                Built: true,
                Pushed: pushPerformed,
                Tags: pushResult.PublishedReferences) { SourceProject = artifactCfg.SourceProject };
            pushDecisions[index] = new Core.Models.PushDecision(
                artifactName,
                pushResult.Success,
                dryRun
                    ? "Dry run: push simulated."
                    : pushResult.Success
                        ? (pushPerformed ? "Push succeeded." : "Push skipped.")
                        : $"Failed to push artifact '{artifactName}'.");

            if (!pushResult.Success)
            {
                if (emitArtifactManifest)
                {
                    await WriteArtifactManifestAsync(repositoryRoot, outputRoot, manifestEntries, cancellationToken);
                }
                return new StepResult(stepId, false, 6, TimeSpan.Zero,
                    new Dictionary<string, object?>
                    {
                        ["error"] = $"Failed to push artifact '{artifactName}'.",
                        ["__artifacts"] = manifestEntries,
                        ["__pushDecisions"] = pushDecisions,
                    });
            }
        }

        if (emitArtifactManifest)
        {
            await WriteArtifactManifestAsync(repositoryRoot, outputRoot, manifestEntries, cancellationToken);
        }
        return new StepResult(stepId, true, 0, TimeSpan.Zero,
            new Dictionary<string, object?>
            {
                ["message"] = dryRun ? $"{successMessage} (dry run)" : successMessage,
                ["__artifacts"] = manifestEntries,
                ["__pushDecisions"] = pushDecisions,
            });
    }

    internal static StepResult PlanArtifacts(
        string stepId,
        RepoConfig config,
        ExecutionContext ctx,
        Artifacts.ArtifactProviderRegistry artifactProviders,
        bool pushRequested,
        Func<RepoArtifactConfig, bool> includePredicate,
        string successMessage,
        string emptyMessage)
    {
        ArtifactGroupSelection selection;
        List<RepoArtifactConfig> artifacts;
        try
        {
            selection = ResolveArtifactGroup(ctx);
            artifacts = SelectArtifacts(config, selection, includePredicate).ToList();
        }
        catch (InvalidOperationException ex)
        {
            return ArtifactSelectionFailure(stepId, ex.Message);
        }

        if (artifacts.Count == 0)
        {
            return new StepResult(stepId, true, 0, TimeSpan.Zero,
                new Dictionary<string, object?> { ["message"] = emptyMessage });
        }

        var version = ctx.Version?.SemVer;
        var branch = ctx.Branch ?? ctx.Version?.Branch;
        var commitSha = ctx.CommitSha;
        var isPullRequest = ctx.IsPullRequest;
        var isCleanTree = ctx.IsCleanWorkingTree;

        var globalPolicy = ParsePushPolicyRules(config);
        var planArtifacts = artifacts.Select(a => BuildPlanArtifact(a, config, ctx, artifactProviders, globalPolicy, pushRequested)).ToList();
        var overallCanPush = pushRequested && planArtifacts.All(a => a.Push.Eligible);
        var overallSkipReasons = pushRequested
            ? planArtifacts.SelectMany(a => a.Push.SkipReasons).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
            : new List<string>();
        var payload = new PlanPayload(
            new PlanRepoSection(config.Name, branch, commitSha, ctx.RemoteUrl),
            ctx.Version is null
                ? null
                : new PlanVersionSection(
                    ctx.Version.SemVer,
                    ctx.Version.DockerVersion,
                    ctx.Version.NuGetVersion,
                    ctx.Version.InformationalVersion),
            planArtifacts,
            selection.DisplayName,
            new PlanPushSection(
                pushRequested,
                pushRequested ? overallCanPush : null,
                pushRequested ? (overallCanPush ? "Push allowed by current policy." : "Push blocked by one or more policy or credential checks.") : "Push not requested.",
                overallSkipReasons));

        // Generate human-readable plan output
        var planLines = new List<string>();
        planLines.Add("");
        planLines.Add("Rexo plan");
        planLines.Add("");

        planLines.Add("Repo:");
        planLines.Add($"  name:    {config.Name}");
        if (!string.IsNullOrWhiteSpace(branch))
            planLines.Add($"  branch:  {branch}");
        if (!string.IsNullOrWhiteSpace(commitSha))
            planLines.Add($"  commit:  {commitSha}");
        if (!string.IsNullOrWhiteSpace(ctx.RemoteUrl))
            planLines.Add($"  remote:  {ctx.RemoteUrl}");
        planLines.Add("");

        planLines.Add($"Artifact group selection: {selection.DisplayName}");
        planLines.Add("");

        // Version section
        if (ctx.Version is not null)
        {
            planLines.Add("Version:");
            planLines.Add($"  semver:   {ctx.Version.SemVer}");
            if (!string.IsNullOrWhiteSpace(ctx.Version.DockerVersion))
                planLines.Add($"  docker:   {ctx.Version.DockerVersion}");
            if (!string.IsNullOrWhiteSpace(ctx.Version.NuGetVersion))
                planLines.Add($"  nuget:    {ctx.Version.NuGetVersion}");
            planLines.Add($"  info:     {ctx.Version.InformationalVersion}");
            planLines.Add("");
        }

        // Artifacts section
        planLines.Add("Artifacts:");
        foreach (var artifact in planArtifacts)
        {
            planLines.Add($"  [{artifact.Type}] {artifact.Name}");
            planLines.Add($"    build: yes");
            foreach (var setting in artifact.BuildSettings)
            {
                planLines.Add($"    {setting.Key}: {setting.Value}");
            }

            if (artifact.Tags.Count > 0)
            {
                planLines.Add("    tags:");
                foreach (var tag in artifact.Tags)
                    planLines.Add($"      - {tag}");
            }

            planLines.Add($"    push eligible: {(artifact.Push.Eligible ? "yes" : "no")}");
            if (artifact.RequiredCredentials.Count > 0)
            {
                planLines.Add("    required credentials:");
                foreach (var credential in artifact.RequiredCredentials)
                    planLines.Add($"      - {credential}");
            }

            if (artifact.ExpectedOutputs.Count > 0)
            {
                planLines.Add("    expected outputs:");
                foreach (var output in artifact.ExpectedOutputs)
                    planLines.Add($"      - {output}");
            }

            if (artifact.Push.SkipReasons.Count > 0)
            {
                planLines.Add("    push blockers:");
                foreach (var reason in artifact.Push.SkipReasons)
                    planLines.Add($"      - {reason}");
            }
        }
        planLines.Add("");

        // Push eligibility section
        planLines.Add("Push:");
        planLines.Add($"  requested: {(pushRequested ? "yes" : "no")}");
        if (pushRequested)
        {
            planLines.Add($"  eligible: {(overallCanPush ? "yes" : "no")}");
            planLines.Add($"  decision: {payload.Push.Decision}");
        }
        else
        {
            planLines.Add("  eligible: not requested");
            planLines.Add("  decision: will not push unless --push is supplied");
        }

        if (pushRequested && !overallCanPush && overallSkipReasons.Count > 0)
        {
            planLines.Add("  skip reasons:");
            foreach (var reason in overallSkipReasons)
                planLines.Add($"    - {reason}");
        }
        planLines.Add("");

        var planOutput = string.Join(Environment.NewLine, planLines);
        Console.WriteLine(planOutput);

        var json = JsonSerializer.Serialize(payload, IndentedJsonOptions);

        return new StepResult(stepId, true, 0, TimeSpan.Zero,
            new Dictionary<string, object?>
            {
                ["message"] = successMessage,
                ["plan"] = json,
                ["pushRequested"] = pushRequested,
                ["canPush"] = overallCanPush,
                ["skipReasons"] = overallSkipReasons,
            });
    }

    internal static async Task<StepResult> PlanArtifactsAsync(
        string stepId, RepoConfig config, ExecutionContext ctx,
        Artifacts.ArtifactProviderRegistry artifactProviders, bool pushRequested,
        Func<RepoArtifactConfig, bool> includePredicate, string successMessage,
        string emptyMessage, CancellationToken cancellationToken)
    {
        try
        {
            var skipped = new List<string>();
            var artifacts = await NuGetProjectDiscovery.ResolveAsync(config, ctx, includePredicate, cancellationToken, skipped);
            var result = PlanArtifacts(stepId, config with { Artifacts = artifacts.ToList() }, ctx,
                artifactProviders, pushRequested, static _ => true, successMessage, emptyMessage);
            return result with
            {
                Outputs = new Dictionary<string, object?>(result.Outputs)
                {
                    ["skippedProjects"] = skipped.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray(),
                },
            };
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return ArtifactSelectionFailure(stepId, ex.Message);
        }
    }

    internal static IReadOnlyList<RepoArtifactConfig> SelectArtifacts(
        RepoConfig config,
        ExecutionContext context,
        Func<RepoArtifactConfig, bool> includePredicate) =>
        SelectArtifacts(config, ResolveArtifactGroup(context), includePredicate);

    internal static ArtifactGroupSelection ResolveArtifactGroup(ExecutionContext context)
    {
        var selectedGroup = context.Options
            .FirstOrDefault(option => string.Equals(option.Key, "artifact-group", StringComparison.OrdinalIgnoreCase));
        var groupSpecified = selectedGroup.Key is not null;
        var allGroups = TryGetOptionBoolean(context.Options, "all-artifact-groups") == true;

        if (groupSpecified && allGroups)
        {
            throw new InvalidOperationException(
                "Use either --artifact-group <name> or --all-artifact-groups, not both.");
        }

        if (groupSpecified)
        {
            ValidateArtifactGroupName(selectedGroup.Value, "selected");
            return new ArtifactGroupSelection(selectedGroup.Value!, AllGroups: false);
        }

        return new ArtifactGroupSelection(null, allGroups);
    }

    internal static IReadOnlyList<RepoArtifactConfig> SelectArtifacts(
        RepoConfig config,
        ArtifactGroupSelection selection,
        Func<RepoArtifactConfig, bool> includePredicate)
    {
        var configuredArtifacts = config.Artifacts ?? [];
        foreach (var artifact in configuredArtifacts)
        {
            if (artifact.Group is not null)
            {
                ValidateArtifactGroupName(artifact.Group, "configured artifact");
            }
        }

        if (configuredArtifacts.Count == 0)
        {
            return [];
        }

        if (selection.AllGroups)
        {
            return configuredArtifacts.Where(includePredicate).ToList();
        }

        var groupArtifacts = configuredArtifacts
            .Where(artifact => string.Equals(artifact.Group, selection.Group, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (groupArtifacts.Count == 0)
        {
            var availableGroups = FormatAvailableArtifactGroups(configuredArtifacts);
            if (selection.Group is null)
            {
                throw new InvalidOperationException(
                    $"The default artifact group contains no artifacts.{Environment.NewLine}{Environment.NewLine}" +
                    $"Available groups:{Environment.NewLine}{availableGroups}{Environment.NewLine}{Environment.NewLine}" +
                    "Select a group with --artifact-group <name> or include all groups with --all-artifact-groups.");
            }

            throw new InvalidOperationException(
                $"Artifact group '{selection.Group}' does not contain any configured artifacts.{Environment.NewLine}{Environment.NewLine}" +
                $"Available groups:{Environment.NewLine}{availableGroups}");
        }

        return groupArtifacts.Where(includePredicate).ToList();
    }

    private static void ValidateArtifactGroupName(string? name, string source)
    {
        if (string.IsNullOrWhiteSpace(name) ||
            name.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '_' or '-')))
        {
            throw new InvalidOperationException(
                $"The {source} artifact group must contain only ASCII letters, numbers, '.', '_' or '-'.");
        }

        if (string.Equals(name, "default", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "The artifact group name 'default' is reserved for ungrouped artifacts; omit 'group' for the default group.");
        }
    }

    private static string FormatAvailableArtifactGroups(IReadOnlyList<RepoArtifactConfig> artifacts)
    {
        var groups = artifacts
            .Where(artifact => artifact.Group is not null)
            .Select(artifact => artifact.Group!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group, StringComparer.OrdinalIgnoreCase)
            .ThenBy(group => group, StringComparer.Ordinal)
            .ToList();

        if (artifacts.Any(artifact => artifact.Group is null))
        {
            groups.Insert(0, "default");
        }

        return string.Join(Environment.NewLine, groups.Select(group => $"  {group}"));
    }

    private static StepResult ArtifactSelectionFailure(string stepId, string message) =>
        new(stepId, false, 2, TimeSpan.Zero, new Dictionary<string, object?> { ["error"] = message });

    internal sealed record ArtifactGroupSelection(string? Group, bool AllGroups)
    {
        public string DisplayName => AllGroups ? "all-artifact-groups" : Group ?? "default";
    }

    private static PlanArtifact BuildPlanArtifact(
        RepoArtifactConfig artifact,
        RepoConfig config,
        Core.Models.ExecutionContext ctx,
        Artifacts.ArtifactProviderRegistry artifactProviders,
        PushPolicyRules globalPolicy,
        bool pushRequested)
    {
        var artifactName = ResolveArtifactName(artifact, config);
        if (artifact.SourceProject is not null)
        {
            artifact = artifact with
            {
                Settings = new Dictionary<string, JsonElement>(
                    ToArtifactConfig(artifact, config, ResolveOutputRoot(config, ctx)).Settings, StringComparer.Ordinal),
            };
        }
        var artifactConfig = new ArtifactConfig(artifact.Type, artifactName, artifact.Settings ?? new Dictionary<string, JsonElement>(StringComparer.Ordinal));
        var provider = artifactProviders.Resolve(artifact.Type);
        var tags = provider?.GetPlannedTags(artifactConfig, ctx) ?? Array.Empty<string>();
        var effectivePolicy = BuildEffectivePushPolicy(globalPolicy, artifact.Settings);
        var pushEligible = true;
        var skipReasons = new List<string>();

        if (pushRequested)
        {
            if (!IsPushAllowed(effectivePolicy, ctx, out var reason))
            {
                pushEligible = false;
                skipReasons.Add(reason);
            }

            foreach (var credentialCheck in GetCredentialChecks(artifact, ctx.RepositoryRoot, ctx.MappedSecretEnvironment, ctx.LoadEnvironmentFiles))
            {
                if (!credentialCheck.Available)
                {
                    pushEligible = false;
                    if (!string.IsNullOrWhiteSpace(credentialCheck.Detail))
                    {
                        skipReasons.Add(credentialCheck.Detail);
                    }
                }
            }
        }

        return new PlanArtifact(
            artifact.Type,
            artifactName,
            GetArtifactBuildSettings(artifact, artifactName),
            tags,
            true,
            GetExpectedOutputs(artifact, ctx, artifactName),
            GetRequiredCredentialNames(artifact),
            new PlanArtifactPush(pushRequested, pushEligible, pushRequested ? (pushEligible ? "Push allowed." : "Push blocked.") : "Push not requested.", skipReasons));
    }

    private static IReadOnlyDictionary<string, string> GetArtifactBuildSettings(RepoArtifactConfig artifact, string artifactName)
    {
        var settings = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        switch (artifact.Type.ToLowerInvariant())
        {
            case "docker":
                settings["image"] = TryGetArtifactSettingString(artifact.Settings, "image") ?? artifactName;
                settings["dockerfile"] = TryGetArtifactSettingString(artifact.Settings, "dockerfile") ?? "Dockerfile";
                settings["context"] = TryGetArtifactSettingString(artifact.Settings, "context") ?? ".";
                settings["runner"] = TryGetArtifactSettingString(artifact.Settings, "runner") ?? "build";
                break;
            case "nuget":
                settings["project"] = TryGetArtifactSettingString(artifact.Settings, "project") ?? string.Empty;
                settings["source"] = TryGetArtifactSettingString(artifact.Settings, "target.source") ?? "https://api.nuget.org/v3/index.json";
                settings["output"] = TryGetArtifactSettingString(artifact.Settings, "output") ?? Path.Join("artifacts", "packages");
                break;
            case "helm-oci":
                settings["chart"] = TryGetArtifactSettingString(artifact.Settings, "chart") ?? artifactName;
                settings["chartPath"] = TryGetArtifactSettingString(artifact.Settings, "chartPath") ?? "chart";
                settings["registry"] = TryGetArtifactSettingString(artifact.Settings, "registry") ?? string.Empty;
                settings["output"] = TryGetArtifactSettingString(artifact.Settings, "output") ?? Path.Join("artifacts", "charts");
                break;
        }

        return settings;
    }

    private static IReadOnlyList<string> GetExpectedOutputs(RepoArtifactConfig artifact, Core.Models.ExecutionContext ctx, string artifactName)
    {
        if (artifact.SourceProject is not null)
        {
            var output = TryGetArtifactSettingString(artifact.Settings, "output") ?? Path.Join("artifacts", "packages");
            var version = ctx.Version?.NuGetVersion ?? ctx.Version?.SemVer ?? "<version>";
            var paths = new List<string> { Path.Join(output, $"{artifactName}.{version}.nupkg") };
            if (bool.TryParse(TryGetArtifactSettingString(artifact.Settings, "symbols.enabled"), out var symbols) && symbols)
            {
                paths.Add(TryGetArtifactSettingString(artifact.Settings, "symbols.pattern") ??
                    Path.Join(output, $"{artifactName}.{version}.snupkg"));
            }
            return paths;
        }
        return artifact.Type.ToLowerInvariant() switch
        {
            "nuget" => [Path.Join(TryGetArtifactSettingString(artifact.Settings, "output") ?? Path.Join("artifacts", "packages"), $"{artifactName}.*.nupkg")],
            "helm-oci" => [Path.Join(TryGetArtifactSettingString(artifact.Settings, "output") ?? Path.Join("artifacts", "charts"), $"{(TryGetArtifactSettingString(artifact.Settings, "chart") ?? artifactName)}-{ctx.Version?.SemVer ?? "<version>"}.tgz")],
            "docker" => (TryGetArtifactSettingString(artifact.Settings, "image") is { Length: > 0 } image)
                ? [image]
                : [artifactName],
            _ => Array.Empty<string>(),
        };
    }

    private static IReadOnlyList<string> GetRequiredCredentialNames(RepoArtifactConfig artifact)
    {
        return artifact.Type.ToLowerInvariant() switch
        {
            "docker" => ["DOCKER_LOGIN_USERNAME", "DOCKER_LOGIN_PASSWORD", "DOCKER_LOGIN_REGISTRY", "GITHUB_ACTOR/GITHUB_TOKEN (for ghcr.io in GitHub Actions)", "CI_REGISTRY_USER/CI_JOB_TOKEN (for GitLab Container Registry in GitLab CI)"],
            "nuget" => [$"{TryGetArtifactSettingString(artifact.Settings, "target.apiKeyEnv") ?? "NUGET_API_KEY"}", "NUGET_AUTH_TOKEN", "GITHUB_TOKEN or SYSTEM_ACCESSTOKEN (CI fallback)"],
            "helm-oci" => ["HELM_REGISTRY_USERNAME", "HELM_REGISTRY_PASSWORD", "HELM_REGISTRY", "GITHUB_ACTOR/GITHUB_TOKEN (for ghcr.io in GitHub Actions)", "CI_REGISTRY_USER/CI_JOB_TOKEN (for GitLab Container Registry in GitLab CI)"],
            _ => Array.Empty<string>(),
        };
    }

    internal static IReadOnlyList<PlanCredentialCheck> GetCredentialChecks(
        RepoArtifactConfig artifact,
        string repositoryRoot,
        IReadOnlyDictionary<string, string> mappedSecretEnvironment,
        bool loadEnvironmentFiles = true)
    {
        var fileEnv = Artifacts.FeedAuthResolver.OverlayMappedEnvironment(
            RepositoryEnvironmentFiles.Load(repositoryRoot, loadEnvironmentFiles),
            mappedSecretEnvironment);
        var ciInferenceEnabled = IsArtifactCiInferenceEnabled(artifact.Settings);

        return artifact.Type.ToLowerInvariant() switch
        {
            "docker" =>
            [
                ToPlanCredentialCheck(Artifacts.FeedAuthResolver.ResolveDocker(
                    TryGetArtifactSettingString(artifact.Settings, "loginRegistry")
                    ?? TryGetArtifactSettingString(artifact.Settings, "target.loginRegistry")
                    ?? TryGetArtifactSettingString(artifact.Settings, "target.registry"),
                    InferDockerRegistry(TryGetArtifactSettingString(artifact.Settings, "image")),
                    fileEnv,
                    ciInferenceEnabled: ciInferenceEnabled))
            ],
            "nuget" =>
            [
                ToPlanCredentialCheck(ResolvePlanNuGetAuth(
                    TryGetArtifactSettingString(artifact.Settings, "target.source") ?? "https://api.nuget.org/v3/index.json",
                    TryGetArtifactSettingString(artifact.Settings, "target.apiKeyEnv"),
                    fileEnv,
                    ciInferenceEnabled))
            ],
            "helm-oci" =>
            [
                ToPlanCredentialCheck(ResolvePlanHelmOciAuth(
                    TryGetArtifactSettingString(artifact.Settings, "target.loginRegistry")
                    ?? TryGetArtifactSettingString(artifact.Settings, "target.registry")
                    ?? Artifacts.FeedAuthResolver.ExtractRegistryHost(TryGetArtifactSettingString(artifact.Settings, "target.oci")),
                    fileEnv,
                    ciInferenceEnabled))
            ],
            _ => Array.Empty<PlanCredentialCheck>(),
        };
    }

    private static PlanCredentialCheck ToPlanCredentialCheck(Artifacts.FeedAuthResolution resolution) =>
        new(resolution.HasCredentials, resolution.HasCredentials
            ? $"Credentials available via {resolution.Source}."
            : resolution.Error ?? $"Credentials not resolved ({resolution.Source}).");

    // Preflight credential checks used by the plan/dry-run output.  These mirror the auth
    // resolution each provider performs at push time, but return only a presence/source
    // signal rather than the actual secrets.

    private static Artifacts.FeedAuthResolution ResolvePlanNuGetAuth(
        string source,
        string? configuredApiKeyEnv,
        IReadOnlyDictionary<string, string> fileEnv,
        bool ciInferenceEnabled)
    {
        var envName = string.IsNullOrWhiteSpace(configuredApiKeyEnv) ? "NUGET_API_KEY" : configuredApiKeyEnv;
        var secret = Artifacts.FeedAuthResolver.GetEnv(envName, fileEnv)
                     ?? Artifacts.FeedAuthResolver.GetEnv("NUGET_AUTH_TOKEN", fileEnv);

        if (string.IsNullOrWhiteSpace(secret))
        {
            if (!ciInferenceEnabled)
            {
                return new Artifacts.FeedAuthResolution(false, null, null, source, null, "none");
            }

            secret = source.Contains("nuget.pkg.github.com", StringComparison.OrdinalIgnoreCase)
                ? Environment.GetEnvironmentVariable("GITHUB_TOKEN")
                : Environment.GetEnvironmentVariable("SYSTEM_ACCESSTOKEN");

            if (!string.IsNullOrWhiteSpace(secret))
            {
                return new Artifacts.FeedAuthResolution(true, null, secret, source, null, "ci-token");
            }

            return new Artifacts.FeedAuthResolution(false, null, null, source, null, "none");
        }

        return new Artifacts.FeedAuthResolution(true, null, secret, source, null, "env");
    }

    private static Artifacts.FeedAuthResolution ResolvePlanHelmOciAuth(
        string? configuredRegistry,
        IReadOnlyDictionary<string, string> fileEnv,
        bool ciInferenceEnabled)
    {
        var username = Artifacts.FeedAuthResolver.GetEnv("HELM_REGISTRY_USERNAME", fileEnv);
        var secret = Artifacts.FeedAuthResolver.GetEnv("HELM_REGISTRY_PASSWORD", fileEnv);
        var endpoint = Artifacts.FeedAuthResolver.GetEnv("HELM_REGISTRY", fileEnv) ?? configuredRegistry;

        if (string.IsNullOrWhiteSpace(endpoint))
        {
            endpoint = Artifacts.FeedAuthResolver.ResolveImplicitContainerRegistry(fileEnv, ciInferenceEnabled);
        }

        return Artifacts.FeedAuthResolver.FinalizeContainerRegistryAuth(
            username,
            secret,
            endpoint,
            fileEnv,
            "HELM_REGISTRY_USERNAME and HELM_REGISTRY_PASSWORD must both be set.",
            "Helm login registry could not be determined. Set settings.target.loginRegistry or HELM_REGISTRY.",
            ciInferenceEnabled);
    }

    private static bool IsArtifactCiInferenceEnabled(Dictionary<string, JsonElement>? settings)
    {
        if (settings is null)
        {
            return true;
        }

        return TryGetBool(settings, "ciInference")
            ?? TryGetBool(settings, "target.ciInference")
            ?? true;
    }


    private static string? InferDockerRegistry(string? image)
    {
        if (string.IsNullOrWhiteSpace(image))
        {
            return null;
        }

        var firstSegment = image.Split('/')[0];
        return firstSegment.Contains('.', StringComparison.Ordinal) ? firstSegment : null;
    }

    private static bool ResolveConfirmRequested(IReadOnlyDictionary<string, string?> options) =>
        TryGetOptionBoolean(options, "confirm")
        ?? TryGetOptionBoolean(options, "push")
        ?? false;

    internal static bool? TryGetOptionBoolean(IReadOnlyDictionary<string, string?> options, string key)
    {
        if (!options.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return bool.TryParse(value, out var parsed) ? parsed : null;
    }

    private static string ResolveCiVariablePrefix(RepoConfig config)
    {
        var prefix = config.Outputs?.Ci?.Prefix;
        return string.IsNullOrWhiteSpace(prefix) ? "REXO_" : prefix;
    }

    private static (bool canPush, List<string> skipReasons) EvaluatePushEligibility(
        RepoConfig config,
        bool isPullRequest,
        bool isCleanTree)
    {
        var skipReasons = new List<string>();
        var canPush = true;

        var pushPolicy = ParsePushPolicyRules(config);
        if (!pushPolicy.Enabled)
        {
            skipReasons.Add("Push disabled by policy");
            canPush = false;
        }

        if (pushPolicy.NoPushInPullRequest)
        {
            if (isPullRequest)
            {
                skipReasons.Add("Pull request: push blocked");
                canPush = false;
            }
        }

        if (pushPolicy.RequireCleanWorkingTree)
        {
            if (!isCleanTree)
            {
                skipReasons.Add("Uncommitted changes: push blocked");
                canPush = false;
            }
        }

        return (canPush, skipReasons);
    }

    internal static IReadOnlyList<string> GetPushPolicyBlockers(
        RepoConfig config,
        RepoArtifactConfig artifact,
        bool isPullRequest,
        bool isCleanTree,
        string? branch)
    {
        var policy = BuildEffectivePushPolicy(ParsePushPolicyRules(config), artifact.Settings);
        var blockers = new List<string>();
        if (!policy.Enabled)
        {
            blockers.Add("push disabled by policy");
        }

        if (policy.NoPushInPullRequest && isPullRequest)
        {
            blockers.Add("pull request context is blocked by policy");
        }

        if (policy.RequireCleanWorkingTree && !isCleanTree)
        {
            blockers.Add("working tree is not clean");
        }

        if (policy.Branches.Count > 0 &&
            (string.IsNullOrWhiteSpace(branch) ||
             !policy.Branches.Any(pattern => BranchMatches(pattern, branch))))
        {
            blockers.Add(string.IsNullOrWhiteSpace(branch)
                ? "branch is unknown but policy requires an allowed branch"
                : $"branch '{branch}' is not allowed by policy");
        }

        return blockers;
    }

    internal static ArtifactConfig ToArtifactConfig(RepoArtifactConfig artifactCfg, RepoConfig config, string outputRoot)
    {
        var settings = artifactCfg.Settings is not null
            ? CloneSettings(artifactCfg.Settings)
            : new Dictionary<string, JsonElement>(StringComparer.Ordinal);

        if (string.Equals(artifactCfg.Type, "nuget", StringComparison.OrdinalIgnoreCase) &&
            !settings.ContainsKey("output"))
        {
            var nugetOutput = Path.Join(outputRoot, "packages");
            settings["output"] = JsonSerializer.SerializeToElement(nugetOutput);
        }

        return new ArtifactConfig(
            artifactCfg.Type,
            ResolveArtifactName(artifactCfg, config),
            settings) { SourceProject = artifactCfg.SourceProject };
    }

    internal static string ResolveArtifactName(RepoArtifactConfig artifactCfg, RepoConfig config) =>
        artifactCfg.Name is null
            ? config.Name
            : artifactCfg.Name;

    private static string? TryGetArtifactSettingString(Dictionary<string, JsonElement>? settings, string key)
    {
        if (settings is null)
        {
            return null;
        }

        var segments = key.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0)
        {
            return null;
        }

        if (!settings.TryGetValue(segments[0], out var value))
        {
            return null;
        }

        for (var i = 1; i < segments.Length; i++)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(segments[i], out value))
            {
                return null;
            }
        }

        return value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => value.GetString(),
            _ => value.ToString(),
        };
    }

    private static IEnumerable<JsonProperty>? TryGetArtifactSettingObject(Dictionary<string, JsonElement>? settings, string key)
    {
        if (settings is null || !settings.TryGetValue(key, out var value) || value.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        return value.EnumerateObject();
    }

    internal static Dictionary<string, JsonElement> CloneSettings(Dictionary<string, JsonElement> settings)
    {
        var clone = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var (key, value) in settings)
        {
            clone[key] = value.Clone();
        }

        return clone;
    }

    private static IReadOnlyDictionary<string, string?> BuildOptionsWithDefaults(
        IReadOnlyDictionary<string, string?> provided,
        RepoCommandConfig commandConfig)
    {
        var result = new Dictionary<string, string?>(provided, StringComparer.OrdinalIgnoreCase);

        foreach (var (optName, optConfig) in commandConfig.Options ?? [])
        {
            if (!result.ContainsKey(optName) && optConfig.Default is not null)
            {
                result[optName] = OptionDefaultToString(optConfig.Default.Value);
            }
        }

        return result;
    }

    private static string? OptionDefaultToString(JsonElement value) =>
        value.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.String => value.GetString(),
            _ => value.ToString(),
        };

    private static RepoCommandConfig NormalizeCommandConfig(RepoCommandConfig commandConfig) =>
        new(
            commandConfig.Description,
            commandConfig.Options ?? [],
            BuildCommandSteps(commandConfig))
        {
            Documentation = commandConfig.Documentation,
            Examples = commandConfig.Examples,
            Hidden = commandConfig.Hidden,
            Echo = commandConfig.Echo,
            Args = commandConfig.Args ?? [],
            Merge = commandConfig.Merge,
            MaxParallel = commandConfig.MaxParallel,
            MaxDepth = commandConfig.MaxDepth,
            Container = commandConfig.Container,
            User = commandConfig.User,
            Domain = commandConfig.Domain,
            PasswordSecret = commandConfig.PasswordSecret,
            RequiresEnvironment = commandConfig.RequiresEnvironment,
            UsesEnvironment = commandConfig.UsesEnvironment,
            RequiredSecrets = commandConfig.RequiredSecrets,
        };

    private static List<RepoStepConfig> BuildCommandSteps(RepoCommandConfig commandConfig)
    {
        var steps = new List<RepoStepConfig>();
        if (commandConfig.Before is { Count: > 0 })
        {
            steps.AddRange(commandConfig.Before);
        }

        if (commandConfig.Steps is { Count: > 0 })
        {
            steps.AddRange(commandConfig.Steps);
        }

        if (commandConfig.After is { Count: > 0 })
        {
            steps.AddRange(commandConfig.After);
        }

        return steps;
    }

    private static async Task WriteArtifactManifestAsync(
        string repositoryRoot,
        string outputRoot,
        IReadOnlyList<Core.Models.ArtifactManifestEntry> entries,
        CancellationToken cancellationToken)
    {
        var artifactsDir = ResolvePathFromRoot(repositoryRoot, outputRoot);
        Directory.CreateDirectory(artifactsDir);
        var manifestPath = Path.Join(artifactsDir, "manifest.json");

        var manifest = new
        {
            SchemaVersion = "1.0",
            GeneratedAt = DateTimeOffset.UtcNow,
            Artifacts = entries,
        };

        var json = System.Text.Json.JsonSerializer.Serialize(manifest, IndentedJsonOptions);
        await File.WriteAllTextAsync(manifestPath, json, cancellationToken);
        Console.WriteLine($"  Artifact manifest written to {manifestPath}");
    }

    private static async Task WriteCommandManifestAsync(
        string repositoryRoot,
        RepoConfig config,
        string manifestDirectory,
        string commandName,
        CommandResult commandResult,
        CancellationToken cancellationToken)
    {
        var manifestsDir = ResolvePathFromRoot(repositoryRoot, manifestDirectory);
        Directory.CreateDirectory(manifestsDir);

        var mode = string.Equals(config.Outputs?.Manifests?.CommandMode, "perCommand", StringComparison.OrdinalIgnoreCase)
            ? "perCommand"
            : "aggregate";
        var detail = string.Equals(config.Outputs?.Manifests?.CommandDetail, "verbose", StringComparison.OrdinalIgnoreCase)
            ? "verbose"
            : "summary";

        // Sanitize command name for use as a file name
        var safeName = string.Concat(commandName.Select(c => char.IsLetterOrDigit(c) || c == '-' || c == '_' ? c : '_'));
        var manifestFileName = mode switch
        {
            "perCommand" => $"{safeName}.json",
            _ => "commands.json",
        };
        var manifestPath = Path.Join(manifestsDir, manifestFileName);

        var stepSummaries = commandResult.Steps
            .Select(s =>
            {
                var fileOutputs = s.Outputs.TryGetValue("__fileOutputs", out var fo)
                    && fo is Dictionary<string, IReadOnlyList<string>> dict
                    ? (object)dict
                    : new Dictionary<string, IReadOnlyList<string>>();
                return new
                {
                    id = s.StepId,
                    success = s.Success,
                    exitCode = s.ExitCode,
                    fileOutputs,
                };
            })
            .ToList();

        var aggregatedFileOutputs = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var step in commandResult.Steps)
        {
            if (step.Outputs.TryGetValue("__fileOutputs", out var fo)
                && fo is Dictionary<string, IReadOnlyList<string>> dict)
            {
                foreach (var (key, files) in dict)
                {
                    if (!aggregatedFileOutputs.TryGetValue(key, out var list))
                    {
                        list = [];
                        aggregatedFileOutputs[key] = list;
                    }

                    list.AddRange(files);
                }
            }
        }

        object entry;
        if (detail == "verbose")
        {
            entry = new
            {
                command = commandName,
                status = commandResult.Success ? "success" : "failure",
                version = commandResult.Version?.SemVer,
                fileOutputs = aggregatedFileOutputs,
                steps = stepSummaries,
                result = commandResult,
                generatedAt = DateTimeOffset.UtcNow,
            };
        }
        else
        {
            entry = new
            {
                command = commandName,
                status = commandResult.Success ? "success" : "failure",
                version = commandResult.Version?.SemVer,
                fileOutputs = aggregatedFileOutputs,
                steps = stepSummaries,
                generatedAt = DateTimeOffset.UtcNow,
            };
        }

        if (mode == "aggregate")
        {
            await WriteAggregateCommandManifestAsync(manifestPath, entry, cancellationToken);
            return;
        }

        object manifest;
        if (detail == "verbose")
        {
            manifest = new
            {
                schemaVersion = "1.0",
                generatedAt = DateTimeOffset.UtcNow,
                command = commandName,
                status = commandResult.Success ? "success" : "failure",
                version = commandResult.Version?.SemVer,
                fileOutputs = aggregatedFileOutputs,
                steps = stepSummaries,
                result = commandResult,
            };
        }
        else
        {
            manifest = new
            {
                schemaVersion = "1.0",
                generatedAt = DateTimeOffset.UtcNow,
                command = commandName,
                status = commandResult.Success ? "success" : "failure",
                version = commandResult.Version?.SemVer,
                fileOutputs = aggregatedFileOutputs,
                steps = stepSummaries,
            };
        }

        var json = System.Text.Json.JsonSerializer.Serialize(manifest, IndentedJsonOptions);
        await WriteTextFileAsync(manifestPath, json, cancellationToken);
    }

    private static async Task WriteAggregateCommandManifestAsync(string manifestPath, object entry, CancellationToken cancellationToken)
    {
        var commands = new List<object>();

        if (File.Exists(manifestPath))
        {
            try
            {
                var existingJson = await ReadTextFileAsyncWithRetry(manifestPath, cancellationToken);
                using var document = JsonDocument.Parse(existingJson);
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    throw new JsonException("Aggregate command manifest must contain a JSON object.");
                }

                if (document.RootElement.TryGetProperty("commands", out var commandsElement) &&
                    commandsElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var commandElement in commandsElement.EnumerateArray())
                    {
                        commands.Add(commandElement.Clone());
                    }
                }
            }
            catch (JsonException ex)
            {
                Console.Error.WriteLine(
                    $"  Warning: replacing malformed aggregate command manifest '{manifestPath}': {ex.Message}");
            }
        }

        commands.Add(entry);

        var manifest = new
        {
            schemaVersion = "1.0",
            generatedAt = DateTimeOffset.UtcNow,
            commands,
        };

        var json = System.Text.Json.JsonSerializer.Serialize(manifest, IndentedJsonOptions);
        await WriteTextFileAsync(manifestPath, json, cancellationToken);
    }

    private static async Task<string> ReadTextFileAsyncWithRetry(string path, CancellationToken cancellationToken)
    {
        const int maxAttempts = 5;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await File.ReadAllTextAsync(path, cancellationToken);
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), cancellationToken);
            }
        }
    }

    private static async Task WriteTextFileAsync(string path, string contents, CancellationToken cancellationToken)
    {
        const int maxAttempts = 5;
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await File.WriteAllTextAsync(path, contents, cancellationToken);
                return;
            }
            catch (IOException) when (attempt < maxAttempts)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt), cancellationToken);
            }
        }
    }

    private static string ResolveManifestsDirectory(string repositoryRoot, string outputRoot, RepoConfig config)
    {
        var manifestsPath = ResolveOutputPath(outputRoot, config.Outputs?.Manifests?.Path, "manifests");
        if (Path.IsPathRooted(manifestsPath))
        {
            return manifestsPath;
        }

        return Path.Join(repositoryRoot, manifestsPath);
    }

    internal static string ResolveOutputRoot(RepoConfig config) =>
        string.IsNullOrWhiteSpace(config.Outputs?.Root)
            ? DefaultOutputRoot
            : config.Outputs.Root!;

    internal static string ResolveOutputRoot(RepoConfig config, ExecutionContext context) =>
        ResolveOutputRoot(config, context, new TemplateRenderer());

    private static string ResolveOutputRoot(
        RepoConfig config,
        ExecutionContext? context,
        ITemplateRenderer? templateRenderer)
    {
        var configuredRoot = config.Outputs?.Root;
        if (string.IsNullOrWhiteSpace(configuredRoot))
        {
            return DefaultOutputRoot;
        }

        if (context is null || templateRenderer is null)
        {
            return configuredRoot!;
        }

        var renderedRoot = templateRenderer.Render(configuredRoot, context);
        return string.IsNullOrWhiteSpace(renderedRoot) ? DefaultOutputRoot : renderedRoot;
    }

    internal static bool ShouldEmitRuntimeFiles(RepoConfig config) =>
        config.Outputs?.Emit ?? true;

    private static bool ShouldEmitAutomaticManifests(RepoConfig config) =>
        ShouldEmitRuntimeFiles(config) && config.Outputs?.Manifests?.Emit == true;

    private sealed record PlanPayload(
        PlanRepoSection Repo,
        PlanVersionSection? Version,
        IReadOnlyList<PlanArtifact> Artifacts,
        string ArtifactGroup,
        PlanPushSection Push);

    private sealed record PlanRepoSection(
        string Name,
        string? Branch,
        string? CommitSha,
        string? RemoteUrl);

    private sealed record PlanVersionSection(
        string SemVer,
        string? DockerVersion,
        string? NuGetVersion,
        string InformationalVersion);

    private sealed record PlanArtifact(
        string Type,
        string Name,
        IReadOnlyDictionary<string, string> BuildSettings,
        IReadOnlyList<string> Tags,
        bool Build,
        IReadOnlyList<string> ExpectedOutputs,
        IReadOnlyList<string> RequiredCredentials,
        PlanArtifactPush Push);

    private sealed record PlanArtifactPush(
        bool Requested,
        bool Eligible,
        string Decision,
        IReadOnlyList<string> SkipReasons);

    private sealed record PlanPushSection(
        bool Requested,
        bool? Eligible,
        string Decision,
        IReadOnlyList<string> SkipReasons);

    internal sealed record PlanCredentialCheck(
        bool Available,
        string Detail);

    internal static bool IsGlobalPushAllowed(RepoConfig config, ExecutionContext context, out string reason) =>
        IsPushAllowed(ParsePushPolicyRules(config), context, out reason);

    private static PushPolicyRules ParsePushPolicyRules(RepoConfig config)
    {
        if (config.Runtime?.Push is not { } structuredPush)
        {
            return PushPolicyRules.Default;
        }

        return new PushPolicyRules(
            Enabled: structuredPush.Enabled ?? true,
            NoPushInPullRequest: structuredPush.NoPushInPullRequest ?? false,
            RequireCleanWorkingTree: structuredPush.RequireCleanWorkingTree ?? false,
            Branches: structuredPush.Branches?.ToList() ?? []);
    }

    private static PushPolicyRules BuildEffectivePushPolicy(
        PushPolicyRules globalPolicy,
        Dictionary<string, JsonElement>? artifactSettings)
    {
        if (artifactSettings is null || artifactSettings.Count == 0)
        {
            return globalPolicy;
        }

        var enabled = TryGetBool(artifactSettings, "push.enabled")
            ?? TryGetBool(artifactSettings, "pushEnabled");
        var noPushInPullRequest = TryGetBool(artifactSettings, "push.noPushInPullRequest")
            ?? TryGetBool(artifactSettings, "push.noPushInPr")
            ?? TryGetBool(artifactSettings, "noPushInPullRequest");
        var requireCleanWorkingTree = TryGetBool(artifactSettings, "push.requireCleanWorkingTree")
            ?? TryGetBool(artifactSettings, "requireCleanWorkingTree");
        var branches = TryGetStringList(artifactSettings, "push.branches")
            ?? TryGetStringList(artifactSettings, "pushBranches");

        return globalPolicy with
        {
            Enabled = enabled ?? globalPolicy.Enabled,
            NoPushInPullRequest = noPushInPullRequest ?? globalPolicy.NoPushInPullRequest,
            RequireCleanWorkingTree = requireCleanWorkingTree ?? globalPolicy.RequireCleanWorkingTree,
            Branches = branches ?? globalPolicy.Branches,
        };
    }

    private static bool IsPushAllowed(
        PushPolicyRules policy,
        Core.Models.ExecutionContext ctx,
        out string reason)
    {
        if (!policy.Enabled)
        {
            reason = "Push skipped by policy: disabled.";
            return false;
        }

        if (policy.NoPushInPullRequest && ctx.IsPullRequest)
        {
            reason = "Push skipped by policy: pull request context.";
            return false;
        }

        if (policy.RequireCleanWorkingTree && !ctx.IsCleanWorkingTree)
        {
            reason = "Push skipped by policy: working tree is not clean.";
            return false;
        }

        if (policy.Branches.Count > 0)
        {
            if (string.IsNullOrWhiteSpace(ctx.Branch))
            {
                reason = "Push skipped by policy: branch is unknown.";
                return false;
            }

            if (!policy.Branches.Any(pattern => BranchMatches(pattern, ctx.Branch!)))
            {
                reason = $"Push skipped by policy: branch '{ctx.Branch}' not allowed.";
                return false;
            }
        }

        reason = "Push allowed by policy.";
        return true;
    }

    private static bool BranchMatches(string pattern, string branch)
    {
        if (pattern.StartsWith("regex:", StringComparison.OrdinalIgnoreCase))
        {
            return Regex.IsMatch(branch, pattern["regex:".Length..], RegexOptions.CultureInvariant);
        }

        var regex = "^" + Regex.Escape(pattern).Replace("\\*", ".*", StringComparison.Ordinal) + "$";
        return Regex.IsMatch(branch, regex, RegexOptions.CultureInvariant);
    }

    private static bool? TryGetBool(Dictionary<string, JsonElement> settings, string path)
    {
        if (!TryGetValue(settings, path, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null,
        };
    }

    private static bool? ReadBoolean(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(value.GetString(), out var parsed) => parsed,
            _ => null,
        };
    }

    private static List<string>? ReadStringList(JsonElement root, string propertyName)
    {
        if (!root.TryGetProperty(propertyName, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => SplitDelimitedList(value.GetString() ?? string.Empty),
            JsonValueKind.Array => value.EnumerateArray()
                .Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString())
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Cast<string>()
                .ToList(),
            _ => null,
        };
    }

    private static List<string>? TryGetStringList(Dictionary<string, JsonElement> settings, string path)
    {
        if (!TryGetValue(settings, path, out var value))
        {
            return null;
        }

        return value.ValueKind switch
        {
            JsonValueKind.String => SplitDelimitedList(value.GetString() ?? string.Empty),
            JsonValueKind.Array => value.EnumerateArray()
                .Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString())
                .Where(v => !string.IsNullOrWhiteSpace(v))
                .Cast<string>()
                .ToList(),
            _ => null,
        };
    }

    private static bool TryGetValue(Dictionary<string, JsonElement> settings, string path, out JsonElement value)
    {
        value = default;
        var parts = path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0 || !settings.TryGetValue(parts[0], out value))
        {
            return false;
        }

        for (var i = 1; i < parts.Length; i++)
        {
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(parts[i], out value))
            {
                return false;
            }
        }

        return true;
    }

    private static List<string> SplitDelimitedList(string value) =>
        value.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

    private sealed record PushPolicyRules(
        bool Enabled = true,
        bool NoPushInPullRequest = false,
        bool RequireCleanWorkingTree = false,
        List<string> Branches = null!)
    {
        public static PushPolicyRules Default => new(Branches: []);
    }

    private static StepResult EnrichWithFileOutputs(
        StepDefinition stepDef,
        StepResult stepResult,
        ExecutionContext context,
        string repositoryRoot,
        ITemplateRenderer templateRenderer)
    {
        if (stepDef.StepOutputs is null || stepDef.StepOutputs.Count == 0)
        {
            return stepResult;
        }

        var fileOutputs = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, patterns) in stepDef.StepOutputs)
        {
            var matchedFiles = new List<string>();
            foreach (var pattern in patterns)
            {
                var resolvedPattern = templateRenderer.Render(pattern, context);
                var files = CollectGlobMatches(resolvedPattern, repositoryRoot);
                matchedFiles.AddRange(files);
            }

            if (matchedFiles.Count > 0)
            {
                fileOutputs[key] = matchedFiles;
            }
        }

        if (fileOutputs.Count == 0)
        {
            return stepResult;
        }

        var updatedOutputs = new Dictionary<string, object?>(stepResult.Outputs) { ["__fileOutputs"] = fileOutputs };
        return stepResult with { Outputs = updatedOutputs };
    }

    private static IEnumerable<string> CollectGlobMatches(string pattern, string repositoryRoot)
    {
        // Normalise the pattern: replace backslashes so glob logic is consistent
        pattern = pattern.Replace('\\', '/');

        // Split on ** to detect recursive patterns
        var recursiveSep = "/**/";
        var endsWithDoubleStar = pattern.EndsWith("/**", StringComparison.Ordinal);

        int recursiveIdx = pattern.IndexOf(recursiveSep, StringComparison.Ordinal);
        bool isRecursive = recursiveIdx >= 0 || endsWithDoubleStar;

        string dirPattern;
        string filePattern;

        if (endsWithDoubleStar)
        {
            dirPattern = pattern[..^3]; // strip /**
            filePattern = "*";
        }
        else if (isRecursive)
        {
            dirPattern = pattern[..recursiveIdx];
            filePattern = pattern[(recursiveIdx + recursiveSep.Length)..];
        }
        else
        {
            // No recursive glob — just split on last /
            var lastSlash = pattern.LastIndexOf('/');
            if (lastSlash < 0)
            {
                dirPattern = ".";
                filePattern = pattern;
            }
            else
            {
                dirPattern = pattern[..lastSlash];
                filePattern = pattern[(lastSlash + 1)..];
            }
        }

        // Resolve directory relative to repo root
        var searchDir = Path.IsPathRooted(dirPattern)
            ? dirPattern
            : Path.Join(repositoryRoot, dirPattern.Replace('/', Path.DirectorySeparatorChar));

        if (!Directory.Exists(searchDir))
        {
            yield break;
        }

        var searchOption = isRecursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
        IEnumerable<string> files;
        try
        {
            files = Directory.EnumerateFiles(searchDir, filePattern, searchOption);
        }
        catch (ArgumentException)
        {
            // filePattern contains invalid glob chars on this OS; yield nothing
            yield break;
        }

        foreach (var file in files)
        {
            // Return relative paths from repository root
            yield return Path.GetRelativePath(repositoryRoot, file).Replace('\\', '/');
        }
    }

    private static StepDefinition BuildStepDefinition(
        RepoStepConfig stepConfig,
        ExecutionContext context,
        ITemplateRenderer templateRenderer) =>
        new(
            Id: stepConfig.Id,
            Run: stepConfig.Run,
            Uses: stepConfig.Uses,
            Command: stepConfig.Command,
            When: stepConfig.When)
        {
            With = stepConfig.With,
            WhenExists = stepConfig.WhenExists ?? false,
            Parallel = stepConfig.Parallel ?? false,
            ContinueOnError = stepConfig.ContinueOnError ?? false,
            AlwaysRun = stepConfig.AlwaysRun ?? false,
            OutputPattern = stepConfig.OutputPattern,
            OutputFile = stepConfig.OutputFile,
            Echo = stepConfig.Echo,
            User = stepConfig.User,
            Domain = stepConfig.Domain,
            PasswordSecret = stepConfig.PasswordSecret,
            StepOutputs = BuildStepOutputs(stepConfig.Outputs),
            Container = stepConfig.Container is null
                ? null
                : BuildStepContainerDefinition(stepConfig.Container, context, templateRenderer),
        };

    private static Core.Models.StepContainerDefinition BuildStepContainerDefinition(
        RepoStepContainerConfig container,
        ExecutionContext context,
        ITemplateRenderer templateRenderer) =>
        new(
            templateRenderer.Render(container.Image ?? string.Empty, context),
            RenderStringDictionary(container.Env, context, templateRenderer, StringComparer.Ordinal),
            container.WorkingDirectory is null ? null : templateRenderer.Render(container.WorkingDirectory, context),
            container.Entrypoint is null ? null : templateRenderer.Render(container.Entrypoint, context),
            container.Dockerfile is null ? null : templateRenderer.Render(container.Dockerfile, context),
            container.Context is null ? null : templateRenderer.Render(container.Context, context),
            container.Build is null
                ? null
                : new Core.Models.StepContainerBuildDefinition(
                    container.Build.Target is null ? null : templateRenderer.Render(container.Build.Target, context),
                    RenderStringDictionary(container.Build.Args, context, templateRenderer, StringComparer.OrdinalIgnoreCase)),
            container.Fallback is null ? "error" : templateRenderer.Render(container.Fallback, context),
            container.InlineDockerfile is null ? null : templateRenderer.Render(container.InlineDockerfile, context),
            container.User is null ? null : templateRenderer.Render(container.User, context),
            container.Network is null ? null : templateRenderer.Render(container.Network, context),
            container.Mounts?.Select(mount => new Core.Models.StepContainerMountDefinition(
                mount.Source is null ? null : templateRenderer.Render(mount.Source, context),
                mount.Secret is null ? null : templateRenderer.Render(mount.Secret, context),
                templateRenderer.Render(mount.Target, context),
                mount.ReadOnly ?? true,
                mount.AllowOutsideRepository ?? false)).ToArray());

    private static IReadOnlyDictionary<string, string>? RenderStringDictionary(
        IReadOnlyDictionary<string, string>? source,
        ExecutionContext context,
        ITemplateRenderer templateRenderer,
        StringComparer comparer)
    {
        if (source is null)
        {
            return null;
        }

        if (source.Count == 0)
        {
            return new Dictionary<string, string>(comparer);
        }

        var rendered = new Dictionary<string, string>(source.Count, comparer);
        foreach (var (key, value) in source)
        {
            rendered[key] = templateRenderer.Render(value, context);
        }

        return rendered;
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<string>>? BuildStepOutputs(
        Dictionary<string, string[]>? outputs)
    {
        if (outputs is null || outputs.Count == 0) return null;
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, patterns) in outputs)
        {
            result[key] = patterns;
        }

        return result;
    }

    /// <summary>
    /// Builds the nested <c>outputs.*</c> dictionary from the resolved output paths.
    /// Missing values fall back to standard defaults under the artifacts root.
    /// </summary>
    public static IReadOnlyDictionary<string, object?> BuildOutputsContext(RepoConfig config) =>
        BuildOutputsContext(config, null);

    public static IReadOnlyDictionary<string, object?> BuildOutputsContext(
        RepoConfig config,
        ExecutionContext? context)
    {
        var templateRenderer = context is null ? null : new TemplateRenderer();
        var emit = config.Outputs?.Emit ?? true;
        var root = ResolveOutputRoot(config, context, templateRenderer);

        var outputs = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["emit"] = emit ? "true" : "false",
            ["root"] = root,
        };

        var renderContext = context is null
            ? null
            : context with { ResolvedOutputs = outputs };

        if (!emit)
        {
            outputs["tests"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["results"] = string.Empty,
                ["coverage"] = string.Empty,
                ["reports"] = string.Empty,
            };

            outputs["analysis"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["reports"] = string.Empty,
                ["sarif"] = string.Empty,
            };

            outputs["security"] = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["audit"] = string.Empty,
                ["reports"] = string.Empty,
                ["sarif"] = string.Empty,
            };

            outputs["packages"] = string.Empty;
            outputs["manifests"] = string.Empty;
            outputs["logs"] = string.Empty;
            outputs["temp"] = string.Empty;
            return outputs;
        }

        var tests = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        outputs["tests"] = tests;
        tests["results"] = ResolveOutputPath(root, RenderTemplate(config.Outputs?.Tests?.Results, renderContext, templateRenderer), "tests");
        tests["coverage"] = ResolveOutputPath(root, RenderTemplate(config.Outputs?.Tests?.Coverage, renderContext, templateRenderer), "tests/coverage");
        tests["reports"] = ResolveOutputPath(root, RenderTemplate(config.Outputs?.Tests?.Reports, renderContext, templateRenderer), "tests/reports");

        var analysis = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        outputs["analysis"] = analysis;
        analysis["reports"] = ResolveOutputPath(root, RenderTemplate(config.Outputs?.Analysis?.Reports, renderContext, templateRenderer), "analysis");
        analysis["sarif"] = ResolveOutputPath(root, RenderTemplate(config.Outputs?.Analysis?.Sarif, renderContext, templateRenderer), "analysis/sarif");

        var security = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        outputs["security"] = security;
        security["audit"] = ResolveOutputPath(root, RenderTemplate(config.Outputs?.Security?.Audit, renderContext, templateRenderer), "security/audit.json");
        security["reports"] = ResolveOutputPath(root, RenderTemplate(config.Outputs?.Security?.Reports, renderContext, templateRenderer), "security");
        security["sarif"] = ResolveOutputPath(root, RenderTemplate(config.Outputs?.Security?.Sarif, renderContext, templateRenderer), "security/sarif");

        outputs["packages"] = ResolveOutputPath(root, RenderTemplate(config.Outputs?.Packages, renderContext, templateRenderer), "packages");
        outputs["manifests"] = ResolveOutputPath(root, RenderTemplate(config.Outputs?.Manifests?.Path, renderContext, templateRenderer), "manifests");
        outputs["logs"] = ResolveOutputPath(root, RenderTemplate(config.Outputs?.Logs, renderContext, templateRenderer), "logs");
        outputs["temp"] = ResolveOutputPath(root, RenderTemplate(config.Outputs?.Temp, renderContext, templateRenderer), "tmp");

        return outputs;
    }

    private static IReadOnlyList<string> EnsureConfiguredOutputDirectories(
        string repositoryRoot,
        IReadOnlyDictionary<string, object?> outputs)
    {
        var createdDirectories = new List<string>();
        EnsureOutputDirectory(repositoryRoot, outputs, createdDirectories, treatAsFile: false, "root");
        EnsureOutputDirectory(repositoryRoot, outputs, createdDirectories, treatAsFile: false, "tests", "results");
        EnsureOutputDirectory(repositoryRoot, outputs, createdDirectories, treatAsFile: false, "tests", "coverage");
        EnsureOutputDirectory(repositoryRoot, outputs, createdDirectories, treatAsFile: false, "tests", "reports");
        EnsureOutputDirectory(repositoryRoot, outputs, createdDirectories, treatAsFile: false, "analysis", "reports");
        EnsureOutputDirectory(repositoryRoot, outputs, createdDirectories, treatAsFile: false, "analysis", "sarif");
        EnsureOutputDirectory(repositoryRoot, outputs, createdDirectories, treatAsFile: true, "security", "audit");
        EnsureOutputDirectory(repositoryRoot, outputs, createdDirectories, treatAsFile: false, "security", "reports");
        EnsureOutputDirectory(repositoryRoot, outputs, createdDirectories, treatAsFile: false, "security", "sarif");
        EnsureOutputDirectory(repositoryRoot, outputs, createdDirectories, treatAsFile: false, "packages");
        EnsureOutputDirectory(repositoryRoot, outputs, createdDirectories, treatAsFile: false, "manifests");
        EnsureOutputDirectory(repositoryRoot, outputs, createdDirectories, treatAsFile: false, "logs");
        EnsureOutputDirectory(repositoryRoot, outputs, createdDirectories, treatAsFile: false, "temp");

        return createdDirectories;
    }

    private static void EnsureOutputDirectory(
        string repositoryRoot,
        IReadOnlyDictionary<string, object?> outputs,
        List<string> createdDirectories,
        bool treatAsFile,
        params string[] pathSegments)
    {
        var outputPath = ResolveOutputPath(outputs, pathSegments);
        if (string.IsNullOrWhiteSpace(outputPath))
        {
            return;
        }

        var absolutePath = Path.IsPathRooted(outputPath)
            ? outputPath
            : Path.GetFullPath(Path.Join(repositoryRoot, outputPath));

        var targetDirectory = treatAsFile
            ? Path.GetDirectoryName(absolutePath)
            : absolutePath;

        if (!string.IsNullOrWhiteSpace(targetDirectory))
        {
            CreateOutputDirectory(repositoryRoot, targetDirectory, createdDirectories);
        }
    }

    private static void CreateOutputDirectory(
        string repositoryRoot,
        string targetDirectory,
        List<string> createdDirectories)
    {
        var repositoryRootFullPath = Path.GetFullPath(repositoryRoot);
        var targetDirectoryFullPath = Path.GetFullPath(targetDirectory);

        if (!TryGetRelativeSubPath(repositoryRootFullPath, targetDirectoryFullPath, out var relativePath))
        {
            Directory.CreateDirectory(targetDirectoryFullPath);
            return;
        }

        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return;
        }

        var currentDirectory = repositoryRootFullPath;
        foreach (var segment in relativePath.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            currentDirectory = Path.Join(currentDirectory, segment);
            if (!Directory.Exists(currentDirectory))
            {
                Directory.CreateDirectory(currentDirectory);
                createdDirectories.Add(currentDirectory);
            }
        }
    }

    private static void CleanupConfiguredOutputDirectories(
        string repositoryRoot,
        IReadOnlyCollection<string> createdDirectories)
    {
        if (createdDirectories.Count == 0)
        {
            return;
        }

        var repositoryRootFullPath = Path.GetFullPath(repositoryRoot);
        foreach (var directory in createdDirectories
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(path => path.Length))
        {
            CleanupEmptyDirectory(repositoryRootFullPath, directory);
        }
    }

    private static void CleanupEmptyDirectory(string repositoryRoot, string directory)
    {
        var directoryFullPath = Path.GetFullPath(directory);
        if (!TryGetRelativeSubPath(repositoryRoot, directoryFullPath, out _))
        {
            return;
        }

        try
        {
            if (Directory.Exists(directoryFullPath) && !Directory.EnumerateFileSystemEntries(directoryFullPath).Any())
            {
                Directory.Delete(directoryFullPath, recursive: false);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine(
                $"  Warning: could not remove empty output directory '{directoryFullPath}': {ex.Message}");
        }
    }

    private static bool TryGetRelativeSubPath(string root, string path, out string relativePath)
    {
        var normalizedRoot = NormalizeDirectoryPath(root);
        var normalizedPath = NormalizeDirectoryPath(path);

        if (string.Equals(normalizedRoot, normalizedPath, StringComparison.OrdinalIgnoreCase))
        {
            relativePath = string.Empty;
            return true;
        }

        var rootPrefix = EnsureTrailingSeparator(normalizedRoot);
        if (!normalizedPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
        {
            relativePath = string.Empty;
            return false;
        }

        relativePath = normalizedPath[rootPrefix.Length..];
        return true;
    }

    private static string NormalizeDirectoryPath(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    private static string EnsureTrailingSeparator(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) || path.EndsWith(Path.AltDirectorySeparatorChar)
            ? path
            : path + Path.DirectorySeparatorChar;

    private static string? ResolveOutputPath(
        IReadOnlyDictionary<string, object?> outputs,
        params string[] pathSegments)
    {
        object? current = outputs;

        foreach (var segment in pathSegments)
        {
            if (current is IReadOnlyDictionary<string, object?> dictionary &&
                dictionary.TryGetValue(segment, out var next))
            {
                current = next;
                continue;
            }

            return null;
        }

        return current?.ToString();
    }

    private static string ResolveOutputPath(string root, string? configuredPath, string defaultRelativePath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return CombineOutputPath(root, defaultRelativePath);
        }

        if (Path.IsPathRooted(configuredPath))
        {
            return configuredPath;
        }

        if (configuredPath.StartsWith("~/", StringComparison.Ordinal) ||
            configuredPath.StartsWith("~\\", StringComparison.Ordinal))
        {
            return CombineOutputPath(root, configuredPath[2..]);
        }

        // Plain relative paths are repo-relative, not outputs.root-relative.
        return configuredPath;
    }

    private static string? RenderTemplate(string? value, ExecutionContext? context, ITemplateRenderer? templateRenderer)
    {
        if (context is null || templateRenderer is null || value is null)
        {
            return value;
        }

        return templateRenderer.Render(value, context);
    }

    private static string ResolveManifestDirectory(string repositoryRoot, string outputRoot, string? configuredPath)
    {
        if (string.IsNullOrWhiteSpace(configuredPath))
        {
            return Path.Join(ResolvePathFromRoot(repositoryRoot, outputRoot), "manifests");
        }

        if (Path.IsPathRooted(configuredPath))
        {
            return configuredPath;
        }

        if (configuredPath.StartsWith("~/", StringComparison.Ordinal) ||
            configuredPath.StartsWith("~\\", StringComparison.Ordinal))
        {
            return Path.Join(
                ResolvePathFromRoot(repositoryRoot, outputRoot),
                configuredPath[2..].Replace('/', Path.DirectorySeparatorChar));
        }

        return Path.Join(repositoryRoot, configuredPath);
    }

    private static string ResolvePathFromRoot(string root, string path) =>
        Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Join(root, path));

    private static string CombineOutputPath(string root, string relative)
    {
        var normalizedRoot = root.TrimEnd('/', '\\');
        var normalizedRelative = relative.TrimStart('/', '\\');

        return string.IsNullOrEmpty(normalizedRoot)
            ? normalizedRelative
            : $"{normalizedRoot}/{normalizedRelative}";
    }

    /// <summary>
    /// Converts the freeform <c>settings</c> JSON dictionary from the repo config into a
    /// nested <c>Dictionary&lt;string, object?&gt;</c> structure for template resolution.
    /// </summary>
    public static IReadOnlyDictionary<string, object?> BuildVarsContext(RepoConfig config)
    {
        if (config.Vars is null || config.Vars.Count == 0)
        {
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        }

        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, element) in config.Vars)
        {
            result[key] = ConvertJsonElement(element);
        }

        return result;
    }

    public static IReadOnlyDictionary<string, object?> BuildSettingsContext(RepoConfig config)
    {
        if (config.Settings is null || config.Settings.Count == 0)
        {
            return new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        }

        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, element) in config.Settings)
        {
            result[key] = ConvertJsonElement(element);
        }

        return result;
    }

    private static object? ConvertJsonElement(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.String => element.GetString(),
            JsonValueKind.Number => element.ToString(),
            JsonValueKind.Object => ConvertJsonObject(element),
            JsonValueKind.Array => ConvertJsonArray(element),
            _ => element.ToString(),
        };

    private static Dictionary<string, object?> ConvertJsonObject(JsonElement element)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in element.EnumerateObject())
        {
            dict[property.Name] = ConvertJsonElement(property.Value);
        }

        return dict;
    }

    private static List<object?> ConvertJsonArray(JsonElement element)
    {
        var list = new List<object?>();
        foreach (var item in element.EnumerateArray())
        {
            list.Add(ConvertJsonElement(item));
        }

        return list;
    }

    /// <summary>
    /// Groups consecutive steps marked <c>parallel: true</c> into batches.
    /// Sequential steps (parallel == false) form singleton groups.
    /// </summary>
    private static List<List<RepoStepConfig>> GroupSteps(IEnumerable<RepoStepConfig> steps)
    {
        var groups = new List<List<RepoStepConfig>>();
        List<RepoStepConfig>? currentGroup = null;

        foreach (var step in steps)
        {
            if (step.Parallel == true)
            {
                currentGroup ??= [];
                currentGroup.Add(step);
            }
            else
            {
                if (currentGroup is { Count: > 0 })
                {
                    groups.Add(currentGroup);
                    currentGroup = null;
                }
                groups.Add([step]);
            }
        }

        if (currentGroup is { Count: > 0 })
        {
            groups.Add(currentGroup);
        }

        return groups;
    }

    private async Task<List<(RepoStepConfig Config, StepResult Result)>> ExecuteParallelGroupAsync(
        IReadOnlyList<RepoStepConfig> group,
        StepExecutor stepExecutor,
        ExecutionContext snapshot,
        int? maxParallel,
        CancellationToken cancellationToken)
    {
        var pending = group
            .Select(sc => (Config: sc, Definition: BuildStepDefinition(sc, snapshot, _templateRenderer)))
            .ToList();

        var results = new List<(RepoStepConfig Config, StepResult Result)>();
        var completedInGroup = new Dictionary<string, StepResult>(StringComparer.OrdinalIgnoreCase);
        var knownGroupStepIds = pending
            .Select(p => p.Definition.Id)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Cast<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Validate missing dependency references before execution starts.
        foreach (var step in pending)
        {
            foreach (var dependencyId in GetDependencies(step.Config))
            {
                var foundInGroup = knownGroupStepIds.Contains(dependencyId);
                var foundInCompleted = snapshot.CompletedSteps.ContainsKey(dependencyId);
                if (foundInGroup || foundInCompleted)
                {
                    continue;
                }

                var stepId = step.Definition.Id ?? step.Config.Id ?? "parallel-step";
                var failed = new StepResult(
                    stepId,
                    false,
                    1,
                    TimeSpan.Zero,
                    new Dictionary<string, object?>
                    {
                        ["error"] = $"Step dependency '{dependencyId}' was not found for step '{stepId}'.",
                    });

                results.Add((step.Config, failed));
                return results;
            }
        }

        while (pending.Count > 0)
        {
            var ready = pending
                .Where(step => DependenciesSatisfied(step.Config, snapshot.CompletedSteps, completedInGroup))
                .ToList();

            if (ready.Count == 0)
            {
                var unresolved = pending
                    .Select(p => p.Definition.Id ?? p.Config.Id ?? "<unnamed>")
                    .ToArray();
                var first = pending[0];
                var stepId = first.Definition.Id ?? first.Config.Id ?? "parallel-step";
                var failed = new StepResult(
                    stepId,
                    false,
                    1,
                    TimeSpan.Zero,
                    new Dictionary<string, object?>
                    {
                        ["error"] =
                            $"Parallel dependency deadlock/cycle detected. Unresolved steps: {string.Join(", ", unresolved)}.",
                    });

                results.Add((first.Config, failed));
                return results;
            }

            var stageContext = BuildStageContext(snapshot, completedInGroup.Values);

            List<(RepoStepConfig Config, StepResult Result)> stageResults;
            if (maxParallel is > 0)
            {
                using var semaphore = new SemaphoreSlim(maxParallel.Value, maxParallel.Value);
                var tasks = ready.Select(async step =>
                {
                    await semaphore.WaitAsync(cancellationToken);
                    try
                    {
                        var result = await stepExecutor.ExecuteAsync(step.Definition, stageContext, cancellationToken);
                        return (step.Config, result);
                    }
                    finally
                    {
                        semaphore.Release();
                    }
                });
                stageResults = [.. await Task.WhenAll(tasks)];
            }
            else
            {
                var tasks = ready.Select(async step =>
                {
                    var result = await stepExecutor.ExecuteAsync(step.Definition, stageContext, cancellationToken);
                    return (step.Config, result);
                });
                stageResults = [.. await Task.WhenAll(tasks)];
            }

            foreach (var stageResult in stageResults)
            {
                results.Add(stageResult);
                completedInGroup[stageResult.Result.StepId] = stageResult.Result;
            }

            foreach (var readyStep in ready)
            {
                pending.Remove(readyStep);
            }
        }

        return results;
    }

    private static IEnumerable<string> GetDependencies(RepoStepConfig step) =>
        step.DependsOn is not { Length: > 0 }
            ? []
            : step.DependsOn
                .Where(d => !string.IsNullOrWhiteSpace(d))
                .Select(d => d.Trim());

    private static bool DependenciesSatisfied(
        RepoStepConfig step,
        IReadOnlyDictionary<string, StepResult> previouslyCompleted,
        IReadOnlyDictionary<string, StepResult> completedInGroup)
    {
        foreach (var dependencyId in GetDependencies(step))
        {
            if (!previouslyCompleted.ContainsKey(dependencyId) && !completedInGroup.ContainsKey(dependencyId))
            {
                return false;
            }
        }

        return true;
    }

    private static ExecutionContext BuildStageContext(
        ExecutionContext snapshot,
        IEnumerable<StepResult> completedInGroup)
    {
        var context = snapshot;
        foreach (var stepResult in completedInGroup)
        {
            context = context.WithStep(stepResult);
            if (stepResult.Outputs.TryGetValue("__version", out var versionObj) && versionObj is VersionResult version)
            {
                context = context.WithVersion(version);
            }
        }

        return context;
    }
}
