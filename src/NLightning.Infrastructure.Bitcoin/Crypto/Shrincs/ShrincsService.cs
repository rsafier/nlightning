using System.Security.Cryptography;

namespace NLightning.Infrastructure.Bitcoin.Crypto.Shrincs;

using Domain.Crypto.Constants;
using Domain.Crypto.Interfaces;
using Domain.Crypto.Models;
using Domain.Exceptions;
using Domain.Node.Fencing;

/// <summary>
/// <see cref="IShrincsService"/> over the module <see cref="Shrincs"/>, with <b>one</b> counter store bound at
/// construction: a caller cannot choose where a counter comes from. A stateful signature validates its arguments,
/// then claims its counter in the store (committed, with the digest of the message, before the store returns),
/// then signs. Thread-safe.
/// </summary>
/// <remarks>
/// The store is the only guard against reusing a one-time key. The service also remembers, per key, which message
/// each counter signed in this process and refuses another message at a remembered counter, but that is a check on
/// a faulty store, not a second source of truth: it is lost at every restart.
/// <para>
/// The public nodes of each key's trees are kept in a <see cref="ShrincsTreeCache"/> (NL-1437) unless the options
/// turn it off. The cache never decides a counter: it is asked only after the store committed the claim, a
/// signature made with it is verified before it is returned, and one that does not verify drops the key's nodes and
/// is made again from the seed.
/// </para>
/// <para>
/// With a node write fence (NL-1341) every signature, stateless ones included, is an effect the fence is asked
/// about first (<see cref="NodeEffect.Sign"/>, as the local Lightning signer does): a fenced process signs nothing,
/// and a stateful call is refused before it claims a counter.
/// </para>
/// </remarks>
internal sealed class ShrincsService : IShrincsService
{
    private readonly Dictionary<string, Dictionary<ulong, string>> _signed = new(StringComparer.Ordinal);
    private readonly Lock _signedLock = new();
    private readonly IShrincsCounterStore _counterStore;
    private readonly ulong _maxLeaves;
    private readonly ShrincsTreeCache? _cache;
    private readonly INodeWriteFence? _writeFence;

    /// <param name="counterStore">The durable one-time state of every key this service signs with.</param>
    /// <param name="writeFence">The node write fence, asked before every signature; null checks nothing.</param>
    public ShrincsService(IShrincsCounterStore counterStore, INodeWriteFence? writeFence = null)
        : this(counterStore, ShrincsConstants.DefaultMaxLeaves, null, writeFence)
    {
    }

    /// <param name="counterStore">The durable one-time state of every key this service signs with.</param>
    /// <param name="maxLeaves">The largest stateful tree this instance generates and signs with.</param>
    /// <param name="cacheOptions">The tree cache; null is the default cache.</param>
    /// <param name="writeFence">The node write fence, asked before every signature; null checks nothing.</param>
    public ShrincsService(IShrincsCounterStore counterStore, ulong maxLeaves,
                          ShrincsTreeCacheOptions? cacheOptions = null, INodeWriteFence? writeFence = null)
    {
        ArgumentNullException.ThrowIfNull(counterStore);
        _counterStore = counterStore;
        _writeFence = writeFence;
        _maxLeaves = maxLeaves;
        cacheOptions ??= new ShrincsTreeCacheOptions();
        _cache = cacheOptions.Enabled ? new ShrincsTreeCache(cacheOptions) : null;
    }

    /// <summary>The tree cache, null when it is off (for tests and benchmarks).</summary>
    internal ShrincsTreeCache? Cache => _cache;

    /// <inheritdoc/>
    public (byte[] SecretKey, byte[] PublicKey) GenerateKey(ReadOnlySpan<byte> seed, ShrincsStructure structure) =>
        Shrincs.KeyGen(seed, structure, _maxLeaves, _cache);

    /// <inheritdoc/>
    public byte[] GetPublicKey(ReadOnlySpan<byte> secretKey) => Shrincs.PublicKeyFromSecretKey(secretKey);

    /// <inheritdoc/>
    public ShrincsStructure GetStructure(ReadOnlySpan<byte> secretKey) => Shrincs.ParseStructure(secretKey);

    /// <inheritdoc/>
    public Task RegisterKeyAsync(ReadOnlyMemory<byte> secretKey, CancellationToken cancellationToken = default) =>
        GuardedAsync(() => _counterStore.RegisterKeyAsync(Shrincs.PublicKeyFromSecretKey(secretKey.Span),
                                                          cancellationToken));

    /// <inheritdoc/>
    public async Task<ulong> PeekNextCounterAsync(ReadOnlyMemory<byte> secretKey,
                                                  CancellationToken cancellationToken = default)
    {
        var publicKey = Shrincs.PublicKeyFromSecretKey(secretKey.Span);
        ulong next = 0;
        await GuardedAsync(async () => next = await _counterStore.PeekNextAsync(publicKey, cancellationToken)
                                                                 .ConfigureAwait(false)).ConfigureAwait(false);
        return next;
    }

    /// <inheritdoc/>
    public async Task<ShrincsSignature> SignStatefulAsync(ReadOnlyMemory<byte> secretKey,
                                                          ReadOnlyMemory<byte> message,
                                                          ReadOnlyMemory<byte> context,
                                                          ShrincsExhaustionPolicy exhaustionPolicy =
                                                              ShrincsExhaustionPolicy.Fail,
                                                          CancellationToken cancellationToken = default)
    {
        // Everything that can refuse is checked before the claim: a refused call must not spend a one-time key.
        if (context.Length > ShrincsConstants.MaxContextLen)
            throw new ArgumentException("A SHRINCS context is at most 255 bytes", nameof(context));

        var structure = Shrincs.ParseStructure(secretKey.Span);
        var publicKey = Shrincs.PublicKeyFromSecretKey(secretKey.Span);
        var capacity = structure.Capacity ?? ulong.MaxValue;
        if (capacity > 0)
            Shrincs.CheckStructure(structure, _maxLeaves);

        // A fenced process is refused here, before a counter is spent on a signature it may not make
        CheckSignFence();

        var digest = MessageDigest(context.Span, message.Span);
        ulong? counter = null;
        if (capacity > 0)
        {
            // The store commits the claim before it returns: from here on the counter belongs to this message.
            await GuardedAsync(async () => counter = await _counterStore
                                                          .ClaimAsync(publicKey, capacity, digest, cancellationToken)
                                                          .ConfigureAwait(false)).ConfigureAwait(false);
        }

        if (counter is null)
        {
            if (exhaustionPolicy != ShrincsExhaustionPolicy.Stateless)
                throw new ShrincsStateException("The SHRINCS key has no unused stateful counter left");

            return new ShrincsSignature(SignStateless(secretKey.Span, message.Span, context.Span), null);
        }

        var claimed = counter.Value;
        if (claimed >= capacity || structure.LeafPosition(claimed) is null)
            throw new ShrincsStateException($"The SHRINCS counter store returned counter {claimed}, out of range");

        // The claim is committed. A store that learned of a restore meanwhile stops the signature (the counter is
        // lost either way)
        (_counterStore as IShrincsSigningGate)?.ThrowIfStatefulSigningStopped();

        var digestHex = Convert.ToHexString(digest);
        lock (_signedLock)
        {
            var keyId = Convert.ToHexString(publicKey);
            if (!_signed.TryGetValue(keyId, out var byCounter))
                _signed[keyId] = byCounter = [];
            if (byCounter.TryGetValue(claimed, out var earlier) && earlier != digestHex)
                throw new ShrincsStateException(
                    $"The SHRINCS counter store returned counter {claimed} again for another message: refusing to "
                  + "reuse a one-time key");

            byCounter[claimed] = digestHex;
        }

        return new ShrincsSignature(SignWithCache(secretKey.Span, message.Span, context.Span, claimed, default),
                                    claimed);
    }

    /// <inheritdoc/>
    public byte[] SignStateless(ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> context,
                                byte[]? optRand = null)
    {
        CheckSignFence();
        if (optRand is not null)
            return SignWithCache(secretKey, message, context, null, optRand);

        Span<byte> fresh = stackalloc byte[ShrincsConstants.OptRandLen];
        RandomNumberGenerator.Fill(fresh);
        return SignWithCache(secretKey, message, context, null, fresh);
    }

    /// <inheritdoc/>
    public byte[] SignStatelessDeterministic(ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> message,
                                             ReadOnlySpan<byte> context)
    {
        CheckSignFence();
        return SignWithCache(secretKey, message, context, null, default);
    }

    /// <summary>
    /// Asks the node write fence whether this process may sign. Any exception of the fence is a refusal.
    /// </summary>
    private void CheckSignFence()
    {
        if (_writeFence is null)
            return;

        try
        {
            _writeFence.CheckEffect(NodeEffect.Sign);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            throw new ShrincsStateException("The node write fence refused the SHRINCS signature", e);
        }
    }

    /// <inheritdoc/>
    public bool Verify(ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> context,
                       ReadOnlySpan<byte> publicKey) =>
        Shrincs.Verify(message, signature, context, publicKey);

    /// <summary>
    /// Signs with the cached public nodes and checks the result: the cache is an accelerator, so a signature it
    /// spoiled is never returned. The counter was claimed before this call and is not claimed again.
    /// </summary>
    private byte[] SignWithCache(ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> message,
                                 ReadOnlySpan<byte> context, ulong? counter, ReadOnlySpan<byte> optRand)
    {
        if (_cache is null)
            return Shrincs.Sign(message, context, secretKey, counter, optRand, _maxLeaves);

        var signature = Shrincs.Sign(message, context, secretKey, counter, optRand, _maxLeaves, _cache);
        if (Shrincs.Verify(message, signature, context, Shrincs.PublicKeyFromSecretKey(secretKey)))
            return signature;

        _cache.Remove(secretKey);
        return Shrincs.Sign(message, context, secretKey, counter, optRand, _maxLeaves);
    }

    /// <summary>What a claim is recorded under: <c>SHA256(len(context) || context || message)</c>.</summary>
    internal static byte[] MessageDigest(ReadOnlySpan<byte> context, ReadOnlySpan<byte> message)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData([(byte)context.Length]);
        hash.AppendData(context);
        hash.AppendData(message);
        return hash.GetHashAndReset();
    }

    /// <summary>Any failure of the store is a refusal to sign.</summary>
    private static async Task GuardedAsync(Func<Task> call)
    {
        try
        {
            await call().ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException and not ShrincsStateException)
        {
            throw new ShrincsStateException("The SHRINCS counter store failed", e);
        }
    }
}