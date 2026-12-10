namespace NLightning.Infrastructure.Bitcoin.Crypto.Shrincs;

/// <summary>
/// How the SHRINCS signer caches the public nodes of its trees (NL-1437). The cache is an accelerator only: it
/// holds no secret and no counter, may be dropped at any time and is rebuilt from the secret key on the next use.
/// </summary>
public sealed class ShrincsTreeCacheOptions
{
    /// <summary>The default budget for the nodes of all keys together: 64 MiB.</summary>
    public const long DefaultMaxBytes = 64L * 1024 * 1024;

    /// <summary>The default height of the lazily computed bottom subtrees of a balanced tree: 256 leaves.</summary>
    public const int DefaultSubtreeHeight = 8;

    /// <summary>False signs as before NL-1437: every tree is recomputed from the seed on one thread.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// The budget for cached nodes of all keys together, in bytes. The least recently used keys are dropped when it
    /// is exceeded; a key that alone exceeds it is not kept. With 0 nothing is kept and a signature computes its
    /// path from the seed as without a cache (key generation and the stateless path still build in parallel).
    /// </summary>
    public long MaxBytes { get; set; } = DefaultMaxBytes;

    /// <summary>
    /// A balanced tree keeps every node from the root down to the roots of its bottom subtrees of this height, and
    /// the nodes of the subtrees it signed in last. A new subtree costs <c>2^height</c> one-time public keys once.
    /// </summary>
    public int SubtreeHeight { get; set; } = DefaultSubtreeHeight;

    /// <summary>The number of bottom subtrees kept per balanced key.</summary>
    public int MaxSubtreesPerKey { get; set; } = 2;

    /// <summary>The threads a tree is built on; 0 means one per processor.</summary>
    public int MaxDegreeOfParallelism { get; set; }
}