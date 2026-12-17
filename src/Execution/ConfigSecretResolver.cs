namespace Rexo.Execution;

using System.Collections.Concurrent;
using System.Text.Json;
using Rexo.Configuration.Models;
using Rexo.Ci;
using Rexo.Core.Abstractions;
using Rexo.Core.Models;
using Rexo.Execution.Secrets;
using Rexo.Templating;

internal sealed class ConfigSecretResolver : ISecretResolver, IDisposable
{
    private readonly RepoConfig _config;
    private readonly IReadOnlyDictionary<string, string> _fileEnvironment;
    private readonly Dictionary<string, string?> _selectorInputs = new(StringComparer.Ordinal);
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
    private readonly HashSet<string> _publishedCollectionNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly CiInfo _ciInfo;
    private bool _activateEnvironmentCollections = true;

    private enum CollectionRequiredMemberOwnership
    {
        None,
        Potential,
        Known,
    }

    private readonly record struct SecretRouteSelection(RepoSecretProviderRouteConfig Route, bool IsImplicitEnvironmentFallback);

    private sealed record RuntimeProviderAttempt(string Provider, string Selector, SecretResolution Resolution);

    private sealed record EnvironmentCollectionAttempt(
        string? Selector,
        string? Prefix,
        bool StripPrefix,
        IReadOnlyList<string>? Include,
        IReadOnlyList<string>? Optional,
        IReadOnlyList<string>? Exclude,
        bool Automatic);

    private static bool IsAutomaticProvider(string? provider) =>
        string.Equals(provider, "auto", StringComparison.OrdinalIgnoreCase);

    private static bool IsRuntimeBackedIndividualProvider(string provider) =>
        provider.Equals("github-actions", StringComparison.OrdinalIgnoreCase) ||
        provider.Equals("azure-devops", StringComparison.OrdinalIgnoreCase) ||
        provider.Equals("gitlab-ci", StringComparison.OrdinalIgnoreCase) ||
        provider.Equals("awx", StringComparison.OrdinalIgnoreCase) ||
        provider.Equals("ansible", StringComparison.OrdinalIgnoreCase);

    private string SelectAutomaticProvider(bool collection)
    {
        var preferred = _ciInfo.Provider?.ToLowerInvariant() switch
        {
            "github-actions" => "github-actions",
            "azure-devops" => "azure-devops",
            "gitlab-ci" => "gitlab-ci",
            "awx" => "awx",
            "ansible" => "ansible",
            _ => "env",
        };

        if (preferred != "env" &&
            _providers.TryResolve(preferred, out var provider) &&
            provider is not null &&
            (!collection || provider is ISecretCollectionProvider))
        {
            return preferred;
        }

        return "env";
    }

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

    internal bool MayBeProvidedByCollection(string logicalName) =>
        _config.Secrets?.Collections?.Values.Any(collection => CollectionMaySupply(collection, logicalName)) == true;

    internal string DetectedSecretRuntime => string.IsNullOrWhiteSpace(_ciInfo.Provider)
        ? _ciInfo.IsCi ? "unknown" : "local"
        : _ciInfo.Provider;

    internal string? DescribeAutomaticItemProvider(RepoSecretConfig item) =>
        BuildCandidates(item).Any(candidate =>
            IsAutomaticProvider(candidate.Route.Provider) && IsCandidateApplicable(candidate.Route.Runtime))
            ? SelectAutomaticProvider(collection: false)
            : null;

    internal string? DescribeAutomaticCollectionProvider(RepoSecretCollectionConfig collection) =>
        BuildCollectionCandidates(collection).Any(route =>
            IsAutomaticProvider(route.Provider) && IsCandidateApplicable(route.Runtime))
            ? SelectAutomaticProvider(collection: true)
            : null;

    internal bool HasAutomaticCollectionRoutes() =>
        _config.Secrets?.Collections?.Values.Any(collection =>
            BuildCollectionCandidates(collection).Any(route => IsAutomaticProvider(route.Provider))) == true;

    internal (string Provider, string? ProviderRef, string Route) DescribeCollectionRoute(
        RepoSecretCollectionConfig collection)
    {
        foreach (var route in BuildCollectionCandidates(collection))
        {
            if (IsCandidateApplicable(route.Runtime))
            {
                return (
                    ResolveCollectionCandidateProviderType(route) ?? route.ProviderRef ?? "unknown",
                    route.ProviderRef,
                    route.Runtime ?? "default");
            }
        }

        return ("unavailable", null, "unavailable");
    }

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
        errors.AddRange(ValidateSelectorConfigurations());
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
        foreach (var requiredName in requiredNameSet.Where(requiredName =>
            GetSecretItem(requiredName) is null &&
            !_collectionValues.ContainsKey(requiredName)))
        {
            errors.Add(new RexoError(
                ErrorCodes.SecretResolutionFailed,
                $"Required secret '{requiredName}' is not defined by an individual secret or collection.")
            {
                Source = $"secrets.collections/{requiredName}",
                SuggestedFix = "Declare this logical secret under secrets.items, configure an applicable collection, or remove it from requiredSecrets.",
            });
        }

        if (items is null || items.Count == 0)
        {
            errors.AddRange(_mappingErrors);
            if (errors.Count == 0)
            {
                MarkPublishedCollectionValues();
            }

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
        if (errors.Count == 0)
        {
            MarkPublishedCollectionValues();
        }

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

            if (_resolvedValues.TryGetValue(name, out var templateValue))
            {
                return templateValue;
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

            return null;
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

        if (!_collectionValues.TryGetValue(name, out var collectionValue))
        {
            return null;
        }

        _publishedCollectionNames.Add(name);
        return collectionValue;
    }

    private void MarkPublishedCollectionValues()
    {
        foreach (var name in _collectionValues.Keys.Where(name =>
            _resolvedValues.ContainsKey(name) || _mappedEnvironment.ContainsKey(name)))
        {
            _publishedCollectionNames.Add(name);
        }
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
        if (cachePolicy.Enabled &&
            _cache.TryGetValue(name, out var cached) &&
            !IsCacheExpired(cached, cachePolicy))
        {
            return cached;
        }

        var result = await ResolveFromCandidateChainAsync(name, item, cachePolicy, cancellationToken);

        if (result.Success)
        {
            var mappedEnvironmentNames = GetMappedEnvironmentNames(item);
            var conflictingMappings = new List<string>();
            if (result.Value is not null)
            {
                foreach (var mappedEnvironmentName in mappedEnvironmentNames.Where(mappedName =>
                    _mappingOwners.TryGetValue(mappedName, out var owner) &&
                    !owner.SecretName.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                    owner.Origin.StartsWith("collection ", StringComparison.Ordinal)))
                {
                    var owner = _mappingOwners[mappedEnvironmentName];
                    _mappingErrors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                        $"Secret '{name}' and {owner.Origin} secret '{owner.SecretName}' both map to runtime environment variable '{mappedEnvironmentName}'.")
                    {
                        Source = $"secrets.items.{name}",
                        SuggestedFix = "Assign different runtime environment variable names or remove one mapping.",
                    });
                    conflictingMappings.Add(mappedEnvironmentName);
                }
            }

            if (conflictingMappings.Count == 0 && result.Value is not null)
            {
                _allResolvedValues[name] = result.Value;
                if (item.ExposeInTemplates ?? true)
                {
                    _resolvedValues[name] = result.Value;
                }

                foreach (var mappedEnvironmentName in mappedEnvironmentNames)
                {
                    _mappingOwners[mappedEnvironmentName] = (name, "individual");
                    _mappedEnvironment[mappedEnvironmentName] = result.Value;
                }

                _metadata[name] = new SecretResolutionMetadata(
                    result.Provider,
                    result.Source,
                    IsRequired(item),
                    result.Cached,
                    mappedEnvironmentNames);
            }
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
        var optionalFailures = new List<(string Name, string[] RequiredNames, string Diagnostic)>();
        var eligible = collections
            .Where(pair => !environmentNames.Contains(pair.Key) || activateEnvironmentCollections)
            .OrderBy(pair => environmentNames.Contains(pair.Key) ? 0 : 1)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase);
        var eligibleCollections = eligible.ToArray();
        foreach (var (name, collection) in eligibleCollections)
        {
            cancellationToken.ThrowIfCancellationRequested();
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

            var requiredMembers = requiredNameSet
                .Where(secretName =>
                    GetSecretItem(secretName) is null &&
                    !_collectionValues.ContainsKey(secretName) &&
                    CollectionOwnsRequiredMember(name, collection, secretName, eligibleCollections))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var result = await ResolveCollectionCandidateAsync(name, collection, requiredMembers, cancellationToken);
            if (!result.Success)
            {
                var failureKind = NormalizeCollectionFailureKind(result.FailureKind);
                var selectorFailure = result.SafeDiagnostic &&
                    result.Error?.StartsWith("Dynamic selector ", StringComparison.Ordinal) == true;
                if (IsNonRecoverableCollectionFailure(failureKind) || required || selectorFailure && neededByCommand)
                {
                    errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                        $"Secret collection '{name}' could not be resolved ({GetCollectionFailureDiagnostic(result, failureKind)}).")
                    {
                        Source = $"secrets.collections.{name}",
                        SuggestedFix = "Check the provider, authentication, selector and collection fallback configuration.",
                    });
                }
                else if (neededByCommand)
                {
                    var requiredNames = requiredNameSet
                        .Where(secretName => CollectionOwnsRequiredMember(name, collection, secretName, eligibleCollections))
                        .ToArray();
                    optionalFailures.Add((
                        name,
                        requiredNames,
                        GetCollectionFailureDiagnostic(result, failureKind)));
                }
                continue;
            }

            var environmentSpecific = environmentNames.Contains(name);
            var errorsBeforeCandidate = errors.Count;
            var overriddenMemberCount = 0;
            var importedMemberNames = new List<string>();
            foreach (var logicalName in result.Members!.Keys)
            {
                if (GetSecretItem(logicalName) is not null)
                {
                    overriddenMemberCount++;
                    continue;
                }

                var overriddenByEnvironment = false;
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
                else if (environmentSpecific &&
                    _collectionValueOwners.TryGetValue(logicalName, out existingOwner) &&
                    !existingOwner.EnvironmentSpecific &&
                    _publishedCollectionNames.Contains(logicalName))
                {
                    errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                        $"Environment collection '{name}' cannot replace already-published repository member '{logicalName}'.")
                    {
                        Source = $"secrets.collections.{name}",
                        SuggestedFix = "Declare the logical member in requiredSecrets so environment collection precedence is finalized before execution.",
                    });
                }
                else if (environmentSpecific &&
                    _collectionValueOwners.TryGetValue(logicalName, out existingOwner) &&
                    !existingOwner.EnvironmentSpecific)
                {
                    overriddenMemberCount++;
                }
                else if (!environmentSpecific &&
                    _collectionValueOwners.TryGetValue(logicalName, out existingOwner) &&
                    existingOwner.EnvironmentSpecific)
                {
                    overriddenMemberCount++;
                    overriddenByEnvironment = true;
                }

                if (!overriddenByEnvironment)
                {
                    importedMemberNames.Add(logicalName);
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
                _collectionCache[name] = new SecretCollectionResolution(
                    false,
                    result.Provider,
                    result.Source,
                    error: "Collection candidate was rejected during effective registry registration.",
                    failureKind: SecretCollectionFailureKind.UnsafeMapping,
                    safeDiagnostic: true,
                    providerRef: result.ProviderRef,
                    route: result.Route,
                    selectedMemberCount: result.SelectedMemberCount);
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

                    RecordCollectionMemberOverride(existingOwner.CollectionName, logicalName);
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
            _collectionCache[name] = new SecretCollectionResolution(
                true,
                result.Provider,
                result.Source,
                result.Members,
                failureKind: result.FailureKind,
                safeDiagnostic: result.SafeDiagnostic,
                providerRef: result.ProviderRef,
                route: result.Route,
                selectedMemberCount: result.SelectedMemberCount,
                importedMemberCount: importedMemberNames.Count,
                overriddenMemberCount: overriddenMemberCount,
                memberNames: importedMemberNames);
        }

        foreach (var (name, requiredNames, diagnostic) in optionalFailures)
        {
            if (requiredNames.Any(requiredName =>
                GetSecretItem(requiredName) is null && !_collectionValues.ContainsKey(requiredName)))
            {
                errors.Add(new RexoError(ErrorCodes.SecretResolutionFailed,
                    $"Optional secret collection '{name}' could not provide a required member ({diagnostic}).")
                {
                    Source = $"secrets.collections.{name}",
                    SuggestedFix = "Check the provider, authentication, selector and collection fallback configuration.",
                });
            }
        }
    }

    private void RecordCollectionMemberOverride(string collectionName, string logicalName)
    {
        if (!_collectionCache.TryGetValue(collectionName, out var previous) ||
            previous.MemberNames is not { Count: > 0 } previousNames)
        {
            return;
        }

        var effectiveNames = previousNames
            .Where(name => !name.Equals(logicalName, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        _collectionCache[collectionName] = new SecretCollectionResolution(
            previous.Success,
            previous.Provider,
            previous.Source,
            previous.Members,
            previous.Error,
            previous.Prefix,
            previous.StripPrefix,
            previous.Include,
            previous.Exclude,
            previous.FailureKind,
            previous.SafeDiagnostic,
            previous.ProviderRef,
            previous.Route,
            previous.SelectedMemberCount,
            effectiveNames.Length,
            previous.OverriddenMemberCount + 1,
            effectiveNames);
    }

    private async Task<SecretCollectionResolution> ResolveCollectionCandidateAsync(
        string collectionName,
        RepoSecretCollectionConfig collection,
        IReadOnlySet<string> requiredMembers,
        CancellationToken cancellationToken)
    {
        if (_collectionCache.TryGetValue(collectionName, out var cached))
        {
            return cached;
        }

        var candidates = BuildCollectionCandidates(collection);
        List<EnvironmentCollectionAttempt>? environmentAttempts =
            candidates.Any(route => IsAutomaticProvider(route.Provider) && IsCandidateApplicable(route.Runtime)) ? [] : null;
        var stopOnFirstError = collection.StopOnFirstError
            ?? _config.Secrets?.Defaults?.StopOnFirstError
            ?? false;
        SecretCollectionResolution? firstFailure = null;
        foreach (var route in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCandidateApplicable(route.Runtime))
            {
                continue;
            }

            var providerType = ResolveCollectionCandidateProviderType(route);
            if (string.IsNullOrWhiteSpace(providerType))
            {
                var invalidReference = new SecretCollectionResolution(false, route.ProviderRef ?? "unknown", "none",
                    error: $"Secret provider reference '{route.ProviderRef}' could not be resolved.",
                    failureKind: SecretCollectionFailureKind.InvalidConfiguration,
                    providerRef: route.ProviderRef,
                    route: route.Runtime ?? "default");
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
                    failureKind: SecretCollectionFailureKind.InvalidConfiguration,
                    providerRef: route.ProviderRef,
                    route: route.Runtime ?? "default");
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
                    failureKind: SecretCollectionFailureKind.InvalidConfiguration,
                    providerRef: route.ProviderRef,
                    route: route.Runtime ?? "default");
                _collectionCache[collectionName] = invalidConfiguration;
                return invalidConfiguration;
            }

            if (IsEnvironmentBackedCollectionProvider(providerType) &&
                string.IsNullOrWhiteSpace(effectivePrefix) &&
                effectiveInclude is not { Count: > 0 })
            {
                var invalidConfiguration = new SecretCollectionResolution(false, providerType, "none",
                    error: $"Environment-backed collection '{collectionName}' requires a prefix or include list.",
                    failureKind: SecretCollectionFailureKind.InvalidConfiguration,
                    safeDiagnostic: true,
                    providerRef: route.ProviderRef,
                    route: route.Runtime ?? "default");
                _collectionCache[collectionName] = invalidConfiguration;
                return invalidConfiguration;
            }

            if (!_providers.TryResolve(providerType, out var provider) ||
                provider is not ISecretCollectionProvider collectionProvider)
            {
                var unsupported = new SecretCollectionResolution(false, providerType, "none",
                    error: $"Secret provider '{providerType}' does not support collections.",
                    failureKind: SecretCollectionFailureKind.UnsupportedCapability,
                    providerRef: route.ProviderRef,
                    route: route.Runtime ?? "default");
                _collectionCache[collectionName] = unsupported;
                return unsupported;
            }

            RepoSecretProviderConfig? providerConfig = null;
            var configuredProviders = _config.Secrets?.Providers;
            if (!string.IsNullOrWhiteSpace(route.ProviderRef) &&
                configuredProviders is { Count: > 0 } providerDefinitions &&
                providerDefinitions.TryGetValue(route.ProviderRef, out var namedProvider))
            {
                providerConfig = namedProvider;
            }

            var automatic = IsAutomaticProvider(route.Provider);
            var settings = automatic
                ? null
                : MergeProviderSettings(providerConfig?.Settings, collection.Settings, route.Settings);
            var selector = route.Selector ?? collection.Selector;
            var dynamicSelector = !IsEnvironmentBackedCollectionProvider(providerType) &&
                selector?.Contains("{{", StringComparison.Ordinal) == true;
            if (dynamicSelector)
            {
                var resolved = TemplateRenderer.ResolveSelector(selector!, GetSelectorInput);
                if (!resolved.Success)
                {
                    var failure = new SecretCollectionResolution(
                        false, providerType, "none",
                        error: SelectorFailureMessage(resolved),
                        failureKind: SecretCollectionFailureKind.MissingSource,
                        safeDiagnostic: true,
                        providerRef: route.ProviderRef,
                        route: route.Runtime ?? "default");
                    _collectionCache[collectionName] = failure;
                    return failure;
                }

                selector = resolved.Value;
            }

            var request = new SecretCollectionRequest(
                collectionName,
                providerType,
                route.ProviderRef,
                selector,
                Auth: providerConfig?.Auth,
                Settings: settings,
                FileEnvironment: _fileEnvironment,
                Prefix: route.Prefix ?? collection.Prefix,
                Include: effectiveInclude,
                Exclude: effectiveExclude,
                Optional: route.Optional ?? collection.Optional);

            if (environmentAttempts is not null &&
                route.ProviderRef is null &&
                settings is not { Count: > 0 } &&
                provider is EnvironmentSecretCollectionProvider or GitHubActionsSecretProvider or AzureDevOpsSecretProvider or GitLabCiSecretProvider)
            {
                var attempt = new EnvironmentCollectionAttempt(
                    request.Selector, effectivePrefix, effectiveStripPrefix, effectiveInclude, request.Optional,
                    effectiveExclude, automatic);
                if (environmentAttempts.Any(previous =>
                    (previous.Automatic || automatic) && EquivalentEnvironmentCollectionAttempt(previous, attempt)))
                {
                    if (automatic)
                    {
                        environmentAttempts.Add(attempt);
                    }
                    continue;
                }

                environmentAttempts.Add(attempt);
            }

            SecretCollectionResolution candidate;
            try
            {
                candidate = await collectionProvider.ResolveCollectionAsync(request, cancellationToken);
            }
            catch (OperationCanceledException) when (dynamicSelector && cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException("Secret collection resolution was cancelled.", cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                candidate = new SecretCollectionResolution(
                    false,
                    providerType,
                    "none",
                    error: "Collection provider operation failed.",
                    failureKind: SecretCollectionFailureKind.ProviderUnavailable,
                    safeDiagnostic: true,
                    providerRef: route.ProviderRef,
                    route: route.Runtime ?? "default");
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (dynamicSelector)
            {
                candidate = new SecretCollectionResolution(
                    candidate.Success, providerType, providerType, candidate.Members,
                    error: candidate.Success ? null : DescribeCollectionFailure(NormalizeCollectionFailureKind(candidate.FailureKind)),
                    failureKind: candidate.FailureKind,
                    providerRef: route.ProviderRef,
                    route: route.Runtime ?? "default");
            }

            if (candidate.Success)
            {
                var processed = await ProcessCollectionCandidateAsync(
                    collectionName,
                    collection,
                    route,
                    candidate,
                    requiredMembers,
                    cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (processed.Success)
                {
                    _collectionCache[collectionName] = processed;
                    return processed;
                }

                var failure = SanitizeCollectionFailure(processed, route, allowSafeDiagnostic: !dynamicSelector);
                firstFailure ??= failure;
                if (IsNonRecoverableCollectionFailure(failure.FailureKind))
                {
                    _collectionCache[collectionName] = failure;
                    return failure;
                }
            }
            else
            {
                var failure = SanitizeCollectionFailure(candidate, route, allowSafeDiagnostic: false);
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

    private static bool EquivalentEnvironmentCollectionAttempt(
        EnvironmentCollectionAttempt left,
        EnvironmentCollectionAttempt right) =>
        string.Equals(left.Selector, right.Selector, StringComparison.Ordinal) &&
        string.Equals(left.Prefix, right.Prefix, StringComparison.Ordinal) &&
        left.StripPrefix == right.StripPrefix &&
        EquivalentFilter(left.Include, right.Include) &&
        EquivalentFilter(left.Optional, right.Optional) &&
        EquivalentFilter(left.Exclude, right.Exclude);

    private static bool EquivalentFilter(IReadOnlyList<string>? left, IReadOnlyList<string>? right) =>
        left is null ? right is null : right is not null && left.SequenceEqual(right, StringComparer.Ordinal);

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
                Optional = collection.Optional,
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
                    Selector = collection.Selector,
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

    internal List<RexoError> ValidateSelectorConfigurations()
    {
        var errors = new List<RexoError>();
        ValidateSelectors(_config.Secrets, "secrets", errors);
        if (_config.Environments is not null)
        {
            foreach (var (name, environment) in _config.Environments)
            {
                ValidateSelectors(environment.Secrets, $"environments.{name}.secrets", errors);
            }
        }

        return errors;
    }

    private static void ValidateSelectors(RepoSecretsConfig? secrets, string path, List<RexoError> errors)
    {
        void Check(string? selector, string source)
        {
            if (selector is null)
            {
                return;
            }

            var result = TemplateRenderer.ValidateSelector(selector);
            if (!result.Success)
            {
                errors.Add(new RexoError(
                    ErrorCodes.ConfigSchemaInvalid,
                    $"Invalid selector expression in {source}: {result.Failure.ToString().ToLowerInvariant()}.")
                {
                    Source = source,
                    SuggestedFix = "Use environment references and supported explicit default or coalesce fallbacks.",
                });
            }
        }

        if (secrets?.Defaults?.ProviderChain is { } defaults)
        {
            for (var index = 0; index < defaults.Count; index++)
            {
                Check(defaults[index].Selector, $"{path}.defaults.providerChain[{index}].selector");
            }
        }

        if (secrets?.Items is { } items)
        {
            foreach (var (name, item) in items)
            {
                Check(item.Selector, $"{path}.items.{name}.selector");
                if (item.ProviderChain is { } routes)
                {
                    for (var index = 0; index < routes.Count; index++)
                    {
                        Check(routes[index].Selector, $"{path}.items.{name}.providerChain[{index}].selector");
                    }
                }
            }
        }

        if (secrets?.Collections is { } collections)
        {
            foreach (var (name, collection) in collections)
            {
                Check(collection.Selector, $"{path}.collections.{name}.selector");
                if (collection.ProviderChain is { } routes)
                {
                    for (var index = 0; index < routes.Count; index++)
                    {
                        Check(routes[index].Selector, $"{path}.collections.{name}.providerChain[{index}].selector");
                    }
                }
            }
        }
    }

    private string? GetSelectorInput(string name)
    {
        if (!_selectorInputs.TryGetValue(name, out var value))
        {
            value = Environment.GetEnvironmentVariable(name)
                ?? (_fileEnvironment.TryGetValue(name, out var fromFile) ? fromFile : null);
            _selectorInputs.Add(name, value);
        }

        return value;
    }

    private static string SelectorFailureMessage(SelectorTemplateResult result) =>
        result.Failure switch
        {
            SelectorTemplateFailure.MissingInput =>
                $"Dynamic selector input '{result.Input}' is missing or empty.",
            SelectorTemplateFailure.UnsafeValue => "Dynamic selector value is unsafe.",
            _ => "Dynamic selector expression is invalid.",
        };

    internal List<RexoError> ValidateCollectionConfigurations()
    {
        var errors = new List<RexoError>();
        if (_config.Secrets?.Providers is { Count: > 0 } namedProviders)
        {
            foreach (var (providerName, provider) in namedProviders)
            {
                if (IsAutomaticProvider(provider.Type))
                {
                    errors.Add(new RexoError(
                        ErrorCodes.ConfigSchemaInvalid,
                        $"Secret provider '{providerName}' cannot use type 'auto'; use provider: auto or an automatic provider-chain route instead.")
                    {
                        Source = $"secrets.providers.{providerName}.type",
                        SuggestedFix = "Choose a concrete provider type, or configure provider: auto on the secret or collection.",
                    });
                }
            }
        }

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
            else if (name.Any(char.IsControl))
            {
                errors.Add(CollectionConfigurationError(name, "collection names must not contain control characters."));
            }

            if (collection.Provider is not null && string.IsNullOrWhiteSpace(collection.Provider) ||
                collection.ProviderRef is not null && string.IsNullOrWhiteSpace(collection.ProviderRef))
            {
                errors.Add(CollectionConfigurationError(name,
                    "provider and providerRef must not be empty or whitespace."));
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
                if (route.Provider is not null && string.IsNullOrWhiteSpace(route.Provider) ||
                    route.ProviderRef is not null && string.IsNullOrWhiteSpace(route.ProviderRef))
                {
                    errors.Add(CollectionConfigurationError(name,
                        "route provider and providerRef must not be empty or whitespace."));
                }

                if (!IsSupportedSecretRuntime(route.Runtime))
                {
                    errors.Add(CollectionConfigurationError(name,
                        $"runtime '{route.Runtime}' is not supported for secret provider routes."));
                }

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
                var optional = route.Optional ?? collection.Optional;
                var exclude = route.Exclude ?? collection.Exclude;
                var stripPrefix = route.StripPrefix ?? collection.StripPrefix ?? false;
                var sourceComparer = GetCollectionSourceComparer(providerType);
                var sourceComparison = GetCollectionSourceComparison(providerType);
                if (stripPrefix && string.IsNullOrWhiteSpace(prefix))
                {
                    errors.Add(CollectionConfigurationError(name, "stripPrefix requires a prefix."));
                }

                if (prefix is not null &&
                    (string.IsNullOrWhiteSpace(prefix) || prefix.Any(char.IsControl)))
                {
                    errors.Add(CollectionConfigurationError(name,
                        "prefix must not be empty, whitespace, or contain control characters."));
                }

                if (include is { Count: 0 } || exclude is { Count: 0 })
                {
                    errors.Add(CollectionConfigurationError(name,
                        "include and exclude lists must be omitted or contain at least one member."));
                }

                if (optional is not null &&
                    (include is not { Count: > 0 } ||
                     optional.Any(member => string.IsNullOrWhiteSpace(member) ||
                         !include.Contains(member, sourceComparer) ||
                         (prefix is { Length: > 0 } && !member.StartsWith(prefix, sourceComparison)) ||
                         exclude?.Contains(member, sourceComparer) == true) ||
                     optional.Distinct(sourceComparer).Count() != optional.Count))
                {
                    errors.Add(CollectionConfigurationError(name,
                        "optional members must be unique included source names selected by the prefix and exclude filters."));
                }

                if (include?.Any(entry => string.IsNullOrWhiteSpace(entry) || entry.Any(char.IsControl)) == true ||
                    exclude?.Any(entry => string.IsNullOrWhiteSpace(entry) || entry.Any(char.IsControl)) == true)
                {
                    errors.Add(CollectionConfigurationError(name,
                        "include and exclude entries must be non-empty names without control characters."));
                }

                if (include is { Count: > 1 } && include.Distinct(sourceComparer).Count() != include.Count ||
                    exclude is { Count: > 1 } && exclude.Distinct(sourceComparer).Count() != exclude.Count)
                {
                    errors.Add(CollectionConfigurationError(name,
                        "include and exclude lists must not contain duplicate members."));
                }

                if (include is { Count: > 0 } &&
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

                if (include is { Count: > 0 })
                {
                    var transformedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var sourceName in include.Where(sourceName =>
                        (string.IsNullOrEmpty(prefix) || sourceName.StartsWith(prefix, sourceComparison)) &&
                        exclude?.Contains(sourceName, sourceComparer) != true))
                    {
                        var logicalName = stripPrefix ? sourceName[prefix!.Length..] : sourceName;
                        if (!TryNormalizeCollectionName(
                                logicalName,
                                collection.ExposeInTemplates == true,
                                collection.MapToEnv == true,
                                out var safeName))
                        {
                            errors.Add(CollectionConfigurationError(name,
                                $"included member '{sourceName}' transforms to an invalid logical name."));
                        }
                        else if (!transformedNames.Add(safeName))
                        {
                            errors.Add(CollectionConfigurationError(name,
                                $"included members transform to duplicate logical name '{safeName}'."));
                        }
                        else if (collection.MapToEnv == true && IsReservedCollectionMapping(safeName))
                        {
                            errors.Add(CollectionConfigurationError(name,
                                $"included member '{safeName}' maps to a reserved runtime variable."));
                        }
                    }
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

                var automatic = IsAutomaticProvider(route.Provider);
                var settings = automatic
                    ? null
                    : MergeProviderSettings(providerConfig?.Settings, collection.Settings, route.Settings);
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

                var automaticSettings = automatic
                    ? MergeProviderSettings(null, null, route.Settings)
                    : null;
                if (automatic &&
                    automaticSettings?.TryGetValue("mode", out var automaticMode) == true &&
                    !string.IsNullOrWhiteSpace(automaticMode) &&
                    !string.Equals(automaticMode, "env", StringComparison.OrdinalIgnoreCase))
                {
                    errors.Add(CollectionConfigurationError(name,
                        $"Automatic environment-backed collection mode '{automaticMode}' is unsupported. Use mode env or move provider-specific settings to the explicit provider route."));
                }
                else if ((providerType.Equals("gitlab", StringComparison.OrdinalIgnoreCase) ||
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

    private static bool IsSupportedSecretRuntime(string? runtime) =>
        runtime is null ||
        runtime.Equals("any", StringComparison.OrdinalIgnoreCase) ||
        runtime.Equals("local", StringComparison.OrdinalIgnoreCase) ||
        runtime.Equals("ci", StringComparison.OrdinalIgnoreCase) ||
        runtime.Equals("unknown", StringComparison.OrdinalIgnoreCase) ||
        runtime.Equals("github-actions", StringComparison.OrdinalIgnoreCase) ||
        runtime.Equals("azure-devops", StringComparison.OrdinalIgnoreCase) ||
        runtime.Equals("gitlab-ci", StringComparison.OrdinalIgnoreCase) ||
        runtime.Equals("bitbucket-pipelines", StringComparison.OrdinalIgnoreCase) ||
        runtime.Equals("awx", StringComparison.OrdinalIgnoreCase) ||
        runtime.Equals("ansible", StringComparison.OrdinalIgnoreCase);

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
        IReadOnlySet<string> requiredMembers,
        CancellationToken cancellationToken)
    {
        var prefix = route.Prefix ?? collection.Prefix;
        var stripPrefix = route.StripPrefix ?? collection.StripPrefix ?? false;
        var includes = route.Include ?? collection.Include;
        var optional = route.Optional ?? collection.Optional;
        var excludes = route.Exclude ?? collection.Exclude;
        var required = collection.Required ?? _config.Secrets?.Defaults?.Required ?? true;
        var candidateMembers = candidate.Members;
        if (candidateMembers is null)
        {
            return new(false, candidate.Provider, candidate.Source,
                error: $"Collection '{collectionName}' returned a malformed response.",
                failureKind: SecretCollectionFailureKind.MalformedResponse,
                safeDiagnostic: true);
        }

        var sourceComparer = GetCollectionSourceComparer(candidate.Provider);
        var sourceComparison = GetCollectionSourceComparison(candidate.Provider);
        var selectedIncludes = includes?.Where(name =>
            (string.IsNullOrEmpty(prefix) || name.StartsWith(prefix, sourceComparison)) &&
            excludes?.Contains(name, sourceComparer) != true).ToArray();
        var allOptional = selectedIncludes is { Length: > 0 } && optional is not null &&
            selectedIncludes.All(name => optional.Contains(name, sourceComparer));
        if (candidateMembers.Count == 0 && !allOptional)
        {
            return new(false, candidate.Provider, candidate.Source,
                error: $"Collection '{collectionName}' returned no members.",
                failureKind: SecretCollectionFailureKind.MissingSource,
                safeDiagnostic: true);
        }

        if (stripPrefix && string.IsNullOrWhiteSpace(prefix))
        {
            return new(false, candidate.Provider, candidate.Source,
                error: $"Invalid collection configuration: secrets.collections.{collectionName}.stripPrefix requires a prefix.",
                failureKind: SecretCollectionFailureKind.InvalidConfiguration,
                safeDiagnostic: true);
        }

        if (required &&
            includes is { Count: > 0 } &&
            prefix is { Length: > 0 } &&
            !includes.Any(name =>
                name.StartsWith(prefix, GetCollectionSourceComparison(candidate.Provider)) &&
                excludes?.Contains(name, GetCollectionSourceComparer(candidate.Provider)) != true))
        {
            return new(false, candidate.Provider, candidate.Source,
                error: $"Invalid collection configuration: secrets.collections.{collectionName} has no included members matching its prefix.",
                failureKind: SecretCollectionFailureKind.InvalidConfiguration,
                safeDiagnostic: true);
        }

        var logicalMembers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var logicalSourceNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var selectedMemberCount = 0;
        foreach (var (sourceName, sourceValue) in candidateMembers)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!PassesCollectionFilters(sourceName, prefix, includes, excludes, sourceComparer, sourceComparison))
            {
                continue;
            }
            selectedMemberCount++;

            var logicalName = stripPrefix ? sourceName[prefix!.Length..] : sourceName;
            if (!TryNormalizeCollectionName(
                    logicalName,
                    collection.ExposeInTemplates == true,
                    collection.MapToEnv == true,
                    out var safeName))
            {
                return new(false, candidate.Provider, candidate.Source,
                    error: $"Invalid collection configuration: collection '{collectionName}' produced a member name that is not valid for its enabled consumers.",
                    failureKind: SecretCollectionFailureKind.UnsafeMapping,
                    safeDiagnostic: true);
            }

            if (string.IsNullOrWhiteSpace(sourceValue))
            {
                return new(false, candidate.Provider, candidate.Source,
                    error: $"Collection '{collectionName}' returned an empty member '{safeName}'.",
                    failureKind: SecretCollectionFailureKind.InvalidMemberValue,
                    safeDiagnostic: true);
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
                SecretResolution resolution;
                try
                {
                    resolution = await ResolveFromProviderAsync(
                        safeName,
                        item,
                        "1password",
                        SecretCachePolicy.Disabled,
                        cancellationToken,
                        providerRefOverride: providerRef,
                        selectorOverride: value);
                    cancellationToken.ThrowIfCancellationRequested();
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    return new(false, candidate.Provider, candidate.Source,
                        error: $"Collection '{collectionName}' could not resolve an implicit 1Password reference.",
                        failureKind: SecretCollectionFailureKind.ProviderUnavailable,
                        safeDiagnostic: true);
                }
                if (!resolution.Success)
                {
                    return new(false, candidate.Provider, candidate.Source,
                        error: $"Collection '{collectionName}' could not resolve an implicit 1Password reference for '{safeName}'.",
                        failureKind: SecretCollectionFailureKind.ProviderUnavailable,
                        safeDiagnostic: true);
                }
                value = resolution.Value!;
            }

            if (!logicalMembers.TryAdd(safeName, value))
            {
                return new(false, candidate.Provider, candidate.Source,
                    error: logicalSourceNames.TryGetValue(safeName, out var existingSourceName)
                        ? $"Collection '{collectionName}' has duplicate logical member '{safeName}' from source members '{existingSourceName}' and '{sourceName}'."
                        : $"Collection '{collectionName}' has duplicate logical member '{safeName}'.",
                    failureKind: SecretCollectionFailureKind.UnsafeMapping,
                    safeDiagnostic: true);
            }
            logicalSourceNames.TryAdd(safeName, sourceName);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var expectedNames = includes is { Count: > 0 }
            ? includes.Where(name =>
                (string.IsNullOrEmpty(prefix) || name.StartsWith(prefix, sourceComparison)) &&
                excludes?.Contains(name, sourceComparer) != true &&
                optional?.Contains(name, sourceComparer) != true)
            : Array.Empty<string>();
        var sourceNames = new HashSet<string>(candidateMembers.Keys, sourceComparer);
        var missing = expectedNames.Where(name => !sourceNames.Contains(name)).ToArray();
        if (missing.Length > 0)
        {
            return new(false, candidate.Provider, candidate.Source,
                error: $"Collection '{collectionName}' is missing required member(s): {string.Join(", ", missing)}.",
                failureKind: SecretCollectionFailureKind.MissingMembers,
                safeDiagnostic: true);
        }

        var missingCommandMembers = requiredMembers
            .Where(name => !logicalMembers.ContainsKey(name))
            .ToArray();
        if (missingCommandMembers.Length > 0)
        {
            return new(false, candidate.Provider, candidate.Source,
                error: $"Collection '{collectionName}' is missing command-required member(s): {string.Join(", ", missingCommandMembers)}.",
                failureKind: SecretCollectionFailureKind.MissingMembers,
                safeDiagnostic: true);
        }

        if (logicalMembers.Count == 0 && !allOptional)
        {
            return new(false, candidate.Provider, candidate.Source,
                error: $"Collection '{collectionName}' resolved no usable members.",
                failureKind: SecretCollectionFailureKind.MissingMembers,
                safeDiagnostic: true);
        }

        cancellationToken.ThrowIfCancellationRequested();
        return new SecretCollectionResolution(
            true,
            candidate.Provider,
            candidate.Source,
            logicalMembers,
            providerRef: route.ProviderRef,
            route: route.Runtime ?? "default",
            selectedMemberCount: selectedMemberCount,
            importedMemberCount: logicalMembers.Count,
            memberNames: logicalMembers.Keys.ToArray());
    }

    private static bool IsEnvironmentBackedCollectionProvider(string providerType) =>
        providerType.Equals("env", StringComparison.OrdinalIgnoreCase)
        || providerType.Equals("github-actions", StringComparison.OrdinalIgnoreCase)
        || providerType.Equals("azure-devops", StringComparison.OrdinalIgnoreCase)
        || providerType.Equals("gitlab-ci", StringComparison.OrdinalIgnoreCase)
        || providerType.Equals("awx", StringComparison.OrdinalIgnoreCase)
        || providerType.Equals("ansible", StringComparison.OrdinalIgnoreCase)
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

    private static SecretCollectionResolution SanitizeCollectionFailure(
        SecretCollectionResolution failure,
        RepoSecretCollectionRouteConfig route,
        bool allowSafeDiagnostic)
    {
        var failureKind = NormalizeCollectionFailureKind(failure.FailureKind);
        return new SecretCollectionResolution(
            false,
            failure.Provider,
            failure.Source,
            error: allowSafeDiagnostic && failure.SafeDiagnostic && !string.IsNullOrWhiteSpace(failure.Error)
                ? failure.Error
                : DescribeCollectionFailure(failureKind),
            failureKind: failureKind,
            safeDiagnostic: failure.SafeDiagnostic,
            providerRef: route.ProviderRef,
            route: route.Runtime ?? "default");
    }

    private static string GetCollectionFailureDiagnostic(
        SecretCollectionResolution failure,
        SecretCollectionFailureKind failureKind) =>
        failure.SafeDiagnostic && !string.IsNullOrWhiteSpace(failure.Error)
            ? failure.Error
            : DescribeCollectionFailure(failureKind);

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
            return IsAutomaticProvider(route.Provider) ? SelectAutomaticProvider(collection: true) : route.Provider;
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
        var hasAutomaticRoute = candidates.Any(candidate =>
            IsAutomaticProvider(candidate.Route.Provider) && IsCandidateApplicable(candidate.Route.Runtime));
        Dictionary<string, SecretResolution>? environmentAttempts = hasAutomaticRoute
            ? new Dictionary<string, SecretResolution>(
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            : null;
        HashSet<string>? automaticAttempts = hasAutomaticRoute
            ? new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            : null;
        List<RuntimeProviderAttempt>? runtimeProviderAttempts = hasAutomaticRoute ? [] : null;
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!IsCandidateApplicable(candidate.Route.Runtime))
            {
                continue;
            }

            var automatic = IsAutomaticProvider(candidate.Route.Provider);
            var providerType = automatic
                ? SelectAutomaticProvider(collection: false)
                : ResolveCandidateProviderType(candidate.Route);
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
            if (candidate.IsImplicitEnvironmentFallback && IsAutomaticProvider(item.Provider) &&
                item.Env is null && item.Selector is null)
            {
                selector = null;
            }

            var effectiveEnvName = automatic
                ? candidate.Route.Env ?? candidate.Route.Selector ?? item.Env ?? item.Selector ?? name
                : envName ?? selector ?? item.Env ?? item.Selector ?? name;
            var environmentLookup = automatic || providerType.Equals("env", StringComparison.OrdinalIgnoreCase);
            var selectedFromSelector = automatic
                ? candidate.Route.Env is null &&
                  (candidate.Route.Selector is not null || item.Env is null && item.Selector is not null)
                : environmentLookup
                    ? candidate.Route.Env is null && item.Env is null &&
                      (candidate.Route.Selector is not null || item.Selector is not null)
                    : candidate.Route.Selector is not null ||
                      candidate.Route.Env is null && item.Selector is not null;
            var selectedValue = environmentLookup ? effectiveEnvName : selector;
            var dynamicSelector = selectedFromSelector &&
                selectedValue?.Contains("{{", StringComparison.Ordinal) == true;
            if (dynamicSelector)
            {
                var resolved = TemplateRenderer.ResolveSelector(selectedValue!, GetSelectorInput);
                var gitLabSettings = providerType.Equals("gitlab", StringComparison.OrdinalIgnoreCase)
                    ? MergeProviderSettings(ResolveProvider(item, candidate.Route.ProviderRef)?.Settings, item.Settings)
                    : null;
                var gitLabEnvironment = providerType.Equals("gitlab", StringComparison.OrdinalIgnoreCase) &&
                    (gitLabSettings?.TryGetValue("mode", out var mode) != true ||
                     string.IsNullOrWhiteSpace(mode) || mode.Equals("env", StringComparison.OrdinalIgnoreCase));
                var usesEnvironmentName = environmentLookup || IsRuntimeBackedIndividualProvider(providerType) ||
                    gitLabEnvironment;
                if (!resolved.Success ||
                    usesEnvironmentName && !TemplateRenderer.IsPortableEnvironmentName(resolved.Value!))
                {
                    return new SecretResolution(
                        name, false, null, providerType, "none",
                        resolved.Success ? "Dynamic selector is not a valid environment variable name." : SelectorFailureMessage(resolved),
                        false);
                }

                if (environmentLookup)
                {
                    effectiveEnvName = resolved.Value!;
                    envName = resolved.Value;
                }
                else
                {
                    selector = resolved.Value;
                    if (candidate.Route.Env is null && item.Env is null)
                    {
                        envName = resolved.Value;
                        effectiveEnvName = resolved.Value!;
                    }
                }
            }

            SecretResolution result;
            try
            {
                if (automatic)
                {
                    environmentAttempts!.TryGetValue(effectiveEnvName, out var previousEnvironmentAttempt);
                    var previousRuntimeAttempt = runtimeProviderAttempts?.LastOrDefault(attempt =>
                        attempt.Provider.Equals(providerType, StringComparison.OrdinalIgnoreCase) &&
                        attempt.Selector.Equals(effectiveEnvName,
                            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))?.Resolution;
                    result = !automaticAttempts!.Add(effectiveEnvName) && previousEnvironmentAttempt is not null
                        ? previousEnvironmentAttempt
                        : await ResolveAutomaticSecretAsync(
                            name, item, providerType, cachePolicy, effectiveEnvName,
                            previousEnvironmentAttempt, previousRuntimeAttempt, cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (dynamicSelector)
                    {
                        result = SanitizeDynamicSecretResult(result, name, providerType);
                    }
                    if (ReferenceEquals(firstFailure, previousEnvironmentAttempt))
                    {
                        firstFailure = result;
                    }
                    environmentAttempts![effectiveEnvName] = result;
                }
                else if (providerType.Equals("env", StringComparison.OrdinalIgnoreCase))
                {
                    var equivalentToAutomatic = candidate.Route.ProviderRef is null &&
                        item.ProviderRef is null && item.Settings is not { Count: > 0 };
                    if (candidate.IsImplicitEnvironmentFallback &&
                        automaticAttempts?.Contains(effectiveEnvName) == true &&
                        environmentAttempts!.TryGetValue(effectiveEnvName, out var previousAutomaticAttempt))
                    {
                        result = previousAutomaticAttempt;
                    }
                    else if (equivalentToAutomatic &&
                        automaticAttempts?.Contains(effectiveEnvName) == true &&
                        environmentAttempts!.TryGetValue(effectiveEnvName, out var previous))
                    {
                        result = previous;
                    }
                    else
                    {
                        result = await ResolveFromEnvironmentAsync(
                            name, item, providerType, cachePolicy, envName, selector,
                            safeReferenceErrors: hasAutomaticRoute,
                            isolateReferenceSettings: candidate.IsImplicitEnvironmentFallback && hasAutomaticRoute,
                            cancellationToken: cancellationToken);
                        if (dynamicSelector)
                        {
                            result = SanitizeDynamicSecretResult(result, name, providerType);
                        }
                        if (equivalentToAutomatic && environmentAttempts is not null)
                        {
                            environmentAttempts[effectiveEnvName] = result;
                        }
                    }
                    cancellationToken.ThrowIfCancellationRequested();
                }
                else
                {
                    result = await ResolveFromProviderAsync(name, item, providerType, cachePolicy, cancellationToken, candidate.Route.ProviderRef, selector);
                    cancellationToken.ThrowIfCancellationRequested();
                    if (dynamicSelector)
                    {
                        result = SanitizeDynamicSecretResult(result, name, providerType);
                    }
                    var providerSelector = selector ?? item.Selector ?? item.Env ?? name;
                    if (runtimeProviderAttempts is not null &&
                        IsRuntimeBackedIndividualProvider(providerType) &&
                        candidate.Route.ProviderRef is null &&
                        item.ProviderRef is null &&
                        item.Settings is not { Count: > 0 } &&
                        providerSelector.Equals(effectiveEnvName,
                            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    {
                        runtimeProviderAttempts.Add(new RuntimeProviderAttempt(providerType, providerSelector, result));
                    }

                    if (hasAutomaticRoute && !result.Success)
                    {
                        result = result with { Error = $"Secret '{name}' could not be resolved from provider '{providerType}'." };
                    }
                }
            }
            catch (OperationCanceledException) when (dynamicSelector)
            {
                throw new OperationCanceledException("Secret resolution was cancelled.", cancellationToken);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception) when (dynamicSelector && !cancellationToken.IsCancellationRequested)
            {
                result = new SecretResolution(name, false, null, providerType, "none",
                    $"Secret '{name}' could not be resolved from provider '{providerType}'.", false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (dynamicSelector)
            {
                result = SanitizeDynamicSecretResult(result, name, providerType);
            }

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

    private static SecretResolution SanitizeDynamicSecretResult(SecretResolution result, string name, string providerType) =>
        result with
        {
            Provider = result.Provider.Equals("env", StringComparison.OrdinalIgnoreCase) ||
                result.Provider.Equals(providerType, StringComparison.OrdinalIgnoreCase)
                    ? result.Provider
                    : providerType,
            Source = result.Source is "env" or "file-env" ? result.Source : providerType,
            Error = result.Success ? null : $"Secret '{name}' could not be resolved from provider '{providerType}'.",
        };

    private async Task<SecretResolution> ResolveAutomaticSecretAsync(
        string name,
        RepoSecretConfig item,
        string providerType,
        SecretCachePolicy cachePolicy,
        string envName,
        SecretResolution? previousEnvironmentAttempt,
        SecretResolution? previousRuntimeAttempt,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (providerType.Equals("env", StringComparison.OrdinalIgnoreCase))
        {
            return previousEnvironmentAttempt is not null
                ? previousEnvironmentAttempt with { Error = $"Environment secret for '{name}' could not be resolved." }
                : await ResolveFromEnvironmentAsync(
                    name, item, "env", cachePolicy, envName, safeReferenceErrors: true,
                    isolateReferenceSettings: true, cancellationToken: cancellationToken);
        }

        // A selected process value takes precedence even when dereferencing it failed.
        if (previousEnvironmentAttempt is { Success: false, Source: "env" })
        {
            return previousEnvironmentAttempt with { Error = $"Environment secret for '{name}' could not be resolved." };
        }

        if (!_providers.TryResolve(providerType, out var provider) || provider is null)
        {
            return await ResolveFromEnvironmentAsync(
                name, item, "env", cachePolicy, envName, safeReferenceErrors: true,
                isolateReferenceSettings: true, cancellationToken: cancellationToken);
        }

        var processResult = previousRuntimeAttempt ?? await provider.ResolveAsync(
            new SecretRequest(name, providerType, envName, IsRequired(item), cachePolicy),
            cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (processResult.Success && !string.IsNullOrWhiteSpace(processResult.Value))
        {
            var resolved = await ResolveEnvironmentValueAsync(
                name, item, providerType, cachePolicy, processResult.Value, processResult.Source, envName,
                safeReferenceErrors: true, isolateReferenceSettings: true, cancellationToken: cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return resolved.Success && !LooksLikeOnePasswordSelector(processResult.Value)
                ? resolved with { Cached = cachePolicy.Enabled }
                : resolved;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return previousEnvironmentAttempt is not null
            ? previousEnvironmentAttempt with { Error = $"Environment secret for '{name}' could not be resolved." }
            : await ResolveFromEnvironmentAsync(
                name, item, "env", cachePolicy, envName, safeReferenceErrors: true,
                isolateReferenceSettings: true, cancellationToken: cancellationToken);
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
        bool safeReferenceErrors = false,
        bool isolateReferenceSettings = false,
        CancellationToken cancellationToken = default)
    {
        var envName = envOverride ?? selectorOverride ?? item.Env ?? item.Selector ?? name;
        var fromProcess = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(fromProcess))
        {
            return await ResolveEnvironmentValueAsync(name, item, providerType, cachePolicy, fromProcess, "env", envName, safeReferenceErrors, isolateReferenceSettings, cancellationToken);
        }

        if (_fileEnvironment.TryGetValue(envName, out var fromFile) && !string.IsNullOrWhiteSpace(fromFile))
        {
            return await ResolveEnvironmentValueAsync(name, item, providerType, cachePolicy, fromFile, "file-env", envName, safeReferenceErrors, isolateReferenceSettings, cancellationToken);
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
        bool safeReferenceErrors,
        bool isolateReferenceSettings,
        CancellationToken cancellationToken)
    {
        if (!LooksLikeOnePasswordSelector(value))
        {
            return new SecretResolution(name, true, value, providerType, source, null, false);
        }

        var onePasswordProviderRef = ResolveImplicitOnePasswordProviderRef();
        var onePasswordResolution = await ResolveFromProviderAsync(
            name,
            isolateReferenceSettings ? item with { ProviderRef = null, Settings = null } : item,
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
            safeReferenceErrors
                ? $"Environment secret for '{name}' could not be resolved from its 1Password reference."
                : $"Environment secret '{envName}' for '{name}' points to 1Password selector '{value}', but 1Password resolution failed: {onePasswordResolution.Error}",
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
            if (IsAutomaticProvider(route.Provider) && !IsCandidateApplicable(route.Runtime))
            {
                return false;
            }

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

    private bool CollectionOwnsRequiredMember(
        string collectionName,
        RepoSecretCollectionConfig collection,
        string logicalName,
        IReadOnlyCollection<KeyValuePair<string, RepoSecretCollectionConfig>> eligibleCollections)
    {
        if (GetSecretItem(logicalName) is not null)
        {
            return false;
        }

        var knownOwners = new List<string>();
        var potentialOwners = new List<string>();
        foreach (var (candidateName, candidateCollection) in eligibleCollections)
        {
            var ownership = GetCollectionRequiredMemberOwnership(
                candidateCollection,
                logicalName);
            if (ownership == CollectionRequiredMemberOwnership.Known)
            {
                knownOwners.Add(candidateName);
            }
            else if (ownership == CollectionRequiredMemberOwnership.Potential)
            {
                potentialOwners.Add(candidateName);
            }
        }

        if (knownOwners.Count > 0)
        {
            return knownOwners.Count == 1 &&
                knownOwners.Any(name => name.Equals(collectionName, StringComparison.OrdinalIgnoreCase));
        }

        return potentialOwners.Count == 1 &&
            potentialOwners.Any(name => name.Equals(collectionName, StringComparison.OrdinalIgnoreCase));
    }

    private CollectionRequiredMemberOwnership GetCollectionRequiredMemberOwnership(
        RepoSecretCollectionConfig collection,
        string logicalName)
    {
        var known = false;
        var potential = false;
        foreach (var route in BuildCollectionCandidates(collection))
        {
            if (!IsCandidateApplicable(route.Runtime))
            {
                continue;
            }

            var providerType = ResolveCollectionCandidateProviderType(route);
            if (string.IsNullOrWhiteSpace(providerType))
            {
                continue;
            }

            var prefix = route.Prefix ?? collection.Prefix;
            var stripPrefix = route.StripPrefix ?? collection.StripPrefix ?? false;
            var include = route.Include ?? collection.Include;
            var exclude = route.Exclude ?? collection.Exclude;
            var sourceComparer = GetCollectionSourceComparer(providerType);
            var sourceComparison = GetCollectionSourceComparison(providerType);

            if (include is { Count: > 0 })
            {
                known |= CollectionMaySupply(
                    prefix,
                    stripPrefix,
                    include,
                    exclude,
                    logicalName,
                    sourceComparer,
                    sourceComparison);
            }
            else if (!string.IsNullOrEmpty(prefix) && stripPrefix)
            {
                var sourceName = prefix + logicalName;
                potential |= exclude?.Contains(sourceName, sourceComparer) != true;
            }
            else if (!string.IsNullOrEmpty(prefix) &&
                logicalName.StartsWith(prefix, sourceComparison))
            {
                known |= exclude?.Contains(logicalName, sourceComparer) != true;
            }
        }

        if (known)
        {
            return CollectionRequiredMemberOwnership.Known;
        }

        return potential
            ? CollectionRequiredMemberOwnership.Potential
            : CollectionRequiredMemberOwnership.None;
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
