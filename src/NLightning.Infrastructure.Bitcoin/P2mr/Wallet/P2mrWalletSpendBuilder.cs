using NBitcoin;

namespace NLightning.Infrastructure.Bitcoin.P2mr.Wallet;

using Domain.Crypto.Constants;
using Domain.Crypto.Interfaces;
using Domain.Exceptions;
using Domain.Onchain.P2mr;

/// <summary>How one input is authorized.</summary>
public enum P2mrSpendPath
{
    /// <summary>The SHRINCS-only PQC leaf, with a stateful signature (one counter).</summary>
    Shrincs,

    /// <summary>The SHRINCS-only PQC leaf, with a stateless signature (no counter; 5,777 bytes).</summary>
    ShrincsStateless,

    /// <summary>The hybrid PQC leaf, SHRINCS stateful. Reveals the leaf's P-521 and secp256k1 keys.</summary>
    Hybrid,

    /// <summary>The hybrid PQC leaf, SHRINCS stateless.</summary>
    HybridStateless,

    /// <summary>The ECC leaf. Reveals its keys: every other output of the tree is exposed afterwards.</summary>
    Ecc
}

/// <summary>One input of a wallet spend: the coin, the tree that locks it, its keys and the leaf to use.</summary>
public sealed record P2mrWalletInput(P2mrCoin Coin, P2mrScriptTree Tree, P2mrAddressKeys Keys, P2mrSpendPath Path);

/// <summary>
/// Builds a transaction whose inputs come from several P2MR trees, each signed with its own keys through the leaf
/// its <see cref="P2mrSpendPath"/> names. The counter capacity of every SHRINCS key is checked for all of its inputs
/// before the first counter is claimed, and every input is verified before the transaction is returned.
/// </summary>
public sealed class P2mrWalletSpendBuilder
{
    private const byte SighashAll = 0x01;
    private const uint RbfSequence = 0xfffffffd;

    private readonly IP2mrSigner _signer;
    private readonly IShrincsService _shrincs;
    private readonly P2mrSpendVerifier _verifier;

    public P2mrWalletSpendBuilder(IP2mrSigner signer, IShrincsService shrincs)
    {
        _signer = signer;
        _shrincs = shrincs;
        _verifier = new P2mrSpendVerifier(signer);
    }

    /// <summary>
    /// Builds and signs. <paramref name="changeScript"/> gets what is left after the payments and the fee when that
    /// is not dust; with <paramref name="sendAll"/> there is no change and the single payment's amount is replaced
    /// by everything but the fee.
    /// </summary>
    public async Task<P2mrSpendResult> BuildAsync(IReadOnlyList<P2mrWalletInput> inputs,
                                                  IReadOnlyList<P2mrPayment> payments, byte[] changeScript,
                                                  decimal feeRateSatPerVb, bool sendAll = false,
                                                  bool tripwireTripped = false,
                                                  CancellationToken cancellationToken = default)
    {
        var (transaction, spent, change, leaves) = await PrepareAsync(inputs, payments, changeScript, feeRateSatPerVb,
                                                                     sendAll, tripwireTripped, cancellationToken)
                                                      .ConfigureAwait(false);
        for (var i = 0; i < inputs.Count; i++)
        {
            var (leaf, keyVersion) = leaves[i];
            var sighash = P2mrSignatureHash.Compute(transaction, i, spent, SighashAll, leaf.Hash, keyVersion)!;
            var keys = inputs[i].Keys;
            var signature = inputs[i].Path switch
            {
                P2mrSpendPath.Shrincs => await _signer.SignPqcAsync(keys.Shrincs, sighash, SighashAll,
                                                                   cancellationToken: cancellationToken)
                                                      .ConfigureAwait(false),
                P2mrSpendPath.Hybrid => await _signer.SignPqcAsync(keys.Hybrid, sighash, SighashAll,
                                                                  cancellationToken: cancellationToken)
                                                     .ConfigureAwait(false),
                P2mrSpendPath.ShrincsStateless => _signer.SignPqcStateless(keys.Shrincs, sighash, SighashAll),
                P2mrSpendPath.HybridStateless => _signer.SignPqcStateless(keys.Hybrid, sighash, SighashAll),
                _ => _signer.SignEcc(keys.Ecc, sighash, SighashAll)
            };
            transaction.Inputs[i].WitScript = new WitScript(
                new[] { signature, leaf.Script!, inputs[i].Tree.GetControlBlock(leaf) }, true);
        }

        for (var i = 0; i < transaction.Inputs.Count; i++)
        {
            var error = _verifier.Verify(transaction, i, spent, standard: true, tripwireTripped);
            if (error != P2mrSpendError.None)
                throw new InvalidOperationException($"The signed P2MR spend does not verify: input {i}: {error}");
        }

        return Result(transaction, spent, change);
    }

    /// <summary>The size, fee and change of the spend <see cref="BuildAsync"/> would make. Claims no counter.</summary>
    public async Task<P2mrSpendResult> EstimateAsync(IReadOnlyList<P2mrWalletInput> inputs,
                                                     IReadOnlyList<P2mrPayment> payments, byte[] changeScript,
                                                     decimal feeRateSatPerVb, bool sendAll = false,
                                                     CancellationToken cancellationToken = default)
    {
        var (transaction, spent, change, _) = await PrepareAsync(inputs, payments, changeScript, feeRateSatPerVb,
                                                                sendAll, false, cancellationToken)
                                                 .ConfigureAwait(false);
        return Result(transaction, spent, change);
    }

    private async Task<(Transaction Transaction, TxOut[] Spent, long Change, (P2mrTreeNode Leaf, byte KeyVersion)[] Leaves)>
        PrepareAsync(IReadOnlyList<P2mrWalletInput> inputs, IReadOnlyList<P2mrPayment> payments, byte[] changeScript,
                     decimal feeRateSatPerVb, bool sendAll, bool tripwireTripped, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(payments);
        ArgumentNullException.ThrowIfNull(changeScript);
        if (inputs.Count == 0)
            throw new ArgumentException("Nothing to spend", nameof(inputs));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(feeRateSatPerVb);
        if (sendAll && payments.Count != 1)
            throw new ArgumentException("Sending everything takes exactly one destination", nameof(payments));
        if (!sendAll && payments.Any(p => p.AmountSat < P2mrSpendBuilder.DustLimitSat))
            throw new ArgumentException(
                $"A payment is below the dust limit of {P2mrSpendBuilder.DustLimitSat} sat", nameof(payments));
        if (inputs.Select(i => (i.Coin.TxId, i.Coin.Vout)).Distinct().Count() != inputs.Count)
            throw new ArgumentException("An output is spent twice", nameof(inputs));
        if (tripwireTripped && inputs.Any(i => i.Path == P2mrSpendPath.Ecc))
            throw new InvalidOperationException("The Tripwire is tripped: spends through the ECC leaf version are invalid");

        // Signature sizes for the fee, and the capacity of every stateful key over all of its inputs, before any
        // counter is claimed.
        var nextCounters = new Dictionary<string, (ulong Next, ulong Capacity)>(StringComparer.Ordinal);
        var transaction = Transaction.Create(Network.RegTest);
        transaction.Version = 2;
        var spent = new TxOut[inputs.Count];
        var leaves = new (P2mrTreeNode Leaf, byte KeyVersion)[inputs.Count];
        for (var i = 0; i < inputs.Count; i++)
        {
            var input = inputs[i];
            var (leaf, keyVersion, size) = await DescribeAsync(input, nextCounters, cancellationToken)
                                              .ConfigureAwait(false);
            leaves[i] = (leaf, keyVersion);
            transaction.Inputs.Add(new TxIn(new OutPoint(uint256.Parse(input.Coin.TxId), input.Coin.Vout))
            {
                Sequence = new Sequence(RbfSequence)
            });
            spent[i] = new TxOut(Money.Satoshis(input.Coin.AmountSat), new Script(input.Tree.ScriptPubKey));
            transaction.Inputs[i].WitScript = new WitScript(
                new[] { new byte[size], leaf.Script!, input.Tree.GetControlBlock(leaf) }, true);
        }

        var total = inputs.Sum(i => i.Coin.AmountSat);
        if (sendAll)
        {
            var output = transaction.Outputs.Add(Money.Zero, new Script(payments[0].ScriptPubKey));
            var amount = total - Fee(transaction, feeRateSatPerVb);
            if (amount < P2mrSpendBuilder.DustLimitSat)
                throw new InvalidOperationException($"Not enough funds: {total} sat leave only dust after the fee");

            output.Value = Money.Satoshis(amount);
            return (transaction, spent, 0, leaves);
        }

        foreach (var payment in payments)
            transaction.Outputs.Add(Money.Satoshis(payment.AmountSat), new Script(payment.ScriptPubKey));

        var paid = payments.Sum(p => p.AmountSat);
        var changeOutput = transaction.Outputs.Add(Money.Zero, new Script(changeScript));
        var change = total - paid - Fee(transaction, feeRateSatPerVb);
        if (change >= P2mrSpendBuilder.DustLimitSat)
        {
            changeOutput.Value = Money.Satoshis(change);
        }
        else
        {
            transaction.Outputs.Remove(changeOutput);
            change = 0;
            if (total - paid < Fee(transaction, feeRateSatPerVb))
                throw new InvalidOperationException($"Not enough funds: {total} sat cannot pay {paid} sat and the fee");
        }

        if (transaction.Outputs.Count == 0)
            throw new InvalidOperationException("The transaction has no output: the coins do not cover the fee");

        return (transaction, spent, change, leaves);
    }

    private async Task<(P2mrTreeNode Leaf, byte KeyVersion, int SignatureSize)> DescribeAsync(
        P2mrWalletInput input, Dictionary<string, (ulong Next, ulong Capacity)> nextCounters,
        CancellationToken cancellationToken)
    {
        if (input.Path == P2mrSpendPath.Ecc)
        {
            var eccLeaf = FindLeaf(input.Tree, P2mrConstants.LeafVersionEcc, _signer.GetPublicKey(input.Keys.Ecc));
            return (eccLeaf, input.Keys.Ecc.KeyVersion,
                    P2mrConstants.Secp256K1SignatureLen + P2mrConstants.P521SignatureLen + 1);
        }

        var hybrid = input.Path is P2mrSpendPath.Hybrid or P2mrSpendPath.HybridStateless;
        var key = hybrid ? input.Keys.Hybrid : input.Keys.Shrincs;
        var leaf = FindLeaf(input.Tree, P2mrConstants.LeafVersionPqc, _signer.GetPublicKey(key));
        var eccSize = hybrid ? P2mrConstants.Secp256K1SignatureLen + P2mrConstants.P521SignatureLen : 0;
        if (input.Path is P2mrSpendPath.ShrincsStateless or P2mrSpendPath.HybridStateless)
            return (leaf, key.KeyType, eccSize + ShrincsConstants.StatelessSignatureLen + 1);

        var secret = key.GetShrincsSecretKey();
        var id = Convert.ToHexString(_shrincs.GetPublicKey(secret));
        if (!nextCounters.TryGetValue(id, out var state))
        {
            var next = await _shrincs.PeekNextCounterAsync(secret, cancellationToken).ConfigureAwait(false);
            state = (next, _shrincs.GetStructure(secret).Capacity ?? ulong.MaxValue);
        }

        if (state.Next >= state.Capacity)
            throw new ShrincsStateException(
                "A SHRINCS key has no one-time signature left for every input it must sign: nothing was signed");

        nextCounters[id] = (state.Next + 1, state.Capacity);
        return (leaf, key.KeyType, eccSize + _shrincs.GetStructure(secret).SignatureLen(state.Next) + 1);
    }

    private static P2mrTreeNode FindLeaf(P2mrScriptTree tree, byte leafVersion, byte[] publicKey)
    {
        var script = P2mrScripts.SingleKeyScript(publicKey);
        return tree.Leaves.FirstOrDefault(l => l.LeafVersion == leafVersion && l.Script!.AsSpan().SequenceEqual(script))
            ?? throw new ArgumentException("The tree has no single-key leaf of that key and leaf version");
    }

    private static long Fee(Transaction transaction, decimal feeRateSatPerVb) =>
        (long)Math.Ceiling(transaction.GetVirtualSize() * feeRateSatPerVb);

    private static P2mrSpendResult Result(Transaction transaction, TxOut[] spent, long change)
    {
        var fee = spent.Sum(o => o.Value.Satoshi) - transaction.Outputs.Sum(o => o.Value.Satoshi);
        return new P2mrSpendResult(transaction.ToBytes(), transaction.GetHash().ToString(),
                                   transaction.GetVirtualSize(), fee, change,
                                   transaction.Inputs.Select(i => i.WitScript.Pushes.First().Length).ToList());
    }
}