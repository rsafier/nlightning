using System.Security.Cryptography;
using System.Text;
using NBitcoin;

namespace NLightning.Infrastructure.Bitcoin.P2mr.Wallet;

using Crypto.P521;
using Domain.Crypto.Constants;
using Domain.Crypto.Interfaces;
using Domain.Crypto.Models;
using Domain.Onchain.P2mr;

/// <summary>The role of one secret under an address index. Every role is a hardened BIP 32 child of its own.</summary>
public enum P2mrKeyRole : uint
{
    /// <summary>The SHRINCS key of the SHRINCS-only PQC leaf.</summary>
    ShrincsLeaf = 0,

    /// <summary>The SHRINCS key of the hybrid PQC leaf.</summary>
    HybridShrincs = 1,

    /// <summary>The P-521 key of the hybrid PQC leaf.</summary>
    HybridP521 = 2,

    /// <summary>The secp256k1 key of the hybrid PQC leaf.</summary>
    HybridSecp256K1 = 3,

    /// <summary>The P-521 key of the ECC leaf.</summary>
    EccP521 = 4,

    /// <summary>The secp256k1 key of the ECC leaf.</summary>
    EccSecp256K1 = 5
}

/// <summary>The keys of one address: one key set per leaf, no secret shared between two leaves.</summary>
public sealed class P2mrAddressKeys
{
    public P2mrAddressKeys(P2mrPqcSigningKey shrincs, P2mrPqcSigningKey hybrid, P2mrEccSigningKey ecc)
    {
        Shrincs = shrincs;
        Hybrid = hybrid;
        Ecc = ecc;
    }

    /// <summary>The SHRINCS-only PQC leaf (key type 0x01).</summary>
    public P2mrPqcSigningKey Shrincs { get; }

    /// <summary>The hybrid PQC leaf (key type 0x07: SHRINCS + P-521 + secp256k1).</summary>
    public P2mrPqcSigningKey Hybrid { get; }

    /// <summary>The ECC leaf (P-521 + secp256k1).</summary>
    public P2mrEccSigningKey Ecc { get; }

    public override string ToString() => "P2mrAddressKeys";
}

/// <summary>
/// The deterministic key hierarchy of the experimental P2MR wallet (scheme version 1, plan section 12).
/// <para>
/// The master seed (32 to 64 bytes) is a BIP 32 seed. Every secret of the address <c>(account, chain, index)</c> is
/// derived from the private key <c>k</c> of the all-hardened path
/// <c>m / 360' / coin' / account' / chain' / index' / role'</c> (<see cref="P2mrKeyRole"/>; chain 0 = receive,
/// 1 = change):
/// </para>
/// <list type="bullet">
/// <item>a SHRINCS key generation seed is the first 48 bytes of <c>HMAC-SHA512(key = "bdk SHRINCS seed", k)</c>,
/// the reference wallet's <c>seed_from_xprv</c>, with the structure <see cref="Structure"/>;</item>
/// <item>a P-521 secret is the reference wallet's <c>SecretKey::from_seed(k)</c>
/// (<see cref="P521Schnorr.SecretKeyFromSeedTagged"/>);</item>
/// <item>a secp256k1 secret is <c>k</c> itself.</item>
/// </list>
/// <para>
/// The two primitives are the reference wallet's; the path layout below <c>360'</c> is NLightning's own (the
/// reference wallet defines none). No secret is used by two leaves or two indexes.
/// </para>
/// </summary>
public static class P2mrKeyDerivation
{
    /// <summary>The purpose step the reference wallet's examples use for hash-based keys.</summary>
    public const uint Purpose = 360;

    public const int MinSeedLen = 32;
    public const int MaxSeedLen = 64;

    public const uint ReceiveChain = 0;
    public const uint ChangeChain = 1;

    private const uint Hardened = 0x80000000;

    private static readonly byte[] s_shrincsSeedLabel = Encoding.ASCII.GetBytes("bdk SHRINCS seed");

    /// <summary>
    /// The SHRINCS structure of every derived key: part of the scheme, because the public key depends on it. An
    /// address signs a handful of times at most, so the smallest signatures (548 bytes first) matter more than
    /// capacity: 9 stateful signatures, the stateless path after them.
    /// </summary>
    public static ShrincsStructure Structure => ShrincsStructure.Unbalanced(8);

    /// <summary>Derives the keys of one address.</summary>
    public static P2mrAddressKeys Derive(ReadOnlySpan<byte> masterSeed, uint coinType, uint account, uint chain,
                                         uint index, IShrincsService shrincs)
    {
        ArgumentNullException.ThrowIfNull(shrincs);
        var root = IndexKey(masterSeed, coinType, account, chain, index);
        var shrincsLeaf = ShrincsSecret(root, P2mrKeyRole.ShrincsLeaf, shrincs);
        var hybridShrincs = ShrincsSecret(root, P2mrKeyRole.HybridShrincs, shrincs);
        return new P2mrAddressKeys(
            new P2mrPqcSigningKey(P2mrConstants.KeyTypeShrincs, shrincsLeaf),
            new P2mrPqcSigningKey(P2mrConstants.KeyTypeHybridSecp256K1, hybridShrincs,
                                  P521Secret(root, P2mrKeyRole.HybridP521), RoleKey(root, P2mrKeyRole.HybridSecp256K1)),
            new P2mrEccSigningKey(P521Secret(root, P2mrKeyRole.EccP521), RoleKey(root, P2mrKeyRole.EccSecp256K1)));
    }

    /// <summary>The path of one role's key, for documentation and vectors.</summary>
    public static string GetPath(uint coinType, uint account, uint chain, uint index, P2mrKeyRole role) =>
        $"m/{Purpose}'/{coinType}'/{account}'/{chain}'/{index}'/{(uint)role}'";

    private static ExtKey IndexKey(ReadOnlySpan<byte> masterSeed, uint coinType, uint account, uint chain, uint index)
    {
        if (masterSeed.Length is < MinSeedLen or > MaxSeedLen)
            throw new ArgumentException($"The master seed has {MinSeedLen} to {MaxSeedLen} bytes", nameof(masterSeed));
        foreach (var step in (ReadOnlySpan<uint>)[coinType, account, chain, index])
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(step, Hardened);

        var master = ExtKey.CreateFromSeed(masterSeed.ToArray());
        return master.Derive(new KeyPath(Purpose | Hardened, coinType | Hardened, account | Hardened,
                                         chain | Hardened, index | Hardened));
    }

    private static byte[] RoleKey(ExtKey indexKey, P2mrKeyRole role) =>
        indexKey.Derive((uint)role | Hardened).PrivateKey.ToBytes();

    private static byte[] ShrincsSecret(ExtKey indexKey, P2mrKeyRole role, IShrincsService shrincs)
    {
        var key = RoleKey(indexKey, role);
        var mac = HMACSHA512.HashData(s_shrincsSeedLabel, key);
        try
        {
            return shrincs.GenerateKey(mac.AsSpan(0, ShrincsConstants.SeedLen), Structure).SecretKey;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(mac);
        }
    }

    private static byte[] P521Secret(ExtKey indexKey, P2mrKeyRole role)
    {
        var key = RoleKey(indexKey, role);
        try
        {
            return P521Schnorr.SecretKeyFromSeedTagged(key);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}