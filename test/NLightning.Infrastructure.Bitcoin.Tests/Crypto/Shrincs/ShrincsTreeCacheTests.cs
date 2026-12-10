using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace NLightning.Infrastructure.Bitcoin.Tests.Crypto.Shrincs;

using Bitcoin.Crypto.Shrincs;
using Domain.Crypto.Constants;
using Domain.Crypto.Models;

/// <summary>
/// The cached SHRINCS signer (NL-1437): every key and signature made with the tree cache is byte for byte the one
/// the uncached, single-threaded transcription of the specification makes, the cache holds only what it should, and
/// dropping it changes nothing.
/// </summary>
public class ShrincsTreeCacheTests
{
    private const string KeygenFingerprint = "bb95274a3fdcca72c7743fe0f4336827e62bab92f8a048320edacfc0548f672a";
    private const string SignaturesFingerprint = "d63891b6bbc7076b8e7b2b7e8c8e6a8ed346d45f1b2f77c2d37f49a9e21c364a";

    private const string Uxmss6SecretKey =
        "9808b8a20a3985fe718939c9346d8965d46620508f040f53774de8070795a061759a6b5e090187b5ec68cd47e03b7339"
      + "b001fdf281e15e0cdf8f43c54ebc8a96000608aaad9493ab2c607c3c3addfa746b6b";

    private const string Bxmss5SecretKey =
        "659f1db58b8e2d879fc3915ba778c93b62262cbc144bf4707d0705780ba2e2e8fd88bc133af444b91aa77bcd01bd27dd"
      + "a8750154f486a3e00a563d51d96729ad0105d5dab9e1d2e67006791e40f0a8e5f1a9";

    private const string Uxmss255SecretKey =
        "da5224d25101b32ec768fe5d206ec439c1fd6eedad5b4f07ead77a8a36b1158b18c9d2e2458f0582e6c6b00c8730d32e"
      + "4f1e1570c8dba6513f40863fb1182bd000ff3f9abe47a311611b9c19528571e21f23";

    private static ShrincsTreeCache NewCache(int subtreeHeight = ShrincsTreeCacheOptions.DefaultSubtreeHeight,
                                             long maxBytes = ShrincsTreeCacheOptions.DefaultMaxBytes,
                                             int maxSubtrees = 2) =>
        new(new ShrincsTreeCacheOptions
        {
            SubtreeHeight = subtreeHeight,
            MaxBytes = maxBytes,
            MaxSubtreesPerKey = maxSubtrees
        });

    [Fact]
    public void Given_TheSpecificationsKeygenInputs_When_GeneratedWithTheCache_Then_TheCsvFingerprintMatches()
    {
        // Arrange: KEYGEN_TEST_VEC_INPUTS of gen_test_vectors.py.
        (string Seed, bool Balanced, byte Depth)[] inputs =
        [
            ("bxmss-5", true, 5), ("bxmss-8", true, 8), ("uxmss-5", false, 5), ("uxmss-6", false, 6),
            ("uxmss-8", false, 8), ("uxmss-255", false, 255)
        ];
        var cache = NewCache(subtreeHeight: 3);
        var csv = new StringBuilder("seed,structure,seckey,pubkey\r\n");

        // Act
        foreach (var (seedText, balanced, depth) in inputs)
        {
            var seedBytes = Encoding.ASCII.GetBytes(seedText);
            byte[] derived = [.. SHA256.HashData([.. seedBytes, (byte)'1']), .. SHA256.HashData([.. seedBytes, (byte)'2'])];
            var structure = new ShrincsStructure(balanced, depth);
            var (secretKey, publicKey) = Shrincs.KeyGen(derived.AsSpan(0, ShrincsConstants.SeedLen), structure,
                                                        cache: cache);
            csv.Append(Hex(derived[..ShrincsConstants.SeedLen])).Append(',').Append(Hex(structure.ToBytes())).Append(',')
               .Append(Hex(secretKey)).Append(',').Append(Hex(publicKey)).Append("\r\n");
        }

        // Assert
        Assert.Equal(KeygenFingerprint, Hex(SHA256.HashData(Encoding.UTF8.GetBytes(csv.ToString()))));
        Assert.Equal(inputs.Length, cache.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Given_TheSpecificationsSigningInputs_When_SignedWithTheCache_Then_TheCsvFingerprintMatches(bool warm)
    {
        // Arrange: SIGNATURES_VALID_TEST_VEC_INPUTS of gen_test_vectors.py (message "hello", empty context).
        (string SecretKey, ulong? Counter)[] inputs =
        [
            (Uxmss6SecretKey, 0), (Uxmss6SecretKey, 2), (Bxmss5SecretKey, 22), (Uxmss6SecretKey, null),
            (Uxmss255SecretKey, 64), (Uxmss255SecretKey, 254)
        ];
        var message = "hello"u8.ToArray();
        var cache = NewCache(subtreeHeight: 2);
        if (warm)
        {
            foreach (var (secretKeyHex, counter) in inputs)
                Shrincs.Sign("warm"u8, default, Convert.FromHexString(secretKeyHex), counter, cache: cache);
        }

        var csv = new StringBuilder("seckey,pubkey,message,ctx,opt_rand,state_ctr,signature\r\n");

        // Act
        foreach (var (secretKeyHex, counter) in inputs)
        {
            var secretKey = Convert.FromHexString(secretKeyHex);
            var publicKey = Shrincs.PublicKeyFromSecretKey(secretKey);
            var signature = Shrincs.Sign(message, default, secretKey, counter, cache: cache);
            Assert.True(Shrincs.Verify(message, signature, default, publicKey));
            csv.Append(secretKeyHex).Append(',').Append(Hex(publicKey)).Append(',').Append(Hex(message)).Append(",,,")
               .Append(counter?.ToString(CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
               .Append(Hex(signature)).Append("\r\n");
        }

        // Assert
        Assert.Equal(SignaturesFingerprint, Hex(SHA256.HashData(Encoding.UTF8.GetBytes(csv.ToString()))));
    }

    public static TheoryData<bool, byte, int> Structures => new()
    {
        { true, 1, 8 }, { true, 2, 8 }, { true, 3, 1 }, { true, 5, 2 }, { true, 6, 8 }, { true, 8, 3 }, { true, 8, 8 },
        { true, 9, 4 }, { true, 10, 8 }, { false, 1, 8 }, { false, 2, 8 }, { false, 6, 8 }, { false, 40, 8 },
        { false, 255, 8 }
    };

    [Theory]
    [MemberData(nameof(Structures))]
    public void Given_ARandomKey_When_SignedAtBoundaryAndRandomCounters_Then_CachedEqualsUncached(
        bool balanced, byte depth, int subtreeHeight)
    {
        // Arrange
        var seed = RandomNumberGenerator.GetBytes(ShrincsConstants.SeedLen);
        var structure = new ShrincsStructure(balanced, depth);
        var capacity = structure.Capacity!.Value;
        var cache = NewCache(subtreeHeight);
        var cold = NewCache(subtreeHeight);
        var subtree = 1UL << Math.Min(subtreeHeight, depth);
        var counters = new SortedSet<ulong> { 0, 1, capacity / 2, capacity - 1, capacity - 2 };
        if (balanced)
        {
            // Both sides of every kind of boundary: a bottom subtree, the half of the tree, the last subtree.
            foreach (var edge in new[] { subtree, 2 * subtree, capacity / 2, capacity - subtree })
            {
                counters.Add(edge - 1);
                counters.Add(edge);
            }
        }

        for (var i = 0; i < 4; i++)
            counters.Add((ulong)RandomNumberGenerator.GetInt32((int)capacity));
        counters.RemoveWhere(counter => counter >= capacity);

        // Act
        var (expectedSecret, expectedPublic) = Shrincs.KeyGen(seed, structure);
        var (secretKey, publicKey) = Shrincs.KeyGen(seed, structure, cache: cache);

        // Assert: the same key, and the same signature from a cache key generation filled, from one built by the
        // first signature, and from none. Descending and ascending order cross subtrees both ways.
        Assert.Equal(expectedSecret, secretKey);
        Assert.Equal(expectedPublic, publicKey);
        foreach (var counter in counters.Reverse().Concat(counters))
        {
            var message = RandomNumberGenerator.GetBytes(1 + (int)(counter % 40));
            var context = RandomNumberGenerator.GetBytes((int)(counter % 3));
            var expected = Shrincs.Sign(message, context, secretKey, counter);
            Assert.Equal(expected, Shrincs.Sign(message, context, secretKey, counter, cache: cache));
            Assert.Equal(expected, Shrincs.Sign(message, context, secretKey, counter, cache: cold));
            Assert.True(Shrincs.Verify(message, expected, context, publicKey));
            Assert.Equal(structure.SignatureLen(counter), expected.Length);
        }
    }

    [Fact]
    public void Given_AStatelessSignature_When_SignedWithTheCache_Then_ItEqualsTheUncachedOne()
    {
        // Arrange
        var seed = RandomNumberGenerator.GetBytes(ShrincsConstants.SeedLen);
        var cache = NewCache();
        var (secretKey, publicKey) = Shrincs.KeyGen(seed, ShrincsStructure.Balanced(2), cache: cache);
        var optRand = RandomNumberGenerator.GetBytes(ShrincsConstants.OptRandLen);
        var cold = NewCache();

        // Act & Assert: deterministic, randomized, a counter past the tree, and a cache that never saw the key.
        for (var i = 0; i < 3; i++)
        {
            var message = RandomNumberGenerator.GetBytes(32);
            var expected = Shrincs.Sign(message, "ctx"u8, secretKey, null);
            Assert.Equal(expected, Shrincs.Sign(message, "ctx"u8, secretKey, null, cache: cache));
            Assert.Equal(expected, Shrincs.Sign(message, "ctx"u8, secretKey, 4, cache: cold));
            Assert.Equal(Shrincs.Sign(message, default, secretKey, null, optRand),
                         Shrincs.Sign(message, default, secretKey, null, optRand, cache: cache));
            Assert.True(Shrincs.Verify(message, expected, "ctx"u8, publicKey));
        }
    }

    [Fact]
    public void Given_AWarmCache_When_SigningInOneSubtree_Then_NothingIsBuiltAgain()
    {
        // Arrange
        var cache = NewCache(subtreeHeight: 3);
        var (secretKey, _) = Shrincs.KeyGen(new byte[ShrincsConstants.SeedLen], ShrincsStructure.Balanced(6),
                                            cache: cache);
        Shrincs.Sign("m"u8, default, secretKey, 8, cache: cache);
        var builds = cache.Builds;

        // Act
        for (ulong counter = 8; counter < 16; counter++)
            Shrincs.Sign("m"u8, default, secretKey, counter, cache: cache);
        var sameSubtree = cache.Builds;
        Shrincs.Sign("m"u8, default, secretKey, 16, cache: cache);

        // Assert: one build for the next subtree, none inside one.
        Assert.Equal(builds, sameSubtree);
        Assert.Equal(builds + 1, cache.Builds);
    }

    [Fact]
    public void Given_ADroppedCache_When_SignedAgain_Then_TheSignatureIsTheSame()
    {
        // Arrange
        var cache = NewCache(subtreeHeight: 2);
        var seed = RandomNumberGenerator.GetBytes(ShrincsConstants.SeedLen);
        var (balanced, _) = Shrincs.KeyGen(seed, ShrincsStructure.Balanced(5), cache: cache);
        var (unbalanced, _) = Shrincs.KeyGen(seed, ShrincsStructure.Unbalanced(9), cache: cache);
        var before = (Shrincs.Sign("m"u8, default, balanced, 13, cache: cache),
                      Shrincs.Sign("m"u8, default, unbalanced, 9, cache: cache));

        // Act
        cache.Remove(balanced);
        var afterRemove = Shrincs.Sign("m"u8, default, balanced, 13, cache: cache);
        cache.Clear();
        var afterClear = Shrincs.Sign("m"u8, default, unbalanced, 9, cache: cache);

        // Assert
        Assert.Equal(before.Item1, afterRemove);
        Assert.Equal(before.Item2, afterClear);
        Assert.Equal(Shrincs.Sign("m"u8, default, balanced, 13), afterRemove);
        Assert.Equal(1, cache.Count);
    }

    [Fact]
    public void Given_ASmallBudget_When_ManyKeysSign_Then_TheCacheStaysWithinItAndSignaturesStayRight()
    {
        // Arrange: a key's nodes take about 17 KiB (the stateless top tree) plus its small stateful tree.
        const long budget = 60_000;
        var cache = NewCache(subtreeHeight: 2, maxBytes: budget);
        var keys = Enumerable.Range(0, 6)
                             .Select(_ => Shrincs.KeyGen(RandomNumberGenerator.GetBytes(ShrincsConstants.SeedLen),
                                                         ShrincsStructure.Balanced(4), cache: cache).SecretKey)
                             .ToArray();

        // Act & Assert
        Assert.InRange(cache.TotalBytes, 1, budget);
        Assert.InRange(cache.Count, 1, 3);
        foreach (var secretKey in keys)
        {
            Assert.Equal(Shrincs.Sign("m"u8, default, secretKey, 5), Shrincs.Sign("m"u8, default, secretKey, 5, cache: cache));
            Assert.InRange(cache.TotalBytes, 1, budget);
        }

        // A budget of nothing keeps nothing and builds no tree for a stateful path: it signs as without a cache.
        var none = NewCache(maxBytes: 0);
        Assert.Equal(Shrincs.Sign("m"u8, default, keys[0], 7), Shrincs.Sign("m"u8, default, keys[0], 7, cache: none));
        Assert.Equal(Shrincs.Sign("m"u8, default, keys[0], null), Shrincs.Sign("m"u8, default, keys[0], null, cache: none));
        Assert.Equal(0, none.Count);
        Assert.Equal(0, none.TotalBytes);
        Assert.Equal(0, none.Builds);
    }

    [Fact]
    public async Task Given_OneKeysTreeBeingBuilt_When_AnotherKeySigns_Then_ItDoesNotWait()
    {
        // Arrange (review C5): the build lock is per key. Hold key A's, as a cold build of a large tree would
        var cache = NewCache(subtreeHeight: 2);
        var (keyA, _) = Shrincs.KeyGen(RandomNumberGenerator.GetBytes(ShrincsConstants.SeedLen), ShrincsStructure.Balanced(4));
        var (keyB, _) = Shrincs.KeyGen(RandomNumberGenerator.GetBytes(ShrincsConstants.SeedLen), ShrincsStructure.Balanced(4));
        var ct = TestContext.Current.CancellationToken;
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            var gate = cache.EnterBuild(ShrincsTreeCache.KeyId(keyA));
            try
            {
                lock (gate)
                {
                    held.SetResult();
                    release.Wait(ct);
                }
            }
            finally
            {
                cache.LeaveBuild(ShrincsTreeCache.KeyId(keyA), gate);
            }
        }, ct);
        await held.Task;

        // Act: B builds and signs while A's build lock is held; A's own signature waits for it
        var signedB = await Task.Run(() => Shrincs.Sign("m"u8, default, keyB, 3, cache: cache), ct)
                                .WaitAsync(TimeSpan.FromSeconds(30), ct);
        var signingA = Task.Run(() => Shrincs.Sign("m"u8, default, keyA, 3, cache: cache), ct);
        var waited = await Task.WhenAny(signingA, Task.Delay(300, ct)) != signingA;
        release.Set();
        await holder;

        // Assert
        Assert.Equal(Shrincs.Sign("m"u8, default, keyB, 3), signedB);
        Assert.True(waited);
        Assert.Equal(Shrincs.Sign("m"u8, default, keyA, 3), await signingA);
        Assert.Equal(2, cache.Count);
    }

    [Fact]
    public void Given_ASecretKeyWithAWrongRoot_When_Signed_Then_NothingIsCachedAndTheResultIsTheUncachedOne()
    {
        // Arrange: a damaged secret key (its stateful root is not the root of its seed's tree).
        var cache = NewCache();
        var (secretKey, _) = Shrincs.KeyGen(new byte[ShrincsConstants.SeedLen], ShrincsStructure.Balanced(3));
        secretKey[^1] ^= 1;

        // Act
        var signature = Shrincs.Sign("m"u8, default, secretKey, 2, cache: cache);

        // Assert
        Assert.Equal(Shrincs.Sign("m"u8, default, secretKey, 2), signature);
        Assert.Equal(0, cache.Count);
    }

    [Fact]
    public async Task Given_ManyThreads_When_TheySignWithOneCache_Then_EverySignatureIsRight()
    {
        // Arrange
        var cache = NewCache(subtreeHeight: 2, maxSubtrees: 1);
        var (secretKey, _) = Shrincs.KeyGen(RandomNumberGenerator.GetBytes(ShrincsConstants.SeedLen),
                                            ShrincsStructure.Balanced(6));
        var expected = Enumerable.Range(0, 64).Select(c => Shrincs.Sign("m"u8, default, secretKey, (ulong)c)).ToArray();

        // Act
        var signed = await Task.WhenAll(Enumerable.Range(0, 256).Select(i => Task.Run(
            () => Shrincs.Sign("m"u8, default, secretKey, (ulong)(i * 37 % 64), cache: cache),
            TestContext.Current.CancellationToken)));

        // Assert
        for (var i = 0; i < signed.Length; i++)
            Assert.Equal(expected[i * 37 % 64], signed[i]);
    }

    [Fact]
    public async Task Given_TheService_When_ItSignsWithAndWithoutTheCache_Then_TheSignaturesAreEqual()
    {
        // Arrange
        var ct = TestContext.Current.CancellationToken;
        var cachedStore = new InMemoryShrincsCounterStore();
        var plainStore = new InMemoryShrincsCounterStore();
        var cached = new ShrincsService(cachedStore, ShrincsConstants.DefaultMaxLeaves);
        var plain = new ShrincsService(plainStore, ShrincsConstants.DefaultMaxLeaves,
                                       new ShrincsTreeCacheOptions { Enabled = false });
        var seed = RandomNumberGenerator.GetBytes(ShrincsConstants.SeedLen);
        var (secretKey, publicKey) = cached.GenerateKey(seed, ShrincsStructure.Balanced(8));
        Assert.Equal(secretKey, plain.GenerateKey(seed, ShrincsStructure.Balanced(8)).SecretKey);
        await cached.RegisterKeyAsync(secretKey, ct);
        await plain.RegisterKeyAsync(secretKey, ct);

        // Act & Assert
        Assert.NotNull(cached.Cache);
        Assert.Null(plain.Cache);
        for (var i = 0; i < 5; i++)
        {
            var message = RandomNumberGenerator.GetBytes(32);
            var a = await cached.SignStatefulAsync(secretKey, message, default, cancellationToken: ct);
            var b = await plain.SignStatefulAsync(secretKey, message, default, cancellationToken: ct);
            Assert.Equal((ulong)i, a.Counter);
            Assert.Equal(b.Counter, a.Counter);
            Assert.Equal(b.Signature, a.Signature);
            Assert.True(cached.Verify(message, a.Signature, default, publicKey));
        }

        var stateless = RandomNumberGenerator.GetBytes(32);
        Assert.Equal(plain.SignStatelessDeterministic(secretKey, stateless, default),
                     cached.SignStatelessDeterministic(secretKey, stateless, default));
    }

    [Fact]
    public void Given_ALargeTree_When_TheSubtreeHeightIsChosen_Then_TheTopFitsAQuarterOfTheBudget()
    {
        // Arrange
        var cache = NewCache(maxBytes: 1024 * 1024);

        // Act & Assert: 2^(d - k + 1) nodes of 16 bytes must fit 256 KiB, so d - k <= 13.
        Assert.Equal(8, cache.SubtreeHeightFor(20));
        Assert.Equal(8, cache.SubtreeHeightFor(21));
        Assert.Equal(9, cache.SubtreeHeightFor(22));
        Assert.Equal(17, cache.SubtreeHeightFor(30));
        Assert.Equal(4, cache.SubtreeHeightFor(4));
    }

    /// <summary>
    /// The numbers of <c>docs/agents/P2MR_PQC_PLAN.md</c> "The cached signer": run with
    /// <c>-- xUnit.Explicit=only</c> and a filter on this method.
    /// </summary>
    [Theory(Explicit = true)]
    [Trait("Category", "Long")]
    [InlineData(true, 8, true)]
    [InlineData(true, 12, true)]
    [InlineData(true, 16, true)]
    [InlineData(true, 20, false)]
    [InlineData(false, 32, true)]
    [InlineData(false, 255, true)]
    public void Benchmark(bool balanced, byte depth, bool uncachedToo)
    {
        var output = TestContext.Current.TestOutputHelper!;
        var structure = new ShrincsStructure(balanced, depth);
        var seed = RandomNumberGenerator.GetBytes(ShrincsConstants.SeedLen);
        var message = RandomNumberGenerator.GetBytes(32);
        var cache = NewCache();
        const ulong max = 1UL << 20;
        var capacity = structure.Capacity!.Value;

        var watch = Stopwatch.StartNew();
        var (secretKey, publicKey) = Shrincs.KeyGen(seed, structure, max, cache);
        var keygen = watch.Elapsed;

        const int rounds = 600;
        watch.Restart();
        for (var i = 0; i < rounds; i++)
            Shrincs.Sign(message, default, secretKey, (ulong)i % capacity, default, max, cache);
        var sign = watch.Elapsed / rounds;

        watch.Restart();
        var crossing = Shrincs.Sign(message, default, secretKey, capacity - 1, default, max, cache);
        var newSubtree = watch.Elapsed;
        Assert.True(Shrincs.Verify(message, crossing, default, publicKey));
        var bytes = cache.TotalBytes;

        cache.Clear();
        watch.Restart();
        Shrincs.Sign(message, default, secretKey, 1, default, max, cache);
        var rebuild = watch.Elapsed;

        watch.Restart();
        for (var i = 0; i < 5; i++)
            Shrincs.Sign(message, default, secretKey, null, default, max, cache);
        var stateless = watch.Elapsed / 5;

        var line = string.Create(CultureInfo.InvariantCulture,
                                 $"{(balanced ? "balanced" : "unbalanced")} {depth}: keygen {keygen.TotalMilliseconds:F0} ms, "
                               + $"sign {sign.TotalMilliseconds:F3} ms, sign in a new subtree {newSubtree.TotalMilliseconds:F1} ms, "
                               + $"cache {bytes / 1024.0:F0} KiB, rebuild + sign {rebuild.TotalMilliseconds:F0} ms, "
                               + $"stateless {stateless.TotalMilliseconds:F0} ms");
        if (uncachedToo)
        {
            watch.Restart();
            Shrincs.KeyGen(seed, structure, max);
            var plainKeygen = watch.Elapsed;
            watch.Restart();
            Assert.Equal(crossing, Shrincs.Sign(message, default, secretKey, capacity - 1, default, max));
            var plainSign = watch.Elapsed;
            watch.Restart();
            Shrincs.Sign(message, default, secretKey, null, default, max);
            line += string.Create(CultureInfo.InvariantCulture,
                                  $"; uncached: keygen {plainKeygen.TotalMilliseconds:F0} ms, sign "
                                + $"{plainSign.TotalMilliseconds:F0} ms, stateless {watch.Elapsed.TotalMilliseconds:F0} ms");
        }

        output.WriteLine(line);
    }

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);
}