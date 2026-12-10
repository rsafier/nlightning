using System.Security.Cryptography;

namespace NLightning.Domain.Protocol.Constants;

using ValueObjects;

/// <summary>
/// SHRINCSNET: a custom signet that runs a prototype post-quantum soft fork (P2MR outputs with SHRINCS and P-521
/// leaves; <c>docs/agents/P2MR_PQC_PLAN.md</c>, NL-1434). It shares the signet genesis block, so for Lightning it is
/// signet (<c>tb</c> addresses, the signet <c>chain_hash</c>); P2MR addresses there start with <c>tb1z</c>.
/// </summary>
/// <remarks>
/// EXPERIMENTAL. The network is a public prototype with test coins only, its consensus code is unreviewed and its
/// rules are expected to change (a rule change restarts the chain from a new challenge). The name is not registered
/// by default: <see cref="Register"/> refuses unless experimental features are allowed.
/// </remarks>
public static class ShrincsNetConstants
{
    /// <summary>The network name (<c>--network</c>, the configuration directory).</summary>
    public const string Name = "shrincsnet";

    /// <summary>The block challenge (<c>signetchallenge</c>): a 1-of-1 multisig of the block signer.</summary>
    public const string SignetChallengeHex =
        "512103e315631984f5d5cbe7e95fe0cf05e9807e90a951c63fa4c01935e59286fb612551ae";

    /// <summary>
    /// The P2P message start: the first four bytes of the double SHA-256 of the challenge as a serialized script,
    /// as for every custom signet.
    /// </summary>
    public const string NetworkMagicHex = "2dae4e98";

    public const int P2PPort = 38333;
    public const int RpcPort = 38332;

    /// <summary>The seed node.</summary>
    public const string SeedNode = "shrincsnet.com:38333";

    /// <summary>The target block interval (<c>signetblocktime</c>, an option of the network's Bitcoin Core fork).</summary>
    public const int BlockIntervalSeconds = 150;

    /// <summary>The height from which P2MR is active (<c>testactivationheight=p2mr@1</c>).</summary>
    public const int P2mrActivationHeight = 1;

    /// <summary>The bech32 prefix of addresses, signet's.</summary>
    public const string AddressHrp = "tb";

    /// <summary>The Esplora/mempool-compatible REST API of the network's explorer.</summary>
    public const string EsploraApiUrl = "https://mempool.shrincsnet.com/api";

    /// <summary>The proof-of-work gated faucet.</summary>
    public const string FaucetUrl = "https://faucet.shrincsnet.com";

    /// <summary>The address of the Tripwire output (two ECC leaves of the Tripwire key).</summary>
    public const string TripwireAddress = "tb1zd8qd9ha9sult899pgpjqd7lqwfnsjkta98djs533e084rcpuhhpqye7xhs";

    /// <summary>
    /// The message start of a signet with <paramref name="challenge"/>: <c>SHA256d(compact_size || challenge)[0..4]</c>.
    /// </summary>
    public static byte[] ComputeNetworkMagic(ReadOnlySpan<byte> challenge)
    {
        if (challenge.Length >= 0xfd)
            throw new ArgumentException("The challenge is too long", nameof(challenge));

        Span<byte> serialized = stackalloc byte[1 + challenge.Length];
        serialized[0] = (byte)challenge.Length;
        challenge.CopyTo(serialized[1..]);
        return SHA256.HashData(SHA256.HashData(serialized))[..4];
    }

    /// <summary>
    /// Registers <see cref="Name"/> as a custom signet, so that <see cref="BitcoinNetwork.Resolve"/> maps it to
    /// signet. Refused unless experimental features are allowed (<c>Features:AllowExperimentalFeatures</c>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The registry is <b>process-global and permanent</b> (<see cref="BitcoinNetwork"/> keeps custom signets in a
    /// static table with no removal): after this call every component of the process resolves the name, whatever
    /// its own configuration says.
    /// </para>
    /// <para>
    /// The name maps to <b>signet's</b> <c>chain_hash</c> and <c>tb</c> prefixes, because every signet shares the
    /// signet genesis block. A Lightning peer therefore cannot tell SHRINCSNET from another signet by its
    /// <c>init</c>: nodes of different signets would talk to each other and fail only at the funding transaction.
    /// </para>
    /// <para>
    /// This is the only way the name gets registered: <c>Node:CustomSignet:Name</c> with this name is refused by
    /// <c>CustomSignetOptions</c> until this method was called.
    /// </para>
    /// </remarks>
    /// <exception cref="InvalidOperationException">Experimental features are not allowed.</exception>
    public static void Register(bool allowExperimentalFeatures)
    {
        if (!allowExperimentalFeatures)
            throw new InvalidOperationException(
                "SHRINCSNET is an experimental prototype network: set Features:AllowExperimentalFeatures=true to use it.");

        BitcoinNetwork.RegisterCustomSignet(Name);
    }
}