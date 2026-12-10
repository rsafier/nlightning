namespace NLightning.Domain.Crypto.Interfaces;

/// <summary>
/// An optional face of an <see cref="IShrincsCounterStore"/> that can stop stateful signing between a claim and
/// its signature (NL-1438): the SHRINCS service asks it after the claim is committed and before it signs, so a
/// restore detected in that window still stops the signature. The claimed counter is lost either way.
/// </summary>
public interface IShrincsSigningGate
{
    /// <summary>Throws when no stateful signature may be made now.</summary>
    /// <exception cref="Exceptions.ShrincsStateException">Stateful signing is stopped.</exception>
    void ThrowIfStatefulSigningStopped();
}