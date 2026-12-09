using NBitcoin;

namespace NLightning.Infrastructure.Bitcoin.P2mr;

using Domain.Crypto.Interfaces;
using Domain.Crypto.Models;
using Domain.Onchain.P2mr;

/// <summary>An unspent output of a P2MR script tree.</summary>
/// <param name="TxId">The funding transaction id, as displayed (big-endian hex).</param>
/// <param name="Vout">The output index.</param>
/// <param name="AmountSat">Its value in satoshis.</param>
public sealed record P2mrCoin(string TxId, uint Vout, long AmountSat);

/// <summary>An output to pay.</summary>
/// <param name="ScriptPubKey">The output script.</param>
/// <param name="AmountSat">The value in satoshis.</param>
public sealed record P2mrPayment(byte[] ScriptPubKey, long AmountSat);

/// <summary>A signed P2MR spend.</summary>
/// <param name="Transaction">The serialized transaction, with its witness.</param>
/// <param name="TxId">Its id, as displayed.</param>
/// <param name="VirtualSize">Its virtual size in vbytes.</param>
/// <param name="FeeSat">The fee it pays.</param>
/// <param name="ChangeSat">The change returned to the tree's own output; 0 when there is none.</param>
/// <param name="SignatureSizes">The size of each input's signature, in input order.</param>
public sealed record P2mrSpendResult(byte[] Transaction, string TxId, int VirtualSize, long FeeSat, long ChangeSat,
                                     IReadOnlyList<int> SignatureSizes);

/// <summary>
/// Builds and signs a transaction that spends outputs of one P2MR script tree through a single-key leaf
/// (<c>&lt;key&gt; OP_CHECKSIG</c>) of either leaf version, with change back to the tree (NL-1434). Every input of a
/// PQC leaf consumes one SHRINCS one-time counter, claimed from the counter store before it is signed; the
/// finished transaction is checked with <see cref="P2mrSpendVerifier"/> under the relay policy before it is returned.
/// EXPERIMENTAL: for SHRINCSNET, a prototype test network.
/// </summary>
public sealed class P2mrSpendBuilder
{
    /// <summary>Outputs below this are not created as change: the amount goes to the fee.</summary>
    public const long DustLimitSat = 1_000;

    private const byte SighashAll = 0x01;
    private const uint RbfSequence = 0xfffffffd;

    private readonly IP2mrSigner _signer;
    private readonly IShrincsService _shrincs;
    private readonly P2mrSpendVerifier _verifier;

    public P2mrSpendBuilder(IP2mrSigner signer, IShrincsService shrincs)
    {
        _signer = signer;
        _shrincs = shrincs;
        _verifier = new P2mrSpendVerifier(signer);
    }

    /// <summary>Spends <paramref name="coins"/> through a PQC leaf (key type 0x01, 0x03 or 0x07).</summary>
    /// <param name="tree">The script tree the coins pay to.</param>
    /// <param name="key">The secret keys of the leaf <c>&lt;key&gt; OP_CHECKSIG</c> to spend through.</param>
    /// <param name="coins">The outputs to spend, all of them.</param>
    /// <param name="payments">The outputs to create; the rest, less the fee, returns to the tree.</param>
    /// <param name="feeRateSatPerVb">The fee rate.</param>
    /// <param name="counterStore">The durable SHRINCS counter store: one counter per input is claimed.</param>
    /// <param name="exhaustionPolicy">What to do when the key has no stateful counter left.</param>
    /// <param name="cancellationToken">Ends the wait for the counter store.</param>
    /// <exception cref="InvalidOperationException">Not enough funds, or the signed spend does not verify.</exception>
    public async Task<P2mrSpendResult> BuildPqcAsync(P2mrScriptTree tree, P2mrPqcSigningKey key,
                                                     IReadOnlyList<P2mrCoin> coins,
                                                     IReadOnlyList<P2mrPayment> payments, decimal feeRateSatPerVb,
                                                     IShrincsCounterStore counterStore,
                                                     ShrincsExhaustionPolicy exhaustionPolicy =
                                                         ShrincsExhaustionPolicy.Fail,
                                                     CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(counterStore);
        var leaf = FindLeaf(tree, P2mrConstants.LeafVersionPqc, _signer.GetPublicKey(key));

        // A fee needs the signature sizes before signing, and they depend on the counters: peek them. A concurrent
        // claim only makes a signature a few bytes larger than budgeted.
        var structure = _shrincs.GetStructure(key.ShrincsSecretKey);
        var next = await counterStore.PeekNextAsync(_shrincs.GetPublicKey(key.ShrincsSecretKey), cancellationToken)
                                     .ConfigureAwait(false);
        var eccSize = (key.Secp256K1SecretKey is null ? 0 : P2mrConstants.Secp256K1SignatureLen)
                    + (key.P521SecretKey is null ? 0 : P2mrConstants.P521SignatureLen);
        var sizes = Enumerable.Range(0, coins.Count)
                              .Select(i => eccSize + structure.SignatureLen(next + (ulong)i) + 1).ToList();

        var (transaction, spent, change) = Prepare(tree, leaf, coins, payments, feeRateSatPerVb, sizes);
        var control = tree.GetControlBlock(leaf);
        for (var i = 0; i < transaction.Inputs.Count; i++)
        {
            var sighash = P2mrSignatureHash.Compute(transaction, i, spent, SighashAll, leaf.Hash, key.KeyType)!;
            var signature = await _signer.SignPqcAsync(key, sighash, SighashAll, counterStore, exhaustionPolicy,
                                                       cancellationToken).ConfigureAwait(false);
            transaction.Inputs[i].WitScript = new WitScript(new[] { signature, leaf.Script!, control }, true);
        }

        return Finish(transaction, spent, change, eccDisabled: false);
    }

    /// <summary>Spends <paramref name="coins"/> through an ECC leaf (a 66-byte or 98-byte key).</summary>
    /// <param name="tree">The script tree the coins pay to.</param>
    /// <param name="key">The secret keys of the leaf <c>&lt;key&gt; OP_CHECKSIG</c> to spend through.</param>
    /// <param name="coins">The outputs to spend, all of them.</param>
    /// <param name="payments">The outputs to create; the rest, less the fee, returns to the tree.</param>
    /// <param name="feeRateSatPerVb">The fee rate.</param>
    /// <param name="tripwireTripped">The network's Tripwire is tripped: the ECC leaf version is invalid.</param>
    /// <exception cref="InvalidOperationException">Not enough funds, the Tripwire, or a spend that does not verify.</exception>
    public P2mrSpendResult BuildEcc(P2mrScriptTree tree, P2mrEccSigningKey key, IReadOnlyList<P2mrCoin> coins,
                                    IReadOnlyList<P2mrPayment> payments, decimal feeRateSatPerVb,
                                    bool tripwireTripped = false)
    {
        if (tripwireTripped)
            throw new InvalidOperationException("The Tripwire is tripped: spends through the ECC leaf version are invalid");

        var leaf = FindLeaf(tree, P2mrConstants.LeafVersionEcc, _signer.GetPublicKey(key));
        var size = (key.Secp256K1SecretKey is null ? 0 : P2mrConstants.Secp256K1SignatureLen)
                 + P2mrConstants.P521SignatureLen + 1;
        var (transaction, spent, change) = Prepare(tree, leaf, coins, payments, feeRateSatPerVb,
                                                   Enumerable.Repeat(size, coins.Count).ToList());
        var control = tree.GetControlBlock(leaf);
        for (var i = 0; i < transaction.Inputs.Count; i++)
        {
            var sighash = P2mrSignatureHash.Compute(transaction, i, spent, SighashAll, leaf.Hash, key.KeyVersion)!;
            var signature = _signer.SignEcc(key, sighash, SighashAll);
            transaction.Inputs[i].WitScript = new WitScript(new[] { signature, leaf.Script!, control }, true);
        }

        return Finish(transaction, spent, change, tripwireTripped);
    }

    private static P2mrTreeNode FindLeaf(P2mrScriptTree tree, byte leafVersion, byte[] publicKey)
    {
        ArgumentNullException.ThrowIfNull(tree);
        var script = P2mrScripts.SingleKeyScript(publicKey);
        return tree.Leaves.FirstOrDefault(l => l.LeafVersion == leafVersion && l.Script!.AsSpan().SequenceEqual(script))
            ?? throw new ArgumentException("The tree has no single-key leaf of that key and leaf version");
    }

    /// <summary>The unsigned transaction with its fee settled from the budgeted signature sizes.</summary>
    private static (Transaction Transaction, TxOut[] Spent, long Change) Prepare(
        P2mrScriptTree tree, P2mrTreeNode leaf, IReadOnlyList<P2mrCoin> coins, IReadOnlyList<P2mrPayment> payments,
        decimal feeRateSatPerVb, IReadOnlyList<int> signatureSizes)
    {
        ArgumentNullException.ThrowIfNull(coins);
        ArgumentNullException.ThrowIfNull(payments);
        if (coins.Count == 0)
            throw new ArgumentException("Nothing to spend", nameof(coins));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(feeRateSatPerVb);
        if (payments.Any(p => p.AmountSat < DustLimitSat))
            throw new ArgumentException($"A payment is below the dust limit of {DustLimitSat} sat", nameof(payments));

        var treeScript = new Script(tree.ScriptPubKey);
        var control = tree.GetControlBlock(leaf);
        var transaction = Transaction.Create(Network.RegTest);
        transaction.Version = 2;
        var spent = new TxOut[coins.Count];
        for (var i = 0; i < coins.Count; i++)
        {
            transaction.Inputs.Add(new TxIn(new OutPoint(uint256.Parse(coins[i].TxId), coins[i].Vout))
            {
                Sequence = new Sequence(RbfSequence)
            });
            spent[i] = new TxOut(Money.Satoshis(coins[i].AmountSat), treeScript);
            // A placeholder witness of the budgeted size, for the fee.
            transaction.Inputs[i].WitScript = new WitScript(
                new[] { new byte[signatureSizes[i]], leaf.Script!, control }, true);
        }

        foreach (var payment in payments)
            transaction.Outputs.Add(Money.Satoshis(payment.AmountSat), new Script(payment.ScriptPubKey));

        var total = coins.Sum(c => c.AmountSat);
        var paid = payments.Sum(p => p.AmountSat);

        // With a change output first; without it when the change would be dust.
        var changeOutput = transaction.Outputs.Add(Money.Zero, treeScript);
        var change = total - paid - Fee(transaction, feeRateSatPerVb);
        if (change >= DustLimitSat)
        {
            changeOutput.Value = Money.Satoshis(change);
        }
        else
        {
            transaction.Outputs.Remove(changeOutput);
            change = 0;
            if (total - paid < Fee(transaction, feeRateSatPerVb))
                throw new InvalidOperationException(
                    $"Not enough funds: {total} sat cannot pay {paid} sat and the fee");
        }

        if (transaction.Outputs.Count == 0)
            throw new InvalidOperationException("The transaction has no output: the coins do not cover the fee");

        return (transaction, spent, change);
    }

    private static long Fee(Transaction transaction, decimal feeRateSatPerVb) =>
        (long)Math.Ceiling(transaction.GetVirtualSize() * feeRateSatPerVb);

    private P2mrSpendResult Finish(Transaction transaction, TxOut[] spent, long change, bool eccDisabled)
    {
        for (var i = 0; i < transaction.Inputs.Count; i++)
        {
            var error = _verifier.Verify(transaction, i, spent, standard: true, eccDisabled);
            if (error != P2mrSpendError.None)
                throw new InvalidOperationException($"The signed P2MR spend does not verify: input {i}: {error}");
        }

        var fee = spent.Sum(o => o.Value.Satoshi) - transaction.Outputs.Sum(o => o.Value.Satoshi);
        return new P2mrSpendResult(transaction.ToBytes(), transaction.GetHash().ToString(),
                                   transaction.GetVirtualSize(), fee, change,
                                   transaction.Inputs.Select(i => i.WitScript.Pushes.First().Length).ToList());
    }
}