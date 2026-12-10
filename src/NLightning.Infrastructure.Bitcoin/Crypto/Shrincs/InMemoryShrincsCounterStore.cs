namespace NLightning.Infrastructure.Bitcoin.Crypto.Shrincs;

using Domain.Crypto.Interfaces;
using Domain.Exceptions;

/// <summary>
/// An <see cref="IShrincsCounterStore"/> that lives in memory, <b>for tests only</b> (internal): it is not durable,
/// so a key signed with through it must never be loaded again. It follows the rules of a durable store: a key must
/// be registered, and a claim for the same digest returns the same counter.
/// </summary>
internal sealed class InMemoryShrincsCounterStore : IShrincsCounterStore
{
    private readonly Dictionary<string, ulong> _next = [];
    private readonly Dictionary<(string Key, string Digest), ulong> _claims = [];
    private readonly Lock _lock = new();

    /// <inheritdoc/>
    public Task RegisterKeyAsync(ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken = default)
    {
        Register(publicKey.Span);
        return Task.CompletedTask;
    }

    /// <summary><see cref="RegisterKeyAsync"/>, for a test's constructor.</summary>
    public void Register(ReadOnlySpan<byte> publicKey)
    {
        lock (_lock)
        {
            if (!_next.TryAdd(Convert.ToHexString(publicKey), 0))
                throw new ShrincsStateException("The SHRINCS key already has counter state: it is not a new key");
        }
    }

    /// <inheritdoc/>
    public Task<ulong?> ClaimAsync(ReadOnlyMemory<byte> publicKey, ulong capacity, ReadOnlyMemory<byte> messageDigest,
                                   CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = Convert.ToHexString(publicKey.Span);
        var digest = Convert.ToHexString(messageDigest.Span);
        lock (_lock)
        {
            if (!_next.TryGetValue(key, out var next))
                throw new ShrincsStateException("The SHRINCS key has no counter state here");
            if (_claims.TryGetValue((key, digest), out var claimed))
                return Task.FromResult<ulong?>(claimed);
            if (next >= capacity)
                return Task.FromResult<ulong?>(null);

            _next[key] = next + 1;
            _claims[(key, digest)] = next;
            return Task.FromResult<ulong?>(next);
        }
    }

    /// <inheritdoc/>
    public Task<ulong> PeekNextAsync(ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken = default)
    {
        lock (_lock)
        {
            return _next.TryGetValue(Convert.ToHexString(publicKey.Span), out var next)
                       ? Task.FromResult(next)
                       : throw new ShrincsStateException("The SHRINCS key has no counter state here");
        }
    }
}