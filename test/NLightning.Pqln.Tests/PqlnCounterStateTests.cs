using System.Diagnostics;
using System.Security.Cryptography;

namespace NLightning.Pqln.Tests;

using Domain.Crypto.Constants;
using Domain.Exceptions;
using Infrastructure.Bitcoin.Crypto.P521;
using Infrastructure.Bitcoin.Crypto.Shrincs;

/// <summary>
/// The peer's one-time state on disk: two processes never get the same counter, and channel keys whose counter
/// journal is gone refuse to sign instead of starting over.
/// </summary>
public sealed class PqlnCounterStateTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("nltg-pqln-state-");

    public void Dispose() => _directory.Delete(true);

    [Fact]
    public async Task Given_TwoProcessesOverOneJournal_When_TheyClaimAtOnce_Then_NoCounterIsHandedOutTwice()
    {
        // Arrange
        var journal = Path.Combine(_directory.FullName, "counters.state");
        var publicKey = RandomNumberGenerator.GetBytes(ShrincsConstants.PubKeyLen);
        await FileShrincsCounterStore.Create(journal).RegisterKeyAsync(publicKey, TestContext.Current.CancellationToken);
        const int perProcess = 40;

        // Act: the peer's own executable, twice, each claiming for fresh messages.
        var processes = Enumerable.Range(0, 2).Select(_ => StartClaimer(journal, publicKey, perProcess)).ToList();
        var outputs = await Task.WhenAll(processes.Select(async p =>
        {
            var output = await p.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            await p.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.True(p.ExitCode == 0, await p.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken));
            return output;
        }));

        // Assert
        var counters = outputs.SelectMany(o => o.Split('\n', StringSplitOptions.RemoveEmptyEntries)).Select(ulong.Parse).ToList();
        Assert.Equal(2 * perProcess, counters.Count);
        Assert.Equal(Enumerable.Range(0, 2 * perProcess).Select(i => (ulong)i), counters.Order());
        Assert.Equal((ulong)(2 * perProcess),
                     await new FileShrincsCounterStore(journal).PeekNextAsync(publicKey, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Given_ChannelKeysWhoseJournalIsGone_When_LoadedAgain_Then_TheyRefuseToSign()
    {
        // Arrange: keys generated, registered and used once.
        var seed = RandomNumberGenerator.GetBytes(32);
        var keyDirectory = Path.Combine(_directory.FullName, "keys");
        Directory.CreateDirectory(keyDirectory);
        var journal = Path.Combine(keyDirectory, "shrincs-counters.state");
        FileShrincsCounterStore.Create(journal);
        var p521 = new P521SchnorrService();
        var keys = await PqlnChannelKeys.LoadAsync(seed, keyDirectory, 0, new ShrincsService(new FileShrincsCounterStore(journal)),
                                                   p521, TestContext.Current.CancellationToken);
        var first = await keys.SignPqcAsync("funding", new byte[32], TestContext.Current.CancellationToken);

        // Act: the journal is lost and replaced by a new, empty one (a restore, a deleted file).
        File.Delete(journal);
        FileShrincsCounterStore.Create(journal);
        var reloaded = await PqlnChannelKeys.LoadAsync(seed, keyDirectory, 0,
                                                       new ShrincsService(new FileShrincsCounterStore(journal)), p521,
                                                       TestContext.Current.CancellationToken);
        var refused = await Record.ExceptionAsync(
            () => reloaded.SignPqcAsync("funding", Enumerable.Repeat((byte)1, 32).ToArray(),
                                        TestContext.Current.CancellationToken));

        // Assert: the keys were registered once; they are never given counter 0 again.
        Assert.Equal(PqlnChannelKeys.PqcSignatureLen, first.Length);
        Assert.IsType<ShrincsStateException>(refused);
        Assert.Single(await File.ReadAllLinesAsync(journal, TestContext.Current.CancellationToken));
    }

    private static Process StartClaimer(string journal, byte[] publicKey, int count)
    {
        // The host that runs this test assembly: the muxer vstest exports, else the one of the running runtime.
        var runtimeDirectory = System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory();
        var muxer = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")
                 ?? Path.GetFullPath(Path.Combine(runtimeDirectory, "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        var info = new ProcessStartInfo(muxer)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        // The peer is an executable project referenced by the tests: its assembly sits next to ours.
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "NLightning.Pqln.dll"));
        info.ArgumentList.Add("--claim-counters");
        info.ArgumentList.Add(journal);
        info.ArgumentList.Add(Convert.ToHexString(publicKey));
        info.ArgumentList.Add(count.ToString());
        return Process.Start(info) ?? throw new InvalidOperationException("Cannot start the claimer");
    }
}