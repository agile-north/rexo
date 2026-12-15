namespace Rexo.Execution;

using System.Text.Json;
using Rexo.Configuration.Models;
using Rexo.Ci;
using Rexo.Core.Abstractions;
using Rexo.Core.Models;
using Rexo.Execution.Secrets;

internal sealed class ConfigSecretResolver : ISecretResolver
{
    private readonly RepoConfig _config;
    private readonly IReadOnlyDictionary<string, string> _fileEnvironment;
    private readonly SecretProviderRegistry _providers;
    private readonly Dictionary<string, SecretResolution> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _resolvedValues = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SecretResolutionMetadata> _metadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _mappedEnvironment = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _collectionValues = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _allResolvedValues = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, SecretCollectionResolution> _collectionCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly CiInfo _ciInfo;

    private readonly record struct SecretRouteSelection(RepoSecretProviderRouteConfig Route, bool IsImplicitEnvironmentFallback);

    public ConfigSecretResolver(
        RepoConfig config,
        IReadOnlyDictionary<string, string> fileEnvironment,
        SecretProviderRegistry providers,
        CiInfo? ciInfo = null)
    {
        _config = config;
        _fileEnvironment = fileEnvironment;
        _providers = providers;
        _ciInfo = ciInfo ?? CiDetector.Detect();
    }

    public IReadOnlyDictionary<string, string> ResolvedValues => _resolvedValues;

    public IReadOnlyDictionary<string, SecretResolutionMetadata> Metadata => _metadata;

    public IReadOnlyDictionary<string, string> MappedEnvironment => _mappedEnvironment;

    public async Task<SecretPreflightResult> PreflightRequiredAsync(CancellationToken cancellationToken)
        => await PreflightRequiredAsync(
            Array.Empty<string>(),
            new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            cancellationToken);

    public async Task<SecretPreflightResult> PreflightRequiredAsync(
        IReadOnlyCollection<string> requiredNames,
        IReadOnlySet<string> deferredEnvironmentNames,
        CancellationToken cancellationToken)
        => await PreflightRequiredAsync(
            requiredNames,
            deferredEnvironmentNames,
            Array.Empty<string>(),
            cancellationToken);

    public async Task<SecretPreflightResult> PreflightRequiredAsync(
        IReadOnlyCollection<string> requiredNames,
        IReadOnlySet<string> deferredEnvironmentNames,
        IReadOnlyCollection<string> optionalNames,
        CancellationToken cancellationToken)
        => await PreflightRequiredAsync(
            requiredNames,
            deferredEnvironmentNames,
            optionalNames,
            activateEnvironmentCollections: true,
            cancellationToken);

    public async Task<SecretPreflightResult> PreflightRequiredAsync(
        IReadOnlyCollection<string> requiredNames,
        IReadOnlySet<string> deferredEnvironmentNames,
        IReadOnlyCollection<string> optionalNames,
        bool activateEnvironmentCollections,
        CancellationToken cancellationToken)
    {
        var errors = new List<RexoError>();
        var items = _config.Secrets?.Items;
        var requiredNameSet = new HashSet<string>(requiredNames, StringComparer.OrdinalIgnoreCase);
        await ResolveCollectionsAsync(requiredNameSet, activateEnvironmentCollections, errors, cancellationToken);
        var optionalNameSet = new HashSet<string>(optionalNames, StringComparer.OrdinalIgnoreCase);
        foreach (var requiredName in requiredNameSet)
        {
            if ((items is null || !items.ContainsKey(requiredName)) && !_collectionValues.ContainsKey(requiredName))
            {
                errors.Add(new RexoError(
                    ErrorCodes.SecretResolutionFailed,
                    $"Required secret '{requiredName}' is not defined by an individual secret or collection.")
                {
                    Source = $"secrets.collections/{requiredName}",
                    SuggestedFix = "Declare this logical secret under secrets.items, configure an applicable collection, or remove it from requiredSecrets.",
                });
            }
        }

        if (items is null || items.Count == 0)
        {
            return new SecretPreflightResult(
                errors.Count == 0,
                errors,
                _resolvedValues,
                _metadata,
                _mappedEnvironment,
                _allResolvedValues);
        }

        foreach (var (name, definition) in items)
        {
            var isRequired = IsRequired(definition) || requiredNameSet.Contains(name);
            var isEagerOptional = optionalNameSet.Contains(name) && !isRequired;
            if ((!isRequired && !isEagerOptional) ||
                (deferredEnvironmentNames.Contains(name) && !requiredNameSet.Contains(name) && !isEagerOptional))
            {
                continue;
            }

            var resolution = await ResolveInternalAsync(name, definition, cancellationToken);
            if (!resolution.Success && isRequired)
            {
                errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed, resolution.Error ?? $"Secret '{name}' could not be resolved.")
                {
                    Source = $"secrets.items.{name}",
                    SuggestedFix = "Check provider/auth configuration and ensure required secret references are available.",
                });
            }
        }

        // Warm optional template-visible secrets so {{secrets.*}} is available without forcing strict failures.
        foreach (var (name, definition) in items)
        {
            if (IsRequired(definition) ||
                definition.ExposeInTemplates == false ||
                optionalNameSet.Contains(name) ||
                deferredEnvironmentNames.Contains(name) && !requiredNameSet.Contains(name))
            {
                continue;
            }

            _ = await ResolveInternalAsync(name, definition, cancellationToken);
        }

        return new SecretPreflightResult(
            errors.Count == 0,
            errors,
            _resolvedValues,
            _metadata,
            _mappedEnvironment,
            _allResolvedValues);
    }

    public async Task<string?> GetSecretValueAsync(string name, CancellationToken cancellationToken)
    {
        if (_collectionValues.TryGetValue(name, out var collectionValue))
        {
            return collectionValue;
        }

        if (_resolvedValues.TryGetValue(name, out var value))
        {
            return value;
        }

        var item = GetSecretItem(name);
        if (item is null)
        {
            return null;
        }

        var resolution = await ResolveInternalAsync(name, item, cancellationToken);
        return resolution.Success ? resolution.Value : null;
    }

    private RepoSecretConfig? GetSecretItem(string name)
    {
        if (_config.Secrets?.Items is not { Count: > 0 } items)
        {
            return null;
        }

        return items.TryGetValue(name, out var value) ? value : null;
    }

    private async Task<SecretResolution> ResolveInternalAsync(
        string name,
        RepoSecretConfig item,
        CancellationToken cancellationToken)
    {
        var cachePolicy = ResolveCachePolicy(item);
        if (cachePolicy.Enabled && _cache.TryGetValue(name, out var cached))
        {
            if (!IsCacheExpired(cached, cachePolicy))
            {
                return cached;
            }
        }

        var result = await ResolveFromCandidateChainAsync(name, item, cachePolicy, cancellationToken);

        if (result.Success)
        {
            var mappedEnvironmentNames = GetMappedEnvironmentNames(item);
            var exposeInTemplates = item.ExposeInTemplates ?? true;
            if (result.Value is not null)
            {
                _allResolvedValues[name] = result.Value;
            }
            if (exposeInTemplates && result.Value is not null)
            {
                _resolvedValues[name] = result.Value;
            }

            if (result.Value is not null)
            {
                foreach (var mappedEnvironmentName in mappedEnvironmentNames)
                {
                    _mappedEnvironment[mappedEnvironmentName] = result.Value;
                }
            }

            _metadata[name] = new SecretResolutionMetadata(
                result.Provider,
                result.Source,
                IsRequired(item),
                result.Cached,
                mappedEnvironmentNames);
        }

        if (cachePolicy.Enabled)
        {
            _cache[name] = result;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    private static IReadOnlyList<string> GetMappedEnvironmentNames(RepoSecretConfig item)
    {
        if (string.IsNullOrWhiteSpace(item.MapToEnv) && item.MapToEnvs is not { Count: > 0 })
        {
            return Array.Empty<string>();
        }

        var mappedNames = string.IsNullOrWhiteSpace(item.MapToEnv)
            ? item.MapToEnvs ?? Array.Empty<string>()
            : item.MapToEnvs is { Count: > 0 } mapToEnvs
                ? Enumerable.Repeat(item.MapToEnv!, 1).Concat(mapToEnvs)
                : Enumerable.Repeat(item.MapToEnv!, 1);

        return mappedNames
            .Where(mappedName => !string.IsNullOrWhiteSpace(mappedName))
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private async Task ResolveCollectionsAsync(
        IReadOnlySet<string> requiredNameSet,
        bool activateEnvironmentCollections,
        ICollection<RexoError> errors,
        CancellationToken cancellationToken)
    {
        if (_config.Secrets?.Collections is not { Count: > 0 } collections)
        {
            return;
        }

        var environmentNames = _config.EnvironmentSpecificSecretCollectionNames
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var itemNames = _config.Secrets.Items?.Keys
            ?? Enumerable.Empty<string>();
        var explicitItems = new HashSet<string>(itemNames, StringComparer.OrdinalIgnoreCase);
        var order = collections
            .Where(pair => !environmentNames.Contains(pair.Key) || activateEnvironmentCollections)
            .OrderBy(pair => environmentNames.Contains(pair.Key) ? 0 : 1)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var (collectionName, collection) in order)
        {
            var isRequired = collection.Required ?? true;
            var hasRelevantConsumer = (collection.MapToEnv == true)
                || (collection.ExposeInTemplates == true)
                || collection.Include is { Count: > 0 }
                && collection.Include.Any(requiredNameSet.Contains);

            if (!isRequired && !hasRelevantConsumer)
            {
                continue;
            }

            var result = await ResolveCollectionCandidateAsync(collectionName, collection, cancellationToken);
            if (!result.Success)
            {
                if (isRequired)
                {
                    errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                        $"Required secret collection '{collectionName}' could not be resolved: {result.Error ?? "provider resolution failed."}")
                    {
                        Source = $"secrets.collections.{collectionName}",
                        SuggestedFix = "Check the provider, authentication, selector and collection fallback configuration.",
                    });
                }
                continue;
            }

            var prefix = result.Prefix ?? collection.Prefix;
            var stripPrefix = result.StripPrefix || collection.StripPrefix == true;
            var includes = result.Include ?? collection.Include;
            var excludes = result.Exclude ?? collection.Exclude;
            var transformed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (sourceName, sourceValue) in result.Members!)
            {
                if (!PassesCollectionFilters(sourceName, prefix, includes, excludes))
                {
                    continue;
                }

                var logicalName = stripPrefix && !string.IsNullOrEmpty(prefix)
                    ? sourceName[prefix.Length..]
                    : sourceName;
                if (string.IsNullOrWhiteSpace(logicalName) ||
                    !TryNormalizeCollectionName(logicalName, collection.MapToEnv == true, out var safeName))
                {
                    errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                        $"Secret collection '{collectionName}' returned an invalid logical secret name.")
                    {
                        Source = $"secrets.collections.{collectionName}",
                        SuggestedFix = "Use a valid environment-compatible name or adjust prefix, stripPrefix and include settings.",
                    });
                    continue;
                }

                if (explicitItems.Contains(safeName))
                {
                    continue;
                }

                if (sourceValue is null ||
                    string.IsNullOrWhiteSpace(sourceValue))
                {
                    if (isRequired || includes?.Contains(sourceName, StringComparer.OrdinalIgnoreCase) == true)
                    {
                        errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                            $"Secret collection '{collectionName}' returned a missing value for '{sourceName}'.")
                        {
                            Source = $"secrets.collections.{collectionName}.{sourceName}",
                            SuggestedFix = "Provide a non-empty member value or mark the collection optional.",
                        });
                    }
                    continue;
                }

                var resolvedValue = sourceValue;
                if (LooksLikeOnePasswordSelector(sourceValue))
                {
                    var implicitRef = ResolveImplicitOnePasswordProviderRef();
                    var item = new RepoSecretConfig
                    {
                        Provider = "1password",
                        ProviderRef = implicitRef,
                        Selector = sourceValue,
                        Required = true,
                    };
                    var providerResolution = await ResolveFromProviderAsync(
                        safeName,
                        item,
                        "1password",
                        SecretCachePolicy.Disabled,
                        cancellationToken,
                        providerRefOverride: implicitRef,
                        selectorOverride: sourceValue);
                    if (!providerResolution.Success)
                    {
                        errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                            $"Secret collection '{collectionName}' could not resolve an implicit 1Password reference for '{sourceName}'.")
                        {
                            Source = $"secrets.collections.{collectionName}.{sourceName}",
                            SuggestedFix = "Check 1Password authentication and the member secret reference.",
                        });
                        continue;
                    }
                    resolvedValue = providerResolution.Value!;
                }

                if (!transformed.TryAdd(safeName, resolvedValue))
                {
                    errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                        $"Secret collection '{collectionName}' returned duplicate logical secret name '{safeName}'.")
                    {
                        Source = $"secrets.collections.{collectionName}",
                        SuggestedFix = "Remove duplicate names or adjust prefix and inclusion settings.",
                    });
                }
            }

            if (includes is { Count: > 0 })
            {
                foreach (var includedSourceName in includes)
                {
                    var isExcluded = excludes?.Contains(includedSourceName, StringComparer.OrdinalIgnoreCase) == true;
                    if (isExcluded)
                    {
                        continue;
                    }

                    var includedLogicalName = stripPrefix && !string.IsNullOrWhiteSpace(prefix)
                        ? includedSourceName[prefix.Length..]
                        : includedSourceName;
                    if (!result.Members!.ContainsKey(includedSourceName) &&
                        !explicitItems.Contains(includedLogicalName))
                    {
                        errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                            $"Required member '{includedSourceName}' is missing from secret collection '{collectionName}'.")
                        {
                            Source = $"secrets.collections.{collectionName}",
                            SuggestedFix = "Add the member to the provider source or remove it from include.",
                        });
                    }
                }
            }

            if (transformed.Count == 0 && isRequired)
            {
                var allMembersExplicitlyOverridden = result.Members.Keys
                    .Select(sourceName => stripPrefix && !string.IsNullOrWhiteSpace(prefix)
                        ? sourceName[prefix.Length..]
                        : sourceName)
                    .Any(explicitItems.Contains);
                if (!allMembersExplicitlyOverridden)
                {
                    errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                        $"Required secret collection '{collectionName}' resolved no usable members.")
                    {
                        Source = $"secrets.collections.{collectionName}",
                        SuggestedFix = "Adjust collection filters or provider selector.",
                    });
                }
            }

            foreach (var (logicalName, value) in transformed)
            {
                if (_collectionValues.TryGetValue(logicalName, out var existing))
                {
                    errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                        $"Secret collection member '{logicalName}' is provided by more than one collection.")
                    {
                        Source = $"secrets.collections.{collectionName}",
                        SuggestedFix = "Rename or exclude one conflicting member.",
                    });
                    continue;
                }

                _collectionValues[logicalName] = value;
                _allResolvedValues[logicalName] = value;
                if (collection.ExposeInTemplates == true)
                {
                    _resolvedValues[logicalName] = value;
                }
                if (collection.MapToEnv == true)
                {
                    if (_mappedEnvironment.TryGetValue(logicalName, out _))
                    {
                        errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                            $"Runtime environment mapping '{logicalName}' conflicts between collection sources.")
                        {
                            Source = $"secrets.collections.{collectionName}",
                            SuggestedFix = "Remove the conflicting collection member or explicit runtime mapping.",
                        });
                        continue;
                    }
                    _mappedEnvironment[logicalName] = value;
                }
                _metadata[logicalName] = new SecretResolutionMetadata(
                    result.Provider,
                    result.Source,
                    isRequired,
                    false,
                    collection.MapToEnv == true ? [logicalName] : []);
            }

        }
    }

    private async Task<SecretCollectionResolution> ResolveCollectionCandidateAsync(
        string collectionName,
        RepoSecretCollectionConfig collection,
        CancellationToken cancellationToken)
    {
        var candidates = new List<RepoSecretProviderRouteConfig>();
        if (!string.IsNullOrWhiteSpace(collection.Provider) || !string.IsNullOrWhiteSpace(collection.ProviderRef))
        {
            candidates.Add(new RepoSecretProviderRouteConfig
            {
                Provider = collection.Provider,
                ProviderRef = collection.ProviderRef,
                Selector = collection.Selector,
                Prefix = collection.Prefix,
                StripPrefix = collection.StripPrefix,
                Include = collection.Include,
                Exclude = collection.Exclude,
                Settings = collection.Settings,
            });
        }
        else if (collection.ProviderChain is { Count: > 0 })
        {
            candidates.AddRange(collection.ProviderChain);
        }
        else
        {
            var defaults = _config.Secrets?.Defaults;
            if (defaults?.ProviderChain is { Count: > 0 } defaultChain)
            {
                candidates.AddRange(defaultChain);
            }
            else
            {
                candidates.Add(new RepoSecretProviderRouteConfig
                {
                    Provider = !string.IsNullOrWhiteSpace(defaults?.Provider) ? defaults.Provider : "env",
                    Selector = collection.Selector,
                });
            }
        }

        SecretCollectionResolution? firstFailure = null;
        foreach (var route in candidates)
        {
            if (!IsCandidateApplicable(route.Runtime))
            {
                continue;
            }

            var providerType = ResolveCollectionCandidateProviderType(route);
            if (string.IsNullOrWhiteSpace(providerType))
            {
                firstFailure ??= new(false, route.ProviderRef ?? "unknown", "none",
                    error: $"Secret provider reference '{route.ProviderRef}' could not be resolved.");
                if (collection.StopOnFirstError == true || _config.Secrets?.Defaults?.StopOnFirstError == true)
                {
                    break;
                }
                continue;
            }

            if (IsEnvironmentBackedCollectionProvider(providerType))
            {
                var effectivePrefix = route.Prefix ?? collection.Prefix;
                var effectiveInclude = route.Include ?? collection.Include;
                if (string.IsNullOrWhiteSpace(effectivePrefix) &&
                    effectiveInclude is not { Count: > 0 })
                {
                    return new(false, providerType, "none",
                        error: $"Environment-backed collection '{collectionName}' requires a prefix or include list.");
                }
            }

            if (!_providers.TryResolve(providerType, out var provider) ||
                provider is not ISecretCollectionProvider collectionProvider)
            {
                firstFailure ??= new(false, providerType, "none",
                    error: $"Secret provider '{providerType}' does not support collections.");
                if (collection.StopOnFirstError == true || _config.Secrets?.Defaults?.StopOnFirstError == true)
                {
                    break;
                }
                continue;
            }

            RepoSecretProviderConfig? providerConfig = null;
            if (!string.IsNullOrWhiteSpace(route.ProviderRef) &&
                _config.Secrets?.Providers is { Count: > 0 } providerDefinitions &&
                providerDefinitions.TryGetValue(route.ProviderRef, out var namedProvider))
            {
                providerConfig = namedProvider;
            }

            var settings = MergeProviderSettings(providerConfig?.Settings, route.Settings)
                ?? MergeProviderSettings(null, collection.Settings);
            var request = new SecretCollectionRequest(
                collectionName,
                providerType,
                route.ProviderRef,
                route.Selector ?? collection.Selector,
                Auth: providerConfig?.Auth,
                Settings: settings,
                FileEnvironment: _fileEnvironment,
                Prefix: route.Prefix ?? collection.Prefix,
                Include: route.Include ?? collection.Include,
                Exclude: route.Exclude ?? collection.Exclude);

            var candidate = await collectionProvider.ResolveCollectionAsync(request, cancellationToken);
            if (candidate.Success)
            {
                return new SecretCollectionResolution(
                    true,
                    candidate.Provider,
                    candidate.Source,
                    candidate.Members,
                    candidate.Error,
                    route.Prefix ?? collection.Prefix,
                    route.StripPrefix ?? collection.StripPrefix ?? false,
                    route.Include ?? collection.Include,
                    route.Exclude ?? collection.Exclude);
            }

            firstFailure ??= candidate;
            if (collection.StopOnFirstError == true || _config.Secrets?.Defaults?.StopOnFirstError == true)
            {
                break;
            }
        }

        return firstFailure ?? new(false, "unknown", "none",
            error: $"Secret collection '{collectionName}' could not be resolved from an applicable provider.");
    }

    private static bool IsEnvironmentBackedCollectionProvider(string providerType) =>
        providerType.Equals("env", StringComparison.OrdinalIgnoreCase)
        || providerType.Equals("github-actions", StringComparison.OrdinalIgnoreCase)
        || providerType.Equals("azure-devops", StringComparison.OrdinalIgnoreCase)
        || providerType.Equals("gitlab-ci", StringComparison.OrdinalIgnoreCase)
        || providerType.Equals("gitlab", StringComparison.OrdinalIgnoreCase);

    private string? ResolveCollectionCandidateProviderType(RepoSecretProviderRouteConfig route)
    {
        if (!string.IsNullOrWhiteSpace(route.Provider))
        {
            return route.Provider;
        }

        if (!string.IsNullOrWhiteSpace(route.ProviderRef) &&
            _config.Secrets?.Providers is { Count: > 0 } providers &&
            providers.TryGetValue(route.ProviderRef, out var provider))
        {
            return provider.Type;
        }

        return null;
    }

    private static bool PassesCollectionFilters(
        string sourceName,
        string? prefix,
        IReadOnlyList<string>? include,
        IReadOnlyList<string>? exclude)
    {
        if (!string.IsNullOrEmpty(prefix) &&
            !sourceName.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }
        if (exclude?.Contains(sourceName, StringComparer.OrdinalIgnoreCase) == true)
        {
            return false;
        }
        return include is not { Count: > 0 } ||
            include.Contains(sourceName, StringComparer.OrdinalIgnoreCase);
    }

    private static bool TryNormalizeCollectionName(
        string name,
        bool requiresEnvironmentName,
        out string logicalName)
    {
        logicalName = name;
        if (string.IsNullOrWhiteSpace(name) ||
            name.StartsWith("REXO_", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("REXO", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!requiresEnvironmentName)
        {
            return true;
        }

        if (char.IsDigit(name[0]))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(char.IsLetter(c) || c == '_' || char.IsDigit(c)))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<SecretResolution> ResolveFromCandidateChainAsync(
        string name,
        RepoSecretConfig item,
        SecretCachePolicy cachePolicy,
        CancellationToken cancellationToken)
    {
        var candidates = BuildCandidates(item).ToList();
        if (candidates.Count == 0)
        {
            return new SecretResolution(
                name,
                false,
                null,
                ResolveProviderType(item),
                "none",
                GetFallbackErrorMessage(name, item),
                false);
        }

        SecretResolution? firstFailure = null;
        SecretResolution? lastFailure = null;
        foreach (var candidate in candidates)
        {
            if (!IsCandidateApplicable(candidate.Route.Runtime))
            {
                continue;
            }

            var providerType = ResolveCandidateProviderType(candidate.Route);
            if (string.IsNullOrWhiteSpace(providerType))
            {
                var missingProvider = new SecretResolution(
                    name,
                    false,
                    null,
                    candidate.Route.ProviderRef ?? candidate.Route.Provider ?? "unknown",
                    "none",
                    $"Secret provider reference '{candidate.Route.ProviderRef ?? candidate.Route.Provider ?? "unknown"}' could not be resolved.",
                    false);

                if (ShouldStopOnFirstError(item))
                {
                    return missingProvider;
                }

                firstFailure ??= missingProvider;
                lastFailure = missingProvider;

                continue;
            }

            var selector = ResolveCandidateSelector(candidate.Route, item);
            var envName = ResolveCandidateEnv(candidate.Route, item);

            var result = providerType.Equals("env", StringComparison.OrdinalIgnoreCase)
                ? await ResolveFromEnvironmentAsync(name, item, providerType, cachePolicy, envName, selector, cancellationToken)
                : await ResolveFromProviderAsync(name, item, providerType, cachePolicy, cancellationToken, candidate.Route.ProviderRef, selector);

            if (result.Success)
            {
                return result;
            }

            firstFailure ??= result;
            lastFailure = result;

            if (ShouldStopOnFirstError(item))
            {
                return result;
            }

            if (candidate.IsImplicitEnvironmentFallback && firstFailure is not null)
            {
                return firstFailure;
            }
        }

        if (lastFailure is not null)
        {
            return lastFailure;
        }

        return new SecretResolution(
            name,
            false,
            null,
            ResolveProviderType(item),
            "none",
            GetFallbackErrorMessage(name, item),
            false);
    }

    private async Task<SecretResolution> ResolveFromProviderAsync(
        string name,
        RepoSecretConfig item,
        string providerType,
        SecretCachePolicy cachePolicy,
        CancellationToken cancellationToken,
        string? providerRefOverride = null,
        string? selectorOverride = null)
    {
        var provider = ResolveProvider(providerType, providerRefOverride);
        if (provider is null)
        {
            return ResolveUnsupportedProvider(name, item, providerType);
        }

        var providerConfig = ResolveProvider(item, providerRefOverride);
        var request = new SecretRequest(
            Name: name,
            Provider: providerType,
            Selector: selectorOverride ?? item.Selector ?? item.Env ?? name,
            Required: IsRequired(item),
            CachePolicy: cachePolicy,
            Auth: providerConfig?.Auth,
            Settings: MergeProviderSettings(providerConfig?.Settings, item.Settings));

        var resolution = await provider.ResolveAsync(request, cancellationToken);
        if (!resolution.Success)
        {
            return resolution;
        }

        return resolution with { Cached = cachePolicy.Enabled };
    }

    private ISecretProvider? ResolveProvider(string providerType, string? providerRefOverride)
    {
        if (!string.IsNullOrWhiteSpace(providerRefOverride) &&
            _config.Secrets?.Providers is { Count: > 0 } providers &&
            providers.TryGetValue(providerRefOverride, out var providerConfig) &&
            !string.IsNullOrWhiteSpace(providerConfig.Type) &&
            _providers.TryResolve(providerConfig.Type, out var providerByRef) &&
            providerByRef is not null)
        {
            return providerByRef;
        }

        return _providers.TryResolve(providerType, out var provider) ? provider : null;
    }

    private SecretCachePolicy ResolveCachePolicy(RepoSecretConfig item)
    {
        var defaults = _config.Secrets?.Defaults?.Cache;
        var providerDefaults = ResolveProvider(item)?.Cache;
        var itemCache = item.Cache;

        var enabled = itemCache?.Enabled
            ?? providerDefaults?.Enabled
            ?? defaults?.Enabled
            ?? false;

        var ttlSeconds = itemCache?.TtlSeconds
            ?? providerDefaults?.TtlSeconds
            ?? defaults?.TtlSeconds;

        TimeSpan? ttl = ttlSeconds is > 0
            ? TimeSpan.FromSeconds(ttlSeconds.Value)
            : null;

        return new SecretCachePolicy(enabled, ttl);
    }

    private static bool IsCacheExpired(SecretResolution resolution, SecretCachePolicy cachePolicy)
    {
        if (!cachePolicy.Enabled || cachePolicy.Ttl is null)
        {
            return false;
        }

        // Cache entries are command-scope only. Expiry checks are currently no-op until timestamps are tracked.
        return false;
    }

    private string ResolveProviderType(RepoSecretConfig item)
    {
        if (!string.IsNullOrWhiteSpace(item.Provider))
        {
            return item.Provider;
        }

        var provider = ResolveProvider(item);
        if (!string.IsNullOrWhiteSpace(provider?.Type))
        {
            return provider.Type!;
        }

        if (!string.IsNullOrWhiteSpace(_config.Secrets?.Defaults?.Provider))
        {
            return _config.Secrets.Defaults.Provider!;
        }

        return "env";
    }

    private RepoSecretProviderConfig? ResolveProvider(RepoSecretConfig item, string? providerRefOverride = null)
    {
        var providerRef = providerRefOverride ?? item.ProviderRef;
        if (string.IsNullOrWhiteSpace(providerRef) || _config.Secrets?.Providers is not { Count: > 0 } providers)
        {
            return null;
        }

        return providers.TryGetValue(providerRef, out var provider) ? provider : null;
    }

    private IEnumerable<SecretRouteSelection> BuildCandidates(RepoSecretConfig item)
    {
        if (!string.IsNullOrWhiteSpace(item.Provider) || !string.IsNullOrWhiteSpace(item.ProviderRef))
        {
            yield return new SecretRouteSelection(
                new RepoSecretProviderRouteConfig
                {
                    Provider = item.Provider,
                    ProviderRef = item.ProviderRef,
                }, false);

            if (ShouldFallbackToEnvironment(item))
            {
                yield return new SecretRouteSelection(new RepoSecretProviderRouteConfig { Provider = "env" }, true);
            }

            yield break;
        }

        if (item.ProviderChain is { Count: > 0 })
        {
            foreach (var route in item.ProviderChain)
            {
                yield return new SecretRouteSelection(route, false);
            }

            if (ShouldFallbackToEnvironment(item))
            {
                yield return new SecretRouteSelection(new RepoSecretProviderRouteConfig { Provider = "env" }, true);
            }

            yield break;
        }

        var defaults = _config.Secrets?.Defaults;
        if (defaults?.ProviderChain is { Count: > 0 })
        {
            foreach (var route in defaults.ProviderChain)
            {
                yield return new SecretRouteSelection(route, false);
            }

            if (ShouldFallbackToEnvironment(item))
            {
                yield return new SecretRouteSelection(new RepoSecretProviderRouteConfig { Provider = "env" }, true);
            }

            yield break;
        }

        if (!string.IsNullOrWhiteSpace(defaults?.Provider))
        {
            yield return new SecretRouteSelection(new RepoSecretProviderRouteConfig { Provider = defaults.Provider }, false);
            if (ShouldFallbackToEnvironment(item))
            {
                yield return new SecretRouteSelection(new RepoSecretProviderRouteConfig { Provider = "env" }, true);
            }

            yield break;
        }

        if (ShouldFallbackToEnvironment(item))
        {
            yield return new SecretRouteSelection(new RepoSecretProviderRouteConfig { Provider = "env" }, true);
        }
    }

    private string? ResolveCandidateProviderType(RepoSecretProviderRouteConfig candidate)
    {
        if (!string.IsNullOrWhiteSpace(candidate.Provider))
        {
            return candidate.Provider;
        }

        if (string.IsNullOrWhiteSpace(candidate.ProviderRef) || _config.Secrets?.Providers is not { Count: > 0 } providers)
        {
            return null;
        }

        return providers.TryGetValue(candidate.ProviderRef, out var provider) ? provider.Type : null;
    }

    private static string? ResolveCandidateSelector(RepoSecretProviderRouteConfig candidate, RepoSecretConfig item)
    {
        return candidate.Selector ?? candidate.Env ?? item.Selector ?? item.Env ?? item.Provider ?? item.ProviderRef;
    }

    private static string? ResolveCandidateEnv(RepoSecretProviderRouteConfig candidate, RepoSecretConfig item)
    {
        return candidate.Env ?? item.Env ?? candidate.Selector ?? item.Selector;
    }

    private bool IsCandidateApplicable(string? runtime)
    {
        if (string.IsNullOrWhiteSpace(runtime) || string.Equals(runtime, "any", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(runtime, "ci", StringComparison.OrdinalIgnoreCase))
        {
            return _ciInfo.IsCi;
        }

        if (string.Equals(runtime, "local", StringComparison.OrdinalIgnoreCase))
        {
            return !_ciInfo.IsCi;
        }

        return string.Equals(runtime, _ciInfo.Provider, StringComparison.OrdinalIgnoreCase);
    }

    private bool ShouldStopOnFirstError(RepoSecretConfig item) => item.StopOnFirstError
        ?? _config.Secrets?.Defaults?.StopOnFirstError
        ?? false;

    private bool ShouldFallbackToEnvironment(RepoSecretConfig item) => item.FallbackToEnvironment
        ?? _config.Secrets?.Defaults?.FallbackToEnvironment
        ?? true;

    private string GetFallbackErrorMessage(string name, RepoSecretConfig item)
    {
        return ShouldStopOnFirstError(item)
            ? $"Secret '{name}' could not be resolved because the selected provider failed."
            : $"Secret '{name}' could not be resolved from any configured provider.";
    }

    private async Task<SecretResolution> ResolveFromEnvironmentAsync(
        string name,
        RepoSecretConfig item,
        string providerType,
        SecretCachePolicy cachePolicy,
        string? envOverride = null,
        string? selectorOverride = null,
        CancellationToken cancellationToken = default)
    {
        var envName = envOverride ?? selectorOverride ?? item.Env ?? item.Selector ?? name;
        var fromProcess = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(fromProcess))
        {
            return await ResolveEnvironmentValueAsync(name, item, providerType, cachePolicy, fromProcess, "env", envName, cancellationToken);
        }

        if (_fileEnvironment.TryGetValue(envName, out var fromFile) && !string.IsNullOrWhiteSpace(fromFile))
        {
            return await ResolveEnvironmentValueAsync(name, item, providerType, cachePolicy, fromFile, "file-env", envName, cancellationToken);
        }

        return new SecretResolution(
            name,
            false,
            null,
            providerType,
            "none",
            $"Required environment secret '{envName}' for '{name}' is missing.",
            false);
    }

    private async Task<SecretResolution> ResolveEnvironmentValueAsync(
        string name,
        RepoSecretConfig item,
        string providerType,
        SecretCachePolicy cachePolicy,
        string value,
        string source,
        string envName,
        CancellationToken cancellationToken)
    {
        if (!LooksLikeOnePasswordSelector(value))
        {
            return new SecretResolution(name, true, value, providerType, source, null, false);
        }

        var onePasswordProviderRef = ResolveImplicitOnePasswordProviderRef();
        var onePasswordResolution = await ResolveFromProviderAsync(
            name,
            item,
            "1password",
            cachePolicy,
            cancellationToken,
            providerRefOverride: onePasswordProviderRef,
            selectorOverride: value);

        if (onePasswordResolution.Success)
        {
            return onePasswordResolution;
        }

        return new SecretResolution(
            name,
            false,
            null,
            providerType,
            source,
            $"Environment secret '{envName}' for '{name}' points to 1Password selector '{value}', but 1Password resolution failed: {onePasswordResolution.Error}",
            false);
    }

    private static bool LooksLikeOnePasswordSelector(string value) =>
        value.StartsWith("op://", StringComparison.OrdinalIgnoreCase);

    private string? ResolveImplicitOnePasswordProviderRef()
    {
        if (_config.Secrets?.Providers is not { Count: > 0 } providers)
        {
            return null;
        }

        if (providers.TryGetValue("op", out var opProvider) && IsOnePasswordProvider(opProvider))
        {
            return "op";
        }

        foreach (var (providerRef, provider) in providers)
        {
            if (IsOnePasswordProvider(provider))
            {
                return providerRef;
            }
        }

        return null;
    }

    private static bool IsOnePasswordProvider(RepoSecretProviderConfig? provider) =>
        provider is not null && string.Equals(provider.Type, "1password", StringComparison.OrdinalIgnoreCase);

    private static SecretResolution ResolveUnsupportedProvider(string name, RepoSecretConfig item, string providerType)
    {
        var selector = item.Selector ?? item.Env ?? name;
        return new SecretResolution(
            name,
            false,
            null,
            providerType,
            "none",
            $"Secret provider '{providerType}' is not implemented yet for selector '{selector}'.",
            false);
    }

    private static IReadOnlyDictionary<string, string>? MergeProviderSettings(
        Dictionary<string, JsonElement>? providerSettings,
        Dictionary<string, JsonElement>? itemSettings)
    {
        if ((providerSettings is null || providerSettings.Count == 0) &&
            (itemSettings is null || itemSettings.Count == 0))
        {
            return null;
        }

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (providerSettings is { Count: > 0 })
        {
            foreach (var (key, value) in providerSettings)
            {
                merged[key] = JsonElementToString(value);
            }
        }

        if (itemSettings is { Count: > 0 })
        {
            foreach (var (key, value) in itemSettings)
            {
                merged[key] = JsonElementToString(value);
            }
        }

        return merged;
    }

    private static string JsonElementToString(JsonElement element) =>
        element.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            JsonValueKind.True => bool.TrueString.ToLowerInvariant(),
            JsonValueKind.False => bool.FalseString.ToLowerInvariant(),
            JsonValueKind.String => element.GetString() ?? string.Empty,
            JsonValueKind.Number => element.GetRawText(),
            JsonValueKind.Object or JsonValueKind.Array => element.GetRawText(),
            _ => element.ToString(),
        };

    private bool IsRequired(RepoSecretConfig item) => item.Required
        ?? _config.Secrets?.Defaults?.Required
        ?? true;
}
