using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using NBitcoin;

namespace NLightning.Infrastructure.Bitcoin.P2mr;
/// <summary>
/// The signature message of a P2MR spend: that of BIP 342 (BIP 341 with <c>ext_flag</c> 1, the tapleaf hash, which
/// commits to the leaf version, and the code separator position), with <c>key_version</c> set by the key: the key
/// type (0x01, 0x03, 0x07) in the PQC leaf version, 0x00 for a 66-byte and 0x06 for a 98-byte key in the ECC one.
/// Mirrors <c>SignatureHashSchnorr</c> of the SHRINCSNET Bitcoin Core fork (NL-1433).
/// </summary>
internal static class P2mrSignatureHash
{
    private const byte SighashAll = 0x01;
    private const byte SighashNone = 0x02;
    private const byte SighashSingle = 0x03;
    private const byte SighashOutputMask = 0x03;
    private const byte SighashAnyoneCanPay = 0x80;

    private static readonly byte[] s_tag = SHA256.HashData(Encoding.ASCII.GetBytes("TapSighash"));

    /// <summary>
    /// The 32-byte signature message hash, or null when there is none: an undefined hash type, or SIGHASH_SINGLE
    /// for an input without a matching output.
    /// </summary>
    /// <param name="transaction">The spending transaction.</param>
    /// <param name="inputIndex">The input that spends the P2MR output.</param>
    /// <param name="spentOutputs">The outputs spent by every input, in input order.</param>
    /// <param name="hashType">0x00 (as SIGHASH_ALL), 0x01-0x03 or 0x81-0x83.</param>
    /// <param name="leafHash">The tapleaf hash of the executed script under its leaf version.</param>
    /// <param name="keyVersion">See the summary.</param>
    /// <param name="annex">The annex witness element (with its 0x50 prefix), if there is one.</param>
    /// <param name="codeSeparatorPosition">The position of the last executed OP_CODESEPARATOR; none by default.</param>
    public static byte[]? Compute(Transaction transaction, int inputIndex, IReadOnlyList<TxOut> spentOutputs,
                                  byte hashType, ReadOnlySpan<byte> leafHash, byte keyVersion,
                                  ReadOnlySpan<byte> annex = default, uint codeSeparatorPosition = uint.MaxValue)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentNullException.ThrowIfNull(spentOutputs);
        if (spentOutputs.Count != transaction.Inputs.Count)
            throw new ArgumentException("One spent output per input is needed", nameof(spentOutputs));
        ArgumentOutOfRangeException.ThrowIfNegative(inputIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(inputIndex, transaction.Inputs.Count);
        if (leafHash.Length != 32)
            throw new ArgumentException("A tapleaf hash is 32 bytes", nameof(leafHash));
        if (!P2mrSigner.IsDefinedHashType(hashType))
            return null;

        var outputType = hashType == 0 ? SighashAll : (byte)(hashType & SighashOutputMask);
        var anyoneCanPay = (hashType & SighashAnyoneCanPay) != 0;
        if (outputType == SighashSingle && inputIndex >= transaction.Outputs.Count)
            return null;

        using var message = new MemoryStream();
        message.Write(s_tag);
        message.Write(s_tag);
        message.WriteByte(0); // epoch
        message.WriteByte(hashType);
        WriteUInt32(message, transaction.Version);
        WriteUInt32(message, transaction.LockTime.Value);

        if (!anyoneCanPay)
        {
            using var prevouts = new MemoryStream();
            using var amounts = new MemoryStream();
            using var scripts = new MemoryStream();
            using var sequences = new MemoryStream();
            for (var i = 0; i < transaction.Inputs.Count; i++)
            {
                prevouts.Write(transaction.Inputs[i].PrevOut.ToBytes());
                WriteInt64(amounts, spentOutputs[i].Value.Satoshi);
                WriteScript(scripts, spentOutputs[i].ScriptPubKey);
                WriteUInt32(sequences, transaction.Inputs[i].Sequence.Value);
            }

            message.Write(SHA256.HashData(prevouts.ToArray()));
            message.Write(SHA256.HashData(amounts.ToArray()));
            message.Write(SHA256.HashData(scripts.ToArray()));
            message.Write(SHA256.HashData(sequences.ToArray()));
        }

        if (outputType is not (SighashNone or SighashSingle))
        {
            using var outputs = new MemoryStream();
            foreach (var output in transaction.Outputs)
                WriteOutput(outputs, output);
            message.Write(SHA256.HashData(outputs.ToArray()));
        }

        // spend_type: ext_flag 1 (a script spend), and the low bit says whether there is an annex.
        message.WriteByte((byte)(2 + (annex.IsEmpty ? 0 : 1)));
        if (anyoneCanPay)
        {
            message.Write(transaction.Inputs[inputIndex].PrevOut.ToBytes());
            WriteOutput(message, spentOutputs[inputIndex]);
            WriteUInt32(message, transaction.Inputs[inputIndex].Sequence.Value);
        }
        else
        {
            WriteUInt32(message, (uint)inputIndex);
        }

        if (!annex.IsEmpty)
        {
            using var annexStream = new MemoryStream();
            annexStream.Write(P2mrSpendVerifier.CompactSize(annex.Length));
            annexStream.Write(annex);
            message.Write(SHA256.HashData(annexStream.ToArray()));
        }

        if (outputType == SighashSingle)
        {
            using var single = new MemoryStream();
            WriteOutput(single, transaction.Outputs[inputIndex]);
            message.Write(SHA256.HashData(single.ToArray()));
        }

        message.Write(leafHash);
        message.WriteByte(keyVersion);
        WriteUInt32(message, codeSeparatorPosition);

        return SHA256.HashData(message.ToArray());
    }

    private static void WriteOutput(Stream stream, TxOut output)
    {
        WriteInt64(stream, output.Value.Satoshi);
        WriteScript(stream, output.ScriptPubKey);
    }

    private static void WriteScript(Stream stream, Script script)
    {
        var bytes = script.ToBytes();
        stream.Write(P2mrSpendVerifier.CompactSize(bytes.Length));
        stream.Write(bytes);
    }

    private static void WriteUInt32(Stream stream, uint value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, value);
        stream.Write(bytes);
    }

    private static void WriteInt64(Stream stream, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        stream.Write(bytes);
    }
}