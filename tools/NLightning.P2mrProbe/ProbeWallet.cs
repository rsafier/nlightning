using System.Security.Cryptography;
using System.Text.Json;

namespace NLightning.P2mrProbe;

using Domain.Crypto.Constants;
using Domain.Crypto.Interfaces;
using Domain.Crypto.Models;
using Domain.Onchain.P2mr;
using Domain.Protocol.Constants;

/// <summary>
/// The probe's key set and its script tree. One address with three single-key leaves:
/// <c>shrincs</c> (PQC, type 0x01), <c>hybrid</c> (PQC, type 0x07: SHRINCS + P-521 + secp256k1) and <c>ecc</c> (ECC,
/// the 98-byte P-521 + secp256k1 key). Every leaf has keys of its own: a key file of version 2 shares no P-521 or
/// secp256k1 key between the hybrid and the ECC leaf (version 1 files, which did, still load). The key file holds
/// the secret keys in the clear with owner-only permissions; nothing here ever prints them.
/// </summary>
internal sealed class ProbeWallet
{
    public const string KeyFileName = "keys.json";
    public const string CounterFileName = "shrincs-counters.state";

    private ProbeWallet(P2mrPqcSigningKey shrincs, P2mrPqcSigningKey hybrid, P2mrEccSigningKey ecc, IP2mrSigner signer)
    {
        Shrincs = shrincs;
        Hybrid = hybrid;
        Ecc = ecc;
        Tree = P2mrScriptTree.FromLeaves([
            P2mrTreeNode.PqcLeaf(signer.GetPublicKey(shrincs)),
            P2mrTreeNode.PqcLeaf(signer.GetPublicKey(hybrid)),
            P2mrTreeNode.EccLeaf(signer.GetPublicKey(ecc))
        ]);
    }

    public P2mrPqcSigningKey Shrincs { get; }
    public P2mrPqcSigningKey Hybrid { get; }
    public P2mrEccSigningKey Ecc { get; }
    public P2mrScriptTree Tree { get; }
    public string Address => Tree.GetAddress(ShrincsNetConstants.AddressHrp);

    /// <summary>
    /// Generates a key set, writes it, and records both SHRINCS keys in the counter journal the service is bound
    /// to (which the caller has just created). It refuses to replace an existing key set.
    /// </summary>
    public static async Task<ProbeWallet> CreateAsync(string directory, byte depth, IShrincsService shrincs,
                                                      IP521SchnorrService p521, IP2mrSigner signer,
                                                      CancellationToken ct)
    {
        var path = Path.Combine(directory, KeyFileName);
        if (File.Exists(path))
            throw new InvalidOperationException($"{path} exists: a key set is never replaced");

        var structure = ShrincsStructure.Unbalanced(depth);
        var shrincsSecret = shrincs.GenerateKey(NewSeed(), structure).SecretKey;
        var hybridSecret = shrincs.GenerateKey(NewSeed(), structure).SecretKey;
        var file = new KeyFile
        {
            Version = 2,
            ShrincsSecretKey = Convert.ToHexStringLower(shrincsSecret),
            HybridShrincsSecretKey = Convert.ToHexStringLower(hybridSecret),
            P521SecretKey = Convert.ToHexStringLower(p521.GenerateSecretKey()),
            Secp256K1SecretKey = Convert.ToHexStringLower(NewSecp256K1Secret()),
            EccP521SecretKey = Convert.ToHexStringLower(p521.GenerateSecretKey()),
            EccSecp256K1SecretKey = Convert.ToHexStringLower(NewSecp256K1Secret())
        };

        // The counters first: a key file without its counter lines can only sign statelessly, which is safe.
        await shrincs.RegisterKeyAsync(shrincsSecret, ct);
        await shrincs.RegisterKeyAsync(hybridSecret, ct);

        // Exclusive and owner-only from the first byte.
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using (var stream = new FileStream(path, options))
        {
            await JsonSerializer.SerializeAsync(stream, file, cancellationToken: ct);
            stream.Flush(flushToDisk: true);
        }

        return FromFile(file, signer);
    }

    public static ProbeWallet Load(string directory, IP2mrSigner signer)
    {
        var path = Path.Combine(directory, KeyFileName);
        if (!File.Exists(path))
            throw new InvalidOperationException($"No key set in {directory}: run 'init' first");
        if (!OperatingSystem.IsWindows()
         && (File.GetUnixFileMode(path) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
            throw new InvalidOperationException(
                $"{path} holds secret keys and is readable by others or executable: make it owner-only (chmod 600)");

        var file = JsonSerializer.Deserialize<KeyFile>(File.ReadAllText(path))
                ?? throw new InvalidOperationException("The key file is empty");
        if (file.Version is not (1 or 2))
            throw new InvalidOperationException($"Unknown key file version {file.Version}");

        return FromFile(file, signer);
    }

    private static ProbeWallet FromFile(KeyFile file, IP2mrSigner signer)
    {
        var p521 = Convert.FromHexString(file.P521SecretKey);
        var secp = Convert.FromHexString(file.Secp256K1SecretKey);

        // Version 1 used one P-521 and one secp256k1 key for both the hybrid and the ECC leaf.
        var eccP521 = file.EccP521SecretKey is null ? p521 : Convert.FromHexString(file.EccP521SecretKey);
        var eccSecp = file.EccSecp256K1SecretKey is null ? secp : Convert.FromHexString(file.EccSecp256K1SecretKey);
        return new ProbeWallet(
            new P2mrPqcSigningKey(P2mrConstants.KeyTypeShrincs, Convert.FromHexString(file.ShrincsSecretKey)),
            new P2mrPqcSigningKey(P2mrConstants.KeyTypeHybridSecp256K1, Convert.FromHexString(file.HybridShrincsSecretKey),
                                  p521, secp),
            new P2mrEccSigningKey(eccP521, eccSecp), signer);
    }

    private static byte[] NewSeed() => RandomNumberGenerator.GetBytes(ShrincsConstants.SeedLen);

    private static byte[] NewSecp256K1Secret()
    {
        while (true)
        {
            var candidate = RandomNumberGenerator.GetBytes(32);
            if (NBitcoin.Secp256k1.ECPrivKey.TryCreate(candidate, out var key) && key is not null)
            {
                key.Dispose();
                return candidate;
            }
        }
    }

    /// <summary>The on-disk key file. Only ever serialized to that file: never log or print an instance.</summary>
    private sealed class KeyFile
    {
        public int Version { get; set; }
        public string ShrincsSecretKey { get; set; } = string.Empty;
        public string HybridShrincsSecretKey { get; set; } = string.Empty;
        public string P521SecretKey { get; set; } = string.Empty;
        public string Secp256K1SecretKey { get; set; } = string.Empty;
        public string? EccP521SecretKey { get; set; }
        public string? EccSecp256K1SecretKey { get; set; }

        public override string ToString() => $"KeyFile(version {Version})";
    }
}