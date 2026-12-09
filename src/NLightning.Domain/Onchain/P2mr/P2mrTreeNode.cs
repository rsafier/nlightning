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

    /// <summary>A leaf.</summary>
    /// <exception cref="ArgumentException">The leaf version has its lowest bit set.</exception>
    public static P2mrTreeNode Leaf(byte leafVersion, byte[] script)
    {
        ArgumentNullException.ThrowIfNull(script);
        if ((leafVersion & 1) != 0)
            throw new ArgumentException("The lowest bit of a leaf version is not set", nameof(leafVersion));

        return new P2mrTreeNode(leafVersion, script.ToArray());
    }

    /// <summary>A branch over two nodes.</summary>
    public static P2mrTreeNode Branch(P2mrTreeNode left, P2mrTreeNode right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        return new P2mrTreeNode(left, right);
    }
}