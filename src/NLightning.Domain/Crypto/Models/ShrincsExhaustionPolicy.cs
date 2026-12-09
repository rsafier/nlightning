namespace NLightning.Domain.Crypto.Models;

/// <summary>
/// What a stateful SHRINCS signer does when the key has no unused one-time counter left, or when the counter store
/// cannot say which one is next.
/// </summary>
public enum ShrincsExhaustionPolicy
{
    /// <summary>Refuse to sign (<see cref="Exceptions.ShrincsStateException"/>).</summary>
    Fail = 0,

    /// <summary>Sign on the stateless path: a 5,777-byte signature that needs no counter.</summary>
    Stateless = 1
}