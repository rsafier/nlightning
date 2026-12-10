namespace NLightning.Infrastructure.Bitcoin.Tests.Crypto.Shrincs;

using Bitcoin.Crypto.Shrincs;
using Domain.Crypto.Constants;
using Domain.Crypto.Interfaces;
using Domain.Crypto.Models;
using Domain.Exceptions;

/// <summary>
/// The stateful signing rule of <see cref="ShrincsService"/>: one counter store bound at construction, every
/// argument checked before the claim, a counter claimed (and committed) for a message before anything is signed,
/// the same message signed again with the same counter, and a key without state refused.
/// </summary>
public class ShrincsServiceTests
{
    private static readonly byte[] s_seed = Enumerable.Range(0, ShrincsConstants.SeedLen).Select(i => (byte)i).ToArray();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(ShrincsService Service, InMemoryShrincsCounterStore Store, byte[] SecretKey, byte[] PublicKey)>
        NewKeyAsync(ShrincsStructure structure, bool register = true)
    {
        var store = new InMemoryShrincsCounterStore();
        var service = new ShrincsService(store);
        var (secretKey, publicKey) = service.GenerateKey(s_seed, structure);
        if (register)
            await service.RegisterKeyAsync(secretKey, Ct);

        return (service, store, secretKey, publicKey);
    }

    [Fact]
    public async Task Given_AFreshKey_When_DifferentMessagesAreSigned_Then_EachUsesTheNextCounter()
    {
        // Arrange
        var (service, _, secretKey, publicKey) = await NewKeyAsync(ShrincsStructure.Unbalanced(3));

        // Act
        var signatures = new List<ShrincsSignature>();
        for (var i = 0; i < 4; i++)
            signatures.Add(await service.SignStatefulAsync(secretKey, new byte[] { (byte)i }, default, cancellationToken: Ct));

        // Assert
        Assert.Equal([0UL, 1UL, 2UL, 3UL], signatures.Select(s => s.Counter!.Value));
        Assert.Equal([548, 564, 580, 580], signatures.Select(s => s.Signature.Length));
        for (var i = 0; i < 4; i++)
            Assert.True(service.Verify([(byte)i], signatures[i].Signature, default, publicKey));
        Assert.Equal(4UL, await service.PeekNextCounterAsync(secretKey, Ct));
    }

    [Fact]
    public async Task Given_AMessageAlreadySigned_When_SignedAgain_Then_TheSameSignatureAndCounterComeBack()
    {
        // Arrange
        var (service, _, secretKey, _) = await NewKeyAsync(ShrincsStructure.Unbalanced(3));
        var first = await service.SignStatefulAsync(secretKey, new byte[] { 1 }, new byte[] { 9 }, cancellationToken: Ct);
        await service.SignStatefulAsync(secretKey, new byte[] { 2 }, new byte[] { 9 }, cancellationToken: Ct);

        // Act
        var again = await service.SignStatefulAsync(secretKey, new byte[] { 1 }, new byte[] { 9 }, cancellationToken: Ct);
        var otherContext = await service.SignStatefulAsync(secretKey, new byte[] { 1 }, new byte[] { 8 }, cancellationToken: Ct);

        // Assert: a retransmission costs no one-time key; another context is another message.
        Assert.Equal(first.Counter, again.Counter);
        Assert.Equal(first.Signature, again.Signature);
        Assert.Equal(2UL, otherContext.Counter);
        Assert.Equal(3UL, await service.PeekNextCounterAsync(secretKey, Ct));
    }

    [Fact]
    public async Task Given_AnExhaustedKey_When_Signed_Then_ThePolicyDecides()
    {
        // Arrange
        var (service, _, secretKey, publicKey) = await NewKeyAsync(ShrincsStructure.Unbalanced(1));
        for (var i = 0; i < 2; i++)
            await service.SignStatefulAsync(secretKey, new byte[] { (byte)i }, default, cancellationToken: Ct);

        // Act
        var refused = await Assert.ThrowsAsync<ShrincsStateException>(
            () => service.SignStatefulAsync(secretKey, new byte[] { 2 }, default, cancellationToken: Ct));
        var stateless = await service.SignStatefulAsync(secretKey, new byte[] { 2 }, default,
                                                        ShrincsExhaustionPolicy.Stateless, Ct);
        var signedBefore = await service.SignStatefulAsync(secretKey, new byte[] { 1 }, default, cancellationToken: Ct);

        // Assert
        Assert.Contains("no unused", refused.Message);
        Assert.True(stateless.IsStateless);
        Assert.Equal(ShrincsConstants.StatelessSignatureLen, stateless.Signature.Length);
        Assert.True(service.Verify([2], stateless.Signature, default, publicKey));
        Assert.Equal(1UL, signedBefore.Counter);
    }

    [Fact]
    public async Task Given_AKeyWithoutCounterState_When_Signed_Then_ItIsRefusedWhateverThePolicy()
    {
        // Arrange: generated, never registered (or: its state was lost).
        var (service, _, secretKey, _) = await NewKeyAsync(ShrincsStructure.Unbalanced(3), register: false);

        // Act & Assert: a missing state never falls back silently, not even to stateless.
        await Assert.ThrowsAsync<ShrincsStateException>(
            () => service.SignStatefulAsync(secretKey, new byte[] { 1 }, default, cancellationToken: Ct));
        await Assert.ThrowsAsync<ShrincsStateException>(
            () => service.SignStatefulAsync(secretKey, new byte[] { 1 }, default, ShrincsExhaustionPolicy.Stateless, Ct));
        await Assert.ThrowsAsync<ShrincsStateException>(() => service.PeekNextCounterAsync(secretKey, Ct));
    }

    [Fact]
    public async Task Given_AKeyAlreadyRegistered_When_RegisteredAgain_Then_ItIsRefused()
    {
        // Arrange
        var (service, _, secretKey, _) = await NewKeyAsync(ShrincsStructure.Unbalanced(3));
        await service.SignStatefulAsync(secretKey, new byte[] { 1 }, default, cancellationToken: Ct);

        // Act & Assert: registering must never reset a key that has signed.
        await Assert.ThrowsAsync<ShrincsStateException>(() => service.RegisterKeyAsync(secretKey, Ct));
        Assert.Equal(1UL, await service.PeekNextCounterAsync(secretKey, Ct));
    }

    [Fact]
    public async Task Given_AFencedProcess_When_Signed_Then_NothingIsSignedAndNoCounterIsClaimed()
    {
        // Arrange (NL-1438 review, P4): every signature is an effect the node write fence is asked about first
        var store = new Mock<IShrincsCounterStore>(MockBehavior.Strict);
        var fence = new NLightning.Tests.Utils.Mocks.FakeNodeWriteFence();
        var service = new ShrincsService(store.Object, fence);
        var (secretKey, publicKey) = service.GenerateKey(s_seed, ShrincsStructure.Balanced(2));

        // Act: allowed, then fenced
        var allowed = service.SignStateless(secretKey, new byte[] { 1 }, default);
        fence.Refuse = true;

        // Assert: stateful (before any claim: the strict store saw no call), stateless and deterministic refuse
        Assert.True(service.Verify(new byte[] { 1 }, allowed, default, publicKey));
        foreach (var policy in new[] { ShrincsExhaustionPolicy.Fail, ShrincsExhaustionPolicy.Stateless })
        {
            var refusal = await Assert.ThrowsAsync<ShrincsStateException>(
                              () => service.SignStatefulAsync(secretKey, new byte[] { 1 }, default, policy, Ct));
            Assert.IsType<Domain.Node.Fencing.NodeFencedException>(refusal.InnerException);
        }

        Assert.Throws<ShrincsStateException>(() => service.SignStateless(secretKey, new byte[] { 1 }, default));
        Assert.Throws<ShrincsStateException>(
            () => service.SignStatelessDeterministic(secretKey, new byte[] { 1 }, default));
        Assert.Equal(5, fence.Effects.Count);
        Assert.All(fence.Effects, effect => Assert.Equal(Domain.Node.Fencing.NodeEffect.Sign, effect));
        store.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Given_AStoreThatStopsSigningAfterTheClaim_When_Signed_Then_NoSignatureIsMade()
    {
        // Arrange (P5): a restore detected between the claim and the signature
        var store = new Mock<IShrincsCounterStore>();
        var stopped = false;
        store.Setup(s => s.ClaimAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<ulong>(), It.IsAny<ReadOnlyMemory<byte>>(),
                                      It.IsAny<CancellationToken>()))
             .Callback(() => stopped = true)
             .ReturnsAsync(0UL);
        store.As<IShrincsSigningGate>().Setup(g => g.ThrowIfStatefulSigningStopped()).Callback(() =>
        {
            if (stopped)
                throw new ShrincsStateException("a restore was detected");
        });
        var service = new ShrincsService(store.Object);
        var (secretKey, _) = service.GenerateKey(s_seed, ShrincsStructure.Balanced(2));

        // Act & Assert: the claim ran, the gate was asked after it, nothing was signed
        await Assert.ThrowsAsync<ShrincsStateException>(
            () => service.SignStatefulAsync(secretKey, new byte[] { 1 }, default, cancellationToken: Ct));
        store.Verify(s => s.ClaimAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<ulong>(),
                                       It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()), Times.Once);
        store.As<IShrincsSigningGate>().Verify(g => g.ThrowIfStatefulSigningStopped(), Times.Once);
    }

    [Fact]
    public async Task Given_ArgumentsThatAreRefused_When_Signed_Then_NoCounterIsClaimed()
    {
        // Arrange
        var store = new Mock<IShrincsCounterStore>(MockBehavior.Strict);
        var small = new ShrincsService(store.Object, maxLeaves: 4);
        var (secretKey, _) = new ShrincsService(store.Object).GenerateKey(s_seed, ShrincsStructure.Balanced(3));

        // Act & Assert: a context that is too long, and a tree this instance will not compute.
        await Assert.ThrowsAsync<ArgumentException>(
            () => small.SignStatefulAsync(secretKey, new byte[] { 1 }, new byte[256], cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(
            () => small.SignStatefulAsync(secretKey, new byte[] { 1 }, default, cancellationToken: Ct));
        await Assert.ThrowsAsync<ArgumentException>(
            () => small.SignStatefulAsync(new byte[81], new byte[] { 1 }, default, cancellationToken: Ct));
        store.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Given_AStoreThatRepeatsACounterForAnotherMessage_When_Signed_Then_TheSecondSignatureIsRefused()
    {
        // Arrange
        var store = new Mock<IShrincsCounterStore>();
        store.Setup(s => s.ClaimAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<ulong>(), It.IsAny<ReadOnlyMemory<byte>>(),
                                      It.IsAny<CancellationToken>()))
             .ReturnsAsync(1UL);
        var service = new ShrincsService(store.Object);
        var (secretKey, _) = service.GenerateKey(s_seed, ShrincsStructure.Unbalanced(4));
        await service.SignStatefulAsync(secretKey, new byte[] { 1 }, default, cancellationToken: Ct);

        // Act
        var exception = await Assert.ThrowsAsync<ShrincsStateException>(
            () => service.SignStatefulAsync(secretKey, new byte[] { 2 }, default, cancellationToken: Ct));

        // Assert
        Assert.Contains("again", exception.Message);
    }

    [Fact]
    public async Task Given_AStoreThatFailsOrLies_When_Signed_Then_NothingIsSigned()
    {
        // Arrange
        var failing = new Mock<IShrincsCounterStore>();
        failing.Setup(s => s.ClaimAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<ulong>(),
                                        It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
               .ThrowsAsync(new IOException("disk full"));
        var lying = new Mock<IShrincsCounterStore>();
        lying.Setup(s => s.ClaimAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<ulong>(), It.IsAny<ReadOnlyMemory<byte>>(),
                                      It.IsAny<CancellationToken>()))
             .ReturnsAsync(3UL);
        var (secretKey, _) = new ShrincsService(failing.Object).GenerateKey(s_seed, ShrincsStructure.Unbalanced(2));

        // Act
        var failed = await Assert.ThrowsAsync<ShrincsStateException>(
            () => new ShrincsService(failing.Object).SignStatefulAsync(secretKey, new byte[] { 1 }, default,
                                                                       ShrincsExhaustionPolicy.Stateless, Ct));
        var outOfRange = await Assert.ThrowsAsync<ShrincsStateException>(
            () => new ShrincsService(lying.Object).SignStatefulAsync(secretKey, new byte[] { 1 }, default,
                                                                     cancellationToken: Ct));

        // Assert
        Assert.IsType<IOException>(failed.InnerException);
        Assert.Contains("out of range", outOfRange.Message);
    }

    [Fact]
    public async Task Given_TheBoundStore_When_Signed_Then_ItIsAskedWithTheKeyTheCapacityAndTheMessageDigest()
    {
        // Arrange
        var store = new Mock<IShrincsCounterStore>();
        ReadOnlyMemory<byte> claimedKey = default, claimedDigest = default;
        ulong claimedCapacity = 0;
        store.Setup(s => s.ClaimAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<ulong>(), It.IsAny<ReadOnlyMemory<byte>>(),
                                      It.IsAny<CancellationToken>()))
             .Callback<ReadOnlyMemory<byte>, ulong, ReadOnlyMemory<byte>, CancellationToken>((key, capacity, digest, _) =>
              {
                  claimedKey = key;
                  claimedCapacity = capacity;
                  claimedDigest = digest;
              })
             .ReturnsAsync(7UL);
        var service = new ShrincsService(store.Object);
        var (secretKey, publicKey) = service.GenerateKey(s_seed, ShrincsStructure.Balanced(3));

        // Act
        var signature = await service.SignStatefulAsync(secretKey, new byte[] { 1 }, new byte[] { 5, 6 }, cancellationToken: Ct);

        // Assert
        Assert.Equal(publicKey, claimedKey.ToArray());
        Assert.Equal(8UL, claimedCapacity);
        Assert.Equal(ShrincsService.MessageDigest([5, 6], [1]), claimedDigest.ToArray());
        Assert.NotEqual(ShrincsService.MessageDigest([5], [6, 1]), claimedDigest.ToArray());
        Assert.Equal(7UL, signature.Counter);
        Assert.Equal(ShrincsStructure.Balanced(3), service.GetStructure(secretKey));
    }

    [Fact]
    public async Task Given_StatelessSigning_When_NoRandomnessIsGiven_Then_ItIsFreshAndTheDeterministicFormIsTheSpecs()
    {
        // Arrange
        var (service, _, secretKey, publicKey) = await NewKeyAsync(ShrincsStructure.Unbalanced(1));

        // Act
        var first = service.SignStateless(secretKey, "m"u8, default);
        var second = service.SignStateless(secretKey, "m"u8, default);
        var deterministic = service.SignStatelessDeterministic(secretKey, "m"u8, default);

        // Assert
        Assert.NotEqual(first, second);
        Assert.True(service.Verify("m"u8, first, default, publicKey));
        Assert.True(service.Verify("m"u8, second, default, publicKey));
        Assert.Equal(Shrincs.Sign("m"u8, default, secretKey, null), deterministic);
    }

    [Fact]
    public async Task Given_NoStoreConfigured_When_Signed_Then_StatefulSigningIsRefused()
    {
        // Arrange: what the node's container holds until it has a database store.
        var service = new ShrincsService(new UnconfiguredShrincsCounterStore());
        var (secretKey, _) = service.GenerateKey(s_seed, ShrincsStructure.Unbalanced(2));

        // Act & Assert
        await Assert.ThrowsAsync<ShrincsStateException>(() => service.RegisterKeyAsync(secretKey, Ct));
        await Assert.ThrowsAsync<ShrincsStateException>(
            () => service.SignStatefulAsync(secretKey, new byte[] { 1 }, default, ShrincsExhaustionPolicy.Stateless, Ct));
    }
}