namespace Rexo.Core.Models;

public sealed class SecretResolutionException : InvalidOperationException
{
    public SecretResolutionException(IReadOnlyList<RexoError> errors)
        : base(errors.Count == 0
            ? "Secret resolution failed."
            : $"Secret resolution failed: {string.Join(" ", errors.Select(error => error.ToString()))}")
    {
        Errors = errors;
    }

    public IReadOnlyList<RexoError> Errors { get; }
}
