namespace Rexo.Execution;

using System.Collections.Concurrent;
using System.Text.Json;
using Rexo.Configuration.Models;
using Rexo.Ci;
using Rexo.Core.Abstractions;
using Rexo.Core.Models;
using Rexo.Execution.Secrets;

internal sealed class ConfigSecretResolver : ISecretResolver, IDisposable
{
    private readonly RepoConfig _config;
    private readonly IReadOnlyDictionary<string, string> _fileEnvironment;
    private readonly SecretProviderRegistry _providers;
    private readonly SemaphoreSlim _resolutionGate = new(1, 1);
    private readonly ConcurrentDictionary<string, SecretResolution> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _resolvedValues = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SecretResolutionMetadata> _metadata = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _mappedEnvironment = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string SecretName, string Origin)> _mappingOwners = new(
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _collectionValues = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, (string CollectionName, bool EnvironmentSpecific)> _collectionValueOwners = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _allResolvedValues = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SecretCollectionResolution> _collectionCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<RexoError> _mappingErrors = [];
    private readonly HashSet<string> _registeredCollections = new(StringComparer.OrdinalIgnoreCase);
    private readonly CiInfo _ciInfo;
    private bool _activateEnvironmentCollections = true;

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

    public IReadOnlyDictionary<string, SecretCollectionResolution> CollectionResolutions => _collectionCache;

    public void Dispose() => _resolutionGate.Dispose();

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

    public Task<SecretPreflightResult> PreflightRequiredAsync(
        IReadOnlyCollection<string> requiredNames,
        IReadOnlySet<string> deferredEnvironmentNames,
        IReadOnlyCollection<string> optionalNames,
        bool activateEnvironmentCollections,
        CancellationToken cancellationToken,
        bool activateOptionalCollections = false)
        => WithResolutionGateAsync(
            () => PreflightRequiredCoreAsync(
                requiredNames,
                deferredEnvironmentNames,
                optionalNames,
                activateEnvironmentCollections,
                activateOptionalCollections,
                cancellationToken),
            cancellationToken);

    private async Task<SecretPreflightResult> PreflightRequiredCoreAsync(
        IReadOnlyCollection<string> requiredNames,
        IReadOnlySet<string> deferredEnvironmentNames,
        IReadOnlyCollection<string> optionalNames,
        bool activateEnvironmentCollections,
        bool activateOptionalCollections,
        CancellationToken cancellationToken)
    {
        var errors = new List<RexoError>();
        _activateEnvironmentCollections = activateEnvironmentCollections;
        var items = _config.Secrets?.Items;
        var requiredNameSet = new HashSet<string>(requiredNames, StringComparer.OrdinalIgnoreCase);
        errors.AddRange(ValidateCollectionConfigurations());
        if (errors.Count > 0)
        {
            return new SecretPreflightResult(
                false,
                errors,
                _resolvedValues,
                _metadata,
                _mappedEnvironment,
                _allResolvedValues);
        }

        await ResolveCollectionsAsync(
            requiredNameSet,
            activateEnvironmentCollections,
            activateOptionalCollections,
            errors,
            cancellationToken);
        var optionalNameSet = new HashSet<string>(optionalNames, StringComparer.OrdinalIgnoreCase);
        foreach (var requiredName in requiredNameSet)
        {
            if (GetSecretItem(requiredName) is null && !_collectionValues.ContainsKey(requiredName))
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
            errors.AddRange(_mappingErrors);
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

        errors.AddRange(_mappingErrors);
        return new SecretPreflightResult(
            errors.Count == 0,
            errors,
            _resolvedValues,
            _metadata,
            _mappedEnvironment,
            _allResolvedValues);
    }

    public Task<string?> GetSecretValueAsync(string name, CancellationToken cancellationToken)
        => WithResolutionGateAsync(() => GetSecretValueCoreAsync(name, cancellationToken), cancellationToken);

    private async Task<string?> GetSecretValueCoreAsync(string name, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (GetSecretItem(name) is { } item)
        {
            var itemSource = $"secrets.items.{name}";
            var existingMappingErrors = _mappingErrors
                .Where(error => string.Equals(error.Source, itemSource, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (existingMappingErrors.Length > 0)
            {
                throw new SecretResolutionException(existingMappingErrors);
            }

            if (_allResolvedValues.TryGetValue(name, out var previouslyResolved))
            {
                return previouslyResolved;
            }

            var mappingErrorCount = _mappingErrors.Count;
            var resolution = await ResolveInternalAsync(name, item, cancellationToken);
            if (_mappingErrors.Count > mappingErrorCount)
            {
                throw new SecretResolutionException(_mappingErrors.Skip(mappingErrorCount).ToArray());
            }

            if (resolution.Success)
            {
                return resolution.Value;
            }

            throw new SecretResolutionException(
            [
                new RexoError(ErrorCodes.SecretResolutionFailed, $"Secret '{name}' requested by an execution consumer could not be resolved.")
                {
                    Source = $"secrets.items.{name}",
                    SuggestedFix = "Check provider/auth configuration and ensure the secret reference is available.",
                },
            ]);
        }

        var errors = new List<RexoError>();
        if (_config.Secrets?.Collections is { Count: > 0 })
        {
            await ResolveCollectionsAsync(
                new HashSet<string>([name], StringComparer.OrdinalIgnoreCase),
                _activateEnvironmentCollections,
                activateOptionalCollections: false,
                errors,
                cancellationToken);
        }

        errors.AddRange(_mappingErrors);
        if (errors.Count > 0)
        {
            throw new SecretResolutionException(errors);
        }

        return _collectionValues.TryGetValue(name, out var collectionValue) ? collectionValue : null;
    }

    private async Task<T> WithResolutionGateAsync<T>(
        Func<Task<T>> operation,
        CancellationToken cancellationToken)
    {
        await _resolutionGate.WaitAsync(cancellationToken);
        try
        {
            return await operation();
        }
        finally
        {
            _resolutionGate.Release();
        }
    }

    private RepoSecretConfig? GetSecretItem(string name)
    {
        if (_config.Secrets?.Items is not { Count: > 0 } items)
        {
            return null;
        }

        if (items.TryGetValue(name, out var value))
        {
            return value;
        }

        return items.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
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
                    if (_mappingOwners.TryGetValue(mappedEnvironmentName, out var owner) &&
                        !owner.SecretName.Equals(name, StringComparison.OrdinalIgnoreCase))
                    {
                        _mappingErrors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                            $"Secret '{name}' and {owner.Origin} secret '{owner.SecretName}' both map to runtime environment variable '{mappedEnvironmentName}'.")
                        {
                            Source = $"secrets.items.{name}",
                            SuggestedFix = "Assign different runtime environment variable names or remove one mapping.",
                        });
                        continue;
                    }

                    _mappingOwners[mappedEnvironmentName] = (name, "individual");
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
        bool activateOptionalCollections,
        ICollection<RexoError> errors,
        CancellationToken cancellationToken)
    {
        if (_config.Secrets?.Collections is not { Count: > 0 } collections)
        {
            return;
        }

        var environmentNames = _config.EnvironmentSpecificSecretCollectionNames
            ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var requiredDefault = _config.Secrets.Defaults?.Required ?? true;
        var optionalFailures = new List<(string Name, SecretCollectionFailureKind Kind, string[] RequiredNames)>();
        var eligible = collections
            .Where(pair => !environmentNames.Contains(pair.Key) || activateEnvironmentCollections)
            .OrderBy(pair => environmentNames.Contains(pair.Key) ? 0 : 1)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, collection) in eligible)
        {
            if (_registeredCollections.Contains(name))
            {
                continue;
            }

            var required = collection.Required ?? requiredDefault;
            var neededByCommand = requiredNameSet.Any(secretName =>
                CollectionMaySupply(collection, secretName));
            if (!required && !neededByCommand && collection.MapToEnv != true &&
                collection.ExposeInTemplates != true && !activateOptionalCollections)
            {
                continue;
            }

            var result = await ResolveCollectionCandidateAsync(name, collection, cancellationToken);
            if (!result.Success)
            {
                var failureKind = NormalizeCollectionFailureKind(result.FailureKind);
                if (IsNonRecoverableCollectionFailure(failureKind) || required)
                {
                    errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                        $"Secret collection '{name}' could not be resolved ({DescribeCollectionFailure(failureKind)}).")
                    {
                        Source = $"secrets.collections.{name}",
                        SuggestedFix = "Check the provider, authentication, selector and collection fallback configuration.",
                    });
                }
                else if (neededByCommand)
                {
                    var requiredNames = requiredNameSet
                        .Where(secretName => CollectionMaySupply(collection, secretName))
                        .ToArray();
                    optionalFailures.Add((name, failureKind, requiredNames));
                }
                continue;
            }

            var environmentSpecific = environmentNames.Contains(name);
            var errorsBeforeCandidate = errors.Count;
            foreach (var logicalName in result.Members!.Keys)
            {
                if (GetSecretItem(logicalName) is not null)
                {
                    continue;
                }

                if (_collectionValueOwners.TryGetValue(logicalName, out var existingOwner) &&
                    existingOwner.EnvironmentSpecific == environmentSpecific)
                {
                    errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                        $"Secret collection member '{logicalName}' is provided by both '{existingOwner.CollectionName}' and '{name}'.")
                    {
                        Source = $"secrets.collections.{name}",
                        SuggestedFix = "Rename or exclude one conflicting member.",
                    });
                }

                if (collection.MapToEnv == true)
                {
                    if (IsReservedCollectionMapping(logicalName))
                    {
                        errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                            $"Collection '{name}' cannot map secret '{logicalName}' to reserved runtime variable '{logicalName}'.")
                        {
                            Source = $"secrets.collections.{name}",
                            SuggestedFix = "Choose a non-reserved runtime environment variable name.",
                        });
                    }
                    else if (_mappingOwners.TryGetValue(logicalName, out var mappingOwner) &&
                        !mappingOwner.SecretName.Equals(logicalName, StringComparison.OrdinalIgnoreCase))
                    {
                        errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                            $"Collection member '{logicalName}' and {mappingOwner.Origin} member '{mappingOwner.SecretName}' both map to runtime environment variable '{logicalName}'.")
                        {
                            Source = $"secrets.collections.{name}",
                            SuggestedFix = "Assign different runtime environment variable names or remove one mapping.",
                        });
                    }
                }
            }

            if (errors.Count > errorsBeforeCandidate)
            {
                _collectionCache[name] = CreateCollectionFailure(
                    result.Provider,
                    result.Source,
                    SecretCollectionFailureKind.UnsafeMapping);
                continue;
            }

            foreach (var (logicalName, value) in result.Members!)
            {
                if (GetSecretItem(logicalName) is not null)
                {
                    continue;
                }

                if (_collectionValueOwners.TryGetValue(logicalName, out var existingOwner))
                {
                    if (existingOwner.EnvironmentSpecific)
                    {
                        continue;
                    }

                    _mappedEnvironment.TryRemove(logicalName, out _);
                    _mappingOwners.TryRemove(logicalName, out _);
                    _resolvedValues.TryRemove(logicalName, out _);
                    _allResolvedValues.TryRemove(logicalName, out _);
                }

                _collectionValues[logicalName] = value;
                _allResolvedValues[logicalName] = value;
                _collectionValueOwners[logicalName] = (name, environmentSpecific);
                if (collection.ExposeInTemplates == true) _resolvedValues[logicalName] = value;
                if (collection.MapToEnv == true)
                {
                    _mappingOwners[logicalName] = (logicalName, $"collection '{name}'");
                    _mappedEnvironment[logicalName] = value;
                }
                _metadata[logicalName] = new SecretResolutionMetadata(
                    result.Provider,
                    result.Source,
                    required,
                    false,
                    collection.MapToEnv == true ? [logicalName] : [],
                    name);
            }
            _registeredCollections.Add(name);
        }

        foreach (var (name, failureKind, requiredNames) in optionalFailures)
        {
            if (requiredNames.Any(requiredName =>
                GetSecretItem(requiredName) is null && !_collectionValues.ContainsKey(requiredName)))
            {
                errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                    $"Optional secret collection '{name}' could not provide a required member ({DescribeCollectionFailure(failureKind)}).")
                {
                    Source = $"secrets.collections.{name}",
                    SuggestedFix = "Check the provider, authentication, selector and collection fallback configuration.",
                });
            }
        }
    }

    private async Task<SecretCollectionResolution> ResolveCollectionCandidateAsync(
        string collectionName,
        RepoSecretCollectionConfig collection,
        CancellationToken cancellationToken)
    {
        if (_collectionCache.TryGetValue(collectionName, out var cached))
        {
            return cached;
        }

        var candidates = BuildCollectionCandidates(collection);
        var stopOnFirstError = collection.StopOnFirstError
            ?? _config.Secrets?.Defaults?.StopOnFirstError
            ?? false;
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
                var invalidReference = new SecretCollectionResolution(false, route.ProviderRef ?? "unknown", "none",
                    error: $"Secret provider reference '{route.ProviderRef}' could not be resolved.",
                    failureKind: SecretCollectionFailureKind.InvalidConfiguration);
                _collectionCache[collectionName] = invalidReference;
                return invalidReference;
            }

            var effectivePrefix = route.Prefix ?? collection.Prefix;
            var effectiveInclude = route.Include ?? collection.Include;
            var effectiveExclude = route.Exclude ?? collection.Exclude;
            var effectiveStripPrefix = route.StripPrefix ?? collection.StripPrefix ?? false;
            if (effectiveStripPrefix && string.IsNullOrWhiteSpace(effectivePrefix))
            {
                var invalidConfiguration = new SecretCollectionResolution(false, providerType, "none",
                    error: $"Invalid collection configuration: secrets.collections.{collectionName}.stripPrefix requires a prefix.",
                    failureKind: SecretCollectionFailureKind.InvalidConfiguration);
                _collectionCache[collectionName] = invalidConfiguration;
                return invalidConfiguration;
            }

            var sourceComparer = GetCollectionSourceComparer(providerType);
            var sourceComparison = GetCollectionSourceComparison(providerType);
            if (effectiveInclude is { Count: > 0 } &&
                !effectiveInclude.Any(name =>
                    (string.IsNullOrEmpty(effectivePrefix) || name.StartsWith(effectivePrefix, sourceComparison)) &&
                    effectiveExclude?.Contains(name, sourceComparer) != true))
            {
                var invalidConfiguration = new SecretCollectionResolution(false, providerType, "none",
                    error: $"Invalid collection configuration: secrets.collections.{collectionName} has no included members in its effective selection.",
                    failureKind: SecretCollectionFailureKind.InvalidConfiguration);
                _collectionCache[collectionName] = invalidConfiguration;
                return invalidConfiguration;
            }

            if (IsEnvironmentBackedCollectionProvider(providerType))
            {
                if (string.IsNullOrWhiteSpace(effectivePrefix) &&
                    effectiveInclude is not { Count: > 0 })
                {
                    var invalidConfiguration = new SecretCollectionResolution(false, providerType, "none",
                        error: $"Environment-backed collection '{collectionName}' requires a prefix or include list.",
                        failureKind: SecretCollectionFailureKind.InvalidConfiguration);
                    _collectionCache[collectionName] = invalidConfiguration;
                    return invalidConfiguration;
                }
            }

            if (!_providers.TryResolve(providerType, out var provider) ||
                provider is not ISecretCollectionProvider collectionProvider)
            {
                var unsupported = new SecretCollectionResolution(false, providerType, "none",
                    error: $"Secret provider '{providerType}' does not support collections.",
                    failureKind: SecretCollectionFailureKind.UnsupportedCapability);
                _collectionCache[collectionName] = unsupported;
                return unsupported;
            }

            RepoSecretProviderConfig? providerConfig = null;
            if (!string.IsNullOrWhiteSpace(route.ProviderRef) &&
                _config.Secrets?.Providers is { Count: > 0 } providerDefinitions &&
                providerDefinitions.TryGetValue(route.ProviderRef, out var namedProvider))
            {
                providerConfig = namedProvider;
            }

            var settings = MergeProviderSettings(providerConfig?.Settings, collection.Settings, route.Settings);
            var request = new SecretCollectionRequest(
                collectionName,
                providerType,
                route.ProviderRef,
                route.Selector ?? collection.Selector,
                Auth: providerConfig?.Auth,
                Settings: settings,
                FileEnvironment: _fileEnvironment,
                Prefix: route.Prefix ?? collection.Prefix,
                Include: effectiveInclude,
                Exclude: effectiveExclude);

            SecretCollectionResolution candidate;
            try
            {
                candidate = await collectionProvider.ResolveCollectionAsync(request, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            if (candidate.Success)
            {
                var processed = await ProcessCollectionCandidateAsync(collectionName, collection, route, candidate, cancellationToken);
                if (processed.Success)
                {
                    _collectionCache[collectionName] = processed;
                    return processed;
                }

                var failure = SanitizeCollectionFailure(processed);
                firstFailure ??= failure;
                if (IsNonRecoverableCollectionFailure(failure.FailureKind))
                {
                    _collectionCache[collectionName] = failure;
                    return failure;
                }
            }
            else
            {
                var failure = SanitizeCollectionFailure(candidate);
                if (IsNonRecoverableCollectionFailure(failure.FailureKind))
                {
                    _collectionCache[collectionName] = failure;
                    return failure;
                }
                firstFailure ??= failure;
            }

            if (stopOnFirstError)
            {
                break;
            }
        }

        var finalFailure = firstFailure ?? CreateCollectionFailure(
            "unknown",
            "none",
            SecretCollectionFailureKind.ProviderUnavailable);
        _collectionCache[collectionName] = finalFailure;
        return finalFailure;
    }

    private List<RepoSecretCollectionRouteConfig> BuildCollectionCandidates(RepoSecretCollectionConfig collection)
    {
        var candidates = new List<RepoSecretCollectionRouteConfig>();
        if (!string.IsNullOrWhiteSpace(collection.Provider) || !string.IsNullOrWhiteSpace(collection.ProviderRef))
        {
            candidates.Add(new RepoSecretCollectionRouteConfig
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
                candidates.AddRange(defaultChain.Select(defaultRoute => new RepoSecretCollectionRouteConfig
                {
                    Provider = defaultRoute.Provider,
                    ProviderRef = defaultRoute.ProviderRef,
                    Selector = collection.Selector ?? defaultRoute.Selector,
                    Runtime = defaultRoute.Runtime,
                }));
            }
            else
            {
                candidates.Add(new RepoSecretCollectionRouteConfig
                {
                    Provider = !string.IsNullOrWhiteSpace(defaults?.Provider) ? defaults.Provider : "env",
                    Selector = collection.Selector,
                });
            }
        }

        return candidates;
    }

    private List<RexoError> ValidateCollectionConfigurations()
    {
        var errors = new List<RexoError>();
        if (_config.Secrets?.Collections is not { Count: > 0 } collections)
        {
            return errors;
        }

        foreach (var (name, collection) in collections)
        {
            var hasInlineProvider = !string.IsNullOrWhiteSpace(collection.Provider);
            var hasProviderRef = !string.IsNullOrWhiteSpace(collection.ProviderRef);
            var hasProviderChain = collection.ProviderChain is not null;
            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add(CollectionConfigurationError(name, "collection names must not be empty."));
            }

            if (hasInlineProvider && hasProviderRef ||
                hasProviderChain && (hasInlineProvider || hasProviderRef))
            {
                errors.Add(CollectionConfigurationError(name,
                    "configure exactly one of provider, providerRef, or providerChain."));
            }

            if (collection.ProviderChain is { Count: 0 })
            {
                errors.Add(CollectionConfigurationError(name, "providerChain must contain at least one route."));
            }

            foreach (var route in BuildCollectionCandidates(collection))
            {
                if (!string.IsNullOrWhiteSpace(route.Provider) &&
                    !string.IsNullOrWhiteSpace(route.ProviderRef))
                {
                    errors.Add(CollectionConfigurationError(name,
                        "each provider route must configure provider or providerRef, but not both."));
                }

                var providerType = ResolveCollectionCandidateProviderType(route);
                if (string.IsNullOrWhiteSpace(providerType))
                {
                    errors.Add(CollectionConfigurationError(name,
                        $"Secret provider reference '{route.ProviderRef}' could not be resolved."));
                    continue;
                }

                var prefix = route.Prefix ?? collection.Prefix;
                var include = route.Include ?? collection.Include;
                var exclude = route.Exclude ?? collection.Exclude;
                var stripPrefix = route.StripPrefix ?? collection.StripPrefix ?? false;
                var sourceComparer = GetCollectionSourceComparer(providerType);
                var sourceComparison = GetCollectionSourceComparison(providerType);
                if (stripPrefix && string.IsNullOrWhiteSpace(prefix))
                {
                    errors.Add(CollectionConfigurationError(name, "stripPrefix requires a prefix."));
                }

                if (include?.Any(string.IsNullOrWhiteSpace) == true ||
                    exclude?.Any(string.IsNullOrWhiteSpace) == true)
                {
                    errors.Add(CollectionConfigurationError(name, "include and exclude entries must be non-empty names."));
                }
                else if (include is { Count: > 0 } &&
                    !include.Any(member =>
                        (string.IsNullOrEmpty(prefix) || member.StartsWith(prefix, sourceComparison)) &&
                        exclude?.Contains(member, sourceComparer) != true))
                {
                    errors.Add(CollectionConfigurationError(name,
                        "the include, prefix and exclude filters select no members."));
                }

                if (IsEnvironmentBackedCollectionProvider(providerType) &&
                    string.IsNullOrWhiteSpace(prefix) && include is not { Count: > 0 })
                {
                    errors.Add(CollectionConfigurationError(name,
                        "environment-backed collections require a prefix or include list."));
                }

                if (!_providers.TryResolve(providerType, out var provider) ||
                    provider is not ISecretCollectionProvider)
                {
                    errors.Add(CollectionConfigurationError(name,
                        $"provider '{providerType}' does not support collections."));
                    continue;
                }

                if (providerType.Equals("1password", StringComparison.OrdinalIgnoreCase) &&
                    string.IsNullOrWhiteSpace(route.Selector ?? collection.Selector))
                {
                    errors.Add(CollectionConfigurationError(name,
                        "1Password collection resolution requires a selector."));
                }

                RepoSecretProviderConfig? providerConfig = null;
                if (!string.IsNullOrWhiteSpace(route.ProviderRef) &&
                    _config.Secrets?.Providers is { Count: > 0 } providers &&
                    providers.TryGetValue(route.ProviderRef, out var configuredProvider))
                {
                    providerConfig = configuredProvider;
                }

                var settings = MergeProviderSettings(providerConfig?.Settings, collection.Settings, route.Settings);
                if (providerType.Equals("exec", StringComparison.OrdinalIgnoreCase) &&
                    (settings is null ||
                     !settings.TryGetValue("command", out var command) ||
                     string.IsNullOrWhiteSpace(command)))
                {
                    errors.Add(CollectionConfigurationError(name,
                        "exec collection providers require settings.command."));
                }
                else if (providerType.Equals("exec", StringComparison.OrdinalIgnoreCase) &&
                    settings is { } execSettings)
                {
                    if (execSettings.TryGetValue("appendSelector", out var appendSelector) &&
                        !bool.TryParse(appendSelector, out _))
                    {
                        errors.Add(CollectionConfigurationError(name,
                            "exec settings.appendSelector must be a boolean."));
                    }

                    if (execSettings.TryGetValue("valuePath", out var valuePath) &&
                        (string.IsNullOrWhiteSpace(valuePath) ||
                         valuePath.Split('.').Any(string.IsNullOrWhiteSpace)))
                    {
                        errors.Add(CollectionConfigurationError(name,
                            "exec settings.valuePath must not contain empty path segments."));
                    }
                }

                if ((providerType.Equals("gitlab", StringComparison.OrdinalIgnoreCase) ||
                    providerType.Equals("gitlab-ci", StringComparison.OrdinalIgnoreCase)) &&
                    settings?.TryGetValue("mode", out var mode) == true &&
                    !string.IsNullOrWhiteSpace(mode) &&
                    !string.Equals(mode, "env", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(CollectionConfigurationError(name,
                        $"GitLab collection mode '{mode}' is unsupported. Use mode env."));
                }
            }
        }

        return errors;
    }

    private static RexoError CollectionConfigurationError(string name, string message) =>
        new(ErrorCodes.ConfigSchemaInvalid, $"Invalid secret collection configuration '{name}': {message}")
        {
            Source = $"secrets.collections.{name}",
            SuggestedFix = "Correct the collection provider, selector, and filtering settings.",
        };

    private async Task<SecretCollectionResolution> ProcessCollectionCandidateAsync(
        string collectionName,
        RepoSecretCollectionConfig collection,
        RepoSecretCollectionRouteConfig route,
        SecretCollectionResolution candidate,
        CancellationToken cancellationToken)
    {
        var prefix = route.Prefix ?? collection.Prefix;
        var stripPrefix = route.StripPrefix ?? collection.StripPrefix ?? false;
        var includes = route.Include ?? collection.Include;
        var excludes = route.Exclude ?? collection.Exclude;
        var required = collection.Required ?? _config.Secrets?.Defaults?.Required ?? true;
        var candidateMembers = candidate.Members;
        if (candidateMembers is null)
        {
            return new(false, candidate.Provider, candidate.Source,
                error: $"Collection '{collectionName}' returned a malformed response.",
                failureKind: SecretCollectionFailureKind.MalformedResponse);
        }

        if (candidateMembers.Count == 0)
        {
            return new(false, candidate.Provider, candidate.Source,
                error: $"Collection '{collectionName}' returned no members.",
                failureKind: SecretCollectionFailureKind.MissingSource);
        }

        if (stripPrefix && string.IsNullOrWhiteSpace(prefix))
        {
            return new(false, candidate.Provider, candidate.Source,
                error: $"Invalid collection configuration: secrets.collections.{collectionName}.stripPrefix requires a prefix.",
                failureKind: SecretCollectionFailureKind.InvalidConfiguration);
        }

        if (includes is { Count: > 0 } && prefix is { Length: > 0 } &&
            !includes.Any(name =>
                name.StartsWith(prefix, GetCollectionSourceComparison(candidate.Provider)) &&
                excludes?.Contains(name, GetCollectionSourceComparer(candidate.Provider)) != true))
        {
            if (required)
            {
                return new(false, candidate.Provider, candidate.Source,
                    error: $"Invalid collection configuration: secrets.collections.{collectionName} has no included members matching its prefix.",
                    failureKind: SecretCollectionFailureKind.InvalidConfiguration);
            }
        }

        var sourceComparer = GetCollectionSourceComparer(candidate.Provider);
        var sourceComparison = GetCollectionSourceComparison(candidate.Provider);
        var logicalMembers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (sourceName, sourceValue) in candidateMembers)
        {
            if (!PassesCollectionFilters(sourceName, prefix, includes, excludes, sourceComparer, sourceComparison))
            {
                continue;
            }

            var logicalName = stripPrefix ? sourceName[prefix!.Length..] : sourceName;
            if (!TryNormalizeCollectionName(
                    logicalName,
                    collection.ExposeInTemplates == true,
                    collection.MapToEnv == true,
                    out var safeName))
            {
                return new(false, candidate.Provider, candidate.Source,
                    error: $"Invalid collection configuration: collection '{collectionName}' produced a member name that is not valid for its enabled consumers.",
                    failureKind: SecretCollectionFailureKind.UnsafeMapping);
            }

            if (string.IsNullOrWhiteSpace(sourceValue))
            {
                return new(false, candidate.Provider, candidate.Source,
                    error: $"Collection '{collectionName}' returned an empty member '{sourceName}'.",
                    failureKind: SecretCollectionFailureKind.InvalidMemberValue);
            }

            var value = sourceValue;
            if (IsEnvironmentBackedCollectionProvider(candidate.Provider) &&
                LooksLikeOnePasswordSelector(value))
            {
                var providerRef = ResolveImplicitOnePasswordProviderRef();
                var item = new RepoSecretConfig
                {
                    Provider = "1password",
                    ProviderRef = providerRef,
                    Selector = value,
                    Required = true,
                };
                var resolution = await ResolveFromProviderAsync(
                    safeName,
                    item,
                    "1password",
                    SecretCachePolicy.Disabled,
                    cancellationToken,
                    providerRefOverride: providerRef,
                    selectorOverride: value);
                if (!resolution.Success)
                {
                    return new(false, candidate.Provider, candidate.Source,
                        error: $"Collection '{collectionName}' could not resolve an implicit 1Password reference for '{sourceName}'.",
                        failureKind: SecretCollectionFailureKind.ProviderUnavailable);
                }
                value = resolution.Value!;
            }

            if (!logicalMembers.TryAdd(safeName, value))
            {
                return new(false, candidate.Provider, candidate.Source,
                    error: $"Collection '{collectionName}' has duplicate logical member '{safeName}'.",
                    failureKind: SecretCollectionFailureKind.UnsafeMapping);
            }
        }

        var expectedNames = includes is { Count: > 0 }
            ? includes.Where(name =>
                (string.IsNullOrEmpty(prefix) || name.StartsWith(prefix, sourceComparison)) &&
                excludes?.Contains(name, sourceComparer) != true)
            : Array.Empty<string>();
        var sourceNames = new HashSet<string>(candidateMembers.Keys, sourceComparer);
        var missing = expectedNames.Where(name => !sourceNames.Contains(name)).ToArray();
        if (missing.Length > 0)
        {
            return new(false, candidate.Provider, candidate.Source,
                error: $"Collection '{collectionName}' is missing required member(s): {string.Join(", ", missing)}.",
                failureKind: SecretCollectionFailureKind.MissingMembers);
        }

        if (logicalMembers.Count == 0)
        {
            return new(false, candidate.Provider, candidate.Source,
                error: $"Collection '{collectionName}' resolved no usable members.",
                failureKind: SecretCollectionFailureKind.MissingMembers);
        }

        return new SecretCollectionResolution(true, candidate.Provider, candidate.Source, logicalMembers);
    }

    private static bool IsEnvironmentBackedCollectionProvider(string providerType) =>
        providerType.Equals("env", StringComparison.OrdinalIgnoreCase)
        || providerType.Equals("github-actions", StringComparison.OrdinalIgnoreCase)
        || providerType.Equals("azure-devops", StringComparison.OrdinalIgnoreCase)
        || providerType.Equals("gitlab-ci", StringComparison.OrdinalIgnoreCase)
        || providerType.Equals("gitlab", StringComparison.OrdinalIgnoreCase);

    private static StringComparer GetCollectionSourceComparer(string providerType) =>
        IsEnvironmentBackedCollectionProvider(providerType) && OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

    private static StringComparison GetCollectionSourceComparison(string providerType) =>
        IsEnvironmentBackedCollectionProvider(providerType) && OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static bool IsNonRecoverableCollectionFailure(SecretCollectionFailureKind failureKind) =>
        failureKind is SecretCollectionFailureKind.InvalidConfiguration
            or SecretCollectionFailureKind.UnsupportedCapability
            or SecretCollectionFailureKind.UnsafeMapping;

    private static SecretCollectionFailureKind NormalizeCollectionFailureKind(
        SecretCollectionFailureKind failureKind) =>
        failureKind == SecretCollectionFailureKind.None
            ? SecretCollectionFailureKind.ProviderUnavailable
            : failureKind;

    private static SecretCollectionResolution SanitizeCollectionFailure(SecretCollectionResolution failure)
    {
        var failureKind = NormalizeCollectionFailureKind(failure.FailureKind);
        return CreateCollectionFailure(failure.Provider, failure.Source, failureKind);
    }

    private static SecretCollectionResolution CreateCollectionFailure(
        string provider,
        string source,
        SecretCollectionFailureKind failureKind) =>
        new(
            false,
            provider,
            source,
            error: DescribeCollectionFailure(failureKind),
            failureKind: failureKind);

    private static string DescribeCollectionFailure(SecretCollectionFailureKind failureKind) =>
        failureKind switch
        {
            SecretCollectionFailureKind.Authentication => "authentication failed",
            SecretCollectionFailureKind.MissingSource => "source not found",
            SecretCollectionFailureKind.MissingMembers => "required members are unavailable",
            SecretCollectionFailureKind.InvalidMemberValue or SecretCollectionFailureKind.MalformedResponse =>
                "provider returned an invalid response",
            SecretCollectionFailureKind.InvalidConfiguration => "configuration is invalid",
            SecretCollectionFailureKind.UnsupportedCapability => "provider capability is unsupported",
            SecretCollectionFailureKind.UnsafeMapping => "member names or runtime mappings are unsafe",
            _ => "provider is unavailable",
        };

    private string? ResolveCollectionCandidateProviderType(RepoSecretCollectionRouteConfig route)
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
        IReadOnlyList<string>? exclude,
        StringComparer sourceComparer,
        StringComparison sourceComparison)
    {
        if (!string.IsNullOrEmpty(prefix) &&
            !sourceName.StartsWith(prefix, sourceComparison))
        {
            return false;
        }
        if (exclude?.Contains(sourceName, sourceComparer) == true)
        {
            return false;
        }
        return include is not { Count: > 0 } ||
            include.Contains(sourceName, sourceComparer);
    }

    private bool IsReservedCollectionMapping(string environmentName)
    {
        var ciPrefix = _config.Outputs?.Ci?.Prefix;
        var sourceBranchVariable = _config.EnvironmentSelection?.SourceBranch?.Variable;
        return environmentName.StartsWith("REXO_", StringComparison.OrdinalIgnoreCase) ||
            environmentName.Equals("REXO", StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(ciPrefix) &&
                environmentName.StartsWith(ciPrefix, StringComparison.OrdinalIgnoreCase) ||
            !string.IsNullOrWhiteSpace(sourceBranchVariable) &&
                environmentName.Equals(sourceBranchVariable, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryNormalizeCollectionName(
        string name,
        bool exposeInTemplates,
        bool mapToEnvironment,
        out string logicalName)
    {
        logicalName = name;
        if (string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl))
        {
            return false;
        }

        if (exposeInTemplates &&
            (name.Contains('.') ||
             name.Contains('{') ||
             name.Contains('}') ||
             name.Contains('|')))
        {
            return false;
        }

        if (!mapToEnvironment)
        {
            return true;
        }

        if (char.IsDigit(name[0]))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' || c == '_' || char.IsDigit(c)))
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

    private static IReadOnlyDictionary<string, string>? MergeProviderSettings(
        Dictionary<string, JsonElement>? providerSettings,
        Dictionary<string, JsonElement>? collectionSettings,
        Dictionary<string, JsonElement>? routeSettings)
    {
        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var settings in new[] { providerSettings, collectionSettings, routeSettings })
        {
            if (settings is null)
            {
                continue;
            }

            foreach (var (key, value) in settings)
            {
                merged[key] = JsonElementToString(value);
            }
        }

        return merged.Count == 0 ? null : merged;
    }

    private bool CollectionMaySupply(RepoSecretCollectionConfig collection, string logicalName)
    {
        return BuildCollectionCandidates(collection).Any(route =>
        {
            var providerType = ResolveCollectionCandidateProviderType(route);
            return CollectionMaySupply(
                route.Prefix ?? collection.Prefix,
                route.StripPrefix ?? collection.StripPrefix ?? false,
                route.Include ?? collection.Include,
                route.Exclude ?? collection.Exclude,
                logicalName,
                GetCollectionSourceComparer(providerType ?? string.Empty),
                GetCollectionSourceComparison(providerType ?? string.Empty));
        });
    }

    private static bool CollectionMaySupply(
        string? prefix,
        bool stripPrefix,
        IReadOnlyList<string>? include,
        IReadOnlyList<string>? exclude,
        string logicalName,
        StringComparer sourceComparer,
        StringComparison sourceComparison)
    {
        if (include is { Count: > 0 })
        {
            return include.Any(sourceName =>
            {
                if (exclude?.Contains(sourceName, sourceComparer) == true ||
                    !string.IsNullOrEmpty(prefix) && !sourceName.StartsWith(prefix, sourceComparison))
                {
                    return false;
                }

                var name = stripPrefix && !string.IsNullOrEmpty(prefix)
                    ? sourceName[prefix.Length..]
                    : sourceName;
                return name.Equals(logicalName, StringComparison.OrdinalIgnoreCase);
            });
        }

        var sourceName = stripPrefix && !string.IsNullOrEmpty(prefix)
            ? prefix + logicalName
            : logicalName;
        return (string.IsNullOrEmpty(prefix) || sourceName.StartsWith(prefix, sourceComparison)) &&
            exclude?.Contains(sourceName, sourceComparer) != true;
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
