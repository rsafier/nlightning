namespace NLightning.Domain.Crypto.Models;

/// <summary>
/// The stored one-time state of a SHRINCS key (NL-1438).
/// </summary>
/// <param name="NextCounter">The next unused counter: every counter below it was handed out.</param>
/// <param name="StatelessOnly">
/// True when the key's counter history is not trusted (a restore, an import): it never signs statefully again.
/// </param>
/// <param name="StatelessOnlyReason">What set the mark, for the operator.</param>
public sealed record ShrincsCounterState(ulong NextCounter, bool StatelessOnly, string? StatelessOnlyReason);