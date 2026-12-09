using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace NLightning.Infrastructure.Bitcoin.Crypto.Shrincs;

using Domain.Crypto.Interfaces;
using Domain.Crypto.Models;
using Domain.Exceptions;

/// <summary>
/// <see cref="IShrincsService"/> over the module <see cref="Shrincs"/>. A stateful signature claims its counter
/// from the <see cref="IShrincsCounterStore"/> first, which commits it before returning; this service then refuses
/// a counter that is out of range or not above every counter it has already signed with for that key in this
/// process (a second line of defence against a faulty store). Thread-safe.
/// </summary>
internal sealed class ShrincsService : IShrincsService
{
    private readonly ConcurrentDictionary<string, ulong> _highestSigned = new();
    private readonly ulong _maxLeaves;

    public ShrincsService() : this(Domain.Crypto.Constants.ShrincsConstants.DefaultMaxLeaves)
    {
    }

    /// <param name="maxLeaves">The largest stateful tree this instance generates and signs with.</param>
    public ShrincsService(ulong maxLeaves)
    {
        _maxLeaves = maxLeaves;
    }

    /// <inheritdoc/>
    public (byte[] SecretKey, byte[] PublicKey) GenerateKey(ReadOnlySpan<byte> seed, ShrincsStructure structure) =>
        Shrincs.KeyGen(seed, structure, _maxLeaves);

    /// <inheritdoc/>
    public byte[] GetPublicKey(ReadOnlySpan<byte> secretKey) => Shrincs.PublicKeyFromSecretKey(secretKey);

    /// <inheritdoc/>
    public ShrincsStructure GetStructure(ReadOnlySpan<byte> secretKey) => Shrincs.ParseStructure(secretKey);

    /// <inheritdoc/>
    public async Task<ShrincsSignature> SignStatefulAsync(ReadOnlyMemory<byte> secretKey,
                                                          ReadOnlyMemory<byte> message,
                                                          ReadOnlyMemory<byte> context,
                                                          IShrincsCounterStore counterStore,
                                                          ShrincsExhaustionPolicy exhaustionPolicy =
                                                              ShrincsExhaustionPolicy.Fail,
                                                          CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(counterStore);
        var structure = Shrincs.ParseStructure(secretKey.Span);
        var publicKey = Shrincs.PublicKeyFromSecretKey(secretKey.Span);
        var capacity = structure.Capacity ?? ulong.MaxValue;

        ulong? counter = null;
        if (capacity > 0)
        {
            try
            {
                // The store commits the claim before it returns: from here on the counter is spent, signed or not.
                counter = await counterStore.ClaimNextAsync(publicKey, capacity, cancellationToken)
                                            .ConfigureAwait(false);
            }
            catch (Exception e) when (e is not OperationCanceledException and not ShrincsStateException)
            {
                throw new ShrincsStateException("The SHRINCS counter store failed to commit a claim", e);
            }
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

        var keyId = Convert.ToHexString(publicKey);
        var accepted = false;
        _highestSigned.AddOrUpdate(keyId,
                                   _ =>
                                   {
                                       accepted = true;
                                       return claimed;
                                   },
                                   (_, highest) =>
                                   {
                                       accepted = claimed > highest;
                                       return accepted ? claimed : highest;
                                   });
        if (!accepted)
            throw new ShrincsStateException(
                $"The SHRINCS counter store returned counter {claimed} again: refusing to reuse a one-time key");

        return new ShrincsSignature(
            Shrincs.Sign(message.Span, context.Span, secretKey.Span, claimed, default, _maxLeaves), claimed);
    }

    /// <inheritdoc/>
    public byte[] SignStateless(ReadOnlySpan<byte> secretKey, ReadOnlySpan<byte> message, ReadOnlySpan<byte> context,
                                byte[]? optRand = null) =>
        Shrincs.Sign(message, context, secretKey, null, optRand, _maxLeaves);

    /// <inheritdoc/>
    public bool Verify(ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> context,
                       ReadOnlySpan<byte> publicKey) =>
        Shrincs.Verify(message, signature, context, publicKey);

    /// <summary>48 bytes from the system's secure random source, for <see cref="GenerateKey"/>.</summary>
    public static byte[] NewSeed() => RandomNumberGenerator.GetBytes(Domain.Crypto.Constants.ShrincsConstants.SeedLen);
}