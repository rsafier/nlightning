namespace NLightning.Infrastructure.Bitcoin.Crypto.Shrincs;

using Domain.Crypto.Models;

/// <summary>
/// The public tree nodes of SHRINCS keys, kept in memory so that a stateful signature costs its one-time signature
/// and a read of the authentication path instead of the whole tree (NL-1437). Thread-safe.
/// </summary>
/// <remarks>
/// <para>
/// <b>Only public nodes.</b> Every cached value is a node of a Merkle tree whose root is in the public key: a
/// one-time public key or a hash of two nodes. No seed, no chain value below a chain's end and no counter is kept.
/// </para>
/// <para>
/// <b>Never authoritative.</b> The cache knows nothing about which counters were used: the counter store decides,
/// and the cache only answers "which nodes authenticate this leaf". An entry is checked against the roots stored in
/// the secret key when it is built, dropping it is always safe, and a signature made with it is verified before it
/// is returned.
/// </para>
/// <para>
/// A balanced tree of depth <c>d</c> keeps the nodes of depths <c>0 .. d - k</c> (the "top", 32 bytes per bottom
/// subtree) and the full nodes of the bottom subtrees of height <c>k</c> it signed in last. An unbalanced tree keeps
/// its <c>depth + 1</c> leaves and its spine. The top layer of the stateless hypertree (one XMSS tree of 512
/// one-time keys, fixed per key) is kept too.
/// </para>
/// </remarks>
internal sealed class ShrincsTreeCache
{
    private const int N = ShrincsHasher.N;

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly Lock _lock = new();
    private readonly Dictionary<string, BuildGate> _buildGates = new(StringComparer.Ordinal);
    private readonly long _maxBytes;
    private readonly int _subtreeHeight;
    private readonly int _maxSubtrees;
    private long _clock;
    private long _totalBytes;

    public ShrincsTreeCache(ShrincsTreeCacheOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxBytes);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.SubtreeHeight, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(options.SubtreeHeight, 20);
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxSubtreesPerKey, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxDegreeOfParallelism);

        _maxBytes = options.MaxBytes;
        _subtreeHeight = options.SubtreeHeight;
        _maxSubtrees = options.MaxSubtreesPerKey;
        Parallelism = new ParallelOptions
        {
            MaxDegreeOfParallelism = options.MaxDegreeOfParallelism == 0
                                         ? Environment.ProcessorCount
                                         : options.MaxDegreeOfParallelism
        };
    }

    /// <summary>How trees are built.</summary>
    public ParallelOptions Parallelism { get; }

    /// <summary>The bytes of all cached nodes.</summary>
    public long TotalBytes
    {
        get
        {
            lock (_lock)
                return _totalBytes;
        }
    }

    /// <summary>The number of keys with cached nodes.</summary>
    public int Count
    {
        get
        {
            lock (_lock)
                return _entries.Count;
        }
    }

    /// <summary>Counts trees and subtrees computed from a seed (for tests and benchmarks).</summary>
    public long Builds => Interlocked.Read(ref _builds);

    private long _builds;

    /// <summary>Drops everything. Always safe.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _entries.Clear();
            _totalBytes = 0;
        }
    }

    /// <summary>Drops one key's nodes. Always safe.</summary>
    public void Remove(ReadOnlySpan<byte> secretKey)
    {
        var id = KeyId(secretKey);
        lock (_lock)
        {
            if (_entries.Remove(id, out var entry))
                _totalBytes -= entry.Bytes;
        }
    }

    /// <summary>
    /// The height of the bottom subtrees of a balanced tree of <paramref name="depth"/>: the configured height,
    /// raised until the top fits a quarter of the budget.
    /// </summary>
    internal int SubtreeHeightFor(int depth)
    {
        var k = Math.Min(depth, _subtreeHeight);
        while (k < depth && TopBytes(depth, k) > _maxBytes / 4)
            k++;

        return k;
    }

    private static long TopBytes(int depth, int k) => ((2L << (depth - k)) - 1) * N;

    /// <summary>Stores the trees key generation computed anyway.</summary>
    public void Store(ReadOnlySpan<byte> secretKey, StatefulTree? stateful, byte[][]? statelessTop)
    {
        var id = KeyId(secretKey);
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out var entry))
                _entries[id] = entry = new Entry();

            entry.Stateful ??= stateful;
            entry.StatelessTop ??= statelessTop;
            Account(id, entry);
        }
    }

    /// <summary>
    /// Writes the authentication path of the leaf <paramref name="counter"/> selects into <paramref name="auth"/>
    /// (one node per level, from the leaf up), building what is missing from the seed. False when the key's trees
    /// do not hash to the root in its secret key or cannot be cached: the caller then computes the path itself.
    /// </summary>
    public bool TryWriteAuthPath(ShrincsHasher hasher, ReadOnlySpan<byte> secretKey, ShrincsStructure structure,
                                 ulong counter, Span<byte> auth)
    {
        // A budget of nothing keeps nothing: building the whole tree for one path would cost more than the path
        if (_maxBytes == 0 || structure.Capacity is not { } capacity || counter >= capacity)
            return false;

        var id = KeyId(secretKey);
        var tree = Lookup(id)?.Stateful;
        if (tree is null)
        {
            // One build per key at a time; other keys build beside it
            var gate = EnterBuild(id);
            try
            {
                lock (gate)
                {
                    tree = Lookup(id)?.Stateful;
                    if (tree is null)
                    {
                        tree = Shrincs.BuildStatefulTree(hasher, Shrincs.SkSeed(secretKey), structure, this);
                        Interlocked.Increment(ref _builds);
                        if (!tree.Root.SequenceEqual(Shrincs.SfRoot(secretKey)))
                            return false;

                        Store(secretKey, tree, null);
                    }
                }
            }
            finally
            {
                LeaveBuild(id, gate);
            }
        }

        if (!tree.IsBalanced)
        {
            tree.WriteUnbalancedPath(counter, auth);
            return true;
        }

        var subtree = tree.FindSubtree(counter >> tree.SubtreeHeight);
        if (subtree is null)
        {
            lock (tree)
            {
                subtree = tree.FindSubtree(counter >> tree.SubtreeHeight);
                if (subtree is null)
                {
                    subtree = Shrincs.BuildSubtree(hasher, Shrincs.SkSeed(secretKey), tree.Depth, tree.SubtreeHeight,
                                                   counter >> tree.SubtreeHeight, Parallelism);
                    Interlocked.Increment(ref _builds);
                    if (!subtree.Levels[0].AsSpan().SequenceEqual(tree.SubtreeRoot(subtree.Index)))
                    {
                        Remove(secretKey);
                        return false;
                    }

                    tree.AddSubtree(subtree, _maxSubtrees);
                }
            }

            lock (_lock)
            {
                if (_entries.TryGetValue(id, out var entry) && ReferenceEquals(entry.Stateful, tree))
                    Account(id, entry);
            }
        }

        tree.WriteBalancedPath(subtree, counter, auth);
        return true;
    }

    /// <summary>
    /// The node levels of the top XMSS tree of the stateless hypertree (level 0 the 512 one-time public keys, level
    /// 9 the root), or null when they do not hash to the root in the secret key.
    /// </summary>
    public byte[][]? GetStatelessTop(ShrincsHasher hasher, ReadOnlySpan<byte> secretKey)
    {
        if (_maxBytes == 0)
            return null;

        var id = KeyId(secretKey);
        var top = Lookup(id)?.StatelessTop;
        if (top is not null)
            return top;

        var gate = EnterBuild(id);
        try
        {
            lock (gate)
            {
                top = Lookup(id)?.StatelessTop;
                if (top is not null)
                    return top;

                top = Shrincs.BuildStatelessTop(hasher, Shrincs.SkSeed(secretKey), Parallelism);
                Interlocked.Increment(ref _builds);
                if (!top[^1].AsSpan().SequenceEqual(Shrincs.SlRoot(secretKey)))
                    return null;

                Store(secretKey, null, top);
                return top;
            }
        }
        finally
        {
            LeaveBuild(id, gate);
        }
    }

    /// <summary>The build lock of one key, kept only while someone builds or waits to build that key.</summary>
    internal object EnterBuild(string id)
    {
        lock (_lock)
        {
            if (!_buildGates.TryGetValue(id, out var gate))
                _buildGates[id] = gate = new BuildGate();
            gate.Users++;
            return gate;
        }
    }

    internal void LeaveBuild(string id, object entered)
    {
        var gate = (BuildGate)entered;
        lock (_lock)
        {
            if (--gate.Users == 0)
                _buildGates.Remove(id);
        }
    }

    private sealed class BuildGate
    {
        public int Users;
    }

    private Entry? Lookup(string id)
    {
        lock (_lock)
        {
            if (!_entries.TryGetValue(id, out var entry))
                return null;

            entry.LastUse = ++_clock;
            return entry;
        }
    }

    /// <summary>Recounts an entry and evicts the least recently used keys over the budget. Under the lock.</summary>
    private void Account(string id, Entry entry)
    {
        _totalBytes -= entry.Bytes;
        entry.Bytes = (entry.Stateful?.Bytes ?? 0) + (entry.StatelessTop?.Sum(level => (long)level.Length) ?? 0);
        entry.LastUse = ++_clock;
        _totalBytes += entry.Bytes;

        while (_totalBytes > _maxBytes && _entries.Count > 0)
        {
            var oldest = _entries.Where(pair => pair.Key != id).OrderBy(pair => pair.Value.LastUse)
                                 .Select(pair => pair.Key).FirstOrDefault() ?? id;
            _totalBytes -= _entries[oldest].Bytes;
            _entries.Remove(oldest);
        }
    }

    /// <summary>The whole secret key's public half and structure name its trees.</summary>
    internal static string KeyId(ReadOnlySpan<byte> secretKey) =>
        Convert.ToHexString(Shrincs.PublicKeyFromSecretKey(secretKey))
      + Convert.ToHexString(secretKey.Slice(Shrincs.StructureOffsetInSecretKey, 2));

    private sealed class Entry
    {
        public StatefulTree? Stateful;
        public byte[][]? StatelessTop;
        public long Bytes;
        public long LastUse;
    }

    /// <summary>The nodes of one bottom subtree: level 0 its root, level <c>r</c> its <c>2^r</c> nodes.</summary>
    internal sealed record Subtree(ulong Index, byte[][] Levels);

    /// <summary>The cached public nodes of one stateful tree.</summary>
    internal sealed class StatefulTree
    {
        private readonly List<Subtree> _subtrees = [];
        private readonly byte[][] _top;
        private readonly byte[] _leaves;
        private readonly byte[] _spine;

        /// <summary>A balanced tree: <paramref name="top"/>[t] holds the nodes of depth t.</summary>
        public StatefulTree(byte depth, int subtreeHeight, byte[][] top)
        {
            IsBalanced = true;
            Depth = depth;
            SubtreeHeight = subtreeHeight;
            _top = top;
            _leaves = _spine = [];
        }

        /// <summary>
        /// An unbalanced tree: leaf <c>c</c> is the one counter <c>c</c> selects, spine node <c>j</c> the node of
        /// index 0 at depth <c>j</c> (the root is 0, the last leaf is <c>depth</c>).
        /// </summary>
        public StatefulTree(byte depth, byte[] leaves, byte[] spine)
        {
            Depth = depth;
            _top = [];
            _leaves = leaves;
            _spine = spine;
        }

        public bool IsBalanced { get; }
        public byte Depth { get; }
        public int SubtreeHeight { get; }

        public ReadOnlySpan<byte> Root => IsBalanced ? _top[0] : _spine.AsSpan(0, N);

        public long Bytes
        {
            get
            {
                long bytes = _leaves.Length + _spine.Length;
                foreach (var level in _top)
                    bytes += level.Length;
                lock (_subtrees)
                {
                    foreach (var subtree in _subtrees)
                        foreach (var level in subtree.Levels)
                            bytes += level.Length;
                }

                return bytes;
            }
        }

        public ReadOnlySpan<byte> SubtreeRoot(ulong index) => _top[^1].AsSpan(checked((int)index * N), N);

        public Subtree? FindSubtree(ulong index)
        {
            lock (_subtrees)
            {
                for (var i = _subtrees.Count - 1; i >= 0; i--)
                {
                    if (_subtrees[i].Index != index)
                        continue;

                    var found = _subtrees[i];
                    if (i != _subtrees.Count - 1)
                    {
                        _subtrees.RemoveAt(i);
                        _subtrees.Add(found);
                    }

                    return found;
                }
            }

            return null;
        }

        public void AddSubtree(Subtree subtree, int max)
        {
            lock (_subtrees)
            {
                _subtrees.Add(subtree);
                while (_subtrees.Count > max)
                    _subtrees.RemoveAt(0);
            }
        }

        public void WriteBalancedPath(Subtree subtree, ulong counter, Span<byte> auth)
        {
            var topDepth = Depth - SubtreeHeight;
            for (var level = 0; level < Depth; level++)
            {
                var sibling = (counter >> level) ^ 1;
                var depth = Depth - level;
                var destination = auth.Slice(level * N, N);
                if (depth <= topDepth)
                {
                    _top[depth].AsSpan(checked((int)sibling * N), N).CopyTo(destination);
                }
                else
                {
                    var relative = depth - topDepth;
                    var index = (int)(sibling & ((1UL << relative) - 1));
                    subtree.Levels[relative].AsSpan(index * N, N).CopyTo(destination);
                }
            }
        }

        public void WriteUnbalancedPath(ulong counter, Span<byte> auth)
        {
            int depth = Depth;
            var c = (int)counter;
            if (c == depth)
            {
                // The last leaf (index 0 at the bottom): every sibling is a spine leaf, from the deepest up.
                for (var level = 0; level < depth; level++)
                    _leaves.AsSpan((depth - 1 - level) * N, N).CopyTo(auth.Slice(level * N, N));
                return;
            }

            // Leaf c is the right child at depth c + 1: its sibling is the rest of the spine, then earlier leaves.
            _spine.AsSpan((c + 1) * N, N).CopyTo(auth[..N]);
            for (var level = 1; level <= c; level++)
                _leaves.AsSpan((c - level) * N, N).CopyTo(auth.Slice(level * N, N));
        }
    }
}