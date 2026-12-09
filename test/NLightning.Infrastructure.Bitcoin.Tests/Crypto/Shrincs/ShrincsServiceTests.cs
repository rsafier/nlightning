namespace NLightning.Infrastructure.Bitcoin.Tests.Crypto.Shrincs;

using Bitcoin.Crypto.Shrincs;
using Domain.Crypto.Constants;
using Domain.Crypto.Interfaces;
using Domain.Crypto.Models;
using Domain.Exceptions;

/// <summary>
/// The stateful signing rule of <see cref="ShrincsService"/>: a counter is claimed from the store (which commits
/// it) before anything is signed, and a counter is never signed with twice.
/// </summary>
public class ShrincsServiceTests
{
    private static readonly byte[] s_seed = Enumerable.Range(0, ShrincsConstants.SeedLen).Select(i => (byte)i).ToArray();

    [Fact]
    public async Task Given_AFreshKey_When_SignedRepeatedly_Then_EachSignatureUsesTheNextCounter()
    {
        // Arrange
        var service = new ShrincsService();
        var (secretKey, publicKey) = service.GenerateKey(s_seed, ShrincsStructure.Unbalanced(3));
        var store = new InMemoryShrincsCounterStore();

        // Act
        var signatures = new List<ShrincsSignature>();
        for (var i = 0; i < 4; i++)
            signatures.Add(await service.SignStatefulAsync(secretKey, new byte[] { (byte)i }, default, store,
                                                           cancellationToken: TestContext.Current.CancellationToken));

        // Assert
        Assert.Equal([0UL, 1UL, 2UL, 3UL], signatures.Select(s => s.Counter!.Value));
        Assert.Equal([548, 564, 580, 580], signatures.Select(s => s.Signature.Length));
        for (var i = 0; i < 4; i++)
            Assert.True(service.Verify([(byte)i], signatures[i].Signature, default, publicKey));
        Assert.Equal(4UL, await store.PeekNextAsync(publicKey, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Given_AnExhaustedKey_When_Signed_Then_ThePolicyDecides()
    {
        // Arrange
        var service = new ShrincsService();
        var (secretKey, publicKey) = service.GenerateKey(s_seed, ShrincsStructure.Unbalanced(1));
        var store = new InMemoryShrincsCounterStore();
        for (var i = 0; i < 2; i++)
            await service.SignStatefulAsync(secretKey, new byte[] { 1 }, default, store,
                                            cancellationToken: TestContext.Current.CancellationToken);

        // Act
        var refused = await Assert.ThrowsAsync<ShrincsStateException>(
            () => service.SignStatefulAsync(secretKey, new byte[] { 2 }, default, store,
                                            cancellationToken: TestContext.Current.CancellationToken));
        var stateless = await service.SignStatefulAsync(secretKey, new byte[] { 2 }, default, store,
                                                        ShrincsExhaustionPolicy.Stateless,
                                                        TestContext.Current.CancellationToken);

        // Assert
        Assert.Contains("no unused", refused.Message);
        Assert.True(stateless.IsStateless);
        Assert.Equal(ShrincsConstants.StatelessSignatureLen, stateless.Signature.Length);
        Assert.True(service.Verify([2], stateless.Signature, default, publicKey));
    }

    [Fact]
    public async Task Given_AStoreThatRepeatsACounter_When_Signed_Then_TheSecondSignatureIsRefused()
    {
        // Arrange
        var service = new ShrincsService();
        var (secretKey, _) = service.GenerateKey(s_seed, ShrincsStructure.Unbalanced(4));
        var store = new Mock<IShrincsCounterStore>();
        store.Setup(s => s.ClaimNextAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<ulong>(),
                                          It.IsAny<CancellationToken>()))
             .ReturnsAsync(1UL);
        await service.SignStatefulAsync(secretKey, new byte[] { 1 }, default, store.Object,
                                        cancellationToken: TestContext.Current.CancellationToken);

        // Act
        var exception = await Assert.ThrowsAsync<ShrincsStateException>(
            () => service.SignStatefulAsync(secretKey, new byte[] { 2 }, default, store.Object,
                                            cancellationToken: TestContext.Current.CancellationToken));

        // Assert
        Assert.Contains("again", exception.Message);
    }

    [Fact]
    public async Task Given_AStoreThatFailsOrLies_When_Signed_Then_NothingIsSigned()
    {
        // Arrange
        var service = new ShrincsService();
        var (secretKey, _) = service.GenerateKey(s_seed, ShrincsStructure.Unbalanced(2));
        var failing = new Mock<IShrincsCounterStore>();
        failing.Setup(s => s.ClaimNextAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<ulong>(),
                                            It.IsAny<CancellationToken>()))
               .ThrowsAsync(new IOException("disk full"));
        var lying = new Mock<IShrincsCounterStore>();
        lying.Setup(s => s.ClaimNextAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<ulong>(),
                                          It.IsAny<CancellationToken>()))
             .ReturnsAsync(3UL);

        // Act
        var failed = await Assert.ThrowsAsync<ShrincsStateException>(
            () => service.SignStatefulAsync(secretKey, new byte[] { 1 }, default, failing.Object,
                                            ShrincsExhaustionPolicy.Stateless,
                                            TestContext.Current.CancellationToken));
        var outOfRange = await Assert.ThrowsAsync<ShrincsStateException>(
            () => service.SignStatefulAsync(secretKey, new byte[] { 1 }, default, lying.Object,
                                            cancellationToken: TestContext.Current.CancellationToken));

        // Assert
        Assert.IsType<IOException>(failed.InnerException);
        Assert.Contains("out of range", outOfRange.Message);
    }

    [Fact]
    public async Task Given_AStoreAskedForACapacity_When_Signed_Then_ItIsTheTreesCapacityAndTheKeysPublicKey()
    {
        // Arrange
        var service = new ShrincsService();
        var (secretKey, publicKey) = service.GenerateKey(s_seed, ShrincsStructure.Balanced(3));
        var store = new Mock<IShrincsCounterStore>();
        ReadOnlyMemory<byte> claimedKey = default;
        ulong claimedCapacity = 0;
        store.Setup(s => s.ClaimNextAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<ulong>(),
                                          It.IsAny<CancellationToken>()))
             .Callback<ReadOnlyMemory<byte>, ulong, CancellationToken>((key, capacity, _) =>
              {
                  claimedKey = key;
                  claimedCapacity = capacity;
              })
             .ReturnsAsync(7UL);

        // Act
        var signature = await service.SignStatefulAsync(secretKey, new byte[] { 1 }, default, store.Object,
                                                        cancellationToken: TestContext.Current.CancellationToken);

        // Assert
        Assert.Equal(publicKey, claimedKey.ToArray());
        Assert.Equal(8UL, claimedCapacity);
        Assert.Equal(7UL, signature.Counter);
        Assert.Equal(ShrincsStructure.Balanced(3), service.GetStructure(secretKey));
    }

    [Fact]
    public async Task Given_AFileStore_When_ReopenedAfterClaims_Then_CountersContinueAndNeverRepeat()
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory("nltg-shrincs-");
        var path = Path.Combine(directory.FullName, "counters.state");
        var keyA = Enumerable.Repeat((byte)0xaa, ShrincsConstants.PubKeyLen).ToArray();
        var keyB = Enumerable.Repeat((byte)0xbb, ShrincsConstants.PubKeyLen).ToArray();
        try
        {
            // Act
            var first = new FileShrincsCounterStore(path);
            var a0 = await first.ClaimNextAsync(keyA, 3, TestContext.Current.CancellationToken);
            var a1 = await first.ClaimNextAsync(keyA, 3, TestContext.Current.CancellationToken);
            var b0 = await first.ClaimNextAsync(keyB, 1, TestContext.Current.CancellationToken);
            var second = new FileShrincsCounterStore(path);
            var peek = await second.PeekNextAsync(keyA, TestContext.Current.CancellationToken);
            var a2 = await second.ClaimNextAsync(keyA, 3, TestContext.Current.CancellationToken);
            var a3 = await second.ClaimNextAsync(keyA, 3, TestContext.Current.CancellationToken);
            var b1 = await second.ClaimNextAsync(keyB, 1, TestContext.Current.CancellationToken);

            // Assert
            Assert.Equal([0UL, 1UL, 2UL], new[] { a0, a1, a2 }.Select(c => c!.Value));
            Assert.Equal(2UL, peek);
            Assert.Null(a3);
            Assert.Equal(0UL, b0);
            Assert.Null(b1);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task Given_ACorruptFileStore_When_Claimed_Then_ItRefusesInsteadOfStartingOver()
    {
        // Arrange
        var directory = Directory.CreateTempSubdirectory("nltg-shrincs-");
        var path = Path.Combine(directory.FullName, "counters.state");
        await File.WriteAllTextAsync(path, "not a counter line\n", TestContext.Current.CancellationToken);
        try
        {
            // Act & Assert
            await Assert.ThrowsAsync<ShrincsStateException>(
                () => new FileShrincsCounterStore(path).ClaimNextAsync(new byte[48], 4,
                                                                       TestContext.Current.CancellationToken));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [Fact]
    public async Task Given_ConcurrentClaims_When_Run_Then_EveryCounterIsHandedOutOnce()
    {
        // Arrange
        var store = new InMemoryShrincsCounterStore();
        var key = new byte[ShrincsConstants.PubKeyLen];

        // Act
        var claims = await Task.WhenAll(Enumerable.Range(0, 64).Select(
                                            _ => Task.Run(() => store.ClaimNextAsync(key, 32),
                                                          TestContext.Current.CancellationToken)));

        // Assert
        Assert.Equal(32, claims.Count(c => c is null));
        Assert.Equal(Enumerable.Range(0, 32).Select(i => (ulong)i),
                     claims.Where(c => c is not null).Select(c => c!.Value).Order());
    }
}