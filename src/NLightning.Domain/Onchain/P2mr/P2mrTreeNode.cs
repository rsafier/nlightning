namespace NLightning.Domain.Onchain.P2mr;

/// <summary>
/// A node of a P2MR script tree: a leaf (a script under a leaf version) or a branch over two nodes.
/// </summary>
public sealed class P2mrTreeNode
{
    private P2mrTreeNode(byte leafVersion, byte[] script)
    {
        LeafVersion = leafVersion;
        Script = script;
        Hash = P2mrMerkle.LeafHash(leafVersion, script);
    }

    private P2mrTreeNode(P2mrTreeNode left, P2mrTreeNode right)
    {
        Left = left;
        Right = right;
        Hash = P2mrMerkle.BranchHash(left.Hash, right.Hash);
    }

    /// <summary>The leaf version; 0 for a branch.</summary>
    public byte LeafVersion { get; }

    /// <summary>The leaf script; null for a branch.</summary>
    public byte[]? Script { get; }

    public P2mrTreeNode? Left { get; }
    public P2mrTreeNode? Right { get; }

    /// <summary>The leaf hash or branch hash.</summary>
    public byte[] Hash { get; }

    public bool IsLeaf => Script is not null;

    /// <summary>A PQC leaf <c>&lt;key&gt; OP_CHECKSIG</c> for a typed key (0x01, 0x03 or 0x07 with its exact size).</summary>
    /// <exception cref="ArgumentException">Not a key the PQC leaf version checks signatures for.</exception>
    public static P2mrTreeNode PqcLeaf(byte[] publicKey) => SingleKeyLeaf(P2mrConstants.LeafVersionPqc, publicKey);

    /// <summary>An ECC leaf <c>&lt;key&gt; OP_CHECKSIG</c> for a 66-byte or 98-byte key.</summary>
    /// <exception cref="ArgumentException">Not a key the ECC leaf version checks signatures for.</exception>
    public static P2mrTreeNode EccLeaf(byte[] publicKey) => SingleKeyLeaf(P2mrConstants.LeafVersionEcc, publicKey);

    /// <summary>
    /// A leaf of the PQC (0xc2) or ECC (0xc4) leaf version whose script passes <see cref="P2mrLeafPolicy"/>: no
    /// <c>OP_SUCCESSx</c>, and every key handed to a signature opcode of a known type and size.
    /// </summary>
    /// <exception cref="ArgumentException">The leaf would be anyone-can-spend or unspendable.</exception>
    public static P2mrTreeNode Leaf(byte leafVersion, byte[] script)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (P2mrLeafPolicy.Check(leafVersion, script) is { } error)
            throw new ArgumentException($"Unsafe P2MR leaf: {error}", nameof(script));

        return new P2mrTreeNode(leafVersion, script.ToArray());
    }

    /// <summary>
    /// A leaf of <b>any</b> version and script, unchecked. Consensus accepts every spend of an undefined leaf
    /// version, of a script with <c>OP_SUCCESSx</c> and of an unknown key type without checking a signature, so
    /// an output built with such a leaf can be taken by anyone. Only for tests and for rebuilding a tree that
    /// already exists on chain; <see cref="P2mrScriptTree"/> still refuses it unless told to skip its check.
    /// </summary>
    public static P2mrTreeNode UnsafeLeafOfAnyVersion(byte leafVersion, byte[] script)
    {
        ArgumentNullException.ThrowIfNull(script);
        if ((leafVersion & 1) != 0)
            throw new ArgumentException("The lowest bit of a leaf version is not set", nameof(leafVersion));

        return new P2mrTreeNode(leafVersion, script.ToArray());
    }

    private static P2mrTreeNode SingleKeyLeaf(byte leafVersion, byte[] publicKey)
    {
        ArgumentNullException.ThrowIfNull(publicKey);
        if (P2mrLeafPolicy.CheckKey(leafVersion, publicKey) is { } error)
            throw new ArgumentException($"Unsafe P2MR leaf: {error}", nameof(publicKey));

        return new P2mrTreeNode(leafVersion, P2mrScripts.SingleKeyScript(publicKey));
    }

    /// <summary>A branch over two nodes.</summary>
    public static P2mrTreeNode Branch(P2mrTreeNode left, P2mrTreeNode right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return new P2mrTreeNode(left, right);
    }
}