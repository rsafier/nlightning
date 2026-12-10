namespace NLightning.Domain.Crypto.Constants;

/// <summary>
/// Sizes of SHRINCS, the hash-based post-quantum signature scheme of the experimental P2MR soft fork (draft
/// <c>SHRINCS/shrincs-bip</c> at commit <c>f6ec72bce483</c>; NL-1430, <c>docs/agents/P2MR_PQC_PLAN.md</c>).
/// </summary>
public static class ShrincsConstants
{
    /// <summary>The key generation seed: <c>sk_seed || sk_prf || pk_seed</c>.</summary>
    public const int SeedLen = 48;

    /// <summary>A public key: <c>pk_seed || sl_root || sf_root</c>.</summary>
    public const int PubKeyLen = 48;

    /// <summary>
    /// A secret key: <c>sk_seed || sk_prf || pk_seed || sl_root || structure (2) || sf_root</c>.
    /// </summary>
    public const int SecretKeyLen = 82;

    /// <summary>The smallest stateful signature (the first leaf of an unbalanced tree).</summary>
    public const int StatefulSignatureMinLen = 548;

    /// <summary>The largest stateful signature (a leaf at depth 255).</summary>
    public const int StatefulSignatureMaxLen = 4619;

    /// <summary>Every stateless signature.</summary>
    public const int StatelessSignatureLen = 5777;

    /// <summary>The longest context string.</summary>
    public const int MaxContextLen = 255;

    /// <summary>The optional randomness of a stateless signature.</summary>
    public const int OptRandLen = 16;

    /// <summary>The height of the stateful tree root, and the indicator byte of a stateless signature.</summary>
    public const byte FxmssHeight = 255;

    /// <summary>The largest depth of a balanced stateful tree.</summary>
    public const byte BalancedMaxDepth = 64;

    /// <summary>
    /// The largest stateful tree this implementation builds unless told otherwise: 2^20 one-time keys (NL-1437).
    /// Key generation computes every leaf, and so does the first signature after a restart, which rebuilds the
    /// cached public nodes: about 0.33 ms of one core per leaf, so a tree of 2^20 costs about 6 core-minutes
    /// (15 s on 28 threads) and each further level doubles it. The cache itself is no limit: it keeps 32 bytes per
    /// 256 leaves.
    /// </summary>
    public const ulong DefaultMaxLeaves = 1UL << 20;
}