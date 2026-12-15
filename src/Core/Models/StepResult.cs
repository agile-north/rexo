namespace Rexo.Core.Models;

public sealed record StepResult(
    string StepId,
    bool Success,
    int ExitCode,
    TimeSpan Duration,
    IReadOnlyDictionary<string, object?> Outputs)
{
    public IReadOnlyList<RexoError> StructuredErrors { get; init; } = [];

    public override string ToString() =>
        $"Step result: id={StepId}, success={Success}, exitCode={ExitCode}";
}
