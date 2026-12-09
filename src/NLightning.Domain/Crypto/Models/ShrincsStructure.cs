namespace NLightning.Domain.Crypto.Models;

using Constants;

/// <summary>
/// The shape of a SHRINCS key's stateful tree (FXMSS): the two structure bytes of the secret key. It decides how
/// many stateful signatures the key has and how large each one is; it is not part of the public key or of a
/// signature, so a verifier never learns it.
/// </summary>
/// <param name="IsBalanced">
/// False for the unbalanced tree (a spine with one leaf per level: <c>depth + 1</c> signatures, the first one the
/// smallest, each later one 16 bytes larger), true for a balanced tree (<c>2^depth</c> signatures of one size).
/// </param>
/// <param name="Depth">The depth of the tree. A depth of 0 has no stateful signature at all.</param>
public readonly record struct ShrincsStructure(bool IsBalanced, byte Depth)
{
    private const int IndexBits = 64;
    private const int NodeLen = 16;
    private const int WotsCSignatureLen = 2 + 32 * NodeLen;

    /// <summary>An unbalanced tree of <paramref name="depth"/> levels: <c>depth + 1</c> stateful signatures.</summary>
    public static ShrincsStructure Unbalanced(byte depth) => new(false, depth);

    /// <summary>A balanced tree of <paramref name="depth"/> levels: <c>2^depth</c> stateful signatures.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The depth is over 64.</exception>
    public static ShrincsStructure Balanced(byte depth)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(depth, ShrincsConstants.BalancedMaxDepth);
        return new ShrincsStructure(true, depth);
    }

    /// <summary>Whether the two structure bytes are a shape this scheme defines.</summary>
    public static bool TryParse(ReadOnlySpan<byte> bytes, out ShrincsStructure structure)
    {
        structure = default;
        if (bytes.Length != 2 || bytes[0] > 1 || (bytes[0] == 1 && bytes[1] > ShrincsConstants.BalancedMaxDepth))
            return false;

        structure = new ShrincsStructure(bytes[0] == 1, bytes[1]);
        return true;
    }

    /// <summary>The two structure bytes: shape (0 unbalanced, 1 balanced), then depth.</summary>
    public byte[] ToBytes() => [(byte)(IsBalanced ? 1 : 0), Depth];

    /// <summary>
    /// The number of stateful signatures: the counters <c>0 .. Capacity - 1</c> each select one leaf. Null when it
    /// does not fit 64 bits (a balanced tree of depth 64).
    /// </summary>
    public ulong? Capacity
    {
        get
        {
            if (Depth == 0)
                return 0;
            if (!IsBalanced)
                return (ulong)Depth + 1;

            return Depth >= IndexBits ? null : 1UL << Depth;
        }
    }

    /// <summary>
    /// The number of one-time keys key generation computes. Null when it does not fit 64 bits.
    /// </summary>
    public ulong? LeafCount
    {
        get
        {
            if (!IsBalanced)
                return (ulong)Depth + 1;

            return Depth >= IndexBits ? null : 1UL << Depth;
        }
    }

    /// <summary>
    /// The leaf a counter selects (<c>shrincs_sf_leaf_select</c>): its index and height, or null when the counter is
    /// out of range, which means the stateless path.
    /// </summary>
    public (ulong LeafIndex, byte LeafHeight)? LeafPosition(ulong counter)
    {
        if (Depth == 0)
            return null;

        if (!IsBalanced)
        {
            if (counter == Depth)
                return (0, (byte)(ShrincsConstants.FxmssHeight - Depth));

            return counter < Depth ? (1, (byte)(ShrincsConstants.FxmssHeight - 1 - (int)counter)) : null;
        }

        if (Depth >= IndexBits || counter < 1UL << Depth)
            return (counter, (byte)(ShrincsConstants.FxmssHeight - Depth));

        return null;
    }

    /// <summary>
    /// The size of the signature made with <paramref name="counter"/>; the stateless size for null or a counter out
    /// of range. A fee estimate needs it before signing: signatures of an unbalanced tree grow with the counter.
    /// </summary>
    public int SignatureLen(ulong? counter)
    {
        if (counter is null || LeafPosition(counter.Value) is not { } position)
            return ShrincsConstants.StatelessSignatureLen;

        return StatefulSignatureLen(position.LeafHeight);
    }

    /// <summary>The size of a stateful signature whose first byte (the leaf height) is given.</summary>
    public static int StatefulSignatureLen(byte leafHeight)
    {
        var leafDepth = ShrincsConstants.FxmssHeight - leafHeight;
        return 1 + NodeLen + LeafIndexLen(leafDepth) + WotsCSignatureLen + leafDepth * NodeLen;
    }

    /// <summary>The number of bytes that encode a leaf index at <paramref name="leafDepth"/>.</summary>
    public static int LeafIndexLen(int leafDepth) => (Math.Min(leafDepth, IndexBits) + 7) / 8;
}