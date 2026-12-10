namespace NLightning.Domain.Onchain.P2mr;

/// <summary>
/// What a leaf script of a P2MR tree must look like before this library builds an output with it: the relay
/// policy the SHRINCSNET consensus code applies to a spend, applied to the script when the tree is made. Consensus
/// accepts several things <b>without checking any signature</b> (reserved for later soft forks); an output built
/// with one of them is anyone-can-spend:
/// <list type="bullet">
/// <item>a leaf version other than 0xc2 (PQC) and 0xc4 (ECC);</item>
/// <item>a script with an <c>OP_SUCCESSx</c> opcode anywhere, even inside what looks like data after a bad push;</item>
/// <item>a public key of an unknown type handed to a signature opcode (a PQC key whose first byte is not 0x01,
/// 0x03 or 0x07; an ECC key that is not 66 or 98 bytes).</item>
/// </list>
/// A key of a known type with the wrong size makes the script unspendable, and is refused too.
/// </summary>
public static class P2mrLeafPolicy
{
    private const byte OpPushData1 = 0x4c;
    private const byte OpPushData2 = 0x4d;
    private const byte OpPushData4 = 0x4e;
    private const byte OpCheckSig = 0xac;
    private const byte OpCheckSigVerify = 0xad;
    private const byte OpCheckSigAdd = 0xba;

    /// <summary>Null when the leaf is safe to build an output with; otherwise why it is not.</summary>
    public static string? Check(byte leafVersion, ReadOnlySpan<byte> script)
    {
        if (leafVersion is not (P2mrConstants.LeafVersionPqc or P2mrConstants.LeafVersionEcc))
            return $"leaf version 0x{leafVersion:x2} is undefined: consensus accepts any spend of it";
        if (script.IsEmpty)
            return "an empty script";

        byte[]? lastPush = null;
        var position = 0;
        while (position < script.Length)
        {
            var opcode = script[position++];
            if (opcode <= OpPushData4)
            {
                if (!TryReadPush(script, opcode, ref position, out lastPush))
                    return "a push runs past the end of the script";

                continue;
            }

            if (IsOpSuccess(opcode))
                return $"opcode 0x{opcode:x2} is OP_SUCCESS: consensus accepts any spend of the script";

            if (opcode is OpCheckSig or OpCheckSigVerify or OpCheckSigAdd)
            {
                if (lastPush is null)
                    return "a signature opcode whose public key is not pushed right before it";
                if (CheckKey(leafVersion, lastPush) is { } keyError)
                    return keyError;
            }

            lastPush = null;
        }

        return null;
    }

    /// <summary>Null when <paramref name="publicKey"/> is a key the leaf version checks signatures for.</summary>
    public static string? CheckKey(byte leafVersion, ReadOnlySpan<byte> publicKey)
    {
        if (publicKey.IsEmpty)
            return "an empty public key";

        if (leafVersion == P2mrConstants.LeafVersionEcc)
            return publicKey.Length is P2mrConstants.EccKeyP521Len or P2mrConstants.EccKeyHybridSecp256K1Len
                       ? null
                       : $"a {publicKey.Length}-byte key is an unknown key type in the ECC leaf version: any signature passes";

        var expected = publicKey[0] switch
        {
            P2mrConstants.KeyTypeShrincs => P2mrConstants.PqcKeyShrincsLen,
            P2mrConstants.KeyTypeHybrid => P2mrConstants.PqcKeyHybridLen,
            P2mrConstants.KeyTypeHybridSecp256K1 => P2mrConstants.PqcKeyHybridSecp256K1Len,
            _ => 0
        };
        if (expected == 0)
            return $"key type 0x{publicKey[0]:x2} is unknown in the PQC leaf version: any signature passes";

        return publicKey.Length == expected
                   ? null
                   : $"a key of type 0x{publicKey[0]:x2} is {expected} bytes, not {publicKey.Length}: the script cannot be spent";
    }

    /// <summary>The <c>OP_SUCCESSx</c> opcodes of BIP 342.</summary>
    public static bool IsOpSuccess(byte opcode) =>
        opcode is 80 or 98 or (>= 126 and <= 129) or (>= 131 and <= 134) or (>= 137 and <= 138)
            or (>= 141 and <= 142) or (>= 149 and <= 153) or (>= 187 and <= 254);

    private static bool TryReadPush(ReadOnlySpan<byte> script, byte opcode, ref int position, out byte[]? push)
    {
        push = null;
        long length = opcode;
        var lengthBytes = opcode switch
        {
            OpPushData1 => 1,
            OpPushData2 => 2,
            OpPushData4 => 4,
            _ => 0
        };
        if (lengthBytes > 0)
        {
            if (script.Length - position < lengthBytes)
                return false;

            length = 0;
            for (var i = 0; i < lengthBytes; i++)
                length |= (long)script[position + i] << (8 * i);
            position += lengthBytes;
        }

        if (script.Length - position < length)
            return false;

        push = script.Slice(position, (int)length).ToArray();
        position += (int)length;
        return true;
    }
}