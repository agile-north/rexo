namespace Rexo.Templating;

using System.Text.Json.Serialization;

public enum SelectorTemplateFailure
{
    None,
    Malformed,
    Unsupported,
    MissingInput,
    UnsafeValue,
}

public sealed class SelectorTemplateResult
{
    internal SelectorTemplateResult(string? value, SelectorTemplateFailure failure, string? input = null)
    {
        Value = value;
        Failure = failure;
        Input = input;
    }

    [JsonIgnore]
    public string? Value { get; }
    public SelectorTemplateFailure Failure { get; }
    public string? Input { get; }
    public bool Success => Failure == SelectorTemplateFailure.None;

    public override string ToString() => $"Selector template result: {Failure}";
}
