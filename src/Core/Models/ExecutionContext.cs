namespace Rexo.Core.Models;

using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using Rexo.Core.Environment;

public sealed record ExecutionContext(
    string RepositoryRoot,
    string? Branch,
    string? CommitSha,
    IReadOnlyDictionary<string, object?> Values)
{
    public string? ShortSha { get; init; }
    public string? RemoteUrl { get; init; }
    public bool IsCi { get; init; }
    public string? CiProvider { get; init; }
    public bool IsPullRequest { get; init; }
    public bool IsCleanWorkingTree { get; init; }
    public bool IsDryRun { get; init; }
    public string? CliEchoMode { get; init; }
    public string? CommandEchoMode { get; init; }
    public string? RuntimeEchoMode { get; init; }
    public string? CiBuildId { get; init; }
    public string? CiRunNumber { get; init; }
    public string? CiWorkflowName { get; init; }
    public string? CiActor { get; init; }
    public string? CiTag { get; init; }
    public string? CiBuildUrl { get; init; }
    public IReadOnlyDictionary<string, string> Args { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string?> Options { get; init; } = new Dictionary<string, string?>();
    [JsonIgnore]
    public IReadOnlyDictionary<string, string> FileEnvironment { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    [JsonIgnore]
    public IReadOnlyDictionary<string, string>? NativeFileEnvironment { get; init; }
    public bool LoadEnvironmentFiles { get; init; } = true;
    public bool InheritRuntimeEnvironment { get; init; } = true;
    public IReadOnlyList<string> AllowedRuntimeEnvironment { get; init; } = [];
    [JsonIgnore]
    public IReadOnlyDictionary<string, string> ResolvedSecrets { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>All internally resolved secrets, including members hidden from templates.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, string> SecretMaskingValues { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, SecretResolutionMetadata> SecretMetadata { get; init; } = new Dictionary<string, SecretResolutionMetadata>(StringComparer.OrdinalIgnoreCase);
    [JsonIgnore]
    public IReadOnlyDictionary<string, string> MappedSecretEnvironment { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
    public string CiVariablePrefix { get; init; } = "REXO_";
    public VersionResult? Version { get; init; }
    public EnvironmentSelectionResult? EnvironmentSelection { get; init; }
    public IReadOnlyList<PreparedArtifact> PreparedArtifacts { get; init; } = [];

    /// <summary>Discovery snapshots shared with delegated commands, keyed by evaluation inputs.</summary>
    [JsonIgnore]
    public ConcurrentDictionary<string, Lazy<Task<IReadOnlyList<ArtifactProject>>>> ArtifactDiscoveryCache { get; init; } = new(StringComparer.Ordinal);
    public IReadOnlyDictionary<string, StepResult> CompletedSteps { get; init; } = new Dictionary<string, StepResult>();

    /// <summary>Resolved output paths available as <c>{{outputs.*}}</c> in templates.</summary>
    public IReadOnlyDictionary<string, object?> ResolvedOutputs { get; init; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Resolved toolchain settings available as <c>{{settings.*}}</c> in templates.</summary>
    public IReadOnlyDictionary<string, object?> ResolvedSettings { get; init; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Resolved template vars available as <c>{{vars.*}}</c> in templates.</summary>
    public IReadOnlyDictionary<string, object?> ResolvedVars { get; init; } = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);

    /// <summary>Tracks the command call stack for cross-command cycle detection.</summary>
    public IReadOnlyList<string> CommandCallStack { get; init; } = [];

    /// <summary>Maximum delegated command call depth allowed for this execution context.</summary>
    public int MaxCommandDepth { get; init; } = 5;

    public static ExecutionContext Empty(string repositoryRoot)
    {
        var layers = RepositoryEnvironmentFiles.LoadLayers(repositoryRoot, true);
        return new(repositoryRoot, null, null, new Dictionary<string, object?>())
        {
            FileEnvironment = RepositoryEnvironmentFiles.MergeLayers(layers, StringComparer.Ordinal),
            NativeFileEnvironment = RepositoryEnvironmentFiles.MergeLayers(
                layers,
                OperatingSystem.IsWindows()
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal),
        };
    }

    public ExecutionContext WithStep(StepResult result) =>
        string.IsNullOrEmpty(result.StepId)
            ? this
            : this with
            {
                CompletedSteps = new Dictionary<string, StepResult>(CompletedSteps) { [result.StepId] = result }
            };

    public ExecutionContext WithVersion(VersionResult version) =>
        this with { Version = version };

    public string? GetEnvironmentValue(string name) =>
        System.Environment.GetEnvironmentVariable(name)
        ?? (LoadEnvironmentFiles && FileEnvironment.TryGetValue(name, out var value) ? value : null);

    public override string ToString() =>
        $"Execution context: repository={RepositoryRoot}, branch={Branch}, ci={IsCi}";
}
