using System.Diagnostics.CodeAnalysis;

namespace NLightning.Domain.Onchain.P2mr;

/// <summary>
/// The bech32m address of a P2MR output: witness version 2 and the 32-byte Merkle root, <c>bc1z...</c> on mainnet,
/// <c>tb1z...</c> on signet and testnet, <c>bcrt1z...</c> on regtest (BIP 350 encoding, BIP 360 output).
/// </summary>
public static class P2mrAddress
{
    private const string Charset = "qpzry9x8gf2tvdw0s3jn54khce6mua7l";
    private const uint Bech32MConst = 0x2bc830a3;
    private const int ChecksumLen = 6;

    /// <summary>The address of the Merkle root <paramref name="merkleRoot"/> under <paramref name="hrp"/>.</summary>
    /// <exception cref="ArgumentException">The root is not 32 bytes or the prefix is not a bech32 prefix.</exception>
    public static string Encode(string hrp, ReadOnlySpan<byte> merkleRoot)
    {
        ArgumentException.ThrowIfNullOrEmpty(hrp);
        if (merkleRoot.Length != P2mrConstants.ProgramLen)
            throw new ArgumentException("A P2MR witness program is 32 bytes", nameof(merkleRoot));
        if (hrp.Any(c => c is < (char)33 or > (char)126 || char.IsAsciiLetterUpper(c)))
            throw new ArgumentException("Not a lower-case bech32 prefix", nameof(hrp));

        var data = new List<byte> { P2mrConstants.WitnessVersion };
        var accumulator = 0;
        var bits = 0;
        foreach (var value in merkleRoot)
        {
            accumulator = (accumulator << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                data.Add((byte)((accumulator >> bits) & 31));
            }
        }

        if (bits > 0)
            data.Add((byte)((accumulator << (5 - bits)) & 31));

        var checksumInput = HrpExpand(hrp);
        checksumInput.AddRange(data);
        checksumInput.AddRange(new byte[ChecksumLen]);
        var polymod = Polymod(checksumInput) ^ Bech32MConst;

        var address = new char[hrp.Length + 1 + data.Count + ChecksumLen];
        hrp.CopyTo(address);
        address[hrp.Length] = '1';
        for (var i = 0; i < data.Count; i++)
            address[hrp.Length + 1 + i] = Charset[data[i]];
        for (var i = 0; i < ChecksumLen; i++)
            address[hrp.Length + 1 + data.Count + i] = Charset[(int)((polymod >> (5 * (ChecksumLen - 1 - i))) & 31)];

        return new string(address);
    }

    /// <summary>
    /// Decodes a P2MR address: a bech32m string whose witness version is 2 and whose program is 32 bytes. Anything
    /// else, a bech32 (not bech32m) checksum and mixed case included, is false.
    /// </summary>
    public static bool TryDecode(string? address, [NotNullWhen(true)] out string? hrp,
                                 [NotNullWhen(true)] out byte[]? merkleRoot)
    {
        hrp = null;
        merkleRoot = null;
        if (string.IsNullOrEmpty(address) || address.Length > 90)
            return false;

        var hasLower = address.Any(char.IsAsciiLetterLower);
        var hasUpper = address.Any(char.IsAsciiLetterUpper);
        if (hasLower && hasUpper)
            return false;

        var lower = address.ToLowerInvariant();
        var separator = lower.LastIndexOf('1');
        if (separator < 1 || separator + 1 + ChecksumLen > lower.Length)
            return false;

        var prefix = lower[..separator];
        if (prefix.Any(c => c is < (char)33 or > (char)126))
            return false;

        var values = new List<byte>(lower.Length - separator - 1);
        foreach (var c in lower.AsSpan(separator + 1))
        {
            var index = Charset.IndexOf(c);
            if (index < 0)
                return false;

            values.Add((byte)index);
        }

        var checksumInput = HrpExpand(prefix);
        checksumInput.AddRange(values);
        if (Polymod(checksumInput) != Bech32MConst)
            return false;

        var dataLength = values.Count - ChecksumLen;
        if (dataLength < 1 || values[0] != P2mrConstants.WitnessVersion)
            return false;

        var program = new List<byte>(P2mrConstants.ProgramLen);
        var accumulator = 0;
        var bits = 0;
        for (var i = 1; i < dataLength; i++)
        {
            accumulator = ((accumulator << 5) | values[i]) & 0xfff;
            bits += 5;
            if (bits < 8)
                continue;

            bits -= 8;
            program.Add((byte)(accumulator >> bits));
        }

        // BIP 173: at most four padding bits, all zero.
        if (bits >= 5 || (accumulator & ((1 << bits) - 1)) != 0 || program.Count != P2mrConstants.ProgramLen)
            return false;

        hrp = prefix;
        merkleRoot = program.ToArray();
        return true;
    }

    private static List<byte> HrpExpand(string hrp)
    {
        var expanded = new List<byte>(2 * hrp.Length + 1);
        expanded.AddRange(hrp.Select(c => (byte)(c >> 5)));
        expanded.Add(0);
        expanded.AddRange(hrp.Select(c => (byte)(c & 31)));
        return expanded;
    }

    private static uint Polymod(List<byte> values)
    {
        ReadOnlySpan<uint> generator = [0x3b6a57b2, 0x26508e6d, 0x1ea119fa, 0x3d4233dd, 0x2a1462b3];
        uint checksum = 1;
        foreach (var value in values)
        {
            var top = checksum >> 25;
            checksum = ((checksum & 0x1ffffff) << 5) ^ value;
            for (var i = 0; i < 5; i++)
                if (((top >> i) & 1) != 0)
                    checksum ^= generator[i];
        }

        return checksum;
    }
}