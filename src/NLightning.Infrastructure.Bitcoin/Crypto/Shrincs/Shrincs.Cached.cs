using System.Security.Cryptography;

namespace NLightning.Infrastructure.Bitcoin.Crypto.Shrincs;

using Domain.Crypto.Models;

/// <summary>
/// The tree builders behind <see cref="ShrincsTreeCache"/> (NL-1437): they compute the same public nodes as the
/// recursive functions of the specification, level by level and on several threads, and keep them. A builder copies
/// the secret seed once for its worker threads and wipes the copy before it returns; everything it returns is a
/// public node.
/// </summary>
internal static partial class Shrincs
{
    internal const int StructureOffsetInSecretKey = StructureOffset;

    internal static ReadOnlySpan<byte> SkSeed(ReadOnlySpan<byte> secretKey) => secretKey.Slice(SkSeedOffset, N);

    internal static ReadOnlySpan<byte> SlRoot(ReadOnlySpan<byte> secretKey) => secretKey.Slice(SlRootOffset, N);

    internal static ReadOnlySpan<byte> SfRoot(ReadOnlySpan<byte> secretKey) => secretKey.Slice(SfRootOffset, N);

    /// <summary>Key generation that keeps the trees it computes anyway.</summary>
    private static void KeyGenCached(ShrincsHasher hasher, ReadOnlySpan<byte> skSeed, ShrincsStructure structure,
                                     byte[] secretKey, ShrincsTreeCache cache)
    {
        var statelessTop = BuildStatelessTop(hasher, skSeed, cache.Parallelism);
        statelessTop[^1].CopyTo(secretKey, SlRootOffset);
        structure.ToBytes().CopyTo(secretKey, StructureOffset);

        if (structure.Capacity == 0)
        {
            // No stateful leaf: the root is a single one-time public key nothing signs with.
            FxmssNode(hasher, skSeed, 0, FxmssHeight, structure.IsBalanced, structure.Depth,
                      secretKey.AsSpan(SfRootOffset, N));
            cache.Store(secretKey, null, statelessTop);
            return;
        }

        var tree = BuildStatefulTree(hasher, skSeed, structure, cache);
        tree.Root.CopyTo(secretKey.AsSpan(SfRootOffset, N));
        cache.Store(secretKey, tree, statelessTop);
    }

    /// <summary>The node levels of the top XMSS tree of the stateless hypertree (layer 4, tree 0).</summary>
    internal static byte[][] BuildStatelessTop(ShrincsHasher hasher, ReadOnlySpan<byte> skSeed,
                                               ParallelOptions parallel) =>
        BuildXmssLevels(hasher, skSeed, SphxLayerCount - 1, 0, parallel);

    /// <summary>
    /// Every node of one XMSS tree of the hypertree: level 0 the WOTS-TW public keys, level 9 the root.
    /// </summary>
    private static byte[][] BuildXmssLevels(ShrincsHasher hasher, ReadOnlySpan<byte> skSeed, byte layer, ulong tree,
                                            ParallelOptions parallel)
    {
        var levels = new byte[SphxXmssHeight + 1][];
        var leaves = levels[0] = new byte[XmssLeaves * N];
        var seed = skSeed.ToArray();
        try
        {
            Parallel.For(0, XmssLeaves, parallel,
                         i => WotsTwPubkeyGen(hasher, seed, layer, tree, (uint)i, leaves.AsSpan(i * N, N)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }

        for (var height = 1; height <= SphxXmssHeight; height++)
        {
            var below = levels[height - 1];
            var level = levels[height] = new byte[(XmssLeaves >> height) * N];
            for (var i = 0; i < XmssLeaves >> height; i++)
                hasher.Hash2(ShrincsAdrs.XmssTree(layer, tree, (uint)height, (uint)i), below.AsSpan(2 * i * N, N),
                             below.AsSpan((2 * i + 1) * N, N), level.AsSpan(i * N, N));
        }

        return levels;
    }

    private static void XmssRootAndPathFromLevels(byte[][] levels, uint keypair, Span<byte> root, Span<byte> path)
    {
        for (var height = 0; height < SphxXmssHeight; height++)
            levels[height].AsSpan((int)((keypair >> height) ^ 1) * N, N).CopyTo(path.Slice(height * N, N));

        levels[SphxXmssHeight].CopyTo(root);
    }

    /// <summary>The public nodes of a stateful tree with at least one leaf.</summary>
    internal static ShrincsTreeCache.StatefulTree BuildStatefulTree(ShrincsHasher hasher, ReadOnlySpan<byte> skSeed,
                                                                    ShrincsStructure structure,
                                                                    ShrincsTreeCache cache)
    {
        var seed = skSeed.ToArray();
        try
        {
            return structure.IsBalanced
                       ? BuildBalancedTop(hasher, seed, structure.Depth, cache.SubtreeHeightFor(structure.Depth),
                                          cache.Parallelism)
                       : BuildUnbalanced(hasher, seed, structure.Depth, cache.Parallelism);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }
    }

    private static ShrincsTreeCache.StatefulTree BuildUnbalanced(ShrincsHasher hasher, byte[] seed, byte depth,
                                                                 ParallelOptions parallel)
    {
        // Leaf c is the right child at depth c + 1 for c < depth, and the node of index 0 at the bottom for depth.
        var leaves = new byte[(depth + 1) * N];
        Parallel.For(0, depth + 1, parallel, c =>
        {
            if (c == depth)
                WotsCPubkeyGen(hasher, seed, (byte)(FxmssHeight - depth), 0, false, depth, leaves.AsSpan(c * N, N));
            else
                WotsCPubkeyGen(hasher, seed, (byte)(FxmssHeight - 1 - c), 1, false, depth, leaves.AsSpan(c * N, N));
        });

        var spine = new byte[(depth + 1) * N];
        leaves.AsSpan(depth * N, N).CopyTo(spine.AsSpan(depth * N, N));
        for (var j = depth - 1; j >= 0; j--)
            hasher.Hash2(ShrincsAdrs.FxmssTree((byte)(FxmssHeight - j), 0), spine.AsSpan((j + 1) * N, N),
                         leaves.AsSpan(j * N, N), spine.AsSpan(j * N, N));

        return new ShrincsTreeCache.StatefulTree(depth, leaves, spine);
    }

    private static ShrincsTreeCache.StatefulTree BuildBalancedTop(ShrincsHasher hasher, byte[] seed, byte depth,
                                                                  int subtreeHeight, ParallelOptions parallel)
    {
        var topDepth = depth - subtreeHeight;
        var top = new byte[topDepth + 1][];
        var subtreeCount = 1L << topDepth;
        var roots = top[topDepth] = new byte[checked(subtreeCount * N)];
        var leafCount = 1 << subtreeHeight;
        var leafHeight = (byte)(FxmssHeight - depth);

        // One bottom subtree per iteration: its leaves, folded in place to its root.
        void Fold(long subtree, byte[] scratch)
        {
            var first = (ulong)subtree << subtreeHeight;
            for (var j = 0; j < leafCount; j++)
                WotsCPubkeyGen(hasher, seed, leafHeight, first + (ulong)j, true, depth, scratch.AsSpan(j * N, N));

            for (var relative = subtreeHeight - 1; relative >= 0; relative--)
            {
                var height = (byte)(FxmssHeight - (topDepth + relative));
                var firstIndex = (ulong)subtree << relative;
                for (var i = 0; i < 1 << relative; i++)
                    hasher.Hash2(ShrincsAdrs.FxmssTree(height, firstIndex + (ulong)i), scratch.AsSpan(2 * i * N, N),
                                 scratch.AsSpan((2 * i + 1) * N, N), scratch.AsSpan(i * N, N));
            }

            scratch.AsSpan(0, N).CopyTo(roots.AsSpan(checked((int)subtree * N), N));
        }

        if (subtreeCount == 1)
        {
            // One subtree is the whole tree: its leaves are the parallel unit.
            BuildSubtree(hasher, seed, depth, subtreeHeight, 0, parallel).Levels[0].CopyTo(roots, 0);
        }
        else
        {
            Parallel.For(0L, subtreeCount, parallel, () => new byte[leafCount * N], (subtree, _, scratch) =>
            {
                Fold(subtree, scratch);
                return scratch;
            }, _ => { });
        }

        for (var t = topDepth - 1; t >= 0; t--)
        {
            var below = top[t + 1];
            var level = top[t] = new byte[(1L << t) * N];
            var height = (byte)(FxmssHeight - t);
            for (var i = 0; i < 1 << t; i++)
                hasher.Hash2(ShrincsAdrs.FxmssTree(height, (ulong)i), below.AsSpan(2 * i * N, N),
                             below.AsSpan((2 * i + 1) * N, N), level.AsSpan(i * N, N));
        }

        return new ShrincsTreeCache.StatefulTree(depth, subtreeHeight, top);
    }

    /// <summary>
    /// Every node of the bottom subtree <paramref name="index"/> of a balanced tree: level 0 its root (the node of
    /// that index at depth <c>depth - subtreeHeight</c>), level <c>subtreeHeight</c> its one-time public keys.
    /// </summary>
    internal static ShrincsTreeCache.Subtree BuildSubtree(ShrincsHasher hasher, ReadOnlySpan<byte> skSeed, byte depth,
                                                          int subtreeHeight, ulong index, ParallelOptions parallel)
    {
        var topDepth = depth - subtreeHeight;
        var levels = new byte[subtreeHeight + 1][];
        var leafCount = 1 << subtreeHeight;
        var leaves = levels[subtreeHeight] = new byte[leafCount * N];
        var leafHeight = (byte)(FxmssHeight - depth);
        var first = index << subtreeHeight;
        var seed = skSeed.ToArray();
        try
        {
            Parallel.For(0, leafCount, parallel,
                         j => WotsCPubkeyGen(hasher, seed, leafHeight, first + (ulong)j, true, depth,
                                             leaves.AsSpan(j * N, N)));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
        }

        for (var relative = subtreeHeight - 1; relative >= 0; relative--)
        {
            var below = levels[relative + 1];
            var level = levels[relative] = new byte[(1 << relative) * N];
            var height = (byte)(FxmssHeight - (topDepth + relative));
            var firstIndex = index << relative;
            for (var i = 0; i < 1 << relative; i++)
                hasher.Hash2(ShrincsAdrs.FxmssTree(height, firstIndex + (ulong)i), below.AsSpan(2 * i * N, N),
                             below.AsSpan((2 * i + 1) * N, N), level.AsSpan(i * N, N));
        }

        return new ShrincsTreeCache.Subtree(index, levels);
    }
}
