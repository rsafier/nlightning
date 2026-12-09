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
/// <c>shrincs</c> (PQC, type 0x01), <c>hybrid</c> (PQC, type 0x07: SHRINCS + P-521 + secp256k1, with a SHRINCS key
/// of its own) and <c>ecc</c> (ECC, the 98-byte P-521 + secp256k1 key). The key file holds the secret keys in the
/// clear with owner-only permissions; nothing here ever prints them.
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
            Leaf(P2mrConstants.LeafVersionPqc, signer.GetPublicKey(shrincs)),
            Leaf(P2mrConstants.LeafVersionPqc, signer.GetPublicKey(hybrid)),
            Leaf(P2mrConstants.LeafVersionEcc, signer.GetPublicKey(ecc))
        ]);
    }

    public P2mrPqcSigningKey Shrincs { get; }
    public P2mrPqcSigningKey Hybrid { get; }
    public P2mrEccSigningKey Ecc { get; }
    public P2mrScriptTree Tree { get; }
    public string Address => Tree.GetAddress(ShrincsNetConstants.AddressHrp);

    /// <summary>Generates a key set and writes it; refuses to replace an existing one.</summary>
    public static ProbeWallet Create(string directory, byte depth, IShrincsService shrincs, IP521SchnorrService p521,
                                     IP2mrSigner signer)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, KeyFileName);
        if (File.Exists(path))
            throw new InvalidOperationException($"{path} exists: a key set is never replaced");
        if (File.Exists(Path.Combine(directory, CounterFileName)))
            throw new InvalidOperationException("A counter file without its key file: use an empty directory");

        var structure = ShrincsStructure.Unbalanced(depth);
        var p521Secret = p521.GenerateSecretKey();
        var secpSecret = NewSecp256K1Secret();
        var file = new KeyFile(
            1,
            Convert.ToHexStringLower(shrincs.GenerateKey(NewSeed(), structure).SecretKey),
            Convert.ToHexStringLower(shrincs.GenerateKey(NewSeed(), structure).SecretKey),
            Convert.ToHexStringLower(p521Secret),
            Convert.ToHexStringLower(secpSecret));

        // Exclusive and owner-only from the first byte.
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(path, options))
        {
            JsonSerializer.Serialize(stream, file);
            stream.Flush(flushToDisk: true);
        }

        return FromFile(file, signer);
    }

    public static ProbeWallet Load(string directory, IP2mrSigner signer)
    {
        var path = Path.Combine(directory, KeyFileName);
        if (!File.Exists(path))
            throw new InvalidOperationException($"No key set in {directory}: run 'init' first");

        var file = JsonSerializer.Deserialize<KeyFile>(File.ReadAllText(path))
                ?? throw new InvalidOperationException("The key file is empty");
        if (file.Version != 1)
            throw new InvalidOperationException($"Unknown key file version {file.Version}");

        return FromFile(file, signer);
    }

    private static ProbeWallet FromFile(KeyFile file, IP2mrSigner signer)
    {
        var p521 = Convert.FromHexString(file.P521SecretKey);
        var secp = Convert.FromHexString(file.Secp256K1SecretKey);
        return new ProbeWallet(
            new P2mrPqcSigningKey(P2mrConstants.KeyTypeShrincs, Convert.FromHexString(file.ShrincsSecretKey)),
            new P2mrPqcSigningKey(P2mrConstants.KeyTypeHybridSecp256K1, Convert.FromHexString(file.HybridShrincsSecretKey),
                                  p521, secp),
            new P2mrEccSigningKey(p521, secp), signer);
    }

    private static P2mrTreeNode Leaf(byte leafVersion, byte[] publicKey) =>
        P2mrTreeNode.Leaf(leafVersion, P2mrScripts.SingleKeyScript(publicKey));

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

    private sealed record KeyFile(int Version, string ShrincsSecretKey, string HybridShrincsSecretKey,
                                  string P521SecretKey, string Secp256K1SecretKey);
}
