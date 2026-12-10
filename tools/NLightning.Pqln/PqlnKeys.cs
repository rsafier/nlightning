using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace NLightning.Pqln;

using Domain.Crypto.Constants;
using Domain.Crypto.Interfaces;
using Domain.Crypto.Models;
using Domain.Onchain.P2mr;
using Infrastructure.Bitcoin.Crypto.P521;

/// <summary>
/// The keys of one side of one channel: five SHRINCS keys (funding, htlc, delayed, payment, revocation; balanced
/// depth-8 trees, 256 stateful signatures of 660 bytes each, the size py-pqln budgets its fees for), two P-521 keys
/// (funding_ecc, payment_ecc) and the per-commitment secrets. Derived from the node seed and a channel index with
/// py-pqln's own derivation (<c>pqln/keys.py</c>), so a seed gives the same keys in both implementations.
/// </summary>
/// <remarks>
/// Every SHRINCS signature goes through <see cref="IShrincsService.SignStatefulAsync"/>, whose one counter store is
/// bound when the node is built: the counter is claimed for the message and committed before the signature exists,
/// and signing the same message again (a retransmission, a rebroadcast) returns the same signature with the same
/// counter. There is no stateless fallback: a key that has signed 256 messages refuses (fees are sized for 660-byte
/// signatures), and so does a key whose counter state is missing.
/// </remarks>
internal sealed class PqlnChannelKeys
{
    public static readonly string[] ShrincsRoles = ["funding", "htlc", "delayed", "payment", "revocation"];
    public static readonly string[] P521Roles = ["funding_ecc", "payment_ecc"];

    /// <summary>A balanced tree of depth 8: the structure bytes <c>01 08</c>.</summary>
    public static readonly ShrincsStructure Structure = ShrincsStructure.Balanced(8);

    public const int ShrincsSignatureLen = 660;
    public const int PqcSignatureLen = ShrincsSignatureLen + 1;
    public const int EccSignatureLen = 133;
    private const byte SighashAll = 0x01;

    private readonly Dictionary<string, byte[]> _shrincsSecret = [];
    private readonly Dictionary<string, byte[]> _shrincsPublic = [];
    private readonly Dictionary<string, byte[]> _p521Secret = [];
    private readonly Dictionary<string, byte[]> _p521Public = [];
    private readonly byte[] _perCommitSeed;
    private readonly IShrincsService _shrincs;
    private readonly IP521SchnorrService _p521;

    private PqlnChannelKeys(byte[] perCommitSeed, IShrincsService shrincs, IP521SchnorrService p521)
    {
        _perCommitSeed = perCommitSeed;
        _shrincs = shrincs;
        _p521 = p521;
    }

    /// <summary>
    /// Loads the keys of channel <paramref name="index"/>. At the first use it generates them, saves them, and
    /// records each SHRINCS key in the counter store with every one-time key unused; a key set that was saved but
    /// whose registration did not finish is registered then (it has never signed). Keys whose registration finished
    /// are never registered again: if their counter state is gone, signing refuses.
    /// </summary>
    public static async Task<PqlnChannelKeys> LoadAsync(byte[] nodeSeed, string keyDirectory, int index,
                                                        IShrincsService shrincs, IP521SchnorrService p521,
                                                        CancellationToken ct)
    {
        Directory.CreateDirectory(keyDirectory);
        var keys = new PqlnChannelKeys(SHA256.HashData(Tagged(nodeSeed, "pqln/percommit/", null, index)), shrincs, p521);
        var path = Path.Combine(keyDirectory, $"{index}-shrincs.json");
        var stored = File.Exists(path)
                         ? JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(path, ct)) ?? []
                         : [];
        var registered = stored.GetValueOrDefault(RegisteredKey) == "true";
        foreach (var role in ShrincsRoles)
        {
            // Key generation computes the whole tree, so the secret key (which holds its roots) is kept.
            if (!stored.TryGetValue(role, out var secretHex))
            {
                var seed = SHA384.HashData(Tagged(nodeSeed, "pqln/shrincs/", role, index));
                secretHex = Convert.ToHexStringLower(shrincs.GenerateKey(seed, Structure).SecretKey);
                stored[role] = secretHex;
            }

            keys._shrincsSecret[role] = Convert.FromHexString(secretHex);
            keys._shrincsPublic[role] = P2mrScripts.PqcShrincsKey(shrincs.GetPublicKey(keys._shrincsSecret[role]));
        }

        if (!registered)
        {
            stored[RegisteredKey] = "false";
            PqlnFiles.WriteSecret(path, JsonSerializer.Serialize(stored));
            foreach (var role in ShrincsRoles)
                await keys.RegisterIfNewAsync(role, ct);
            stored[RegisteredKey] = "true";
            PqlnFiles.WriteSecret(path, JsonSerializer.Serialize(stored));
        }

        foreach (var role in P521Roles)
        {
            var secret = P521Schnorr.SecretKeyFromSeed(SHA256.HashData(Tagged(nodeSeed, "pqln/p521/", role, index)));
            keys._p521Secret[role] = secret;
            keys._p521Public[role] = p521.GetPublicKey(secret);
        }

        return keys;
    }

    private const string RegisteredKey = "registered";

    /// <summary>A registration that was interrupted may have recorded some of the keys already.</summary>
    private async Task RegisterIfNewAsync(string role, CancellationToken ct)
    {
        try
        {
            await _shrincs.PeekNextCounterAsync(_shrincsSecret[role], ct);
        }
        catch (Domain.Exceptions.ShrincsStateException)
        {
            await _shrincs.RegisterKeyAsync(_shrincsSecret[role], ct);
        }
    }

    /// <summary>The public keys by role, hex, as <c>open_channel</c> and <c>accept_channel</c> carry them.</summary>
    public Dictionary<string, string> Public()
    {
        var keys = ShrincsRoles.ToDictionary(r => r, r => Convert.ToHexStringLower(_shrincsPublic[r]));
        foreach (var role in P521Roles)
            keys[role] = Convert.ToHexStringLower(_p521Public[role]);

        return keys;
    }

    /// <summary><c>HMAC-SHA256(per-commitment seed, n as 8 bytes big-endian)</c>.</summary>
    public byte[] PerCommitmentSecret(long n)
    {
        Span<byte> number = stackalloc byte[8];
        System.Buffers.Binary.BinaryPrimitives.WriteInt64BigEndian(number, n);
        return HMACSHA256.HashData(_perCommitSeed, number);
    }

    public byte[] RevocationHash(long n) => SHA256.HashData(PerCommitmentSecret(n));

    /// <summary>The next unused counter of each SHRINCS key, for the channel summary.</summary>
    public async Task<Dictionary<string, ulong>> CountersAsync(CancellationToken ct)
    {
        var counters = new Dictionary<string, ulong>();
        foreach (var role in ShrincsRoles)
            counters[role] = await _shrincs.PeekNextCounterAsync(_shrincsSecret[role], ct);

        return counters;
    }

    /// <summary>
    /// A signature as pushed in a PQC leaf: a stateful SHRINCS signature of the 32-byte signature message, then the
    /// hash type SIGHASH_ALL. The counter is committed to the store, with the message's digest, before the signature
    /// is made; the same message again gives the same signature and counter.
    /// </summary>
    public async Task<byte[]> SignPqcAsync(string role, byte[] sighash, CancellationToken ct)
    {
        var signature = await _shrincs.SignStatefulAsync(_shrincsSecret[role], sighash, ReadOnlyMemory<byte>.Empty,
                                                         ShrincsExhaustionPolicy.Fail, ct);
        if (signature.Signature.Length != ShrincsSignatureLen)
            throw new InvalidOperationException($"A SHRINCS signature of {signature.Signature.Length} bytes");

        return [.. signature.Signature, SighashAll];
    }

    /// <summary>
    /// A P-521 signature with the hash type SIGHASH_ALL (133 bytes), for an ECC leaf. The only place this peer signs
    /// with P-521 is a cooperative close through the funding output's ECC leaf (<c>funding_ecc</c>); the
    /// <c>payment_ecc</c> key never signs (we sweep to_remote through its PQC leaf). The P-521 code is not
    /// constant-time (NL-1436), so a close the <b>peer</b> starts through that leaf is refused unless the node was
    /// started with <see cref="PqlnNodeOptions.AllowEccClose"/>.
    /// </summary>
    public byte[] SignEcc(string role, byte[] sighash) => [.. _p521.Sign(_p521Secret[role], sighash), SighashAll];

    /// <summary>Checks a signature, as pushed, for a 49-byte SHRINCS key of the PQC leaf version.</summary>
    public bool VerifyPqc(byte[] pqcPublicKey, byte[] sighash, byte[] signatureWithHashType) =>
        pqcPublicKey.Length == P2mrConstants.PqcKeyShrincsLen && pqcPublicKey[0] == P2mrConstants.KeyTypeShrincs
     && signatureWithHashType.Length >= 2 && signatureWithHashType[^1] == SighashAll
     && _shrincs.Verify(sighash, signatureWithHashType.AsSpan(..^1), default, pqcPublicKey.AsSpan(1));

    public bool VerifyEcc(byte[] publicKey, byte[] sighash, byte[] signatureWithHashType) =>
        signatureWithHashType.Length == EccSignatureLen && signatureWithHashType[^1] == SighashAll
     && _p521.Verify(publicKey, sighash, signatureWithHashType.AsSpan(..^1));

    /// <summary><c>seed || tag || role || index (4 bytes, big-endian)</c>.</summary>
    internal static byte[] Tagged(byte[] seed, string tag, string? role, int index) =>
    [
        .. seed, .. Encoding.ASCII.GetBytes(tag), .. Encoding.ASCII.GetBytes(role ?? string.Empty),
        (byte)(index >> 24), (byte)(index >> 16), (byte)(index >> 8), (byte)index
    ];

    /// <summary>The seed size SHRINCS key generation takes: SHA-384 gives exactly that.</summary>
    internal const int SeedLen = ShrincsConstants.SeedLen;
}

internal static class PqlnFiles
{
    /// <summary>Writes a file through a temporary file, a flush to disk and a rename.</summary>
    public static void WriteAtomic(string path, string content)
    {
        var temporary = path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(Encoding.UTF8.GetBytes(content));
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }

    /// <summary><see cref="WriteAtomic"/> with owner-only permissions.</summary>
    public static void WriteSecret(string path, string content)
    {
        WriteAtomic(path, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }
}