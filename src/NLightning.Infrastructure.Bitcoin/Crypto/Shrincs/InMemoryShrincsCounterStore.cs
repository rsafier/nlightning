using System.Collections.Concurrent;

namespace NLightning.Infrastructure.Bitcoin.Crypto.Shrincs;

using Domain.Crypto.Interfaces;

/// <summary>
/// An <see cref="IShrincsCounterStore"/> that lives in memory: for tests and for keys that never outlive the
/// process. It is <b>not</b> durable: a key signed with through this store must never be loaded again.
/// </summary>
public sealed class InMemoryShrincsCounterStore : IShrincsCounterStore
{
    private readonly ConcurrentDictionary<string, ulong> _next = new();
    private readonly Lock _lock = new();

    /// <inheritdoc/>
    public Task<ulong?> ClaimNextAsync(ReadOnlyMemory<byte> publicKey, ulong capacity,
                                       CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var key = Convert.ToHexString(publicKey.Span);
        lock (_lock)
        {
            var next = _next.GetValueOrDefault(key);
            if (next >= capacity)
                return Task.FromResult<ulong?>(null);

            _next[key] = next + 1;
            return Task.FromResult<ulong?>(next);
        }
    }

    /// <inheritdoc/>
    public Task<ulong> PeekNextAsync(ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken = default) =>
        Task.FromResult(_next.GetValueOrDefault(Convert.ToHexString(publicKey.Span)));
}