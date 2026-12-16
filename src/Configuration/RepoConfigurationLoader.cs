namespace Rexo.Configuration;

using System.Text.Json;
using NJsonSchema;
using Rexo.Configuration.Models;
using Rexo.Core.Models;
using Rexo.Policies;

public sealed partial class RepoConfigurationLoader
{
    public const string DisableSchemaValidationEnvVar = "REXO_DISABLE_SCHEMA_VALIDATION";
    public const string RawGitHubBaseUrl = "https://raw.githubusercontent.com/agile-north/rexo/";
    public const string SupportedRexoSchemaPath = "rexo.schema.json";
    public const string SupportedRexoSchemaPathInRexoFolder = ".rexo/rexo.schema.json";
    public const string SupportedPolicySchemaPath = "policy.schema.json";
    public const string SupportedPolicySchemaPathInRexoFolder = ".rexo/policy.schema.json";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        Converters = { new RepoCommandConfigJsonConverter() },
    };

    public static async Task<RepoConfig> LoadAsync(string configPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(configPath))
        {
            throw new FileNotFoundException("Configuration file was not found.", configPath);
        }

        var jsonText = await ReadAsJsonAsync(configPath, cancellationToken);
        if (!IsSchemaValidationDisabled())
        {
            ValidateMetadata(configPath, jsonText);
            await ValidateSchemaAsync(configPath, jsonText, cancellationToken);
        }

        var config = JsonSerializer.Deserialize<RepoConfig>(jsonText, JsonOptions);

        if (config is null)
        {
            throw new InvalidOperationException("Configuration file is empty or invalid.");
        }

        // Resolve extends chain (breadth-first, child overrides base)
        if (config.Extends is { Count: > 0 })
        {
            config = await ResolveExtendsAsync(config, configPath, [], cancellationToken);
        }

        // Apply environment overlay if REXO_OVERLAY is set (overlay wins over everything)
        var overlayEnvPath = Environment.GetEnvironmentVariable("REXO_OVERLAY");
        if (!string.IsNullOrEmpty(overlayEnvPath))
        {
            var configDir = Path.GetDirectoryName(configPath) ?? Directory.GetCurrentDirectory();
            var overlayPath = Path.IsPathRooted(overlayEnvPath)
                ? overlayEnvPath
                : Path.GetFullPath(Path.Join(configDir, overlayEnvPath));

            if (File.Exists(overlayPath))
            {
                var overlayJson = await ReadAsJsonAsync(overlayPath, cancellationToken);
                var overlayConfig = JsonSerializer.Deserialize<RepoConfig>(overlayJson, JsonOptions);
                if (overlayConfig is not null)
                {
                    config = MergeConfigs(config, overlayConfig);
                }
            }
        }

        ValidateCapabilities(config.Capabilities, "configuration", configPath);

        return config;
    }

    private static async Task<RepoConfig> ResolveExtendsAsync(
        RepoConfig config,
        string configPath,
        HashSet<string> visited,
        CancellationToken cancellationToken)
    {
        var configDir = Path.GetDirectoryName(configPath) ?? Directory.GetCurrentDirectory();
        _ = visited.Add(Path.GetFullPath(configPath));

        // Load and merge all base configs (first listed = lowest priority)
        RepoConfig? merged = null;
        foreach (var extendPath in config.Extends!)
        {
            // Handle embedded: URI scheme — loads a named embedded policy template as a base config
            if (extendPath.StartsWith("embedded:", StringComparison.OrdinalIgnoreCase))
            {
                var embeddedBase = await LoadPolicyLayerAsync(extendPath, configDir, [], cancellationToken);
                merged = merged is null ? embeddedBase : MergeConfigs(merged, embeddedBase, policyMerge: true);
                continue;
            }

            var basePath = Path.IsPathRooted(extendPath)
                ? extendPath
                : Path.GetFullPath(Path.Join(configDir, extendPath));

            if (visited.Contains(basePath))
            {
                throw new InvalidOperationException(
                    $"Circular 'extends' reference detected for '{basePath}'.");
            }

            if (!File.Exists(basePath))
            {
                throw new FileNotFoundException(
                    $"Extended config file not found: '{basePath}'.", basePath);
            }

            var baseJsonText = await ReadAsJsonAsync(basePath, cancellationToken);
            if (!IsSchemaValidationDisabled())
            {
                ValidateMetadata(basePath, baseJsonText);
                await ValidateSchemaAsync(basePath, baseJsonText, cancellationToken);
            }
            var baseConfig = JsonSerializer.Deserialize<RepoConfig>(baseJsonText, JsonOptions)
                ?? throw new InvalidOperationException($"Extended config '{basePath}' is empty or invalid.");

            if (baseConfig.Extends is { Count: > 0 })
            {
                baseConfig = await ResolveExtendsAsync(baseConfig, basePath, visited, cancellationToken);
            }

            merged = merged is null ? baseConfig : MergeConfigs(merged, baseConfig);
        }

        // Child config takes priority over merged base
        return merged is null ? config : MergeConfigs(merged, config);
    }

    public static async Task<PolicyConfig?> LoadPolicyAsync(string policyPath, CancellationToken cancellationToken)
    {
        var policyConfig = await ReadPolicyFileAsync(policyPath, cancellationToken);
        if (policyConfig?.Extends is not { Count: > 0 })
        {
            return policyConfig;
        }

        var layer = await LoadPolicyLayerAsync(Path.GetFullPath(policyPath), null, [], cancellationToken);
        return FromRepoConfigLayer(layer, policyConfig.Capabilities);
    }

    private static async Task<PolicyConfig?> ReadPolicyFileAsync(string policyPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(policyPath))
        {
            throw new FileNotFoundException("Policy file was not found.", policyPath);
        }

        var policyJson = await ReadAsJsonAsync(policyPath, cancellationToken);
        ValidatePolicyMetadata(policyPath, policyJson);
        await ValidatePolicySchemaAsync(policyPath, policyJson, cancellationToken);
        var policyConfig = JsonSerializer.Deserialize<PolicyConfig>(policyJson, JsonOptions);
        if (policyConfig is not null)
        {
            ValidateCapabilities(policyConfig.Capabilities, "policy", policyPath);
        }

        return policyConfig;
    }

    /// <summary>Loads an embedded policy template (with its <c>extends</c> chain resolved).</summary>
    public static async Task<PolicyConfig> LoadEmbeddedPolicyAsync(string templateName, CancellationToken cancellationToken)
    {
        var layer = await LoadPolicyLayerAsync("embedded:" + templateName, null, [], cancellationToken);
        return FromRepoConfigLayer(layer, null);
    }

    /// <summary>
    /// Loads a policy (<c>embedded:&lt;name&gt;</c> or a file path) as a <see cref="RepoConfig"/> layer,
    /// resolving the policy's own <c>extends</c> chain first (base policies have lower priority).
    /// </summary>
    private static async Task<RepoConfig> LoadPolicyLayerAsync(
        string reference,
        string? baseDirectory,
        HashSet<string> visiting,
        CancellationToken cancellationToken)
    {
        PolicyConfig policy;
        string key;
        string? policyDirectory;
        string fallbackName;

        if (reference.StartsWith("embedded:", StringComparison.OrdinalIgnoreCase))
        {
            var templateName = reference["embedded:".Length..];
            key = "embedded:" + templateName.ToUpperInvariant();
            fallbackName = templateName;
            policyDirectory = null;
            var templateJson = EmbeddedPolicyTemplates.ReadTemplate(templateName);
            policy = JsonSerializer.Deserialize<PolicyConfig>(templateJson, JsonOptions)
                ?? throw new InvalidOperationException($"Embedded template '{templateName}' is empty or invalid.");
        }
        else
        {
            if (!Path.IsPathRooted(reference) && baseDirectory is null)
            {
                throw new InvalidOperationException(
                    $"Policy reference '{reference}' must be 'embedded:<name>' or an absolute path when extended from an embedded policy.");
            }

            var path = Path.IsPathRooted(reference)
                ? reference
                : Path.GetFullPath(Path.Join(baseDirectory!, reference));
            key = path;
            fallbackName = Path.GetFileNameWithoutExtension(path);
            policyDirectory = Path.GetDirectoryName(path);
            policy = await ReadPolicyFileAsync(path, cancellationToken)
                ?? throw new InvalidOperationException($"Policy '{path}' is empty or invalid.");
        }

        if (!visiting.Add(key))
        {
            throw new InvalidOperationException($"Circular policy 'extends' reference detected for '{reference}'.");
        }

        try
        {
            var layer = policy.ToRepoConfigLayer(fallbackName);
            if (policy.Extends is not { Count: > 0 })
            {
                return layer;
            }

            RepoConfig? merged = null;
            foreach (var parent in policy.Extends)
            {
                var parentLayer = await LoadPolicyLayerAsync(parent, policyDirectory, visiting, cancellationToken);
                merged = merged is null ? parentLayer : MergeConfigs(merged, parentLayer, policyMerge: true);
            }

            return MergeConfigs(merged!, layer);
        }
        finally
        {
            _ = visiting.Remove(key);
        }
    }

    private static PolicyConfig FromRepoConfigLayer(RepoConfig layer, RepoCapabilityConfig? capabilities) =>
        new(layer.Commands, layer.Aliases)
        {
            Name = layer.Name,
            Description = layer.Description,
            Capabilities = capabilities ?? layer.Capabilities,
            Vars = layer.Vars,
            Settings = layer.Settings,
            Containers = layer.Containers,
            Outputs = layer.Outputs,
            Runtime = layer.Runtime,
            Secrets = layer.Secrets,
            Versioning = layer.Versioning,
        };

    /// <summary>
    /// Merges two policies. Commands and aliases from <paramref name="override"/> replace those in
    /// <paramref name="baseline"/> by name; vars/settings deep-merge; other sections follow config merge rules.
    /// </summary>
    public static PolicyConfig MergePolicies(PolicyConfig? baseline, PolicyConfig? @override)
    {
        if (baseline is null) return @override ?? new PolicyConfig();
        if (@override is null) return baseline;

        var defaults = MergeConfigs(
            baseline.ToRepoConfigLayer() with { Commands = null, Aliases = null },
            @override.ToRepoConfigLayer() with { Commands = null, Aliases = null });

        var commands = new Dictionary<string, RepoCommandConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, command) in baseline.Commands ?? []) commands[name] = command;
        foreach (var (name, command) in @override.Commands ?? []) commands[name] = command;

        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (alias, target) in baseline.Aliases ?? []) aliases[alias] = target;
        foreach (var (alias, target) in @override.Aliases ?? []) aliases[alias] = target;

        return FromRepoConfigLayer(defaults with { Commands = commands, Aliases = aliases }, null) with
        {
            Capabilities = MergeCapabilities(baseline.Capabilities, @override.Capabilities, null),
        };
    }

    /// <summary>
    /// Applies a policy's non-command sections (vars, settings, containers, outputs, runtime, secrets,
    /// versioning) underneath <paramref name="config"/>. The repository config always wins.
    /// Commands and aliases are left untouched (policy commands are registered separately).
    /// </summary>
    public static RepoConfig ApplyPolicyDefaults(RepoConfig config, PolicyConfig? policy)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (policy is null)
        {
            return config;
        }

        var policyLayer = policy.ToRepoConfigLayer() with { Commands = null, Aliases = null, Capabilities = null, Description = null };
        var merged = MergeConfigs(policyLayer, config with { Commands = null, Aliases = null });
        return merged with
        {
            Name = config.Name,
            Commands = config.Commands,
            Aliases = config.Aliases,
            Capabilities = config.Capabilities,
        };
    }

    public static RepoConfig ApplyEnvironment(RepoConfig config, string? environmentName)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (environmentName is null || config.Environments is null)
        {
            return config;
        }

        var environment = config.Environments.FirstOrDefault(entry =>
            entry.Key.Equals(environmentName, StringComparison.OrdinalIgnoreCase));
        if (environment.Value is null)
        {
            throw new InvalidOperationException($"Environment '{environmentName}' is not configured.");
        }

        return config with
        {
            Vars = DeepMergeJsonMaps(config.Vars, environment.Value.Vars),
            Settings = DeepMergeJsonMaps(config.Settings, environment.Value.Settings),
            Secrets = MergeEnvironmentSecrets(config.Secrets, environment.Value.Secrets),
            EnvironmentSpecificSecretNames = environment.Value.Secrets?.Items is { } environmentSecrets
                ? new HashSet<string>(environmentSecrets.Keys, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            EnvironmentSpecificSecretCollectionNames = environment.Value.Secrets?.Collections is { } environmentCollections
                ? new HashSet<string>(environmentCollections.Keys, StringComparer.OrdinalIgnoreCase)
                : new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            BaseSecrets = config.BaseSecrets ?? config.Secrets,
            BaseRequiredSecretNames = config.BaseRequiredSecretNames ??
                new HashSet<string>(
                    config.Secrets?.Items?
                        .Where(entry => entry.Value.Required ?? config.Secrets.Defaults?.Required ?? true)
                        .Select(entry => entry.Key) ?? [],
                    StringComparer.OrdinalIgnoreCase),
        };
    }

    public static async Task<string> ReadEmbeddedRexoSchemaJsonAsync(CancellationToken cancellationToken)
    {
        var asm = typeof(RepoConfigurationLoader).Assembly;
        using var stream = asm.GetManifestResourceStream(EmbeddedRexoSchemaResourceName)
            ?? throw new InvalidOperationException(
                $"Embedded schema resource '{EmbeddedRexoSchemaResourceName}' was not found in the assembly.");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    public static async Task<string> ReadEmbeddedPolicySchemaJsonAsync(CancellationToken cancellationToken)
    {
        var asm = typeof(RepoConfigurationLoader).Assembly;
        using var stream = asm.GetManifestResourceStream(EmbeddedPolicySchemaResourceName)
            ?? throw new InvalidOperationException(
                $"Embedded schema resource '{EmbeddedPolicySchemaResourceName}' was not found in the assembly.");
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(cancellationToken);
    }

    /// <summary>
    /// Merges <paramref name="child"/> on top of <paramref name="base"/>:
    /// child wins for scalar properties; collections are combined (child appended after base).
    /// </summary>
    private static RepoConfig MergeConfigs(RepoConfig @base, RepoConfig child, bool policyMerge = false) =>
        new(
            Name: string.IsNullOrEmpty(child.Name) ? @base.Name : child.Name,
            Commands: MergeCommandDictionaries(
                @base.Commands,
                child.Commands,
                policyMerge,
                child.Runtime?.Commands?.DefaultMergeMode ?? @base.Runtime?.Commands?.DefaultMergeMode),
            Aliases: MergeDictionaries(@base.Aliases, child.Aliases))
        {
            Schema = child.Schema ?? @base.Schema,
            SchemaVersion = child.SchemaVersion ?? @base.SchemaVersion,
            Description = child.Description ?? @base.Description,
            Version = child.Version ?? @base.Version,
            Extends = null, // consumed — do not propagate
            PolicySources = MergeLists(@base.PolicySources, child.PolicySources, child.MergeStrategy),
            Versioning = child.Versioning ?? @base.Versioning,
            Artifacts = MergeLists(@base.Artifacts, child.Artifacts, child.MergeStrategy),
            Environments = MergeEnvironments(@base.Environments, child.Environments),
            EnvironmentSelection = MergeEnvironmentSelection(@base.EnvironmentSelection, child.EnvironmentSelection),
            Runtime = MergeRuntimeConfig(@base.Runtime, child.Runtime),
            Outputs = MergeOutputsConfig(@base.Outputs, child.Outputs),
            Settings = DeepMergeJsonMaps(@base.Settings, child.Settings),
            Vars = DeepMergeJsonMaps(@base.Vars, child.Vars),
            Containers = ContainerResolver.MergeRegistries(@base.Containers, child.Containers),
            Secrets = MergeSecretsConfig(@base.Secrets, child.Secrets),
            Capabilities = MergeCapabilities(@base.Capabilities, child.Capabilities, child.MergeStrategy),
            MergeStrategy = child.MergeStrategy ?? @base.MergeStrategy,
        };

    private static RepoEnvironmentSelectionConfig? MergeEnvironmentSelection(
        RepoEnvironmentSelectionConfig? @base,
        RepoEnvironmentSelectionConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;
        if (@base.SourceBranch is null) return child;
        if (child.SourceBranch is null) return @base;

        return new RepoEnvironmentSelectionConfig
        {
            SourceBranch = new RepoSourceBranchConfig
            {
                Variable = child.SourceBranch.Variable ?? @base.SourceBranch.Variable,
                Fallback = child.SourceBranch.Fallback ?? @base.SourceBranch.Fallback,
            },
        };
    }

    private static Dictionary<string, RepoEnvironmentConfig>? MergeEnvironments(
        Dictionary<string, RepoEnvironmentConfig>? @base,
        Dictionary<string, RepoEnvironmentConfig>? child)
    {
        if (@base is null or { Count: 0 }) return child;
        if (child is null or { Count: 0 }) return @base;

        var result = new Dictionary<string, RepoEnvironmentConfig>(@base, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, environment) in child)
        {
            result[name] = result.TryGetValue(name, out var existing)
                ? MergeEnvironmentConfig(existing, environment)
                : environment;
        }

        return result;
    }

    private static RepoEnvironmentConfig MergeEnvironmentConfig(
        RepoEnvironmentConfig @base,
        RepoEnvironmentConfig child) =>
        new()
        {
            Description = child.Description ?? @base.Description,
            Selection = child.Selection is null
                ? @base.Selection
                : new RepoEnvironmentBranchSelectionConfig
                {
                    Branches = child.Selection.Branches ?? @base.Selection?.Branches,
                },
            Vars = DeepMergeJsonMaps(@base.Vars, child.Vars),
            Settings = DeepMergeJsonMaps(@base.Settings, child.Settings),
            Secrets = MergeEnvironmentSecrets(@base.Secrets, child.Secrets),
            Promotion = child.Promotion ?? @base.Promotion,
        };

    private static RepoSecretsConfig? MergeEnvironmentSecrets(
        RepoSecretsConfig? @base,
        RepoSecretsConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        var merged = MergeSecretsConfig(@base, child)!;
        var defaults = merged.Defaults;
        if (child.Defaults?.ProviderChain is not null)
        {
            defaults = (defaults ?? new RepoSecretDefaultsConfig()) with
            {
                Provider = child.Defaults.Provider,
                ProviderChain = child.Defaults.ProviderChain,
            };
        }
        else if (child.Defaults?.Provider is not null)
        {
            defaults = defaults! with { ProviderChain = null };
        }

        var items = merged.Items;
        if (items is not null && child.Items is not null && @base.Items is not null)
        {
            items = new Dictionary<string, RepoSecretConfig>(items, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, environmentSecret) in child.Items)
            {
                if (!@base.Items.TryGetValue(name, out _) ||
                    !items.TryGetValue(name, out var mergedSecret))
                {
                    continue;
                }

                if (environmentSecret.ProviderChain is not null)
                {
                    mergedSecret = mergedSecret with
                    {
                        Provider = environmentSecret.Provider,
                        ProviderRef = environmentSecret.ProviderRef,
                        ProviderChain = environmentSecret.ProviderChain,
                    };
                }
                else if (environmentSecret.Provider is not null || environmentSecret.ProviderRef is not null)
                {
                    mergedSecret = mergedSecret with { ProviderChain = null };
                }

                items[name] = mergedSecret;
            }
        }

        return merged with { Defaults = defaults, Items = items };
    }

    private static RepoSecretsConfig? MergeSecretsConfig(RepoSecretsConfig? @base, RepoSecretsConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoSecretsConfig
        {
            Defaults = MergeSecretDefaults(@base.Defaults, child.Defaults),
            Providers = MergeSecretProviders(@base.Providers, child.Providers),
            Items = MergeSecretItems(@base.Items, child.Items),
            Collections = MergeSecretCollections(@base.Collections, child.Collections),
        };
    }

    private static RepoSecretDefaultsConfig? MergeSecretDefaults(RepoSecretDefaultsConfig? @base, RepoSecretDefaultsConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoSecretDefaultsConfig
        {
            Provider = child.Provider ?? @base.Provider,
            ProviderChain = MergeSecretRoutes(@base.ProviderChain, child.ProviderChain),
            FallbackToEnvironment = child.FallbackToEnvironment ?? @base.FallbackToEnvironment,
            StopOnFirstError = child.StopOnFirstError ?? @base.StopOnFirstError,
            Cache = MergeSecretCache(@base.Cache, child.Cache),
            Required = child.Required ?? @base.Required,
        };
    }

    private static RepoSecretCacheConfig? MergeSecretCache(RepoSecretCacheConfig? @base, RepoSecretCacheConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoSecretCacheConfig
        {
            Enabled = child.Enabled ?? @base.Enabled,
            TtlSeconds = child.TtlSeconds ?? @base.TtlSeconds,
        };
    }

    private static Dictionary<string, RepoSecretProviderConfig>? MergeSecretProviders(
        Dictionary<string, RepoSecretProviderConfig>? @base,
        Dictionary<string, RepoSecretProviderConfig>? child)
    {
        if (@base is null or { Count: 0 }) return child;
        if (child is null or { Count: 0 }) return @base;

        var result = new Dictionary<string, RepoSecretProviderConfig>(@base, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, childProvider) in child)
        {
            if (!result.TryGetValue(name, out var baseProvider))
            {
                result[name] = childProvider;
                continue;
            }

            result[name] = new RepoSecretProviderConfig
            {
                Type = childProvider.Type ?? baseProvider.Type,
                Auth = MergeDictionaries(baseProvider.Auth, childProvider.Auth),
                Settings = MergeDictionaries(baseProvider.Settings, childProvider.Settings),
                Cache = MergeSecretCache(baseProvider.Cache, childProvider.Cache),
            };
        }

        return result;
    }

    private static Dictionary<string, RepoSecretConfig>? MergeSecretItems(
        Dictionary<string, RepoSecretConfig>? @base,
        Dictionary<string, RepoSecretConfig>? child)
    {
        if (@base is null or { Count: 0 }) return child;
        if (child is null or { Count: 0 }) return @base;

        var result = new Dictionary<string, RepoSecretConfig>(@base, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, childSecret) in child)
        {
            if (!result.TryGetValue(name, out var baseSecret))
            {
                result[name] = childSecret;
                continue;
            }

            result[name] = new RepoSecretConfig
            {
                ProviderRef = childSecret.ProviderRef ?? baseSecret.ProviderRef,
                Provider = childSecret.Provider ?? baseSecret.Provider,
                ProviderChain = MergeSecretRoutes(baseSecret.ProviderChain, childSecret.ProviderChain),
                FallbackToEnvironment = childSecret.FallbackToEnvironment ?? baseSecret.FallbackToEnvironment,
                StopOnFirstError = childSecret.StopOnFirstError ?? baseSecret.StopOnFirstError,
                Selector = childSecret.Selector ?? baseSecret.Selector,
                Env = childSecret.Env ?? baseSecret.Env,
                Required = childSecret.Required ?? baseSecret.Required,
                ExposeInTemplates = childSecret.ExposeInTemplates ?? baseSecret.ExposeInTemplates,
                MapToEnv = childSecret.MapToEnv ?? baseSecret.MapToEnv,
                MapToEnvs = MergeSecretEnvironmentAliases(baseSecret.MapToEnvs, childSecret.MapToEnvs),
                Cache = MergeSecretCache(baseSecret.Cache, childSecret.Cache),
                Settings = MergeDictionaries(baseSecret.Settings, childSecret.Settings),
            };
        }

        return result;
    }

    private static IReadOnlyList<string>? MergeSecretEnvironmentAliases(
        IReadOnlyList<string>? @base,
        IReadOnlyList<string>? child)
    {
        if (@base is null or { Count: 0 }) return child;
        if (child is null or { Count: 0 }) return @base;

        return @base
            .Concat(child)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static Dictionary<string, RepoSecretCollectionConfig>? MergeSecretCollections(
        Dictionary<string, RepoSecretCollectionConfig>? @base,
        Dictionary<string, RepoSecretCollectionConfig>? child)
    {
        if (@base is null or { Count: 0 }) return child;
        if (child is null or { Count: 0 }) return @base;

        var result = new Dictionary<string, RepoSecretCollectionConfig>(@base, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, childCollection) in child)
        {
            result[name] = childCollection;
        }

        return result;
    }

    private static IReadOnlyList<RepoSecretProviderRouteConfig>? MergeSecretRoutes(
        IReadOnlyList<RepoSecretProviderRouteConfig>? @base,
        IReadOnlyList<RepoSecretProviderRouteConfig>? child)
    {
        if (@base is null or { Count: 0 }) return child;
        if (child is null or { Count: 0 }) return @base;

        var result = new List<RepoSecretProviderRouteConfig>(@base.Count + child.Count);
        result.AddRange(@base);
        result.AddRange(child);
        return result;
    }

    private static RepoCapabilityConfig? MergeCapabilities(
        RepoCapabilityConfig? @base,
        RepoCapabilityConfig? child,
        string? strategy)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoCapabilityConfig(
            ContractVersion: child.ContractVersion ?? @base.ContractVersion,
            Required: MergeLists(@base.Required?.ToList(), child.Required?.ToList(), strategy)?.ToArray());
    }

    private static RepoOutputsConfig? MergeOutputsConfig(RepoOutputsConfig? @base, RepoOutputsConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoOutputsConfig
        {
            Emit = child.Emit ?? @base.Emit,
            PrecreateDirectories = child.PrecreateDirectories ?? @base.PrecreateDirectories,
            Command = MergeCommandOutputsConfig(@base.Command, child.Command),
            Ci = MergeCiOutputsConfig(@base.Ci, child.Ci),
            Root = child.Root ?? @base.Root,
            Tests = MergeTestOutputsConfig(@base.Tests, child.Tests),
            Analysis = MergeAnalysisOutputsConfig(@base.Analysis, child.Analysis),
            Security = MergeSecurityOutputsConfig(@base.Security, child.Security),
            Packages = child.Packages ?? @base.Packages,
            Manifests = MergeManifestOutputsConfig(@base.Manifests, child.Manifests),
            Logs = child.Logs ?? @base.Logs,
            Temp = child.Temp ?? @base.Temp,
        };
    }

    private static RepoManifestOutputsConfig? MergeManifestOutputsConfig(
        RepoManifestOutputsConfig? @base,
        RepoManifestOutputsConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoManifestOutputsConfig
        {
            Emit = child.Emit ?? @base.Emit,
            Path = child.Path ?? @base.Path,
            CommandMode = child.CommandMode ?? @base.CommandMode,
            CommandDetail = child.CommandDetail ?? @base.CommandDetail,
        };
    }

    private static RepoRuntimeConfig? MergeRuntimeConfig(RepoRuntimeConfig? @base, RepoRuntimeConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoRuntimeConfig(
            DryRun: child.DryRun ?? @base.DryRun,
            Push: MergePushConfig(@base.Push, child.Push),
            Commands: MergeRuntimeCommandsConfig(@base.Commands, child.Commands))
        {
            Environment = MergeRuntimeEnvironmentConfig(@base.Environment, child.Environment),
        };
    }

    private static RepoRuntimeEnvironmentConfig? MergeRuntimeEnvironmentConfig(
        RepoRuntimeEnvironmentConfig? @base, RepoRuntimeEnvironmentConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;
        return new RepoRuntimeEnvironmentConfig(
            LoadFiles: child.LoadFiles ?? @base.LoadFiles,
            Inherit: child.Inherit ?? @base.Inherit,
            Allow: child.Allow ?? (child.Inherit == true ? null : @base.Allow));
    }

    private static RepoPushConfig? MergePushConfig(RepoPushConfig? @base, RepoPushConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoPushConfig(
            DryRun: child.DryRun ?? @base.DryRun,
            Enabled: child.Enabled ?? @base.Enabled,
            NoPushInPullRequest: child.NoPushInPullRequest ?? @base.NoPushInPullRequest,
            RequireCleanWorkingTree: child.RequireCleanWorkingTree ?? @base.RequireCleanWorkingTree,
            Branches: child.Branches ?? @base.Branches);
    }

    private static RepoRuntimeCommandsConfig? MergeRuntimeCommandsConfig(
        RepoRuntimeCommandsConfig? @base,
        RepoRuntimeCommandsConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoRuntimeCommandsConfig(
            MaxDepth: child.MaxDepth ?? @base.MaxDepth,
            DefaultMergeMode: child.DefaultMergeMode ?? @base.DefaultMergeMode,
            Echo: child.Echo ?? @base.Echo);
    }

    private static RepoCommandOutputConfig? MergeCommandOutputsConfig(
        RepoCommandOutputConfig? @base,
        RepoCommandOutputConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoCommandOutputConfig
        {
            Stdout = child.Stdout ?? @base.Stdout,
            Json = child.Json ?? @base.Json,
            JsonFile = child.JsonFile ?? @base.JsonFile,
        };
    }

    private static RepoCiOutputsConfig? MergeCiOutputsConfig(
        RepoCiOutputsConfig? @base,
        RepoCiOutputsConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoCiOutputsConfig
        {
            Emit = child.Emit ?? @base.Emit,
            Provider = child.Provider ?? @base.Provider,
            GitHubActions = MergeGitHubActionsCiOutputsConfig(@base.GitHubActions, child.GitHubActions),
            Prefix = child.Prefix ?? @base.Prefix,
            KeyCasing = child.KeyCasing ?? @base.KeyCasing,
            Scope = child.Scope ?? @base.Scope,
            IncludeStepOutputs = child.IncludeStepOutputs ?? @base.IncludeStepOutputs,
            EmitEmptyValues = child.EmitEmptyValues ?? @base.EmitEmptyValues,
            Redact = child.Redact ?? @base.Redact,
            FailOnError = child.FailOnError ?? @base.FailOnError,
            MaxValueLength = child.MaxValueLength ?? @base.MaxValueLength,
            MaxVariables = child.MaxVariables ?? @base.MaxVariables,
        };
    }

    private static RepoGitHubActionsCiOutputsConfig? MergeGitHubActionsCiOutputsConfig(
        RepoGitHubActionsCiOutputsConfig? @base,
        RepoGitHubActionsCiOutputsConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoGitHubActionsCiOutputsConfig
        {
            Scope = child.Scope ?? @base.Scope,
        };
    }

    private static RepoTestOutputPathsConfig? MergeTestOutputsConfig(
        RepoTestOutputPathsConfig? @base,
        RepoTestOutputPathsConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoTestOutputPathsConfig
        {
            Results = child.Results ?? @base.Results,
            Coverage = child.Coverage ?? @base.Coverage,
            Reports = child.Reports ?? @base.Reports,
        };
    }

    private static RepoAnalysisOutputPathsConfig? MergeAnalysisOutputsConfig(
        RepoAnalysisOutputPathsConfig? @base,
        RepoAnalysisOutputPathsConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoAnalysisOutputPathsConfig
        {
            Reports = child.Reports ?? @base.Reports,
            Sarif = child.Sarif ?? @base.Sarif,
        };
    }

    private static RepoSecurityOutputPathsConfig? MergeSecurityOutputsConfig(
        RepoSecurityOutputPathsConfig? @base,
        RepoSecurityOutputPathsConfig? child)
    {
        if (@base is null) return child;
        if (child is null) return @base;

        return new RepoSecurityOutputPathsConfig
        {
            Audit = child.Audit ?? @base.Audit,
            Reports = child.Reports ?? @base.Reports,
            Sarif = child.Sarif ?? @base.Sarif,
        };
    }

    private static Dictionary<string, RepoCommandConfig>? MergeCommandDictionaries(
        Dictionary<string, RepoCommandConfig>? @base,
        Dictionary<string, RepoCommandConfig>? child,
        bool policyMerge = false,
        string? defaultMergeMode = null)
    {
        if (@base is null or { Count: 0 }) return child;
        if (child is null or { Count: 0 }) return @base;

        var result = new Dictionary<string, RepoCommandConfig>(@base);
        foreach (var kvp in child)
        {
            if (result.TryGetValue(kvp.Key, out var baseCmd))
            {
                result[kvp.Key] = MergeCommandConfigs(kvp.Key, baseCmd, kvp.Value, policyMerge, defaultMergeMode);
            }
            else
            {
                result[kvp.Key] = kvp.Value;
            }
        }

        return result;
    }

    private static RepoCommandConfig MergeCommandConfigs(
        string commandName,
        RepoCommandConfig baseCmd,
        RepoCommandConfig childCmd,
        bool policyMerge = false,
        string? defaultMergeMode = null)
    {
        var effectiveMode = childCmd.MergeConfig?.Mode ?? childCmd.Merge;
        var effectiveStepOps = childCmd.MergeConfig?.Steps ?? childCmd.StepOps;

        if (effectiveStepOps is not null)
        {
            var baseForOperations = BuildBaseCommandForStepOperations(baseCmd, childCmd, effectiveMode, effectiveStepOps);
            return ApplyStepOperations(baseForOperations, effectiveStepOps);
        }

        var explicitMerge = effectiveMode;

        if (explicitMerge is not null)
        {
            return ApplyMergeMode(commandName, baseCmd, childCmd, explicitMerge);
        }

        if (policyMerge)
        {
            // Auto-detect composition mode based on self-referential continuation steps.
            var childHasSelfRef = childCmd.Steps.Exists(s =>
                string.Equals(s.Command, commandName, StringComparison.OrdinalIgnoreCase));

            if (childHasSelfRef)
            {
                return MergeCommandWrap(commandName, baseCmd, childCmd);
            }

            var baseHasSelfRef = baseCmd.Steps.Exists(s =>
                string.Equals(s.Command, commandName, StringComparison.OrdinalIgnoreCase));

            if (baseHasSelfRef)
            {
                return MergeCommandBaseWrap(commandName, baseCmd, childCmd);
            }
        }

        if (!string.IsNullOrWhiteSpace(defaultMergeMode))
        {
            return ApplyMergeMode(commandName, baseCmd, childCmd, defaultMergeMode);
        }

        if (policyMerge)
        {
            // Neither side has a self-ref: base layer wins (child layer is suppressed).
            return baseCmd;
        }

        // Default (non-policy, no explicit merge, no runtime default): child replaces base.
        return childCmd;
    }

    private static RepoCommandConfig ApplyMergeMode(
        string commandName,
        RepoCommandConfig baseCmd,
        RepoCommandConfig childCmd,
        string mergeMode)
    {
        return mergeMode.ToUpperInvariant() switch
        {
            "LAYER" => baseCmd,
            "REPLACE" => childCmd,
            "APPEND" => MergeCommandAppend(baseCmd, childCmd),
            "PREPEND" => MergeCommandPrepend(baseCmd, childCmd),
            "WRAP" => MergeCommandWrap(commandName, baseCmd, childCmd),
            _ => childCmd,
        };
    }

    private static RepoCommandConfig BuildBaseCommandForStepOperations(
        RepoCommandConfig baseCmd,
        RepoCommandConfig childCmd,
        string? effectiveMode,
        RepoCommandStepOpsConfig effectiveStepOps)
    {
        return new RepoCommandConfig(
            Description: childCmd.Description ?? baseCmd.Description,
            Options: MergeDictionaries(baseCmd.Options, childCmd.Options) ?? [],
            Steps: PushDownCommandDefaults([.. baseCmd.Steps ?? []], baseCmd))
        {
            Documentation = childCmd.Documentation ?? baseCmd.Documentation,
            Examples = childCmd.Examples ?? baseCmd.Examples,
            Echo = childCmd.Echo ?? baseCmd.Echo,
            Hidden = childCmd.Hidden ?? baseCmd.Hidden,
            Args = MergeDictionaries(baseCmd.Args, childCmd.Args),
            MergeConfig = childCmd.MergeConfig,
            Merge = effectiveMode,
            MaxParallel = childCmd.MaxParallel ?? baseCmd.MaxParallel,
            StepOps = effectiveStepOps,
            Before = baseCmd.Before is null ? null : PushDownCommandDefaults([.. baseCmd.Before], baseCmd),
            After = baseCmd.After is null ? null : PushDownCommandDefaults([.. baseCmd.After], baseCmd),
            MaxDepth = childCmd.MaxDepth ?? baseCmd.MaxDepth,
            Container = childCmd.Container,
            User = childCmd.User,
            Domain = childCmd.Domain,
            PasswordSecret = childCmd.PasswordSecret,
            RequiresEnvironment = childCmd.RequiresEnvironment ?? baseCmd.RequiresEnvironment,
            UsesEnvironment = childCmd.UsesEnvironment ?? baseCmd.UsesEnvironment,
            RequiredSecrets = MergeRequiredSecrets(baseCmd.RequiredSecrets, childCmd.RequiredSecrets),
        };
    }

    private static RepoCommandConfig ApplyStepOperations(
        RepoCommandConfig command,
        RepoCommandStepOpsConfig operations)
    {
        var steps = new List<RepoStepConfig>(command.Steps ?? []);

        // Deterministic order: remove -> replace -> prepend -> append
        if (operations.Remove is { Length: > 0 })
        {
            var ids = new HashSet<string>(operations.Remove, StringComparer.OrdinalIgnoreCase);
            _ = steps.RemoveAll(step => step.Id is not null && ids.Contains(step.Id));
        }

        if (operations.Replace is { Count: > 0 })
        {
            foreach (var replacement in operations.Replace)
            {
                var replacementIndex = steps.FindIndex(step =>
                    string.Equals(step.Id, replacement.Id, StringComparison.OrdinalIgnoreCase));

                if (replacementIndex < 0)
                {
                    continue;
                }

                var replacementStep = replacement.Step.Id is null
                    ? replacement.Step with { Id = replacement.Id }
                    : replacement.Step;

                steps[replacementIndex] = replacementStep;
            }
        }

        if (operations.Prepend is { Count: > 0 })
        {
            var prepended = new List<RepoStepConfig>(operations.Prepend);
            prepended.AddRange(steps);
            steps = prepended;
        }

        if (operations.Append is { Count: > 0 })
        {
            steps.AddRange(operations.Append);
        }

        return command with
        {
            Steps = PushDownCommandDefaults(steps, command),
            User = null,
            Domain = null,
            PasswordSecret = null,
        };
    }

    private static RepoCommandConfig MergeCommandAppend(RepoCommandConfig baseCmd, RepoCommandConfig childCmd)
    {
        var steps = new List<RepoStepConfig>(BuildCommandSteps(baseCmd));
        steps.AddRange(BuildCommandSteps(childCmd));

        return CreateMergedCommand(
            baseCmd,
            childCmd,
            steps,
            preferFirstMetadata: true);
    }

    private static RepoCommandConfig MergeCommandPrepend(RepoCommandConfig baseCmd, RepoCommandConfig childCmd)
    {
        var steps = new List<RepoStepConfig>(BuildCommandSteps(childCmd));
        steps.AddRange(BuildCommandSteps(baseCmd));

        return CreateMergedCommand(
            childCmd,
            baseCmd,
            steps,
            preferFirstMetadata: true);
    }

    private static RepoCommandConfig MergeCommandWrap(
        string commandName,
        RepoCommandConfig baseCmd,
        RepoCommandConfig childCmd)
    {
        var childSteps = BuildCommandSteps(childCmd);
        var baseSteps = BuildCommandSteps(baseCmd);

        var continuationIdx = childSteps.FindIndex(s =>
            string.Equals(s.Command, commandName, StringComparison.OrdinalIgnoreCase));

        if (continuationIdx < 0)
        {
            // No continuation marker: fallback — child steps first, base steps after.
            var fallback = new List<RepoStepConfig>(childSteps);
            fallback.AddRange(baseSteps);
            return CreateMergedCommand(
                childCmd,
                baseCmd,
                fallback,
                preferFirstMetadata: true);
        }

        var steps = new List<RepoStepConfig>(childSteps.Count - 1 + baseSteps.Count);
        for (var i = 0; i < childSteps.Count; i++)
        {
            if (i == continuationIdx)
            {
                steps.AddRange(baseSteps);
            }
            else
            {
                steps.Add(childSteps[i]);
            }
        }

        return CreateMergedCommand(
            childCmd,
            baseCmd,
            steps,
            preferFirstMetadata: true);
    }

    private static RepoCommandConfig MergeCommandBaseWrap(
        string commandName,
        RepoCommandConfig baseCmd,
        RepoCommandConfig childCmd)
    {
        var baseSteps = BuildCommandSteps(baseCmd);
        var childSteps = BuildCommandSteps(childCmd);

        var continuationIdx = baseSteps.FindIndex(s =>
            string.Equals(s.Command, commandName, StringComparison.OrdinalIgnoreCase));

        if (continuationIdx < 0)
        {
            // No continuation marker in base: fallback — base steps first, child steps after.
            var fallback = new List<RepoStepConfig>(baseSteps);
            fallback.AddRange(childSteps);
            return CreateMergedCommand(
                baseCmd,
                childCmd,
                fallback,
                preferFirstMetadata: true);
        }

        var steps = new List<RepoStepConfig>(baseSteps.Count - 1 + childSteps.Count);
        for (var i = 0; i < baseSteps.Count; i++)
        {
            if (i == continuationIdx)
            {
                steps.AddRange(childSteps);
            }
            else
            {
                steps.Add(baseSteps[i]);
            }
        }

        return CreateMergedCommand(
            baseCmd,
            childCmd,
            steps,
            preferFirstMetadata: true);
    }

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

        return PushDownCommandDefaults(steps, commandConfig);
    }

    /// <summary>
    /// Copies command-level execution defaults onto its own run steps so that each default keeps
    /// applying only to the steps it was declared for once commands from different layers are combined.
    /// </summary>
    private static List<RepoStepConfig> PushDownCommandDefaults(List<RepoStepConfig> steps, RepoCommandConfig command)
    {
        for (var i = 0; i < steps.Count; i++)
        {
            steps[i] = CommandUserResolver.ApplyDefaults(steps[i], command);
            if (steps[i].Run is not null && steps[i].Container is null)
            {
                steps[i] = steps[i] with { Container = command.Container };
            }
        }

        return steps;
    }

    /// <summary>
    /// Deep-merges two JSON maps: nested objects merge recursively; scalars and arrays in
    /// <paramref name="child"/> replace those in <paramref name="base"/>.
    /// </summary>
    internal static Dictionary<string, JsonElement>? DeepMergeJsonMaps(
        Dictionary<string, JsonElement>? @base,
        Dictionary<string, JsonElement>? child)
    {
        if (@base is null or { Count: 0 }) return child;
        if (child is null or { Count: 0 }) return @base;

        var result = new Dictionary<string, JsonElement>(@base, StringComparer.Ordinal);
        foreach (var (key, value) in child)
        {
            result[key] = result.TryGetValue(key, out var existing) ? DeepMergeJson(existing, value) : value;
        }

        return result;
    }

    private static JsonElement DeepMergeJson(JsonElement @base, JsonElement child)
    {
        if (@base.ValueKind != JsonValueKind.Object || child.ValueKind != JsonValueKind.Object)
        {
            return child;
        }

        var merged = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var property in @base.EnumerateObject())
        {
            merged[property.Name] = property.Value;
        }

        foreach (var property in child.EnumerateObject())
        {
            merged[property.Name] = merged.TryGetValue(property.Name, out var existing)
                ? DeepMergeJson(existing, property.Value)
                : property.Value;
        }

        return JsonSerializer.SerializeToElement(merged);
    }

    private static RepoCommandConfig CreateMergedCommand(
        RepoCommandConfig primary,
        RepoCommandConfig secondary,
        List<RepoStepConfig> steps,
        bool preferFirstMetadata)
    {
        return new RepoCommandConfig(
            Description: preferFirstMetadata ? primary.Description ?? secondary.Description : secondary.Description ?? primary.Description,
            Options: MergeDictionaries(primary.Options, secondary.Options) ?? [],
            Steps: steps)
        {
            Documentation = preferFirstMetadata
                ? primary.Documentation ?? secondary.Documentation
                : secondary.Documentation ?? primary.Documentation,
            Examples = preferFirstMetadata
                ? primary.Examples ?? secondary.Examples
                : secondary.Examples ?? primary.Examples,
            Echo = preferFirstMetadata ? primary.Echo ?? secondary.Echo : secondary.Echo ?? primary.Echo,
            Hidden = preferFirstMetadata ? primary.Hidden ?? secondary.Hidden : secondary.Hidden ?? primary.Hidden,
            Args = MergeDictionaries(primary.Args, secondary.Args),
            MaxParallel = preferFirstMetadata ? primary.MaxParallel ?? secondary.MaxParallel : secondary.MaxParallel ?? primary.MaxParallel,
            MaxDepth = preferFirstMetadata ? primary.MaxDepth ?? secondary.MaxDepth : secondary.MaxDepth ?? primary.MaxDepth,
            RequiresEnvironment = preferFirstMetadata
                ? primary.RequiresEnvironment ?? secondary.RequiresEnvironment
                : secondary.RequiresEnvironment ?? primary.RequiresEnvironment,
            UsesEnvironment = preferFirstMetadata
                ? primary.UsesEnvironment ?? secondary.UsesEnvironment
                : secondary.UsesEnvironment ?? primary.UsesEnvironment,
            RequiredSecrets = MergeRequiredSecrets(primary.RequiredSecrets, secondary.RequiredSecrets),
        };
    }

    private static string[]? MergeRequiredSecrets(string[]? baseline, string[]? overrideSecrets)
    {
        if (baseline is null or { Length: 0 }) return overrideSecrets;
        if (overrideSecrets is null or { Length: 0 }) return baseline;
        return baseline
            .Concat(overrideSecrets)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static Dictionary<TKey, TValue> MergeDictionaries<TKey, TValue>(
        Dictionary<TKey, TValue>? @base,
        Dictionary<TKey, TValue>? child)
        where TKey : notnull
    {
        if (@base is null or { Count: 0 }) return child ?? [];
        if (child is null or { Count: 0 }) return @base;

        var result = new Dictionary<TKey, TValue>(@base);
        foreach (var kvp in child)
        {
            result[kvp.Key] = kvp.Value;
        }

        return result;
    }

    /// <summary>
    /// Merges two lists according to the specified strategy.
    /// <list type="bullet">
    ///   <item><c>replace</c> — child list discards base; only child entries are kept.</item>
    ///   <item><c>prepend</c> — child entries are inserted before base entries.</item>
    ///   <item>Default (<c>union</c>) — child entries are appended after base entries.</item>
    /// </list>
    /// </summary>
    private static List<T>? MergeLists<T>(List<T>? @base, List<T>? child, string? strategy = null)
    {
        if (@base is null or { Count: 0 }) return child;
        if (child is null or { Count: 0 }) return @base;

        if (string.Equals(strategy, "replace", StringComparison.OrdinalIgnoreCase))
        {
            return child;
        }

        if (string.Equals(strategy, "prepend", StringComparison.OrdinalIgnoreCase))
        {
            var prepended = new List<T>(child);
            prepended.AddRange(@base);
            return prepended;
        }

        // Default: union (append child after base)
        var merged = new List<T>(@base);
        merged.AddRange(child);
        return merged;
    }

    private static void ValidateMetadata(string configPath, string jsonText)
    {
        using var doc = JsonDocument.Parse(jsonText);
        var root = doc.RootElement;

        if (!root.TryGetProperty("$schema", out var schemaProp) || schemaProp.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException("Configuration must define a '$schema' string property.");
        }

        var schema = schemaProp.GetString();
        var allowedSchemaValues = new[]
        {
            SupportedRexoSchemaUri,
            SupportedRexoSchemaPath,
            "./" + SupportedRexoSchemaPath,
            "../" + SupportedRexoSchemaPath,
            SupportedRexoSchemaPathInRexoFolder,
        };

        if (string.IsNullOrWhiteSpace(schema) || !allowedSchemaValues.Contains(schema, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"Unsupported '$schema' value '{schema}'. Expected one of: {string.Join(", ", allowedSchemaValues)}");
        }

        if (!root.TryGetProperty("schemaVersion", out var versionProp) || versionProp.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException("Configuration must define a 'schemaVersion' string property.");
        }

        var version = versionProp.GetString();
        if (!string.Equals(version, SupportedSchemaVersion, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Unsupported schemaVersion '{version}'. Supported version is '{SupportedSchemaVersion}'.");
        }
    }

    private static async Task ValidateSchemaAsync(string configPath, string jsonText, CancellationToken cancellationToken)
    {
        var configDirectory = Path.GetDirectoryName(configPath)
            ?? throw new InvalidOperationException("Could not determine config directory.");

        cancellationToken.ThrowIfCancellationRequested();

        string schemaJson;
        JsonSchema schema;
        var schemaPath = FindLocalSchemaPath(configDirectory, SupportedRexoSchemaPath);
        if (schemaPath is not null)
        {
            schemaJson = await File.ReadAllTextAsync(schemaPath, cancellationToken);
            schema = await ParseSchemaWithCompatibilityAsync(schemaJson, cancellationToken);
        }
        else
        {
            // Fall back to the embedded schema so the tool works when installed globally.
            schemaJson = await ReadEmbeddedRexoSchemaJsonAsync(cancellationToken);
            schema = await ParseSchemaWithCompatibilityAsync(schemaJson, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var errors = ValidateWithCompatibilityFallback(schema, schemaJson, jsonText, cancellationToken);
        if (errors.Count > 0)
        {
            var details = string.Join(
                Environment.NewLine,
                errors.Select(e => $"- {e.Path}: {e.Kind} ({e.Property})"));
            var automaticProviderError = ExplainAutomaticNamedProvider(jsonText);

            throw new InvalidOperationException(
                "Configuration does not match the declared schema. Validation errors:" +
                Environment.NewLine +
                details +
                (automaticProviderError is null ? string.Empty : Environment.NewLine + automaticProviderError));
        }
    }

    private static void ValidatePolicyMetadata(string policyPath, string jsonText)
    {
        using var doc = JsonDocument.Parse(jsonText);
        var root = doc.RootElement;

        if (!root.TryGetProperty("$schema", out var schemaProp) || schemaProp.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException("Policy must define a '$schema' string property.");
        }

        var schema = schemaProp.GetString();
        var allowedSchemaValues = new[]
        {
            SupportedPolicySchemaUri,
            SupportedPolicySchemaPath,
            "./" + SupportedPolicySchemaPath,
            "../" + SupportedPolicySchemaPath,
            SupportedPolicySchemaPathInRexoFolder,
        };

        if (string.IsNullOrWhiteSpace(schema) || !allowedSchemaValues.Contains(schema, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                $"Unsupported policy '$schema' value '{schema}'. Expected one of: {string.Join(", ", allowedSchemaValues)}");
        }

        if (!root.TryGetProperty("schemaVersion", out var versionProp) || versionProp.ValueKind != JsonValueKind.String)
        {
            throw new InvalidOperationException("Policy must define a 'schemaVersion' string property.");
        }

        var version = versionProp.GetString();
        if (!string.Equals(version, SupportedSchemaVersion, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Unsupported policy schemaVersion '{version}'. Supported version is '{SupportedSchemaVersion}'.");
        }
    }

    private static async Task ValidatePolicySchemaAsync(string policyPath, string jsonText, CancellationToken cancellationToken)
    {
        var policyDirectory = Path.GetDirectoryName(policyPath)
            ?? throw new InvalidOperationException("Could not determine policy directory.");

        cancellationToken.ThrowIfCancellationRequested();

        string schemaJson;
        JsonSchema schema;
        var schemaPath = FindLocalSchemaPath(policyDirectory, SupportedPolicySchemaPath);
        if (schemaPath is not null)
        {
            schemaJson = await File.ReadAllTextAsync(schemaPath, cancellationToken);
            schema = await ParseSchemaWithCompatibilityAsync(schemaJson, cancellationToken);
        }
        else
        {
            schemaJson = await ReadEmbeddedPolicySchemaJsonAsync(cancellationToken);
            schema = await ParseSchemaWithCompatibilityAsync(schemaJson, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var errors = ValidateWithCompatibilityFallback(schema, schemaJson, jsonText, cancellationToken);
        if (errors.Count > 0)
        {
            var details = string.Join(
                Environment.NewLine,
                errors.Select(e => $"- {e.Path}: {e.Kind} ({e.Property})"));
            var automaticProviderError = ExplainAutomaticNamedProvider(jsonText);

            throw new InvalidOperationException(
                "Policy does not match the declared schema. Validation errors:" +
                Environment.NewLine +
                details +
                (automaticProviderError is null ? string.Empty : Environment.NewLine + automaticProviderError));
        }
    }

    private static string? ExplainAutomaticNamedProvider(string jsonText)
    {
        using var document = JsonDocument.Parse(jsonText);
        var root = document.RootElement;
        var error = ExplainAutomaticNamedProviderInSecrets(root, "secrets");
        if (error is not null)
        {
            return error;
        }

        if (root.ValueKind == JsonValueKind.Object &&
            root.TryGetProperty("environments", out var environments) &&
            environments.ValueKind == JsonValueKind.Object)
        {
            foreach (var environment in environments.EnumerateObject())
            {
                error = ExplainAutomaticNamedProviderInSecrets(environment.Value, $"environments.{environment.Name}.secrets");
                if (error is not null)
                {
                    return error;
                }
            }
        }

        return null;
    }

    private static string? ExplainAutomaticNamedProviderInSecrets(JsonElement owner, string path)
    {
        if (owner.ValueKind != JsonValueKind.Object ||
            !owner.TryGetProperty("secrets", out var secrets) || secrets.ValueKind != JsonValueKind.Object ||
            !secrets.TryGetProperty("providers", out var providers) || providers.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        foreach (var provider in providers.EnumerateObject())
        {
            if (provider.Value.ValueKind == JsonValueKind.Object &&
                provider.Value.TryGetProperty("type", out var type) &&
                type.ValueKind == JsonValueKind.String &&
                string.Equals(type.GetString(), "auto", StringComparison.OrdinalIgnoreCase))
            {
                return $"- {path}.providers.{provider.Name}.type: use a concrete type; configure provider: auto on an item, collection, or route instead.";
            }
        }

        return null;
    }

    private static string? FindLocalSchemaPath(string baseDirectory, string schemaFileName)
    {
        string[] candidates =
        [
            Path.Join(baseDirectory, schemaFileName),
            Path.Join(baseDirectory, "..", schemaFileName),
            Path.Join(baseDirectory, ".rexo", schemaFileName),
        ];

        return candidates.FirstOrDefault(File.Exists);
    }

    private static ICollection<NJsonSchema.Validation.ValidationError> ValidateWithCompatibilityFallback(
        JsonSchema schema,
        string schemaJson,
        string jsonText,
        CancellationToken cancellationToken)
    {
        try
        {
            return schema.Validate(jsonText);
        }
        catch (Exception ex) when (NeedsDefsCompatibilityFallback(ex.Message))
        {
            var normalizedSchemaJson = NormalizeSchemaForLegacyDefinitions(schemaJson);
            var normalizedSchema = JsonSchema.FromJsonAsync(normalizedSchemaJson, CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            cancellationToken.ThrowIfCancellationRequested();
            return normalizedSchema.Validate(jsonText);
        }
    }

    private static async Task<JsonSchema> ParseSchemaWithCompatibilityAsync(
        string schemaJson,
        CancellationToken cancellationToken)
    {
        try
        {
            return await JsonSchema.FromJsonAsync(schemaJson, CancellationToken.None);
        }
        catch (Exception ex) when (NeedsDefsCompatibilityFallback(ex.Message))
        {
            var normalizedSchemaJson = NormalizeSchemaForLegacyDefinitions(schemaJson);
            return await JsonSchema.FromJsonAsync(normalizedSchemaJson, CancellationToken.None);
        }
    }

    private static bool NeedsDefsCompatibilityFallback(string? message) =>
        !string.IsNullOrWhiteSpace(message) &&
        message.Contains("#/$defs/", StringComparison.Ordinal);

    private static string NormalizeSchemaForLegacyDefinitions(string schemaJson)
    {
        // NJsonSchema may require draft-07 style definitions in some execution paths.
        return schemaJson
            .Replace("\"$defs\"", "\"definitions\"", StringComparison.Ordinal)
            .Replace("#/$defs/", "#/definitions/", StringComparison.Ordinal)
            .Replace(
                "https://json-schema.org/draft/2020-12/schema",
                "http://json-schema.org/draft-07/schema#",
                StringComparison.Ordinal);
    }

    private static async Task<string> ReadAsJsonAsync(string path, CancellationToken cancellationToken)
    {
        var text = await File.ReadAllTextAsync(path, cancellationToken);
        if (!YamlJsonConverter.IsYamlPath(path))
        {
            return text;
        }

        var json = YamlJsonConverter.ToJson(text, path);
        return NormalizeYamlSchemaVersion(json);
    }

    // `schemaVersion: 1.0` is a float in YAML; accept it as the string "1.0" for parity with JSON.
    private static string NormalizeYamlSchemaVersion(string json)
    {
        if (System.Text.Json.Nodes.JsonNode.Parse(json) is not System.Text.Json.Nodes.JsonObject root ||
            !root.TryGetPropertyValue("schemaVersion", out var version) ||
            version is null ||
            version.GetValueKind() != JsonValueKind.Number)
        {
            return json;
        }

        root["schemaVersion"] = version.ToJsonString();
        return root.ToJsonString();
    }

    private static void ValidateCapabilities(RepoCapabilityConfig? capabilities, string sourceKind, string sourcePath)
    {
        if (capabilities is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(capabilities.ContractVersion) &&
            !string.Equals(capabilities.ContractVersion, RuntimeCapabilityCatalog.ContractVersion, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"[{ErrorCodes.CapabilityContractMismatch}] {sourceKind} '{sourcePath}' declares capabilities.contractVersion '{capabilities.ContractVersion}', " +
                $"but runtime supports '{RuntimeCapabilityCatalog.ContractVersion}'.");
        }

        if (capabilities.Required is null || capabilities.Required.Length == 0)
        {
            return;
        }

        var unsupported = capabilities.Required
            .Where(capability => !RuntimeCapabilityCatalog.IsSupported(capability))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(capability => capability, StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (unsupported.Count == 0)
        {
            return;
        }

        var supportedList = string.Join(", ", RuntimeCapabilityCatalog.SupportedCapabilities.OrderBy(c => c, StringComparer.OrdinalIgnoreCase));
        throw new InvalidOperationException(
            $"[{ErrorCodes.CapabilityRequirementNotSupported}] {sourceKind} '{sourcePath}' requires unsupported capabilities: {string.Join(", ", unsupported)}. " +
            $"Supported capabilities: {supportedList}");
    }

    private static bool IsSchemaValidationDisabled()
    {
        var value = Environment.GetEnvironmentVariable(DisableSchemaValidationEnvVar);
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.Trim() switch
        {
            "1" => true,
            "true" => true,
            "TRUE" => true,
            "yes" => true,
            "YES" => true,
            "on" => true,
            "ON" => true,
            _ => bool.TryParse(value, out var parsed) && parsed,
        };
    }
}
