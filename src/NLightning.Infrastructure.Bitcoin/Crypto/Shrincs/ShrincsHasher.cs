using System.Buffers.Binary;
using System.Security.Cryptography;

namespace NLightning.Infrastructure.Bitcoin.Crypto.Shrincs;

/// <summary>
/// The tweakable hash functions, pseudorandom functions and message digests of SHRINCS for one public seed
/// (specification sections "ADRS" and "Hash and Pseudorandom Functions"). Every tweakable hash is
/// <c>SHA256(pk_seed || zeros(48) || ADRS || input)</c> truncated to 16 bytes.
/// </summary>
internal sealed class ShrincsHasher
{
    /// <summary>The size of every node, seed and randomizer.</summary>
    public const int N = 16;

    public const int AdrsLen = 22;
    private const int BlockLen = 64;
    private const int DigestLen = 32;
    private const int LeafLen = 9;

    private static readonly byte[] s_zero4 = new byte[4];

    private readonly byte[] _seedBlock = new byte[BlockLen];

    public ShrincsHasher(ReadOnlySpan<byte> pkSeed)
    {
        if (pkSeed.Length != N)
            throw new ArgumentException("pk_seed is 16 bytes", nameof(pkSeed));

        pkSeed.CopyTo(_seedBlock);
    }

    public ReadOnlySpan<byte> PkSeed => _seedBlock.AsSpan(0, N);

    /// <summary>
    /// <c>T_sl</c>, <c>T_sf</c>, <c>T_k</c>, <c>F</c>, <c>H</c> and <c>PRF</c>: they differ only in the address and
    /// the input size. <paramref name="output"/> may alias <paramref name="input"/>.
    /// </summary>
    public void Hash(in ShrincsAdrs adrs, ReadOnlySpan<byte> input, Span<byte> output)
    {
        var length = BlockLen + AdrsLen + input.Length;
        var buffer = length <= 1024 ? stackalloc byte[length] : new byte[length];
        _seedBlock.CopyTo(buffer);
        adrs.Write(buffer.Slice(BlockLen, AdrsLen));
        input.CopyTo(buffer[(BlockLen + AdrsLen)..]);
        Finish(buffer, output);
    }

    /// <summary><c>H</c> over two child nodes.</summary>
    public void Hash2(in ShrincsAdrs adrs, ReadOnlySpan<byte> left, ReadOnlySpan<byte> right, Span<byte> output)
    {
        Span<byte> buffer = stackalloc byte[BlockLen + AdrsLen + 2 * N];
        _seedBlock.CopyTo(buffer);
        adrs.Write(buffer.Slice(BlockLen, AdrsLen));
        left.CopyTo(buffer[(BlockLen + AdrsLen)..]);
        right.CopyTo(buffer[(BlockLen + AdrsLen + N)..]);
        Finish(buffer, output);
    }

    /// <summary>
    /// <c>H_grind</c>: the first 10 bytes of the address, the 32-byte message digest, eight zero bytes and the
    /// 2-byte counter.
    /// </summary>
    public void Grind(in ShrincsAdrs adrs, ReadOnlySpan<byte> messageDigest, ushort counter, Span<byte> output)
    {
        Span<byte> packed = stackalloc byte[AdrsLen];
        adrs.Write(packed);
        Span<byte> buffer = stackalloc byte[BlockLen + 10 + DigestLen + 10];
        buffer.Clear();
        _seedBlock.CopyTo(buffer);
        packed[..10].CopyTo(buffer[BlockLen..]);
        messageDigest.CopyTo(buffer[(BlockLen + 10)..]);
        BinaryPrimitives.WriteUInt16BigEndian(buffer[^2..], counter);
        Finish(buffer, output);
    }

    /// <summary><c>H_msg_sl</c>: the 32-byte digest of a stateless signature.</summary>
    public byte[] MessageDigestStateless(ReadOnlySpan<byte> r, ReadOnlySpan<byte> slRoot, ReadOnlySpan<byte> message)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(r);
        hash.AppendData(PkSeed);
        hash.AppendData(slRoot);
        hash.AppendData(message);
        var inner = hash.GetHashAndReset();
        hash.AppendData(r);
        hash.AppendData(PkSeed);
        hash.AppendData(inner);
        hash.AppendData(s_zero4);
        return hash.GetHashAndReset();
    }

    /// <summary><c>H_msg_sf</c>: the 32-byte digest of a stateful signature, bound to its leaf.</summary>
    public byte[] MessageDigestStateful(ReadOnlySpan<byte> r, ReadOnlySpan<byte> sfRoot, byte leafHeight,
                                        ulong leafIndex, ReadOnlySpan<byte> message)
    {
        Span<byte> leaf = stackalloc byte[LeafLen];
        WriteLeaf(leaf, leafHeight, leafIndex);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(r);
        hash.AppendData(PkSeed);
        hash.AppendData(sfRoot);
        hash.AppendData(leaf);
        hash.AppendData(message);
        var inner = hash.GetHashAndReset();
        hash.AppendData(r);
        hash.AppendData(PkSeed);
        hash.AppendData(inner);
        hash.AppendData(leaf);
        return hash.GetHashAndReset();
    }

    /// <summary><c>PRF_msg_sl</c>: HMAC-SHA256 keyed with <c>sk_prf || zeros(48)</c>, truncated to 16 bytes.</summary>
    public static byte[] RandomizerStateless(ReadOnlySpan<byte> skPrf, ReadOnlySpan<byte> optRand,
                                             ReadOnlySpan<byte> message)
    {
        Span<byte> key = stackalloc byte[BlockLen];
        key.Clear();
        skPrf.CopyTo(key);
        try
        {
            using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
            hmac.AppendData(optRand);
            hmac.AppendData(message);
            return hmac.GetHashAndReset()[..N];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>
    /// <c>PRF_msg_sf</c>: HMAC-SHA256 keyed with <c>sk_prf || 0xff * 48</c> over <c>pk_seed || leaf || message</c>,
    /// truncated to 16 bytes.
    /// </summary>
    public byte[] RandomizerStateful(ReadOnlySpan<byte> skPrf, byte leafHeight, ulong leafIndex,
                                     ReadOnlySpan<byte> message)
    {
        Span<byte> key = stackalloc byte[BlockLen];
        key.Fill(0xff);
        skPrf.CopyTo(key);
        Span<byte> leaf = stackalloc byte[LeafLen];
        WriteLeaf(leaf, leafHeight, leafIndex);
        try
        {
            using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
            hmac.AppendData(PkSeed);
            hmac.AppendData(leaf);
            hmac.AppendData(message);
            return hmac.GetHashAndReset()[..N];
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static void WriteLeaf(Span<byte> leaf, byte leafHeight, ulong leafIndex)
    {
        leaf[0] = leafHeight;
        BinaryPrimitives.WriteUInt64BigEndian(leaf[1..], leafIndex);
    }

    private static void Finish(ReadOnlySpan<byte> buffer, Span<byte> output)
    {
        Span<byte> digest = stackalloc byte[DigestLen];
        SHA256.HashData(buffer, digest);
        digest[..N].CopyTo(output);
    }
}