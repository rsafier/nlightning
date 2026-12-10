using System.Security.Cryptography;
using System.Text;

namespace NLightning.Domain.Onchain.P2mr;

/// <summary>
/// The hashes of a P2MR script tree. They are those of BIP 341: <c>TapLeaf</c> over
/// <c>leaf_version || compact_size(script) || script</c> and <c>TapBranch</c> over the two children in
/// lexicographic order. A P2MR output has no internal key and no tweak: the witness program is the root itself.
/// </summary>
public static class P2mrMerkle
{
    private static readonly byte[] s_tapLeafTag = SHA256.HashData(Encoding.ASCII.GetBytes("TapLeaf"));
    private static readonly byte[] s_tapBranchTag = SHA256.HashData(Encoding.ASCII.GetBytes("TapBranch"));

    /// <summary>The leaf hash of <paramref name="script"/> under <paramref name="leafVersion"/>.</summary>
    public static byte[] LeafHash(byte leafVersion, ReadOnlySpan<byte> script)
    {
        var compactSize = CompactSize(script.Length);
        var message = new byte[1 + compactSize.Length + script.Length];
        message[0] = leafVersion;
        compactSize.CopyTo(message, 1);
        script.CopyTo(message.AsSpan(1 + compactSize.Length));
        return TaggedHash(s_tapLeafTag, message);
    }

    /// <summary>The hash of the branch over two 32-byte children, in either order.</summary>
    public static byte[] BranchHash(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        Span<byte> message = stackalloc byte[2 * P2mrConstants.ControlNodeLen];
        var aFirst = a.SequenceCompareTo(b) < 0;
        (aFirst ? a : b).CopyTo(message);
        (aFirst ? b : a).CopyTo(message[P2mrConstants.ControlNodeLen..]);
        return TaggedHash(s_tapBranchTag, message);
    }

    /// <summary>
    /// Whether <paramref name="controlBlock"/> has the size of a P2MR control block: <c>1 + 32m</c> bytes with
    /// <c>0 &lt;= m &lt;= 128</c>.
    /// </summary>
    public static bool IsControlBlockSize(int length) =>
        length >= 1
     && (length - 1) % P2mrConstants.ControlNodeLen == 0
     && (length - 1) / P2mrConstants.ControlNodeLen <= P2mrConstants.ControlMaxNodes;

    /// <summary>
    /// The Merkle root a control block commits to for a script: the leaf hash under the control block's leaf
    /// version, folded with each branch node.
    /// </summary>
    /// <exception cref="ArgumentException">The control block has an impossible size.</exception>
    public static byte[] RootFromControlBlock(ReadOnlySpan<byte> script, ReadOnlySpan<byte> controlBlock)
    {
        if (!IsControlBlockSize(controlBlock.Length))
            throw new ArgumentException("Not a P2MR control block", nameof(controlBlock));

        var k = LeafHash((byte)(controlBlock[0] & P2mrConstants.LeafVersionMask), script);
        for (var offset = 1; offset < controlBlock.Length; offset += P2mrConstants.ControlNodeLen)
            k = BranchHash(k, controlBlock.Slice(offset, P2mrConstants.ControlNodeLen));

        return k;
    }

    private static byte[] TaggedHash(byte[] tagHash, ReadOnlySpan<byte> message)
    {
        var data = new byte[2 * tagHash.Length + message.Length];
        tagHash.CopyTo(data, 0);
        tagHash.CopyTo(data, tagHash.Length);
        message.CopyTo(data.AsSpan(2 * tagHash.Length));
        return SHA256.HashData(data);
    }

    internal static byte[] CompactSize(int value) => value switch
    {
        < 0xfd => [(byte)value],
        <= 0xffff => [0xfd, (byte)value, (byte)(value >> 8)],
        _ => [0xfe, (byte)value, (byte)(value >> 8), (byte)(value >> 16), (byte)(value >> 24)]
    };
}