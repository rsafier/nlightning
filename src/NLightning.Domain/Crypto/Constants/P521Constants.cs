namespace NLightning.Domain.Crypto.Constants;

/// <summary>
/// Sizes of BIP 340-style Schnorr signatures over NIST P-521 (secp521r1), as the experimental P2MR soft fork of
/// SHRINCSNET defines them (NL-1430, <c>docs/agents/P2MR_PQC_PLAN.md</c>). Every number is 66 bytes, big-endian.
/// </summary>
public static class P521Constants
{
    /// <summary>A field element, coordinate or scalar.</summary>
    public const int ElementLen = 66;

    /// <summary>A secret key: a big-endian scalar in [1, n-1].</summary>
    public const int SecretKeyLen = ElementLen;

    /// <summary>An x-only public key: the X coordinate of the point with an even Y coordinate.</summary>
    public const int PubKeyLen = ElementLen;

    /// <summary>A signature: <c>r || s</c>.</summary>
    public const int SignatureLen = 2 * ElementLen;

    /// <summary>The auxiliary randomness of a signature.</summary>
    public const int AuxRandLen = 32;
}