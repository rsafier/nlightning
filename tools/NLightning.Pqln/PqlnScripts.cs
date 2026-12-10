namespace NLightning.Pqln;

using Domain.Onchain.P2mr;

/// <summary>
/// The P2MR script trees of a py-pqln channel (<c>pqln/scripts.py</c> at commit <c>d5737a3</c>), byte for byte: the
/// scripts as its <c>CScript</c> encodes them (small integers as <c>OP_n</c>, other integers as minimal pushes) and
/// the trees in the shape its <c>p2mr_construct</c> builds (a list of two is a branch; a nested list is a subtree).
/// Keys in PQC leaves are 49-byte SHRINCS keys (type 0x01); keys in ECC leaves are 66-byte P-521 keys.
/// </summary>
internal static class PqlnScripts
{
    private const byte OpDrop = 0x75;
    private const byte OpSize = 0x82;
    private const byte OpEqualVerify = 0x88;
    private const byte OpSha256 = 0xa8;
    private const byte OpCheckSig = 0xac;
    private const byte OpCheckSigVerify = 0xad;
    private const byte OpCheckLockTimeVerify = 0xb1;
    private const byte OpCheckSequenceVerify = 0xb2;

    /// <summary>A named tree: the leaves by the names py-pqln gives them.</summary>
    internal sealed class Tree
    {
        private readonly Dictionary<string, P2mrTreeNode> _leaves;

        public Tree(P2mrScriptTree scriptTree, Dictionary<string, P2mrTreeNode> leaves)
        {
            ScriptTree = scriptTree;
            _leaves = leaves;
        }

        public P2mrScriptTree ScriptTree { get; }
        public byte[] ScriptPubKey => ScriptTree.ScriptPubKey;
        public P2mrTreeNode Leaf(string name) => _leaves[name];
        public byte[] ControlBlock(string name) => ScriptTree.GetControlBlock(_leaves[name]);
    }

    /// <summary><c>&lt;k1&gt; CHECKSIGVERIFY &lt;k2&gt; CHECKSIG</c>.</summary>
    public static byte[] Multisig2(byte[] k1, byte[] k2) =>
        new Builder().Push(k1).Op(OpCheckSigVerify).Push(k2).Op(OpCheckSig).ToArray();

    /// <summary>
    /// The funding output: a SHRINCS 2-of-2 leaf and a P-521 2-of-2 leaf, the parties ordered by their SHRINCS
    /// funding keys.
    /// </summary>
    public static Tree Funding(byte[] pqcA, byte[] pqcB, byte[] eccA, byte[] eccB)
    {
        if (pqcB.AsSpan().SequenceCompareTo(pqcA) < 0)
            (pqcA, pqcB, eccA, eccB) = (pqcB, pqcA, eccB, eccA);

        return Two(("pqc", Multisig2(pqcA, pqcB), P2mrConstants.LeafVersionPqc),
                   ("ecc", Multisig2(eccA, eccB), P2mrConstants.LeafVersionEcc));
    }

    /// <summary>Whether <paramref name="pqcLocal"/> is the first key of the funding scripts.</summary>
    public static bool LocalFirst(byte[] pqcLocal, byte[] pqcRemote) => pqcLocal.AsSpan().SequenceCompareTo(pqcRemote) < 0;

    /// <summary>
    /// The holder's balance after <paramref name="delay"/> blocks, or the counterparty's at once with the holder's
    /// per-commitment secret. Also the output of HTLC transactions.
    /// </summary>
    public static Tree ToLocal(byte[] delayedKey, int delay, byte[] revocationHash, byte[] revocationKey) =>
        Two(("delayed", new Builder().Num(delay).Op(OpCheckSequenceVerify).Op(OpDrop).Push(delayedKey).Op(OpCheckSig)
                                     .ToArray(), P2mrConstants.LeafVersionPqc),
            RevokeLeaf(revocationHash, revocationKey));

    public static Tree ToRemote(byte[] paymentKey, byte[] paymentEccKey) =>
        Two(("pqc", new Builder().Push(paymentKey).Op(OpCheckSig).ToArray(), P2mrConstants.LeafVersionPqc),
            ("ecc", new Builder().Push(paymentEccKey).Op(OpCheckSig).ToArray(), P2mrConstants.LeafVersionEcc));

    /// <summary>
    /// An HTLC the holder offered: the counterparty takes it with the preimage, or the holder takes it back through
    /// an HTLC-timeout transaction both signed.
    /// </summary>
    public static Tree OfferedHtlc(byte[] paymentHash, byte[] holderHtlc, byte[] remoteHtlc, byte[] revocationHash,
                                   byte[] revocationKey) =>
        Three(("success", new Builder().Op(OpSize).Num(32).Op(OpEqualVerify).Op(OpSha256).Push(paymentHash)
                                       .Op(OpEqualVerify).Push(remoteHtlc).Op(OpCheckSig).ToArray(),
               P2mrConstants.LeafVersionPqc),
              ("timeout", Multisig2(holderHtlc, remoteHtlc), P2mrConstants.LeafVersionPqc),
              RevokeLeaf(revocationHash, revocationKey));

    /// <summary>
    /// An HTLC offered to the holder: the holder takes it with the preimage through an HTLC-success transaction both
    /// signed, or the counterparty takes it back after <paramref name="cltvExpiry"/>.
    /// </summary>
    public static Tree ReceivedHtlc(byte[] paymentHash, int cltvExpiry, byte[] holderHtlc, byte[] remoteHtlc,
                                    byte[] revocationHash, byte[] revocationKey) =>
        Three(("success", new Builder().Op(OpSize).Num(32).Op(OpEqualVerify).Op(OpSha256).Push(paymentHash)
                                       .Op(OpEqualVerify).Push(holderHtlc).Op(OpCheckSigVerify).Push(remoteHtlc)
                                       .Op(OpCheckSig).ToArray(), P2mrConstants.LeafVersionPqc),
              ("timeout", new Builder().Num(cltvExpiry).Op(OpCheckLockTimeVerify).Op(OpDrop).Push(remoteHtlc)
                                       .Op(OpCheckSig).ToArray(), P2mrConstants.LeafVersionPqc),
              RevokeLeaf(revocationHash, revocationKey));

    /// <summary>A one-key wallet tree as py-pqln's P2MR wallet builds it: a SHRINCS leaf and a P-521 leaf.</summary>
    public static Tree Wallet(byte[] pqcKey, byte[] eccKey) => ToRemote(pqcKey, eccKey);

    private static (string, byte[], byte) RevokeLeaf(byte[] revocationHash, byte[] revocationKey) =>
        ("revoke", new Builder().Op(OpSha256).Push(revocationHash).Op(OpEqualVerify).Push(revocationKey).Op(OpCheckSig)
                                .ToArray(), P2mrConstants.LeafVersionPqc);

    private static Tree Two((string Name, byte[] Script, byte Version) a, (string Name, byte[] Script, byte Version) b)
    {
        var left = P2mrTreeNode.Leaf(a.Version, a.Script);
        var right = P2mrTreeNode.Leaf(b.Version, b.Script);
        return new Tree(new P2mrScriptTree(P2mrTreeNode.Branch(left, right)),
                        new Dictionary<string, P2mrTreeNode> { [a.Name] = left, [b.Name] = right });
    }

    /// <summary><c>[a, [b, c]]</c>: the first leaf one level deep, the other two under a branch.</summary>
    private static Tree Three((string Name, byte[] Script, byte Version) a, (string Name, byte[] Script, byte Version) b,
                              (string Name, byte[] Script, byte Version) c)
    {
        var first = P2mrTreeNode.Leaf(a.Version, a.Script);
        var second = P2mrTreeNode.Leaf(b.Version, b.Script);
        var third = P2mrTreeNode.Leaf(c.Version, c.Script);
        return new Tree(new P2mrScriptTree(P2mrTreeNode.Branch(first, P2mrTreeNode.Branch(second, third))),
                        new Dictionary<string, P2mrTreeNode> { [a.Name] = first, [b.Name] = second, [c.Name] = third });
    }

    /// <summary>Script bytes as the Bitcoin Core test framework's <c>CScript([...])</c> encodes its elements.</summary>
    private sealed class Builder
    {
        private readonly List<byte> _bytes = [];

        public Builder Op(byte opcode)
        {
            _bytes.Add(opcode);
            return this;
        }

        public Builder Push(byte[] data)
        {
            if (data.Length < 0x4c)
            {
                _bytes.Add((byte)data.Length);
            }
            else if (data.Length <= 0xff)
            {
                _bytes.Add(0x4c);
                _bytes.Add((byte)data.Length);
            }
            else
            {
                _bytes.Add(0x4d);
                _bytes.Add((byte)data.Length);
                _bytes.Add((byte)(data.Length >> 8));
            }

            _bytes.AddRange(data);
            return this;
        }

        /// <summary>0 is OP_0, 1 to 16 are OP_1 to OP_16, anything else a minimal little-endian push.</summary>
        public Builder Num(long value)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            if (value == 0)
                return Op(0x00);
            if (value <= 16)
                return Op((byte)(0x50 + value));

            var number = new List<byte>();
            for (var rest = value; rest != 0; rest >>= 8)
                number.Add((byte)(rest & 0xff));
            if ((number[^1] & 0x80) != 0)
                number.Add(0);

            return Push(number.ToArray());
        }

        public byte[] ToArray() => _bytes.ToArray();
    }
}
