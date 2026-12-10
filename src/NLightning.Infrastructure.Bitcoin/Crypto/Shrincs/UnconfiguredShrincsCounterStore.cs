namespace NLightning.Infrastructure.Bitcoin.Crypto.Shrincs;

using Domain.Crypto.Interfaces;
using Domain.Exceptions;

/// <summary>
/// The <see cref="IShrincsCounterStore"/> a host gets when it registered none: every call refuses. The node has no
/// durable SHRINCS counter store yet (NL-1438), so nothing in it can sign statefully by accident.
/// </summary>
internal sealed class UnconfiguredShrincsCounterStore : IShrincsCounterStore
{
    private const string Message =
        "No durable SHRINCS counter store is configured: stateful SHRINCS signing is refused";

    /// <inheritdoc/>
    public Task RegisterKeyAsync(ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken = default) =>
        throw new ShrincsStateException(Message);

    /// <inheritdoc/>
    public Task<ulong?> ClaimAsync(ReadOnlyMemory<byte> publicKey, ulong capacity, ReadOnlyMemory<byte> messageDigest,
                                   CancellationToken cancellationToken = default) =>
        throw new ShrincsStateException(Message);

    /// <inheritdoc/>
    public Task<ulong> PeekNextAsync(ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken = default) =>
        throw new ShrincsStateException(Message);
}