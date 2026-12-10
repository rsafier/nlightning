using System.Buffers.Binary;
using System.Security.Cryptography;

namespace NLightning.Infrastructure.Bitcoin.Crypto.Shrincs;

using Domain.Crypto.Constants;
using Domain.Crypto.Models;

/// <summary>
/// SHRINCS (draft <c>SHRINCS/shrincs-bip</c> at commit <c>f6ec72bce4835a4b881a759c464c34c1aeb6d7a8</c>, the one the
/// SHRINCSNET consensus code pins): key generation, stateful and stateless signing, and verification, transcribed
/// from the reference <c>impl/shrincs.py</c> and checked against the consensus verifier <c>src/crypto/shrincs.cpp</c>
/// of <c>shrincsnet/bitcoin-dev</c>. Function names follow the specification (NL-1432).
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Sign"/> takes the state counter as an argument and does nothing to stop a counter from being used
/// twice: signing two messages with one key and one counter lets anyone who sees both signatures forge. Only
/// <see cref="ShrincsService"/> calls it, after the counter store has committed the claim; tests call it for
/// vectors.
/// </para>
/// <para>
/// Not constant-time, and secrets are wiped on a best-effort basis. Without a <see cref="ShrincsTreeCache"/> trees
/// are recomputed from the seed for every signature; with one, the public nodes are kept and built on several
/// threads (<c>Shrincs.Cached.cs</c>, NL-1437), and every signature is byte for byte the same either way.
/// </para>
/// </remarks>
internal static partial class Shrincs
{
    private const int N = ShrincsHasher.N;
    private const int WotsChainBits = 4;
    private const uint WotsChainMax = (1u << WotsChainBits) - 1;

    // Stateless component (an SLH-DSA variant).
    private const int SphxLayerCount = 5;
    private const int SphxXmssHeight = 9;
    private const int SphxForsHeight = 13;
    private const int SphxForsCount = 10;
    private const int XmssLeaves = 1 << SphxXmssHeight;
    private const int ForsLeaves = 1 << SphxForsHeight;
    private const int WotsTwChainCount1 = 32;
    private const int WotsTwChainCount2 = 3;
    private const int WotsTwChainCount = WotsTwChainCount1 + WotsTwChainCount2;
    private const uint WotsTwChecksumMax = WotsTwChainCount1 * WotsChainMax;
    private const int WotsTwChainsSize = WotsTwChainCount * N;
    private const int SphxXmssSignatureSize = WotsTwChainsSize + N * SphxXmssHeight;
    private const int HypertreeSignatureSize = SphxLayerCount * SphxXmssSignatureSize;
    private const int ForsDigestSize = (SphxForsCount * SphxForsHeight + 7) / 8;
    private const int ForsTreeSignatureSize = N * (SphxForsHeight + 1);
    private const int ForsSignatureSize = SphxForsCount * ForsTreeSignatureSize;
    private const int SphxTreeIndexBits = SphxXmssHeight * (SphxLayerCount - 1);
    private const int SphxDigestTreeIndexSize = (SphxTreeIndexBits + 7) / 8;
    private const int SphxDigestLeafIndexSize = (SphxXmssHeight + 7) / 8;
    private const int SphxSignatureSize = N + ForsSignatureSize + HypertreeSignatureSize;

    // Stateful component (FXMSS over WOTS+C).
    private const byte FxmssHeight = ShrincsConstants.FxmssHeight;
    private const int FxmssIndexBits = 64;
    private const int WotsCChainCount = 32;
    private const uint WotsCConstantSum = 240;
    private const int WotsCChainsSize = WotsCChainCount * N;
    private const int WotsCSignatureSize = 2 + WotsCChainsSize;

    // Secret key layout.
    private const int SkSeedOffset = 0;
    private const int SkPrfOffset = 16;
    private const int PkSeedOffset = 32;
    private const int SlRootOffset = 48;
    private const int StructureOffset = 64;
    private const int SfRootOffset = 66;

    /// <summary><c>shrincs_keygen</c>.</summary>
    /// <exception cref="ArgumentException">
    /// The seed is not 48 bytes, or the tree has more than <paramref name="maxLeaves"/> one-time keys.
    /// </exception>
    public static (byte[] SecretKey, byte[] PublicKey) KeyGen(ReadOnlySpan<byte> seed, ShrincsStructure structure,
                                                              ulong maxLeaves = ShrincsConstants.DefaultMaxLeaves,
                                                              ShrincsTreeCache? cache = null)
    {
        if (seed.Length != ShrincsConstants.SeedLen)
            throw new ArgumentException("A SHRINCS seed is 48 bytes", nameof(seed));

        CheckStructure(structure, maxLeaves);

        var skSeed = seed[..N];
        var hasher = new ShrincsHasher(seed.Slice(PkSeedOffset, N));

        var secretKey = new byte[ShrincsConstants.SecretKeyLen];
        seed.CopyTo(secretKey);
        if (cache is not null)
        {
            KeyGenCached(hasher, skSeed, structure, secretKey, cache);
            return (secretKey, PublicKeyFromSecretKey(secretKey));
        }

        XmssRootAndPath(hasher, skSeed, SphxLayerCount - 1, 0, 0, secretKey.AsSpan(SlRootOffset, N), default);
        structure.ToBytes().CopyTo(secretKey, StructureOffset);
        FxmssNode(hasher, skSeed, 0, FxmssHeight, structure.IsBalanced, structure.Depth,
                  secretKey.AsSpan(SfRootOffset, N));

        return (secretKey, PublicKeyFromSecretKey(secretKey));
    }

    /// <summary><c>shrincs_pubkey_from_seckey</c>: <c>pk_seed || sl_root || sf_root</c>.</summary>
    public static byte[] PublicKeyFromSecretKey(ReadOnlySpan<byte> secretKey)
    {
        ParseStructure(secretKey);
        var publicKey = new byte[ShrincsConstants.PubKeyLen];
        secretKey.Slice(PkSeedOffset, 2 * N).CopyTo(publicKey);
        secretKey.Slice(SfRootOffset, N).CopyTo(publicKey.AsSpan(2 * N));
        return publicKey;
    }

    /// <summary>The structure bytes of a secret key.</summary>
    /// <exception cref="ArgumentException">Not an 82-byte secret key with a defined structure.</exception>
    public static ShrincsStructure ParseStructure(ReadOnlySpan<byte> secretKey)
    {
        if (secretKey.Length != ShrincsConstants.SecretKeyLen)
            throw new ArgumentException("A SHRINCS secret key is 82 bytes", nameof(secretKey));
        if (!ShrincsStructure.TryParse(secretKey.Slice(StructureOffset, 2), out var structure))
            throw new ArgumentException("The SHRINCS secret key has an invalid tree structure", nameof(secretKey));

        return structure;
    }

    /// <summary>
    /// <c>shrincs_sign</c>: stateful with the leaf <paramref name="stateCounter"/> selects, stateless when it is null
    /// or out of range. <b>The caller must have durably consumed the counter first.</b>
    /// </summary>
    /// <param name="optRand">16 bytes of randomness for the stateless path; null makes it deterministic.</param>
    public static byte[] Sign(ReadOnlySpan<byte> message, ReadOnlySpan<byte> context, ReadOnlySpan<byte> secretKey,
                              ulong? stateCounter, ReadOnlySpan<byte> optRand = default,
                              ulong maxLeaves = ShrincsConstants.DefaultMaxLeaves, ShrincsTreeCache? cache = null)
    {
        if (context.Length > ShrincsConstants.MaxContextLen)
            throw new ArgumentException("A SHRINCS context is at most 255 bytes", nameof(context));
        if (!optRand.IsEmpty && optRand.Length != ShrincsConstants.OptRandLen)
            throw new ArgumentException("The optional randomness is 16 bytes", nameof(optRand));

        var structure = ParseStructure(secretKey);
        var skSeed = secretKey.Slice(SkSeedOffset, N);
        var skPrf = secretKey.Slice(SkPrfOffset, N);
        var slRoot = secretKey.Slice(SlRootOffset, N);
        var sfRoot = secretKey.Slice(SfRootOffset, N);
        var hasher = new ShrincsHasher(secretKey.Slice(PkSeedOffset, N));

        if (stateCounter is null || structure.LeafPosition(stateCounter.Value) is not { } position)
        {
            // Stateless path. The signature is bound to the stateful keypair.
            var stateless = new byte[ShrincsConstants.StatelessSignatureLen];
            stateless[0] = FxmssHeight;
            SlhDsaSign(hasher, BoundMessage(context, sfRoot, message), skSeed, skPrf, slRoot, optRand,
                       stateless.AsSpan(1), cache, cache?.GetStatelessTop(hasher, secretKey));
            return stateless;
        }

        // Stateful path, bound to the stateless keypair and the context as the stateless component is.
        CheckStructure(structure, maxLeaves);
        var (leafIndex, leafHeight) = position;
        var bound = BoundMessage(context, slRoot, message);
        var r = hasher.RandomizerStateful(skPrf, leafHeight, leafIndex, bound);
        var digest = hasher.MessageDigestStateful(r, sfRoot, leafHeight, leafIndex, bound);

        var leafDepth = FxmssHeight - leafHeight;
        var indexLen = ShrincsStructure.LeafIndexLen(leafDepth);
        var signature = new byte[ShrincsStructure.StatefulSignatureLen(leafHeight)];
        signature[0] = leafHeight;
        r.CopyTo(signature, 1);
        Span<byte> indexBytes = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(indexBytes, leafIndex);
        indexBytes[^indexLen..].CopyTo(signature.AsSpan(1 + N));
        var fxmss = signature.AsSpan(1 + N + indexLen);
        if (cache is not null && cache.TryWriteAuthPath(hasher, secretKey, structure, stateCounter.Value,
                                                        fxmss[WotsCSignatureSize..]))
            WotsCSign(hasher, digest, skSeed, leafHeight, leafIndex, structure.IsBalanced, structure.Depth, fxmss);
        else
            FxmssSign(hasher, digest, skSeed, leafIndex, leafHeight, structure.IsBalanced, structure.Depth, fxmss);

        return signature;
    }

    /// <summary><c>shrincs_verify</c>: false for malformed input of any size.</summary>
    public static bool Verify(ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> context,
                              ReadOnlySpan<byte> publicKey)
    {
        if (publicKey.Length != ShrincsConstants.PubKeyLen || context.Length > ShrincsConstants.MaxContextLen
                                                           || signature.IsEmpty)
            return false;

        var pkSeed = publicKey[..N];
        var slRoot = publicKey.Slice(N, N);
        var sfRoot = publicKey.Slice(2 * N, N);
        var hasher = new ShrincsHasher(pkSeed);

        var indicator = signature[0];
        if (indicator == FxmssHeight)
            return SlhDsaVerify(hasher, BoundMessage(context, sfRoot, message), signature[1..], slRoot);

        // Stateful signature: the indicator is the height of the signing leaf.
        if (signature.Length < ShrincsConstants.StatefulSignatureMinLen
         || signature.Length > ShrincsConstants.StatefulSignatureMaxLen)
            return false;

        var leafHeight = indicator;
        var leafDepth = FxmssHeight - leafHeight;
        var indexLen = ShrincsStructure.LeafIndexLen(leafDepth);
        // The minimum size covers the indicator, R and a one-byte index: check the exact size before a longer one.
        if (signature.Length != ShrincsStructure.StatefulSignatureLen(leafHeight))
            return false;

        ulong leafIndex = 0;
        for (var i = 0; i < indexLen; i++)
            leafIndex = (leafIndex << 8) | signature[1 + N + i];
        if (leafDepth < FxmssIndexBits && leafIndex >= 1UL << leafDepth)
            return false;

        var r = signature.Slice(1, N);
        var digest = hasher.MessageDigestStateful(r, sfRoot, leafHeight, leafIndex,
                                                  BoundMessage(context, slRoot, message));
        Span<byte> root = stackalloc byte[N];
        return FxmssPubkeyFromSig(hasher, leafIndex, leafHeight, signature[(1 + N + indexLen)..], digest, root)
            && root.SequenceEqual(sfRoot);
    }

    /// <summary>Refuses a tree this implementation will not compute.</summary>
    internal static void CheckStructure(ShrincsStructure structure, ulong maxLeaves)
    {
        if (structure.IsBalanced && structure.Depth > ShrincsConstants.BalancedMaxDepth)
            throw new ArgumentException("A balanced SHRINCS tree is at most 64 levels deep", nameof(structure));
        if (structure.LeafCount is not { } leaves || leaves > maxLeaves)
            throw new ArgumentException($"The SHRINCS stateful tree has more than {maxLeaves} one-time keys",
                                        nameof(structure));
    }

    /// <summary><c>0x00 || len(ctx) || ctx || other_root || message</c>.</summary>
    private static byte[] BoundMessage(ReadOnlySpan<byte> context, ReadOnlySpan<byte> otherRoot,
                                       ReadOnlySpan<byte> message)
    {
        var bound = new byte[2 + context.Length + N + message.Length];
        bound[1] = (byte)context.Length;
        context.CopyTo(bound.AsSpan(2));
        otherRoot.CopyTo(bound.AsSpan(2 + context.Length));
        message.CopyTo(bound.AsSpan(2 + context.Length + N));
        return bound;
    }

    /// <summary>
    /// <c>base_2b</c>: the leading groups of <paramref name="bits"/> bits of <paramref name="x"/>, each a big-endian
    /// integer; missing trailing input bits are zero.
    /// </summary>
    private static void Base2B(ReadOnlySpan<byte> x, int bits, Span<uint> output)
    {
        var position = 0;
        var available = 0;
        ulong total = 0;
        for (var i = 0; i < output.Length; i++)
        {
            while (available < bits)
            {
                total = (total << 8) + (position < x.Length ? x[position] : 0u);
                position++;
                available += 8;
            }

            available -= bits;
            output[i] = (uint)(total >> available);
            total &= (1UL << available) - 1;
        }
    }

    /// <summary>
    /// <c>wots_tw_chain_iter</c> and <c>wots_c_chain_iter</c>: iterates a hash chain in place from index
    /// <paramref name="start"/> to <paramref name="stop"/>; the address's hash index is each step's index.
    /// </summary>
    private static void ChainIter(ShrincsHasher hasher, Span<byte> node, uint start, uint stop, ShrincsAdrs adrs)
    {
        for (var j = start; j < stop; j++)
            hasher.Hash(adrs with { Word3 = j }, node, node);
    }

    #region WOTS-TW (stateless path)

    private static void WotsTwMessageToIndexes(ReadOnlySpan<byte> message, Span<uint> indexes)
    {
        Base2B(message, WotsChainBits, indexes[..WotsTwChainCount1]);
        uint sum = 0;
        for (var i = 0; i < WotsTwChainCount1; i++)
            sum += indexes[i];

        var checksum = WotsTwChecksumMax - sum;
        for (var i = 0; i < WotsTwChainCount2; i++)
            indexes[WotsTwChainCount - 1 - i] = (checksum >> (WotsChainBits * i)) & WotsChainMax;
    }

    private static void WotsTwPubkeyGen(ShrincsHasher hasher, ReadOnlySpan<byte> skSeed, byte layer, ulong tree,
                                        uint keypair, Span<byte> output)
    {
        Span<byte> tips = stackalloc byte[WotsTwChainsSize];
        for (uint i = 0; i < WotsTwChainCount; i++)
        {
            var tip = tips.Slice((int)i * N, N);
            hasher.Hash(ShrincsAdrs.WotsTwPrf(layer, tree, keypair, i), skSeed, tip);
            ChainIter(hasher, tip, 0, WotsChainMax, ShrincsAdrs.WotsTwHash(layer, tree, keypair, i, 0));
        }

        hasher.Hash(ShrincsAdrs.WotsTwPk(layer, tree, keypair), tips, output);
        CryptographicOperations.ZeroMemory(tips);
    }

    private static void WotsTwSign(ShrincsHasher hasher, ReadOnlySpan<byte> message, ReadOnlySpan<byte> skSeed,
                                   byte layer, ulong tree, uint keypair, Span<byte> output)
    {
        Span<uint> indexes = stackalloc uint[WotsTwChainCount];
        WotsTwMessageToIndexes(message, indexes);
        for (uint i = 0; i < WotsTwChainCount; i++)
        {
            var node = output.Slice((int)i * N, N);
            hasher.Hash(ShrincsAdrs.WotsTwPrf(layer, tree, keypair, i), skSeed, node);
            ChainIter(hasher, node, 0, indexes[(int)i], ShrincsAdrs.WotsTwHash(layer, tree, keypair, i, 0));
        }
    }

    private static void WotsTwPubkeyFromSig(ShrincsHasher hasher, ReadOnlySpan<byte> signature,
                                            ReadOnlySpan<byte> message, byte layer, ulong tree, uint keypair,
                                            Span<byte> output)
    {
        Span<uint> indexes = stackalloc uint[WotsTwChainCount];
        WotsTwMessageToIndexes(message, indexes);
        Span<byte> tips = stackalloc byte[WotsTwChainsSize];
        signature[..WotsTwChainsSize].CopyTo(tips);
        for (uint i = 0; i < WotsTwChainCount; i++)
            ChainIter(hasher, tips.Slice((int)i * N, N), indexes[(int)i], WotsChainMax,
                      ShrincsAdrs.WotsTwHash(layer, tree, keypair, i, 0));

        hasher.Hash(ShrincsAdrs.WotsTwPk(layer, tree, keypair), tips, output);
    }

    #endregion

    #region XMSS, hypertree and FORS (stateless path)

    /// <summary>
    /// <c>xmss_node</c> for the root, with the authentication path of <paramref name="keypair"/> when
    /// <paramref name="path"/> is not empty: every WOTS-TW public key of the tree is computed once.
    /// </summary>
    private static void XmssRootAndPath(ShrincsHasher hasher, ReadOnlySpan<byte> skSeed, byte layer, ulong tree,
                                        uint keypair, Span<byte> root, Span<byte> path)
    {
        var nodes = new byte[XmssLeaves * N];
        for (uint i = 0; i < XmssLeaves; i++)
            WotsTwPubkeyGen(hasher, skSeed, layer, tree, i, nodes.AsSpan((int)i * N, N));

        MerkleRootAndPath(nodes, XmssLeaves, keypair, root, path,
                          (height, index) => ShrincsAdrs.XmssTree(layer, tree, height, index), hasher);
    }

    /// <summary>
    /// Folds a full leaf layer (in place) into its root, writing the sibling of <paramref name="leafIndex"/>'s
    /// ancestor at each height into <paramref name="path"/> when it is not empty.
    /// </summary>
    private static void MerkleRootAndPath(byte[] nodes, int count, uint leafIndex, Span<byte> root, Span<byte> path,
                                          Func<uint, uint, ShrincsAdrs> parentAdrs, ShrincsHasher hasher)
    {
        var index = leafIndex;
        uint height = 0;
        while (count > 1)
        {
            if (!path.IsEmpty)
                nodes.AsSpan((int)(index ^ 1) * N, N).CopyTo(path.Slice((int)height * N, N));

            height++;
            count /= 2;
            for (var i = 0; i < count; i++)
                hasher.Hash2(parentAdrs(height, (uint)i), nodes.AsSpan(2 * i * N, N), nodes.AsSpan((2 * i + 1) * N, N),
                             nodes.AsSpan(i * N, N));
            index >>= 1;
        }

        nodes.AsSpan(0, N).CopyTo(root);
    }

    private static void XmssPubkeyFromSig(ShrincsHasher hasher, uint keypair, ReadOnlySpan<byte> signature,
                                          ReadOnlySpan<byte> message, byte layer, ulong tree, Span<byte> output)
    {
        var auth = signature[WotsTwChainsSize..];
        Span<byte> node = stackalloc byte[N];
        WotsTwPubkeyFromSig(hasher, signature, message, layer, tree, keypair, node);
        for (var k = 0; k < SphxXmssHeight; k++)
        {
            var parent = ShrincsAdrs.XmssTree(layer, tree, (uint)k + 1, keypair >> (k + 1));
            var sibling = auth.Slice(k * N, N);
            if (((keypair >> k) & 1) == 1)
                hasher.Hash2(parent, sibling, node, node);
            else
                hasher.Hash2(parent, node, sibling, node);
        }

        node.CopyTo(output);
    }

    private static void HypertreeSign(ShrincsHasher hasher, ReadOnlySpan<byte> message, ReadOnlySpan<byte> skSeed,
                                      ulong treeIndex, uint leafIndex, Span<byte> output,
                                      ShrincsTreeCache? cache, byte[][]? cachedTop)
    {
        Span<byte> current = stackalloc byte[N];
        message.CopyTo(current);
        for (byte layer = 0; layer < SphxLayerCount; layer++)
        {
            var layerSignature = output.Slice(layer * SphxXmssSignatureSize, SphxXmssSignatureSize);
            WotsTwSign(hasher, current, skSeed, layer, treeIndex, leafIndex, layerSignature);
            if (cache is not null)
            {
                // The top tree is the same for every signature of a key; the others are built on several threads.
                var levels = layer == SphxLayerCount - 1 && cachedTop is not null
                                 ? cachedTop
                                 : BuildXmssLevels(hasher, skSeed, layer, treeIndex, cache.Parallelism);
                XmssRootAndPathFromLevels(levels, leafIndex, current, layerSignature[WotsTwChainsSize..]);
            }
            else
            {
                XmssRootAndPath(hasher, skSeed, layer, treeIndex, leafIndex, current,
                                layerSignature[WotsTwChainsSize..]);
            }

            leafIndex = (uint)(treeIndex & (XmssLeaves - 1));
            treeIndex >>= SphxXmssHeight;
        }
    }

    private static bool HypertreeVerify(ShrincsHasher hasher, ReadOnlySpan<byte> message, ReadOnlySpan<byte> signature,
                                        ulong treeIndex, uint leafIndex, ReadOnlySpan<byte> slRoot)
    {
        Span<byte> current = stackalloc byte[N];
        message.CopyTo(current);
        for (byte layer = 0; layer < SphxLayerCount; layer++)
        {
            XmssPubkeyFromSig(hasher, leafIndex, signature.Slice(layer * SphxXmssSignatureSize, SphxXmssSignatureSize),
                              current, layer, treeIndex, current);
            leafIndex = (uint)(treeIndex & (XmssLeaves - 1));
            treeIndex >>= SphxXmssHeight;
        }

        return current.SequenceEqual(slRoot);
    }

    /// <summary><c>fors_sign</c>; writes the FORS public key into <paramref name="forsPubkey"/>.</summary>
    private static void ForsSign(ShrincsHasher hasher, ReadOnlySpan<byte> messageDigest, ReadOnlySpan<byte> skSeed,
                                 ulong tree, uint keypair, Span<byte> output, Span<byte> forsPubkey)
    {
        Span<uint> indexSet = stackalloc uint[SphxForsCount];
        Base2B(messageDigest, SphxForsHeight, indexSet);
        Span<byte> roots = stackalloc byte[SphxForsCount * N];
        var nodes = new byte[ForsLeaves * N];
        Span<byte> preimage = stackalloc byte[N];
        for (var i = 0; i < SphxForsCount; i++)
        {
            // Node indexes are global across the forest: tree i's nodes at height h start at i * 2^(HEIGHT - h).
            var treeBase = (uint)(i * ForsLeaves);
            var treeSignature = output.Slice(i * ForsTreeSignatureSize, ForsTreeSignatureSize);
            hasher.Hash(ShrincsAdrs.ForsPrf(0, tree, keypair, treeBase + indexSet[i]), skSeed, treeSignature[..N]);
            for (uint j = 0; j < ForsLeaves; j++)
            {
                hasher.Hash(ShrincsAdrs.ForsPrf(0, tree, keypair, treeBase + j), skSeed, preimage);
                hasher.Hash(ShrincsAdrs.ForsTree(0, tree, keypair, 0, treeBase + j), preimage,
                            nodes.AsSpan((int)j * N, N));
            }

            MerkleRootAndPath(nodes, ForsLeaves, indexSet[i], roots.Slice(i * N, N), treeSignature[N..],
                              (height, index) => ShrincsAdrs.ForsTree(0, tree, keypair, height,
                                                                      (treeBase >> (int)height) + index), hasher);
        }

        CryptographicOperations.ZeroMemory(preimage);
        hasher.Hash(ShrincsAdrs.ForsRoots(0, tree, keypair), roots, forsPubkey);
    }

    private static void ForsPubkeyFromSig(ShrincsHasher hasher, ReadOnlySpan<byte> signature,
                                          ReadOnlySpan<byte> messageDigest, ulong tree, uint keypair,
                                          Span<byte> output)
    {
        Span<uint> indexSet = stackalloc uint[SphxForsCount];
        Base2B(messageDigest, SphxForsHeight, indexSet);
        Span<byte> roots = stackalloc byte[SphxForsCount * N];
        for (var i = 0; i < SphxForsCount; i++)
        {
            var treeSignature = signature.Slice(i * ForsTreeSignatureSize, ForsTreeSignatureSize);
            var treeIndex = (uint)(i * ForsLeaves) + indexSet[i];
            var node = roots.Slice(i * N, N);
            hasher.Hash(ShrincsAdrs.ForsTree(0, tree, keypair, 0, treeIndex), treeSignature[..N], node);
            for (var j = 0; j < SphxForsHeight; j++)
            {
                var parent = ShrincsAdrs.ForsTree(0, tree, keypair, (uint)j + 1, treeIndex >> (j + 1));
                var sibling = treeSignature.Slice(N * (j + 1), N);
                if (((treeIndex >> j) & 1) == 1)
                    hasher.Hash2(parent, sibling, node, node);
                else
                    hasher.Hash2(parent, node, sibling, node);
            }
        }

        hasher.Hash(ShrincsAdrs.ForsRoots(0, tree, keypair), roots, output);
    }

    /// <summary><c>slh_dsa_digest_message</c>.</summary>
    private static (ulong TreeIndex, uint LeafIndex) DigestIndexes(ReadOnlySpan<byte> digest)
    {
        ulong treeIndex = 0;
        for (var i = 0; i < SphxDigestTreeIndexSize; i++)
            treeIndex = (treeIndex << 8) | digest[ForsDigestSize + i];
        treeIndex &= (1UL << SphxTreeIndexBits) - 1;

        uint leafIndex = 0;
        for (var i = 0; i < SphxDigestLeafIndexSize; i++)
            leafIndex = (leafIndex << 8) | digest[ForsDigestSize + SphxDigestTreeIndexSize + i];
        leafIndex &= XmssLeaves - 1;

        return (treeIndex, leafIndex);
    }

    /// <summary><c>slh_dsa_sign</c> over the already contextualized message.</summary>
    private static void SlhDsaSign(ShrincsHasher hasher, ReadOnlySpan<byte> boundMessage, ReadOnlySpan<byte> skSeed,
                                   ReadOnlySpan<byte> skPrf, ReadOnlySpan<byte> slRoot, ReadOnlySpan<byte> optRand,
                                   Span<byte> output, ShrincsTreeCache? cache = null, byte[][]? cachedTop = null)
    {
        var r = ShrincsHasher.RandomizerStateless(skPrf, optRand.IsEmpty ? hasher.PkSeed : optRand, boundMessage);
        var digest = hasher.MessageDigestStateless(r, slRoot, boundMessage);
        var (treeIndex, leafIndex) = DigestIndexes(digest);

        r.CopyTo(output);
        Span<byte> forsPubkey = stackalloc byte[N];
        ForsSign(hasher, digest.AsSpan(0, ForsDigestSize), skSeed, treeIndex, leafIndex,
                 output.Slice(N, ForsSignatureSize), forsPubkey);
        HypertreeSign(hasher, forsPubkey, skSeed, treeIndex, leafIndex, output[(N + ForsSignatureSize)..], cache,
                      cachedTop);
    }

    /// <summary><c>slh_dsa_verify</c> over the already contextualized message.</summary>
    private static bool SlhDsaVerify(ShrincsHasher hasher, ReadOnlySpan<byte> boundMessage,
                                     ReadOnlySpan<byte> signature, ReadOnlySpan<byte> slRoot)
    {
        if (signature.Length != SphxSignatureSize)
            return false;

        var digest = hasher.MessageDigestStateless(signature[..N], slRoot, boundMessage);
        var (treeIndex, leafIndex) = DigestIndexes(digest);
        Span<byte> forsPubkey = stackalloc byte[N];
        ForsPubkeyFromSig(hasher, signature.Slice(N, ForsSignatureSize), digest.AsSpan(0, ForsDigestSize), treeIndex,
                          leafIndex, forsPubkey);
        return HypertreeVerify(hasher, forsPubkey, signature[(N + ForsSignatureSize)..], treeIndex, leafIndex,
                               slRoot);
    }

    #endregion

    #region WOTS+C and FXMSS (stateful path)

    /// <summary>
    /// <c>wots_c_map_digest</c>: the chain indexes of <paramref name="counter"/>, false unless they sum to 240.
    /// </summary>
    private static bool WotsCMapDigest(ShrincsHasher hasher, ReadOnlySpan<byte> messageDigest, byte nodeHeight,
                                       ulong nodeIndex, ushort counter, Span<uint> indexes)
    {
        Span<byte> hashed = stackalloc byte[N];
        hasher.Grind(ShrincsAdrs.WotsCGrind(nodeHeight, nodeIndex), messageDigest, counter, hashed);
        Base2B(hashed, WotsChainBits, indexes);
        uint sum = 0;
        for (var i = 0; i < WotsCChainCount; i++)
            sum += indexes[i];

        return sum == WotsCConstantSum;
    }

    private static void WotsCPubkeyGen(ShrincsHasher hasher, ReadOnlySpan<byte> skSeed, byte nodeHeight,
                                       ulong nodeIndex, bool balanced, byte depth, Span<byte> output)
    {
        Span<byte> tips = stackalloc byte[WotsCChainsSize];
        for (uint i = 0; i < WotsCChainCount; i++)
        {
            var tip = tips.Slice((int)i * N, N);
            hasher.Hash(ShrincsAdrs.WotsCPrf(nodeHeight, nodeIndex, balanced, depth, i), skSeed, tip);
            ChainIter(hasher, tip, 0, WotsChainMax, ShrincsAdrs.WotsCHash(nodeHeight, nodeIndex, i, 0));
        }

        hasher.Hash(ShrincsAdrs.WotsCPk(nodeHeight, nodeIndex), tips, output);
        CryptographicOperations.ZeroMemory(tips);
    }

    /// <summary><c>wots_c_sign</c>: the lowest grinding counter whose indexes sum to 240, then the chain nodes.</summary>
    private static void WotsCSign(ShrincsHasher hasher, ReadOnlySpan<byte> messageDigest, ReadOnlySpan<byte> skSeed,
                                  byte nodeHeight, ulong nodeIndex, bool balanced, byte depth, Span<byte> output)
    {
        Span<uint> indexes = stackalloc uint[WotsCChainCount];
        var counter = 0;
        while (!WotsCMapDigest(hasher, messageDigest, nodeHeight, nodeIndex, (ushort)counter, indexes))
        {
            if (++counter > ushort.MaxValue)
                throw new CryptographicException("WOTS+C grinding exhausted");
        }

        BinaryPrimitives.WriteUInt16BigEndian(output, (ushort)counter);
        for (uint i = 0; i < WotsCChainCount; i++)
        {
            var node = output.Slice(2 + (int)i * N, N);
            hasher.Hash(ShrincsAdrs.WotsCPrf(nodeHeight, nodeIndex, balanced, depth, i), skSeed, node);
            ChainIter(hasher, node, 0, indexes[(int)i], ShrincsAdrs.WotsCHash(nodeHeight, nodeIndex, i, 0));
        }
    }

    private static bool WotsCPubkeyFromSig(ShrincsHasher hasher, ReadOnlySpan<byte> signature,
                                           ReadOnlySpan<byte> messageDigest, byte nodeHeight, ulong nodeIndex,
                                           Span<byte> output)
    {
        Span<uint> indexes = stackalloc uint[WotsCChainCount];
        var counter = BinaryPrimitives.ReadUInt16BigEndian(signature);
        if (!WotsCMapDigest(hasher, messageDigest, nodeHeight, nodeIndex, counter, indexes))
            return false;

        Span<byte> tips = stackalloc byte[WotsCChainsSize];
        signature.Slice(2, WotsCChainsSize).CopyTo(tips);
        for (uint i = 0; i < WotsCChainCount; i++)
            ChainIter(hasher, tips.Slice((int)i * N, N), indexes[(int)i], WotsChainMax,
                      ShrincsAdrs.WotsCHash(nodeHeight, nodeIndex, i, 0));

        hasher.Hash(ShrincsAdrs.WotsCPk(nodeHeight, nodeIndex), tips, output);
        return true;
    }

    /// <summary>
    /// <c>fxmss_node</c>: the node at (<paramref name="nodeIndex"/>, <paramref name="nodeHeight"/>), computed from
    /// the seed. Leaves are the bottom layer, and in an unbalanced tree every right child on the spine.
    /// </summary>
    private static void FxmssNode(ShrincsHasher hasher, ReadOnlySpan<byte> skSeed, ulong nodeIndex, byte nodeHeight,
                                  bool balanced, byte depth, Span<byte> output)
    {
        var nodeDepth = FxmssHeight - nodeHeight;
        if (nodeDepth == depth || (!balanced && nodeIndex == 1))
        {
            WotsCPubkeyGen(hasher, skSeed, nodeHeight, nodeIndex, balanced, depth, output);
            return;
        }

        Span<byte> children = stackalloc byte[2 * N];
        var childHeight = (byte)(nodeHeight - 1);
        FxmssNode(hasher, skSeed, nodeIndex << 1, childHeight, balanced, depth, children[..N]);
        FxmssNode(hasher, skSeed, (nodeIndex << 1) + 1, childHeight, balanced, depth, children[N..]);
        hasher.Hash2(ShrincsAdrs.FxmssTree(nodeHeight, nodeIndex), children[..N], children[N..], output);
    }

    /// <summary><c>fxmss_sign</c>: the WOTS+C signature, then the authentication path from the leaf up.</summary>
    private static void FxmssSign(ShrincsHasher hasher, ReadOnlySpan<byte> messageDigest, ReadOnlySpan<byte> skSeed,
                                  ulong leafIndex, byte leafHeight, bool balanced, byte depth, Span<byte> output)
    {
        var leafDepth = FxmssHeight - leafHeight;
        WotsCSign(hasher, messageDigest, skSeed, leafHeight, leafIndex, balanced, depth, output);
        for (var level = 0; level < leafDepth; level++)
            FxmssNode(hasher, skSeed, ShiftRight(leafIndex, level) ^ 1, (byte)(leafHeight + level), balanced, depth,
                      output.Slice(WotsCSignatureSize + level * N, N));
    }

    private static bool FxmssPubkeyFromSig(ShrincsHasher hasher, ulong leafIndex, byte leafHeight,
                                           ReadOnlySpan<byte> signature, ReadOnlySpan<byte> messageDigest,
                                           Span<byte> output)
    {
        var leafDepth = FxmssHeight - leafHeight;
        var auth = signature[WotsCSignatureSize..];
        Span<byte> node = stackalloc byte[N];
        if (!WotsCPubkeyFromSig(hasher, signature, messageDigest, leafHeight, leafIndex, node))
            return false;

        for (var level = 0; level < leafDepth; level++)
        {
            var ancestorIndex = ShiftRight(leafIndex, level);
            var parent = ShrincsAdrs.FxmssTree((byte)(leafHeight + level + 1), ancestorIndex >> 1);
            var sibling = auth.Slice(level * N, N);
            if ((ancestorIndex & 1) == 1)
                hasher.Hash2(parent, sibling, node, node);
            else
                hasher.Hash2(parent, node, sibling, node);
        }

        node.CopyTo(output);
        return true;
    }

    /// <summary><c>x >> shift</c>, zero for any shift of 64 or more (as on an unbounded integer).</summary>
    private static ulong ShiftRight(ulong x, int shift) => shift >= 64 ? 0 : x >> shift;

    #endregion
}