// ReSharper disable PropertyCanBeMadeInitOnly.Global

namespace NLightning.Infrastructure.Persistence.Entities.Crypto;

/// <summary>
/// One counter of a SHRINCS key and the digest of the message it was handed out for (NL-1438, migration
/// <c>AddShrincsCounters</c>). The key (<see cref="PublicKey"/>, <see cref="Counter"/>) makes a counter claimed twice
/// a constraint violation, and the unique index on (<see cref="PublicKey"/>, <see cref="MessageDigest"/>) gives a
/// message one counter. Rows are only ever inserted.
/// </summary>
public class ShrincsCounterClaimEntity
{
    /// <summary>The 48-byte SHRINCS public key.</summary>
    public required byte[] PublicKey { get; set; }

    /// <summary>The claimed counter.</summary>
    public required long Counter { get; set; }

    /// <summary>The 32-byte digest of everything the signature covers.</summary>
    public required byte[] MessageDigest { get; set; }

    internal ShrincsCounterClaimEntity() { }
}