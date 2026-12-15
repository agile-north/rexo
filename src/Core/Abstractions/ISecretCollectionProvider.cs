namespace Rexo.Core.Abstractions;

using Rexo.Core.Models;

/// <summary>Optional capability for providers that resolve named collections of secrets.</summary>
public interface ISecretCollectionProvider
{
    Task<SecretCollectionResolution> ResolveCollectionAsync(
        SecretCollectionRequest request,
        CancellationToken cancellationToken);
}
