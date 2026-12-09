using System.Buffers.Binary;

namespace NLightning.Infrastructure.Bitcoin.Crypto.Shrincs;

/// <summary>
/// A SHRINCS hash address (22 bytes): where in a key's structure a hash is computed. The stateless format is
/// <c>layer || tree address (8) || type || keypair (4) || word (4) || word (4)</c>; the stateful one puts a node
/// height and index in the first nine bytes.
/// </summary>
internal readonly record struct ShrincsAdrs(byte Height, ulong Index, byte Type, uint Word1, uint Word2, uint Word3)
{
    private const byte SlWotsTwHash = 0;
    private const byte SlWotsTwPk = 1;
    private const byte SlXmssTree = 2;
    private const byte SlForsTree = 3;
    private const byte SlForsRoots = 4;
    private const byte SlWotsTwPrf = 5;
    private const byte SlForsPrf = 6;
    private const byte SfWotsCHash = 16;
    private const byte SfWotsCPk = 17;
    private const byte SfFxmssTree = 18;
    private const byte SfWotsCPrf = 21;
    private const byte SfWotsCGrind = 22;

    public void Write(Span<byte> destination)
    {
        destination[0] = Height;
        BinaryPrimitives.WriteUInt64BigEndian(destination[1..], Index);
        destination[9] = Type;
        BinaryPrimitives.WriteUInt32BigEndian(destination[10..], Word1);
        BinaryPrimitives.WriteUInt32BigEndian(destination[14..], Word2);
        BinaryPrimitives.WriteUInt32BigEndian(destination[18..], Word3);
    }

    public static ShrincsAdrs WotsTwHash(byte layer, ulong tree, uint keypair, uint chain, uint hash) =>
        new(layer, tree, SlWotsTwHash, keypair, chain, hash);

    public static ShrincsAdrs WotsTwPrf(byte layer, ulong tree, uint keypair, uint chain) =>
        new(layer, tree, SlWotsTwPrf, keypair, chain, 0);

    public static ShrincsAdrs WotsTwPk(byte layer, ulong tree, uint keypair) =>
        new(layer, tree, SlWotsTwPk, keypair, 0, 0);

    public static ShrincsAdrs XmssTree(byte layer, ulong tree, uint treeHeight, uint treeIndex) =>
        new(layer, tree, SlXmssTree, 0, treeHeight, treeIndex);

    public static ShrincsAdrs ForsTree(byte layer, ulong tree, uint keypair, uint treeHeight, uint treeIndex) =>
        new(layer, tree, SlForsTree, keypair, treeHeight, treeIndex);

    public static ShrincsAdrs ForsRoots(byte layer, ulong tree, uint keypair) =>
        new(layer, tree, SlForsRoots, keypair, 0, 0);

    public static ShrincsAdrs ForsPrf(byte layer, ulong tree, uint keypair, uint treeIndex) =>
        new(layer, tree, SlForsPrf, keypair, 0, treeIndex);

    public static ShrincsAdrs WotsCHash(byte height, ulong index, uint chain, uint hash) =>
        new(height, index, SfWotsCHash, 0, chain, hash);

    /// <summary>The tree shape and depth are part of the address, so a key of another structure shares no chain.</summary>
    public static ShrincsAdrs WotsCPrf(byte height, ulong index, bool balanced, byte depth, uint chain) =>
        new(height, index, SfWotsCPrf, ((balanced ? 1u : 0u) << 24) + ((uint)depth << 16), chain, 0);

    public static ShrincsAdrs WotsCPk(byte height, ulong index) => new(height, index, SfWotsCPk, 0, 0, 0);

    public static ShrincsAdrs WotsCGrind(byte height, ulong index) => new(height, index, SfWotsCGrind, 0, 0, 0);

    public static ShrincsAdrs FxmssTree(byte height, ulong index) => new(height, index, SfFxmssTree, 0, 0, 0);
}