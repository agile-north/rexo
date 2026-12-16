namespace Rexo.Core.Models;

using System.Text.Json.Serialization;

public enum SecretCollectionFailureKind
{
    None,
    ProviderUnavailable,
    Authentication,
    MissingSource,
    MissingMembers,
    InvalidMemberValue,
    MalformedResponse,
    InvalidConfiguration,
    UnsupportedCapability,
    UnsafeMapping,
}

/// <summary>Provider-specific request for one collection snapshot.</summary>
public sealed record SecretCollectionRequest(
    string Name,
    string Provider,
    string? ProviderRef,
    [property: JsonIgnore] string? Selector,
    [property: JsonIgnore] IReadOnlyDictionary<string, string>? Auth = null,
    [property: JsonIgnore] IReadOnlyDictionary<string, string>? Settings = null,
    [property: JsonIgnore] IReadOnlyDictionary<string, string>? FileEnvironment = null,
    string? Prefix = null,
    IReadOnlyList<string>? Include = null,
    IReadOnlyList<string>? Exclude = null,
    IReadOnlyList<string>? Optional = null)
{
    public override string ToString() => $"Secret collection request: provider={Provider}";
}

/// <summary>A provider response whose sensitive members are excluded from serialization.</summary>
public sealed class SecretCollectionResolution
{
    public SecretCollectionResolution(
        bool success,
        string provider,
        string source,
        IReadOnlyDictionary<string, string>? members = null,
        string? error = null,
        string? prefix = null,
        bool stripPrefix = false,
        IReadOnlyList<string>? include = null,
        IReadOnlyList<string>? exclude = null,
        SecretCollectionFailureKind failureKind = SecretCollectionFailureKind.None,
        bool safeDiagnostic = false,
        string? providerRef = null,
        string? route = null,
        int selectedMemberCount = 0,
        int importedMemberCount = 0,
        int overriddenMemberCount = 0,
        IReadOnlyList<string>? memberNames = null)
    {
        Success = success;
        Provider = provider;
        Source = source;
        Members = members;
        Error = error;
        Prefix = prefix;
        StripPrefix = stripPrefix;
        Include = include;
        Exclude = exclude;
        FailureKind = failureKind;
        SafeDiagnostic = safeDiagnostic;
        ProviderRef = providerRef;
        Route = route;
        SelectedMemberCount = selectedMemberCount;
        ImportedMemberCount = importedMemberCount;
        OverriddenMemberCount = overriddenMemberCount;
        MemberNames = memberNames;
    }

    public bool Success { get; }
    public string Provider { get; }
    public string Source { get; }
    [JsonIgnore]
    public IReadOnlyDictionary<string, string>? Members { get; }
    [JsonIgnore]
    public string? Error { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public SecretCollectionFailureKind FailureKind { get; }
    [JsonIgnore]
    public bool SafeDiagnostic { get; }
    public string? ProviderRef { get; }
    public string? Route { get; }
    public int SelectedMemberCount { get; }
    public int ImportedMemberCount { get; }
    public int OverriddenMemberCount { get; }
    public IReadOnlyList<string>? MemberNames { get; }
    [JsonIgnore]
    public string? Prefix { get; }
    [JsonIgnore]
    public bool StripPrefix { get; }
    [JsonIgnore]
    public IReadOnlyList<string>? Include { get; }
    [JsonIgnore]
    public IReadOnlyList<string>? Exclude { get; }

    public override string ToString() => $"Secret collection resolution: provider={Provider}, success={Success}";
}
