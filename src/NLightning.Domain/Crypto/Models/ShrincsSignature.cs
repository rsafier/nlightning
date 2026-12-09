namespace NLightning.Domain.Crypto.Models;

/// <summary>
/// A SHRINCS signature and the stateful counter it consumed.
/// </summary>
/// <param name="Signature">The signature: 548 to 4,619 bytes when stateful, 5,777 bytes when stateless.</param>
/// <param name="Counter">The one-time counter claimed for it; null for a stateless signature.</param>
public sealed record ShrincsSignature(byte[] Signature, ulong? Counter)
{
    /// <summary>Whether the signature came from the stateless path (no counter was consumed).</summary>
    public bool IsStateless => Counter is null;
}