namespace NLightning.Infrastructure.Bitcoin.Tests.Crypto.Shrincs;

using Bitcoin.Crypto.Shrincs;
using Domain.Crypto.Constants;
using Domain.Exceptions;

/// <summary>
/// The file journal of one-time counters fails closed: a missing, empty, foreign or damaged journal, or a key
/// without a line, is a refusal and never a fresh start at counter 0.
/// </summary>
public sealed class FileShrincsCounterStoreTests : IDisposable
{
    private const string Header = "nltg-shrincs-counters 1\n";
    private static readonly byte[] s_keyA = Enumerable.Repeat((byte)0xaa, ShrincsConstants.PubKeyLen).ToArray();
    private static readonly byte[] s_keyB = Enumerable.Repeat((byte)0xbb, ShrincsConstants.PubKeyLen).ToArray();
    private static readonly string s_hexA = Convert.ToHexStringLower(s_keyA);

    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("nltg-shrincs-");
    private readonly string _path;

    public FileShrincsCounterStoreTests()
    {
        _path = Path.Combine(_directory.FullName, "counters.state");
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => _directory.Delete(true);

    private static byte[] Digest(int n) => Enumerable.Repeat((byte)n, 32).ToArray();

    private static string DigestHex(int n) => Convert.ToHexStringLower(Digest(n));

    [Fact]
    public async Task Given_AJournal_When_ReopenedAfterClaims_Then_CountersContinueAndNeverRepeat()
    {
        // Arrange
        var first = FileShrincsCounterStore.Create(_path);
        await first.RegisterKeyAsync(s_keyA, Ct);
        await first.RegisterKeyAsync(s_keyB, Ct);

        // Act
        var a0 = await first.ClaimAsync(s_keyA, 3, Digest(1), Ct);
        var a1 = await first.ClaimAsync(s_keyA, 3, Digest(2), Ct);
        var b0 = await first.ClaimAsync(s_keyB, 1, Digest(1), Ct);
        var second = new FileShrincsCounterStore(_path);
        var peek = await second.PeekNextAsync(s_keyA, Ct);
        var a2 = await second.ClaimAsync(s_keyA, 3, Digest(3), Ct);
        var a3 = await second.ClaimAsync(s_keyA, 3, Digest(4), Ct);
        var b1 = await second.ClaimAsync(s_keyB, 1, Digest(2), Ct);

        // Assert
        Assert.Equal([0UL, 1UL, 2UL], new[] { a0, a1, a2 }.Select(c => c!.Value));
        Assert.Equal(2UL, peek);
        Assert.Null(a3);
        Assert.Equal(0UL, b0);
        Assert.Null(b1);
        Assert.False(File.Exists(_path + ".lock"));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_path));
    }

    [Fact]
    public async Task Given_ADigestAlreadyClaimed_When_ClaimedAgain_Then_TheSameCounterComesBackAlsoAfterAReopen()
    {
        // Arrange
        var store = FileShrincsCounterStore.Create(_path);
        await store.RegisterKeyAsync(s_keyA, Ct);
        var first = await store.ClaimAsync(s_keyA, 2, Digest(1), Ct);
        await store.ClaimAsync(s_keyA, 2, Digest(2), Ct);

        // Act: the key is exhausted, but a message it already signed can be signed again.
        var again = await new FileShrincsCounterStore(_path).ClaimAsync(s_keyA, 2, Digest(1), Ct);
        var other = await new FileShrincsCounterStore(_path).ClaimAsync(s_keyA, 2, Digest(3), Ct);

        // Assert
        Assert.Equal(first, again);
        Assert.Null(other);
        Assert.Equal(4, (await File.ReadAllLinesAsync(_path, Ct)).Length);
    }

    [Fact]
    public async Task Given_NoJournal_When_Claimed_Then_ItRefusesInsteadOfStartingAtZero()
    {
        // Arrange: the reviewer's case, the state file deleted.
        var store = FileShrincsCounterStore.Create(_path);
        await store.RegisterKeyAsync(s_keyA, Ct);
        await store.ClaimAsync(s_keyA, 8, Digest(1), Ct);
        File.Delete(_path);

        // Act & Assert
        await Assert.ThrowsAsync<ShrincsStateException>(() => store.ClaimAsync(s_keyA, 8, Digest(2), Ct));
        await Assert.ThrowsAsync<ShrincsStateException>(() => store.PeekNextAsync(s_keyA, Ct));
        await Assert.ThrowsAsync<ShrincsStateException>(() => store.RegisterKeyAsync(s_keyA, Ct));
        Assert.False(File.Exists(_path));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\n")]
    [InlineData("something else\n")]
    [InlineData("nltg-shrincs-counters 2\n")]
    public async Task Given_AnEmptyOrForeignFile_When_Claimed_Then_ItRefuses(string content)
    {
        // Arrange: truncated to nothing, or not a journal of this version.
        await File.WriteAllTextAsync(_path, content, Ct);
        var store = new FileShrincsCounterStore(_path);

        // Act & Assert
        await Assert.ThrowsAsync<ShrincsStateException>(() => store.ClaimAsync(s_keyA, 8, Digest(1), Ct));
        await Assert.ThrowsAsync<ShrincsStateException>(() => store.RegisterKeyAsync(s_keyA, Ct));
        Assert.Equal(content, await File.ReadAllTextAsync(_path, Ct));
    }

    [Fact]
    public async Task Given_AKeyWithoutALine_When_Claimed_Then_ItRefuses()
    {
        // Arrange
        var store = FileShrincsCounterStore.Create(_path);
        await store.RegisterKeyAsync(s_keyA, Ct);

        // Act & Assert
        await Assert.ThrowsAsync<ShrincsStateException>(() => store.ClaimAsync(s_keyB, 8, Digest(1), Ct));
        await Assert.ThrowsAsync<ShrincsStateException>(() => store.PeekNextAsync(s_keyB, Ct));
    }

    [Fact]
    public async Task Given_UpperCaseKeysAndDuplicateLines_When_Read_Then_TheHighestCounterWins()
    {
        // Arrange: the key in upper case, claims out of order and repeated.
        var upper = s_hexA.ToUpperInvariant();
        await File.WriteAllTextAsync(_path,
                                     $"{Header}key {upper}\nclaim {upper} 5 {DigestHex(1)}\nclaim {s_hexA} 2 {DigestHex(2)}\n"
                                   + $"key {s_hexA}\nclaim {upper} 5 {DigestHex(1).ToUpperInvariant()}\n", Ct);
        var store = new FileShrincsCounterStore(_path);

        // Act
        var peek = await store.PeekNextAsync(s_keyA, Ct);
        var next = await store.ClaimAsync(s_keyA, 100, Digest(9), Ct);
        var again = await store.ClaimAsync(s_keyA, 100, Digest(2), Ct);

        // Assert
        Assert.Equal(6UL, peek);
        Assert.Equal(6UL, next);
        Assert.Equal(2UL, again);
        await Assert.ThrowsAsync<ShrincsStateException>(() => store.RegisterKeyAsync(s_keyA, Ct));
    }

    [Fact]
    public async Task Given_ATornLastLine_When_Claimed_Then_ItIsDroppedAndTheCounterIsNotSkippedTwice()
    {
        // Arrange: the process died while writing a claim, so its signature never existed.
        await File.WriteAllTextAsync(_path, $"{Header}key {s_hexA}\nclaim {s_hexA} 0 {DigestHex(1)}\nclaim {s_hexA} 1 ab", Ct);
        var store = new FileShrincsCounterStore(_path);

        // Act
        var next = await store.ClaimAsync(s_keyA, 8, Digest(2), Ct);

        // Assert
        Assert.Equal(1UL, next);
        Assert.Equal($"{Header}key {s_hexA}\nclaim {s_hexA} 0 {DigestHex(1)}\nclaim {s_hexA} 1 {DigestHex(2)}\n",
                     await File.ReadAllTextAsync(_path, Ct));
    }

    [Theory]
    [InlineData("claim {0} x {1}\n")]
    [InlineData("claim {0} 1\n")]
    [InlineData("claim {0} -1 {1}\n")]
    [InlineData("garbage\n")]
    [InlineData("key 00\n")]
    public async Task Given_ADamagedLine_When_Claimed_Then_ItRefusesToGuess(string line)
    {
        // Arrange
        await File.WriteAllTextAsync(_path, $"{Header}key {s_hexA}\n" + string.Format(line, s_hexA, DigestHex(1))
                                                                      + $"claim {s_hexA} 3 {DigestHex(2)}\n", Ct);

        // Act & Assert
        await Assert.ThrowsAsync<ShrincsStateException>(
            () => new FileShrincsCounterStore(_path).ClaimAsync(s_keyA, 8, Digest(5), Ct));
    }

    [Fact]
    public async Task Given_AClaimForAnUnregisteredKeyInTheFile_When_Read_Then_ItRefuses()
    {
        // Arrange
        await File.WriteAllTextAsync(_path, $"{Header}claim {s_hexA} 3 {DigestHex(2)}\n", Ct);

        // Act & Assert
        await Assert.ThrowsAsync<ShrincsStateException>(
            () => new FileShrincsCounterStore(_path).PeekNextAsync(s_keyA, Ct));
    }

    [Fact]
    public void Given_AnExistingJournal_When_CreatedAgain_Then_ItIsRefused()
    {
        // Arrange
        FileShrincsCounterStore.Create(_path);

        // Act & Assert
        Assert.Throws<ShrincsStateException>(() => FileShrincsCounterStore.Create(_path));
    }

    [Fact]
    public async Task Given_TwoStoresOverOneJournal_When_TheyClaimConcurrently_Then_EveryCounterIsHandedOutOnce()
    {
        // Arrange: two instances do not share the in-process gate, only the lock file.
        var first = FileShrincsCounterStore.Create(_path);
        await first.RegisterKeyAsync(s_keyA, Ct);
        var second = new FileShrincsCounterStore(_path);

        // Act
        var claims = await Task.WhenAll(Enumerable.Range(0, 40).Select(
                                            i => Task.Run(() => (i % 2 == 0 ? first : second)
                                                             .ClaimAsync(s_keyA, 30, Digest(i + 1), Ct), Ct)));

        // Assert
        Assert.Equal(10, claims.Count(c => c is null));
        Assert.Equal(Enumerable.Range(0, 30).Select(i => (ulong)i),
                     claims.Where(c => c is not null).Select(c => c!.Value).Order());
        Assert.Equal(30UL, await first.PeekNextAsync(s_keyA, Ct));
    }

    [Fact]
    public async Task Given_ALockLeftByADeadProcess_When_Claimed_Then_ItRefusesAfterTheTimeout()
    {
        // Arrange
        FileShrincsCounterStore.Create(_path);
        var store = new FileShrincsCounterStore(_path, TimeSpan.FromMilliseconds(200));
        await store.RegisterKeyAsync(s_keyA, Ct);
        await File.WriteAllTextAsync(_path + ".lock", "999999", Ct);

        // Act
        var exception = await Assert.ThrowsAsync<ShrincsStateException>(() => store.ClaimAsync(s_keyA, 8, Digest(1), Ct));

        // Assert: nothing was claimed, and the lock is left for a human to judge.
        Assert.Contains("locked", exception.Message);
        Assert.True(File.Exists(_path + ".lock"));
        File.Delete(_path + ".lock");
        Assert.Equal(0UL, await store.PeekNextAsync(s_keyA, Ct));
    }

    [Fact]
    public async Task Given_WrongSizes_When_Used_Then_TheyAreRefusedBeforeTheJournalIsTouched()
    {
        // Arrange
        var store = FileShrincsCounterStore.Create(_path);

        // Act & Assert
        await Assert.ThrowsAsync<ArgumentException>(() => store.RegisterKeyAsync(new byte[47], Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => store.ClaimAsync(s_keyA, 8, new byte[31], Ct));
        Assert.Equal(Header, await File.ReadAllTextAsync(_path, Ct));
    }
}