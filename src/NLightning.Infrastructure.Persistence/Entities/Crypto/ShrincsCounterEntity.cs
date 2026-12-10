// ReSharper disable PropertyCanBeMadeInitOnly.Global

namespace NLightning.Infrastructure.Persistence.Entities.Crypto;

/// <summary>
/// The one-time state of a stateful SHRINCS key (NL-1438, migration <c>AddShrincsCounters</c>): one row per key
/// registered in this database. Written only by <c>ShrincsCounterDbRepository</c>: <see cref="NextCounter"/> only
/// rises, <see cref="StatelessOnly"/> is never cleared, and a row is never deleted.
/// </summary>
public class ShrincsCounterEntity
{
    /// <summary>The 48-byte SHRINCS public key, which names the state.</summary>
    public required byte[] PublicKey { get; set; }

    /// <summary>The next unused counter: every counter below it has a row in <c>ShrincsCounterClaims</c>.</summary>
    public required long NextCounter { get; set; }

    /// <summary>True when the key's history is not trusted (a restore, an import): no counter is handed out.</summary>
    public required bool StatelessOnly { get; set; }

    /// <summary>What set <see cref="StatelessOnly"/>.</summary>
    public string? StatelessOnlyReason { get; set; }

    internal ShrincsCounterEntity() { }
}