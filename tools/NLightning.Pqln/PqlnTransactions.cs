using System.Security.Cryptography;
using NBitcoin;

namespace NLightning.Pqln;

using Domain.Onchain.P2mr;
using Infrastructure.Bitcoin.P2mr;

/// <summary>What one output of a commitment is.</summary>
internal sealed record PqlnCommitOutput(string Kind, long Amount, PqlnScripts.Tree Tree, PqlnHtlc? Htlc);

/// <summary>An HTLC-timeout or HTLC-success transaction of a commitment.</summary>
internal sealed record PqlnHtlcTx(Transaction Tx, int Vout, P2mrTreeNode Leaf, byte[] ControlBlock, bool Offered,
                                  TxOut Spent, PqlnHtlc Htlc);

/// <summary>One input of a sweep: a P2MR output spent through a single-signature leaf.</summary>
internal sealed record PqlnSweepInput(string TxId, int Vout, TxOut TxOut, PqlnScripts.Tree Tree, string LeafName,
                                      string Role, uint Sequence, byte[][] Top, int Cltv = 0);

/// <summary>
/// The transactions of a py-pqln channel, built from its state exactly as <c>pqln/channel.py</c> builds them: both
/// sides must produce byte-identical commitments, HTLC transactions and closing transactions, or no signature
/// verifies. "holder" is whose commitment it is, <c>true</c> for ours.
/// </summary>
/// <remarks>
/// Fees are fixed when a transaction is signed, so their weight is computed with 661-byte placeholders for every
/// PQC signature (133 bytes in an ECC leaf): <c>fee = feerate * vsize</c>.
/// </remarks>
internal sealed class PqlnTransactions
{
    public const uint SequenceRbf = 0xfffffffd;
    private const byte SighashAll = 0x01;
    private static readonly Network s_network = Network.RegTest;

    private readonly PqlnChannelData _d;

    public PqlnTransactions(PqlnChannelData data)
    {
        _d = data;
    }

    public string Me => _d.IsOpener ? PqlnParty.Opener : PqlnParty.Accepter;
    public string Them => PqlnParty.Other(Me);

    /// <summary>A public key of ours (<paramref name="local"/>) or of the peer, by role.</summary>
    public byte[] Pub(bool local, string role) => Convert.FromHexString((local ? _d.LocalKeys : _d.RemoteKeys)[role]);

    /// <summary>The blocks the holder waits for its own outputs.</summary>
    public int DelayOf(bool holderIsLocal) => holderIsLocal ? _d.LocalDelay : _d.RemoteDelay;

    public PqlnScripts.Tree Funding() =>
        PqlnScripts.Funding(Pub(true, "funding"), Pub(false, "funding"), Pub(true, "funding_ecc"),
                            Pub(false, "funding_ecc"));

    public TxOut FundingTxOut() => new(Money.Satoshis(_d.FundingSat), new Script(Funding().ScriptPubKey));

    public OutPoint FundingOutPoint() => new(uint256.Parse(_d.FundingTxId), _d.FundingVout);

    /// <summary>The stack for <c>&lt;k1&gt; CHECKSIGVERIFY &lt;k2&gt; CHECKSIG</c>: k2's signature, then k1's.</summary>
    public byte[][] FundingWitness(byte[] localSig, byte[] remoteSig) =>
        PqlnScripts.LocalFirst(Pub(true, "funding"), Pub(false, "funding")) ? [remoteSig, localSig] : [localSig, remoteSig];

    /// <summary>
    /// The BOLT 3 style obscuring factor: the last six bytes of SHA-256 over the opener's and the accepter's SHRINCS
    /// payment keys.
    /// </summary>
    public long Obscure()
    {
        var hash = SHA256.HashData([.. Pub(_d.IsOpener, "payment"), .. Pub(!_d.IsOpener, "payment")]);
        long value = 0;
        foreach (var b in hash.AsSpan(26))
            value = (value << 8) | b;

        return value;
    }

    /// <summary>The commitment number a transaction encodes in its sequence and locktime; null if it is none.</summary>
    public long? CommitmentNumberOf(Transaction tx)
    {
        if (tx.Inputs.Count != 1 || tx.Inputs[0].Sequence.Value >> 24 != 0x80 || tx.LockTime.Value >> 24 != 0x20)
            return null;

        var obscured = ((long)(tx.Inputs[0].Sequence.Value & 0xffffff) << 24) | (tx.LockTime.Value & 0xffffff);
        return obscured ^ Obscure();
    }

    public PqlnScripts.Tree HtlcTree(bool holderIsLocal, PqlnHtlc htlc, byte[] revocationHash)
    {
        var holderParty = holderIsLocal ? Me : Them;
        var paymentHash = Convert.FromHexString(htlc.PaymentHash);
        return htlc.Offerer == holderParty
                   ? PqlnScripts.OfferedHtlc(paymentHash, Pub(holderIsLocal, "htlc"), Pub(!holderIsLocal, "htlc"),
                                             revocationHash, Pub(!holderIsLocal, "revocation"))
                   : PqlnScripts.ReceivedHtlc(paymentHash, htlc.CltvExpiry, Pub(holderIsLocal, "htlc"),
                                              Pub(!holderIsLocal, "htlc"), revocationHash,
                                              Pub(!holderIsLocal, "revocation"));
    }

    public PqlnScripts.Tree DelayedTree(bool holderIsLocal, byte[] revocationHash) =>
        PqlnScripts.ToLocal(Pub(holderIsLocal, "delayed"), DelayOf(holderIsLocal), revocationHash,
                            Pub(!holderIsLocal, "revocation"));

    /// <summary>The fixed fee of the HTLC transaction of <paramref name="htlc"/> on the holder's commitment.</summary>
    public long HtlcTxFee(bool holderIsLocal, PqlnHtlc htlc, byte[] revocationHash)
    {
        var offered = htlc.Offerer == (holderIsLocal ? Me : Them);
        var tree = HtlcTree(holderIsLocal, htlc, revocationHash);
        var leafName = offered ? "timeout" : "success";
        var tx = NewTransaction();
        tx.Inputs.Add(new TxIn(new OutPoint(uint256.Zero, 0)) { Sequence = 0 });
        tx.Outputs.Add(Money.Zero, new Script(DelayedTree(holderIsLocal, revocationHash).ScriptPubKey));
        byte[][] stack = offered
                             ? [new byte[PqlnChannelKeys.PqcSignatureLen], new byte[PqlnChannelKeys.PqcSignatureLen]]
                             : [new byte[PqlnChannelKeys.PqcSignatureLen], new byte[PqlnChannelKeys.PqcSignatureLen], new byte[32]];
        SetWitness(tx, 0, stack, tree, leafName);
        return (long)_d.FeeRate * tx.GetVirtualSize();
    }

    /// <summary>
    /// The commitment number <paramref name="n"/> of the holder for a snapshot, and what each output is, in output
    /// order: untrimmed HTLCs, then to_local and to_remote when above the dust limit, sorted by amount, script and
    /// CLTV. The opener pays the fee.
    /// </summary>
    public (Transaction Tx, List<PqlnCommitOutput> Outputs) Commitment(bool holderIsLocal, long n, PqlnSnapshot snap,
                                                                      byte[] revocationHash)
    {
        var holderParty = holderIsLocal ? Me : Them;
        var counterparty = PqlnParty.Other(holderParty);
        var outputs = new List<(PqlnCommitOutput Output, int Cltv)>();
        foreach (var htlc in snap.Htlcs)
        {
            var amount = htlc.AmountMsat / 1000;
            if (amount - HtlcTxFee(holderIsLocal, htlc, revocationHash) < _d.DustLimit)
                continue; // trimmed: its amount goes to fees

            outputs.Add((new PqlnCommitOutput("htlc", amount, HtlcTree(holderIsLocal, htlc, revocationHash), htlc),
                         htlc.CltvExpiry));
        }

        var localTree = DelayedTree(holderIsLocal, revocationHash);
        var remoteTree = PqlnScripts.ToRemote(Pub(!holderIsLocal, "payment"), Pub(!holderIsLocal, "payment_ecc"));

        var tx = NewTransaction();
        var obscured = n ^ Obscure();
        tx.Inputs.Add(new TxIn(FundingOutPoint()) { Sequence = (0x80u << 24) | (uint)((obscured >> 24) & 0xffffff) });
        tx.LockTime = new LockTime((0x20u << 24) | (uint)(obscured & 0xffffff));

        // The fee is set by the weight with both balance outputs and every untrimmed HTLC.
        foreach (var (output, _) in outputs)
            tx.Outputs.Add(Money.Zero, new Script(output.Tree.ScriptPubKey));
        tx.Outputs.Add(Money.Zero, new Script(localTree.ScriptPubKey));
        tx.Outputs.Add(Money.Zero, new Script(remoteTree.ScriptPubKey));
        var dummy = new byte[PqlnChannelKeys.PqcSignatureLen];
        SetWitness(tx, 0, [dummy, dummy], Funding(), "pqc");
        var fee = (long)_d.FeeRate * tx.GetVirtualSize();

        var holderSat = snap.Balance(holderParty) / 1000;
        var counterpartySat = snap.Balance(counterparty) / 1000;
        var openerSat = snap.OpenerMsat / 1000;
        if (openerSat < fee)
            throw new PqlnProtocolException($"opener cannot pay the commitment fee of {fee} sat");
        if (holderParty == PqlnParty.Opener)
            holderSat -= fee;
        else
            counterpartySat -= fee;

        if (holderSat >= _d.DustLimit)
            outputs.Add((new PqlnCommitOutput("to_local", holderSat, localTree, null), 0));
        if (counterpartySat >= _d.DustLimit)
            outputs.Add((new PqlnCommitOutput("to_remote", counterpartySat, remoteTree, null), 0));

        // A stable sort by (amount, scriptPubKey, cltv), as Python's list.sort with that key.
        var sorted = outputs.OrderBy(o => o, Comparer<(PqlnCommitOutput Output, int Cltv)>.Create((a, b) =>
        {
            var byAmount = a.Output.Amount.CompareTo(b.Output.Amount);
            if (byAmount != 0)
                return byAmount;

            var byScript = a.Output.Tree.ScriptPubKey.AsSpan().SequenceCompareTo(b.Output.Tree.ScriptPubKey);
            return byScript != 0 ? byScript : a.Cltv.CompareTo(b.Cltv);
        })).Select(o => o.Output).ToList();

        tx.Outputs.Clear();
        tx.Inputs[0].WitScript = WitScript.Empty;
        foreach (var output in sorted)
            tx.Outputs.Add(Money.Satoshis(output.Amount), new Script(output.Tree.ScriptPubKey));

        return (tx, sorted);
    }

    public byte[] CommitmentSighash(Transaction tx) => Sighash(tx, [FundingTxOut()], 0, Funding().Leaf("pqc"));

    /// <summary>The HTLC-timeout and HTLC-success transactions of a commitment, by HTLC id.</summary>
    public SortedDictionary<long, PqlnHtlcTx> HtlcTxs(bool holderIsLocal, Transaction commitTx,
                                                     List<PqlnCommitOutput> outputs, byte[] revocationHash)
    {
        var holderParty = holderIsLocal ? Me : Them;
        var result = new SortedDictionary<long, PqlnHtlcTx>();
        var commitTxId = commitTx.GetHash();
        for (var i = 0; i < outputs.Count; i++)
        {
            if (outputs[i].Htlc is not { } htlc)
                continue;

            var offered = htlc.Offerer == holderParty;
            var tx = NewTransaction();
            tx.Inputs.Add(new TxIn(new OutPoint(commitTxId, i)) { Sequence = 0 });
            var fee = HtlcTxFee(holderIsLocal, htlc, revocationHash);
            tx.Outputs.Add(Money.Satoshis(outputs[i].Amount - fee),
                           new Script(DelayedTree(holderIsLocal, revocationHash).ScriptPubKey));
            tx.LockTime = new LockTime(offered ? (uint)htlc.CltvExpiry : 0);
            var leafName = offered ? "timeout" : "success";
            result[htlc.Id] = new PqlnHtlcTx(tx, i, outputs[i].Tree.Leaf(leafName), outputs[i].Tree.ControlBlock(leafName),
                                             offered, commitTx.Outputs[i], htlc);
        }

        return result;
    }

    public static byte[] HtlcSighash(PqlnHtlcTx htlcTx) => Sighash(htlcTx.Tx, [htlcTx.Spent], 0, htlcTx.Leaf);

    /// <summary>
    /// The cooperative close: each party's balance (the opener's less the fee) to its shutdown script, outputs under
    /// the dust limit dropped, sorted by amount and script.
    /// </summary>
    public Transaction ClosingTx(long fee)
    {
        var snap = _d.Snap!;
        var outputs = new List<(long Amount, byte[] Script)>();
        foreach (var party in new[] { PqlnParty.Opener, PqlnParty.Accepter })
        {
            var amount = snap.Balance(party) / 1000 - (party == PqlnParty.Opener ? fee : 0);
            if (amount >= _d.DustLimit)
                outputs.Add((amount, Convert.FromHexString(_d.Shutdown[party])));
        }

        var tx = NewTransaction();
        tx.Inputs.Add(new TxIn(FundingOutPoint()) { Sequence = SequenceRbf });
        foreach (var (amount, script) in outputs.OrderBy(o => o.Amount)
                                                .ThenBy(o => o.Script, Comparer<byte[]>.Create(
                                                            (a, b) => a.AsSpan().SequenceCompareTo(b))))
            tx.Outputs.Add(Money.Satoshis(amount), new Script(script));

        return tx;
    }

    /// <summary>The closing fee through a funding leaf ("pqc" or "ecc"): the weight of the fee-less transaction.</summary>
    public long ClosingFee(string leafName)
    {
        var tx = ClosingTx(0);
        var dummy = new byte[leafName == "pqc" ? PqlnChannelKeys.PqcSignatureLen : PqlnChannelKeys.EccSignatureLen];
        SetWitness(tx, 0, [dummy, dummy], Funding(), leafName);
        return (long)_d.FeeRate * tx.GetVirtualSize();
    }

    public byte[] ClosingSighash(Transaction tx, string leafName) =>
        Sighash(tx, [FundingTxOut()], 0, Funding().Leaf(leafName));

    /// <summary>
    /// An unsigned sweep of P2MR outputs to one script, its fee sized with placeholder signatures, and the signature
    /// message of each input.
    /// </summary>
    public static (Transaction Tx, byte[][] Sighashes) BuildSweep(IReadOnlyList<PqlnSweepInput> inputs,
                                                                 byte[] destinationScript, int feeRate, long dustLimit)
    {
        var tx = NewTransaction();
        foreach (var input in inputs)
            tx.Inputs.Add(new TxIn(new OutPoint(uint256.Parse(input.TxId), input.Vout)) { Sequence = input.Sequence });
        tx.LockTime = new LockTime((uint)inputs.Max(i => i.Cltv));
        var total = inputs.Sum(i => i.TxOut.Value.Satoshi);
        var output = tx.Outputs.Add(Money.Zero, new Script(destinationScript));
        for (var i = 0; i < inputs.Count; i++)
            SetWitness(tx, i, [new byte[PqlnChannelKeys.PqcSignatureLen], .. inputs[i].Top], inputs[i].Tree,
                       inputs[i].LeafName);

        var fee = (long)feeRate * tx.GetVirtualSize();
        if (total - fee < dustLimit)
            throw new InvalidOperationException($"sweep of {total} sat cannot pay its fee of {fee} sat");

        output.Value = Money.Satoshis(total - fee);
        var spent = inputs.Select(i => i.TxOut).ToArray();
        var sighashes = new byte[inputs.Count][];
        for (var i = 0; i < inputs.Count; i++)
        {
            tx.Inputs[i].WitScript = WitScript.Empty;
            sighashes[i] = Sighash(tx, spent, i, inputs[i].Tree.Leaf(inputs[i].LeafName));
        }

        return (tx, sighashes);
    }

    /// <summary>The P2MR signature message with SIGHASH_ALL; <c>key_version</c> 1 in a PQC leaf, 0 in an ECC leaf.</summary>
    public static byte[] Sighash(Transaction tx, TxOut[] spent, int index, P2mrTreeNode leaf) =>
        P2mrSignatureHash.Compute(tx, index, spent, SighashAll, leaf.Hash,
                                  leaf.LeafVersion == P2mrConstants.LeafVersionPqc
                                      ? P2mrConstants.KeyTypeShrincs
                                      : P2mrConstants.EccKeyVersionP521)!;

    /// <summary>Sets the witness of an input: the stack, then the leaf script and its control block.</summary>
    public static void SetWitness(Transaction tx, int index, byte[][] stack, PqlnScripts.Tree tree, string leafName) =>
        tx.Inputs[index].WitScript = new WitScript([.. stack, tree.Leaf(leafName).Script!, tree.ControlBlock(leafName)],
                                                   true);

    public static void SetWitness(Transaction tx, int index, byte[][] stack, P2mrTreeNode leaf, byte[] controlBlock) =>
        tx.Inputs[index].WitScript = new WitScript([.. stack, leaf.Script!, controlBlock], true);

    public static Transaction Parse(string hex) => Transaction.Parse(hex, s_network);

    private static Transaction NewTransaction()
    {
        var tx = Transaction.Create(s_network);
        tx.Version = 2;
        return tx;
    }
}
