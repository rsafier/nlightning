namespace NLightning.Domain.Onchain.P2mr;

/// <summary>
/// A P2MR script tree with its output: the Merkle root is the witness program (<c>OP_2 root</c>), and each leaf
/// is spent with the witness <c>stack... script control_block</c>, where the control block is
/// <c>(leaf_version | 1) || Merkle branch</c>.
/// </summary>
/// <remarks>
/// The constructor refuses what would make the output anyone-can-spend: a tree of a single leaf (its control block
/// has no branch node, and consensus accepts such a spend without running the script), and any leaf that does not
/// pass <see cref="P2mrLeafPolicy"/> (an undefined leaf version, <c>OP_SUCCESSx</c>, an unknown key type).
/// </remarks>
public sealed class P2mrScriptTree
{
    private readonly List<(P2mrTreeNode Leaf, byte[] Branch)> _leaves = [];

    /// <summary>The tree under <paramref name="root"/>.</summary>
    /// <exception cref="ArgumentException">
    /// The root is a leaf, a leaf is deeper than 128, or a leaf does not pass <see cref="P2mrLeafPolicy"/>.
    /// </exception>
    public P2mrScriptTree(P2mrTreeNode root) : this(root, false)
    {
    }

    private P2mrScriptTree(P2mrTreeNode root, bool allowUnsafeLeaves)
    {
        ArgumentNullException.ThrowIfNull(root);
        if (root.IsLeaf)
            throw new ArgumentException("A P2MR tree of a single leaf is anyone-can-spend; use two leaves or more",
                                        nameof(root));

        Root = root;
        Collect(root, []);
        if (allowUnsafeLeaves)
            return;

        foreach (var (leaf, _) in _leaves)
        {
            if (P2mrLeafPolicy.Check(leaf.LeafVersion, leaf.Script) is { } error)
                throw new ArgumentException($"Unsafe P2MR leaf: {error}", nameof(root));
        }
    }

    /// <summary>
    /// A tree whose leaves are <b>not</b> checked against <see cref="P2mrLeafPolicy"/>: for tests and for rebuilding
    /// a tree that already exists on chain. Never build a new output with it.
    /// </summary>
    public static P2mrScriptTree UnsafeWithUncheckedLeaves(P2mrTreeNode root) => new(root, true);

    /// <summary>
    /// A tree over <paramref name="leaves"/> in the given order, as balanced as their number allows (adjacent pairs
    /// are joined level by level; an odd node moves up alone).
    /// </summary>
    public static P2mrScriptTree FromLeaves(IReadOnlyList<P2mrTreeNode> leaves)
    {
        ArgumentNullException.ThrowIfNull(leaves);
        if (leaves.Count < 2)
            throw new ArgumentException("A P2MR tree needs two leaves or more", nameof(leaves));
        if (leaves.Any(l => !l.IsLeaf))
            throw new ArgumentException("Only leaves", nameof(leaves));

        var level = leaves.ToList();
        while (level.Count > 1)
        {
            var next = new List<P2mrTreeNode>((level.Count + 1) / 2);
            for (var i = 0; i + 1 < level.Count; i += 2)
                next.Add(P2mrTreeNode.Branch(level[i], level[i + 1]));
            if (level.Count % 2 == 1)
                next.Add(level[^1]);
            level = next;
        }

        return new P2mrScriptTree(level[0]);
    }

    public P2mrTreeNode Root { get; }

    /// <summary>The 32-byte Merkle root: the witness program.</summary>
    public byte[] MerkleRoot => Root.Hash.ToArray();

    /// <summary>The scriptPubKey <c>OP_2 OP_PUSHBYTES_32 root</c>.</summary>
    public byte[] ScriptPubKey => P2mrScripts.ScriptPubKey(Root.Hash);

    /// <summary>The leaves, left to right.</summary>
    public IReadOnlyList<P2mrTreeNode> Leaves => _leaves.Select(l => l.Leaf).ToList();

    /// <summary>The bech32m address under <paramref name="hrp"/> (<c>tb</c>, <c>bc</c>, <c>bcrt</c>).</summary>
    public string GetAddress(string hrp) => P2mrAddress.Encode(hrp, Root.Hash);

    /// <summary>The control block of a leaf of this tree: <c>(leaf_version | 1) || Merkle branch</c>.</summary>
    /// <exception cref="ArgumentException">The node is not a leaf of this tree.</exception>
    public byte[] GetControlBlock(P2mrTreeNode leaf)
    {
        ArgumentNullException.ThrowIfNull(leaf);
        foreach (var (candidate, branch) in _leaves)
        {
            if (!ReferenceEquals(candidate, leaf))
                continue;

            var control = new byte[1 + branch.Length];
            control[0] = (byte)(leaf.LeafVersion | 1);
            branch.CopyTo(control, 1);
            return control;
        }

        throw new ArgumentException("Not a leaf of this tree", nameof(leaf));
    }

    private void Collect(P2mrTreeNode node, List<byte[]> siblingsFromRoot)
    {
        if (node.IsLeaf)
        {
            if (siblingsFromRoot.Count > P2mrConstants.ControlMaxNodes)
                throw new ArgumentException("A P2MR leaf is at most 128 levels deep");

            // The branch goes from the leaf up: the siblings in reverse.
            var branch = new byte[siblingsFromRoot.Count * P2mrConstants.ControlNodeLen];
            for (var i = 0; i < siblingsFromRoot.Count; i++)
                siblingsFromRoot[siblingsFromRoot.Count - 1 - i].CopyTo(branch, i * P2mrConstants.ControlNodeLen);

            _leaves.Add((node, branch));
            return;
        }

        siblingsFromRoot.Add(node.Right!.Hash);
        Collect(node.Left!, siblingsFromRoot);
        siblingsFromRoot[^1] = node.Left!.Hash;
        Collect(node.Right!, siblingsFromRoot);
        siblingsFromRoot.RemoveAt(siblingsFromRoot.Count - 1);
    }
}