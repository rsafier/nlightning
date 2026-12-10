using System.Collections.Concurrent;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NLightning.Tests.Utils.Mocks;

namespace NLightning.Integration.Tests.Persistence;

using Domain.Bitcoin.Interfaces;
using Domain.Crypto.Constants;
using Domain.Crypto.Interfaces;
using Domain.Crypto.Models;
using Domain.Exceptions;
using Domain.Node.Fencing;
using Domain.Node.Options;
using Domain.Persistence.Interfaces;
using Infrastructure.Bitcoin;
using Infrastructure.Crypto.Hashes;
using Infrastructure.Persistence.Contexts;
using Infrastructure.Repositories;
using Infrastructure.Repositories.Database.Crypto;

/// <summary>
/// NL-1438: the proofs of the database SHRINCS counter store, written once and run on SQLite
/// (<see cref="ShrincsCounterStoreSqliteTests"/>, a database file) and on Postgres
/// (<c>Docker.ShrincsCounterPostgresTests</c>, the cluster's <c>postgres</c> suite). A "process" is a service
/// provider of its own with the node's registrations; two of them over one database behave as two node processes.
/// </summary>
internal sealed class ShrincsCounterStoreProof(Func<NLightningDbContext> createContext)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A node process over the database, with the experimental gate open unless told otherwise.</summary>
    public ServiceProvider BuildProcess(INodeWriteFence? writeFence = null, bool experimental = true,
                                        ShrincsCounterStoreKind kind = ShrincsCounterStoreKind.Database)
    {
        var services = new ServiceCollection();
        if (writeFence is not null)
            services.AddSingleton(writeFence);
        services.AddLogging();
        services.Configure<NodeOptions>(o =>
        {
            o.BitcoinNetwork = "regtest";
            o.Features.AllowExperimentalFeatures = experimental;
        });
        services.Configure<ShrincsOptions>(o => o.CounterStore = kind);
        services.AddP2mrServices();
        services.AddRepositoriesInfrastructureServices();
        services.AddScoped<IUnitOfWork>(sp => new UnitOfWork(createContext(), NullLogger<UnitOfWork>.Instance,
                                                             new Sha256(),
                                                             sp.GetRequiredService<IUtxoMemoryRepository>(),
                                                             writeFence: sp.GetService<INodeWriteFence>()));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private static byte[] Digest(int i) => SHA256.HashData(BitConverter.GetBytes(i));

    private static (byte[] SecretKey, byte[] PublicKey) NewKey(IServiceProvider process, byte depth = 4) =>
        process.GetRequiredService<IShrincsService>()
               .GenerateKey(RandomNumberGenerator.GetBytes(ShrincsConstants.SeedLen), ShrincsStructure.Balanced(depth));

    private static IShrincsCounterStore Store(IServiceProvider process) =>
        process.GetRequiredService<IShrincsCounterStore>();

    private static IShrincsRestoreGuard Guard(IServiceProvider process) =>
        process.GetRequiredService<IShrincsRestoreGuard>();

    public async Task TheNodesContainerUsesTheDatabaseStoreAsync()
    {
        await using var process = BuildProcess();
        Assert.IsType<ShrincsCounterDbStore>(Store(process));
        Assert.Same(Store(process), Guard(process));
        Assert.True(process.GetRequiredService<ShrincsCounterDbStore>().IsEnabled);
    }

    public async Task ClaimsAreGapFreeAndIdempotentAsync()
    {
        // Arrange
        await using var process = BuildProcess();
        var (_, publicKey) = NewKey(process);
        var store = Store(process);
        await store.RegisterKeyAsync(publicKey, Ct);

        // Act & Assert: 0, 1, 2 for new digests; the same digest again gets its counter and spends nothing
        Assert.Equal(0UL, await store.PeekNextAsync(publicKey, Ct));
        Assert.Equal(0UL, await store.ClaimAsync(publicKey, 16, Digest(0), Ct));
        Assert.Equal(1UL, await store.ClaimAsync(publicKey, 16, Digest(1), Ct));
        Assert.Equal(0UL, await store.ClaimAsync(publicKey, 16, Digest(0), Ct));
        Assert.Equal(2UL, await store.ClaimAsync(publicKey, 16, Digest(2), Ct));
        Assert.Equal(1UL, await store.ClaimAsync(publicKey, 16, Digest(1), Ct));
        Assert.Equal(3UL, await store.PeekNextAsync(publicKey, Ct));

        // A second process sees the same state
        await using var other = BuildProcess();
        Assert.Equal(2UL, await Store(other).ClaimAsync(publicKey, 16, Digest(2), Ct));
        Assert.Equal(3UL, await Store(other).ClaimAsync(publicKey, 16, Digest(3), Ct));
        Assert.Equal(new ShrincsCounterState(4, false, null), await Guard(process).GetStateAsync(publicKey, Ct));
    }

    public async Task AnExhaustedKeyGetsNoCounterAsync()
    {
        await using var process = BuildProcess();
        var (_, publicKey) = NewKey(process);
        var store = Store(process);
        await store.RegisterKeyAsync(publicKey, Ct);

        Assert.Equal(0UL, await store.ClaimAsync(publicKey, 2, Digest(0), Ct));
        Assert.Equal(1UL, await store.ClaimAsync(publicKey, 2, Digest(1), Ct));
        Assert.Null(await store.ClaimAsync(publicKey, 2, Digest(2), Ct));
        Assert.Null(await store.ClaimAsync(publicKey, 2, Digest(3), Ct));

        // The claims made before still answer, and nothing moved
        Assert.Equal(1UL, await store.ClaimAsync(publicKey, 2, Digest(1), Ct));
        Assert.Equal(2UL, (await Guard(process).GetStateAsync(publicKey, Ct))!.NextCounter);
    }

    public async Task AKeyIsRegisteredOnceAndMissingStateRefusesAsync()
    {
        await using var process = BuildProcess();
        var (_, known) = NewKey(process);
        var (_, unknown) = NewKey(process);
        var store = Store(process);
        await store.RegisterKeyAsync(known, Ct);
        Assert.Equal(0UL, await store.ClaimAsync(known, 16, Digest(0), Ct));

        // Registered once: a second registration would restart the counter
        await Assert.ThrowsAsync<ShrincsStateException>(() => store.RegisterKeyAsync(known, Ct));
        Assert.Equal(1UL, await store.PeekNextAsync(known, Ct));

        // Never registered: no claim, no peek, and no row appears
        await Assert.ThrowsAsync<ShrincsStateException>(() => store.ClaimAsync(unknown, 16, Digest(0), Ct));
        await Assert.ThrowsAsync<ShrincsStateException>(() => store.PeekNextAsync(unknown, Ct));
        Assert.Null(await Guard(process).GetStateAsync(unknown, Ct));
    }

    public async Task ADamagedRowRefusesAsync()
    {
        await using var process = BuildProcess();
        var store = Store(process);
        var (_, lowered) = NewKey(process);
        var (_, stripped) = NewKey(process);
        foreach (var key in new[] { lowered, stripped })
        {
            await store.RegisterKeyAsync(key, Ct);
            for (var i = 0; i < 3; i++)
                await store.ClaimAsync(key, 16, Digest(i), Ct);
        }

        // A counter set back (an edited or partly restored row), and claims that went missing
        await using (var context = createContext())
        {
            await context.ShrincsCounters.Where(e => e.PublicKey == lowered)
                         .ExecuteUpdateAsync(s => s.SetProperty(e => e.NextCounter, 1L), Ct);
            await context.ShrincsCounterClaims.Where(e => e.PublicKey == stripped && e.Counter == 2)
                         .ExecuteDeleteAsync(Ct);
        }

        foreach (var key in new[] { lowered, stripped })
        {
            var e = await Assert.ThrowsAsync<ShrincsStateException>(() => store.ClaimAsync(key, 16, Digest(9), Ct));
            Assert.Contains("damaged", e.Message);
            await Assert.ThrowsAsync<ShrincsStateException>(() => store.ClaimAsync(key, 16, Digest(0), Ct));
            await Assert.ThrowsAsync<ShrincsStateException>(() => store.PeekNextAsync(key, Ct));
        }
    }

    public async Task TwoProcessesRacingNeverShareACounterAsync(int perProcess)
    {
        // Arrange
        await using var processA = BuildProcess();
        await using var processB = BuildProcess();
        var (_, publicKey) = NewKey(processA);
        await Store(processA).RegisterKeyAsync(publicKey, Ct);
        var stores = new[] { Store(processA), Store(processB) };
        var claimed = new ConcurrentBag<(int Digest, ulong Counter)>();

        // Act: each process claims its own digests, two claims at a time, and both claim a shared set
        await Task.WhenAll(Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
        {
            var store = stores[worker % 2];
            for (var i = 0; i < perProcess / 2; i++)
            {
                var own = 1000 * (worker + 1) + i;
                claimed.Add((own, (await store.ClaimAsync(publicKey, 1UL << 20, Digest(own), Ct))!.Value));
                claimed.Add((i, (await store.ClaimAsync(publicKey, 1UL << 20, Digest(i), Ct))!.Value));
            }
        }, Ct)));

        // Assert: one counter per digest, no counter for two digests, and no gap
        var byDigest = claimed.GroupBy(c => c.Digest).ToList();
        Assert.All(byDigest, group => Assert.Single(group.Select(c => c.Counter).Distinct()));
        var counters = byDigest.Select(group => group.First().Counter).ToList();
        Assert.Equal(counters.Count, counters.Distinct().Count());
        Assert.Equal(Enumerable.Range(0, counters.Count).Select(i => (ulong)i), counters.Order());
        Assert.Equal((ulong)counters.Count, await stores[0].PeekNextAsync(publicKey, Ct));
        Assert.Equal(2 * perProcess + perProcess / 2, counters.Count);
    }

    public async Task ACrashBetweenClaimAndSignBurnsTheCounterAsync()
    {
        // Arrange: process A claims a counter for a message and dies before it signs
        byte[] secretKey, publicKey;
        var lost = RandomNumberGenerator.GetBytes(32);
        var lostDigest = SHA256.HashData([0, .. lost]); // SHA256(len(ctx) || ctx || message) with an empty context
        await using (var processA = BuildProcess())
        {
            (secretKey, publicKey) = NewKey(processA);
            var shrincs = processA.GetRequiredService<IShrincsService>();
            await shrincs.RegisterKeyAsync(secretKey, Ct);
            Assert.Equal(0UL, (await shrincs.SignStatefulAsync(secretKey, new byte[] { 1 }, default,
                                                               cancellationToken: Ct)).Counter);
            Assert.Equal(1UL, await Store(processA).ClaimAsync(publicKey, 16, lostDigest, Ct));
        }

        // Act: the restarted process signs something else
        await using var processB = BuildProcess();
        var service = processB.GetRequiredService<IShrincsService>();
        var next = await service.SignStatefulAsync(secretKey, new byte[] { 2 }, default, cancellationToken: Ct);

        // Assert: counter 1 is gone for every other message; only the message it was claimed for may still use it
        Assert.Equal(2UL, next.Counter);
        Assert.True(service.Verify(new byte[] { 2 }, next.Signature, default, publicKey));
        var resumed = await service.SignStatefulAsync(secretKey, lost, default, cancellationToken: Ct);
        Assert.Equal(1UL, resumed.Counter);
        Assert.True(service.Verify(lost, resumed.Signature, default, publicKey));
        Assert.Equal(3UL, await service.PeekNextCounterAsync(secretKey, Ct));
    }

    public async Task AFencedProcessGetsNoCounterAsync()
    {
        // Arrange
        var fence = new FakeNodeWriteFence();
        await using var fenced = BuildProcess(fence);
        await using var active = BuildProcess();
        var (secretKey, publicKey) = NewKey(fenced);
        var (_, unregistered) = NewKey(fenced);
        await Store(fenced).RegisterKeyAsync(publicKey, Ct);
        Assert.Equal(0UL, await Store(fenced).ClaimAsync(publicKey, 16, Digest(0), Ct));
        var checks = fence.SaveChecks;
        Assert.True(checks >= 2);

        // Act: the fence is lost
        fence.Refuse = true;

        // Assert: no new counter, no counter claimed before (the signature would be an effect), no registration,
        // no signature; and nothing was written
        await Assert.ThrowsAsync<NodeFencedException>(() => Store(fenced).ClaimAsync(publicKey, 16, Digest(1), Ct));
        await Assert.ThrowsAsync<NodeFencedException>(() => Store(fenced).ClaimAsync(publicKey, 16, Digest(0), Ct));
        await Assert.ThrowsAsync<NodeFencedException>(() => Store(fenced).RegisterKeyAsync(unregistered, Ct));
        await Assert.ThrowsAsync<ShrincsStateException>(
            () => fenced.GetRequiredService<IShrincsService>()
                        .SignStatefulAsync(secretKey, new byte[] { 7 }, default, ShrincsExhaustionPolicy.Stateless, Ct));
        Assert.True(fence.SaveChecks > checks);
        Assert.Equal(new ShrincsCounterState(1, false, null), await Guard(active).GetStateAsync(publicKey, Ct));
        Assert.Null(await Guard(active).GetStateAsync(unregistered, Ct));

        // The process that holds the fence goes on from the committed state
        Assert.Equal(1UL, await Store(active).ClaimAsync(publicKey, 16, Digest(1), Ct));
    }

    public async Task AStatelessOnlyKeySignsOnlyStatelesslyAsync()
    {
        // Arrange: three keys with history, and one never seen by this database
        await using var process = BuildProcess();
        var service = process.GetRequiredService<IShrincsService>();
        var keys = Enumerable.Range(0, 3).Select(_ => NewKey(process)).ToArray();
        var imported = NewKey(process);
        foreach (var (secretKey, _) in keys)
        {
            await service.RegisterKeyAsync(secretKey, Ct);
            await service.SignStatefulAsync(secretKey, new byte[] { 1 }, default, cancellationToken: Ct);
        }

        // Act: one key is imported again, an unknown key is imported, then a restore marks everything
        await Guard(process).ImportStatelessOnlyAsync(keys[0].PublicKey, "import: test", Ct);
        await Guard(process).ImportStatelessOnlyAsync(imported.PublicKey, "import: test", Ct);
        Assert.Equal(1UL, await service.PeekNextCounterAsync(keys[1].SecretKey, Ct));
        var marked = await Guard(process).MarkAllStatelessOnlyAsync("restore: test", Ct);

        // Assert
        Assert.Equal(2, marked);
        Assert.Equal(0, await Guard(process).MarkAllStatelessOnlyAsync("restore: again", Ct));
        Assert.Equal(new ShrincsCounterState(1, true, "import: test"),
                     await Guard(process).GetStateAsync(keys[0].PublicKey, Ct));
        Assert.Equal(new ShrincsCounterState(1, true, "restore: test"),
                     await Guard(process).GetStateAsync(keys[1].PublicKey, Ct));
        Assert.Equal(new ShrincsCounterState(0, true, "import: test"),
                     await Guard(process).GetStateAsync(imported.PublicKey, Ct));

        await using var restarted = BuildProcess();
        var after = restarted.GetRequiredService<IShrincsService>();
        foreach (var (secretKey, publicKey) in keys.Append(imported))
        {
            // No stateful signature, not for a new message, not for the one signed before, not as a fallback
            foreach (var policy in new[] { ShrincsExhaustionPolicy.Fail, ShrincsExhaustionPolicy.Stateless })
            {
                await Assert.ThrowsAsync<ShrincsStateException>(
                    () => after.SignStatefulAsync(secretKey, new byte[] { 2 }, default, policy, Ct));
                await Assert.ThrowsAsync<ShrincsStateException>(
                    () => after.SignStatefulAsync(secretKey, new byte[] { 1 }, default, policy, Ct));
            }

            await Assert.ThrowsAsync<ShrincsStateException>(() => after.PeekNextCounterAsync(secretKey, Ct));

            // Never registered again, never unmarked
            await Assert.ThrowsAsync<ShrincsStateException>(() => after.RegisterKeyAsync(secretKey, Ct));
            Assert.True((await Guard(restarted).GetStateAsync(publicKey, Ct))!.StatelessOnly);

            // The explicit stateless path still signs
            var stateless = after.SignStateless(secretKey, new byte[] { 2 }, default);
            Assert.Equal(ShrincsConstants.StatelessSignatureLen, stateless.Length);
            Assert.True(after.Verify(new byte[] { 2 }, stateless, default, publicKey));
        }
    }

    public async Task WithoutTheExperimentalGateNothingIsHandedOutAsync()
    {
        // Arrange: a key with state, written by a process with the gate open
        byte[] secretKey, publicKey;
        await using (var open = BuildProcess())
        {
            (secretKey, publicKey) = NewKey(open);
            await Store(open).RegisterKeyAsync(publicKey, Ct);
        }

        // Act & Assert: the defaults, the option alone and the feature gate alone all refuse
        foreach (var (experimental, kind) in new[]
                 {
                     (false, ShrincsCounterStoreKind.None), (false, ShrincsCounterStoreKind.Database),
                     (true, ShrincsCounterStoreKind.None)
                 })
        {
            await using var closed = BuildProcess(experimental: experimental, kind: kind);
            Assert.False(closed.GetRequiredService<ShrincsCounterDbStore>().IsEnabled);
            var (_, fresh) = NewKey(closed);
            await Assert.ThrowsAsync<ShrincsStateException>(() => Store(closed).RegisterKeyAsync(fresh, Ct));
            await Assert.ThrowsAsync<ShrincsStateException>(() => Store(closed).ClaimAsync(publicKey, 16, Digest(0), Ct));
            await Assert.ThrowsAsync<ShrincsStateException>(() => Store(closed).PeekNextAsync(publicKey, Ct));
            await Assert.ThrowsAsync<ShrincsStateException>(
                () => closed.GetRequiredService<IShrincsService>()
                            .SignStatefulAsync(secretKey, new byte[] { 1 }, default, cancellationToken: Ct));
            Assert.Null(await Guard(closed).GetStateAsync(fresh, Ct));
            Assert.Equal(0UL, (await Guard(closed).GetStateAsync(publicKey, Ct))!.NextCounter);
        }

        // The restore guard is not gated: marking only ever takes signing away
        await using var guardOnly = BuildProcess(experimental: false);
        Assert.Equal(1, await Guard(guardOnly).MarkAllStatelessOnlyAsync("restore: test", Ct));
    }

    public async Task ARestoreMarkThatCannotBeWrittenStopsStatefulSigningAsync()
    {
        // Arrange
        var fence = new FakeNodeWriteFence();
        await using var process = BuildProcess(fence);
        var (_, publicKey) = NewKey(process);
        await Store(process).RegisterKeyAsync(publicKey, Ct);

        // Act: a restore is detected while the mark cannot be committed
        fence.Refuse = true;
        await Assert.ThrowsAsync<NodeFencedException>(
            () => Guard(process).MarkAllStatelessOnlyAsync("restore: test", Ct));
        fence.Refuse = false;

        // Assert: the key is not marked in the database, and this process still hands out nothing
        Assert.False((await Guard(process).GetStateAsync(publicKey, Ct))!.StatelessOnly);
        var refusal = await Assert.ThrowsAsync<ShrincsStateException>(
                          () => Store(process).ClaimAsync(publicKey, 16, Digest(0), Ct));
        Assert.Contains("restore", refusal.Message);

        // The mark written later ends the latch; the keys are stateless-only then
        Assert.Equal(1, await Guard(process).MarkAllStatelessOnlyAsync("restore: test", Ct));
        var marked = await Assert.ThrowsAsync<ShrincsStateException>(
                         () => Store(process).ClaimAsync(publicKey, 16, Digest(0), Ct));
        Assert.Contains("stateless-only", marked.Message);
    }

    /// <summary>Stores a channel carrying the data-loss flag, as a proven data loss or a restore leaves one.</summary>
    private async Task<Domain.Channels.ValueObjects.ChannelId> AddDataLossChannelAsync(IServiceProvider process)
    {
        var channel = SqliteDbTestContext.CreateChannel(true, state: Domain.Channels.Enums.ChannelState.Failed);
        channel.MarkDataLossDetected();
        using var scope = process.CreateScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        await unitOfWork.ChannelDbRepository.AddAsync(channel);
        await unitOfWork.SaveChangesAsync();
        return channel.ChannelId;
    }

    public async Task ADataLossMarkThatFailedIsWrittenAfterARestartAsync()
    {
        // Arrange (review C1): data loss is proven while the mark cannot be written; the channel's flag is saved
        var fence = new FakeNodeWriteFence();
        byte[] publicKey;
        await using (var process = BuildProcess(fence))
        {
            (_, publicKey) = NewKey(process);
            await Store(process).RegisterKeyAsync(publicKey, Ct);
            Assert.Equal(0UL, await Store(process).ClaimAsync(publicKey, 16, Digest(0), Ct));
            fence.Refuse = true;
            await Assert.ThrowsAsync<NodeFencedException>(
                () => Guard(process).MarkAllStatelessOnlyAsync("restore: test", Ct));
            fence.Refuse = false;
            await AddDataLossChannelAsync(process);

            // This process stays closed; the database still shows the key as stateful
            await Assert.ThrowsAsync<ShrincsStateException>(() => Store(process).ClaimAsync(publicKey, 16, Digest(1), Ct));
            Assert.False((await Guard(process).GetStateAsync(publicKey, Ct))!.StatelessOnly);
        }

        // Act: the restarted process asks for a counter
        await using var restarted = BuildProcess();
        var refusal = await Assert.ThrowsAsync<ShrincsStateException>(
                          () => Store(restarted).ClaimAsync(publicKey, 16, Digest(1), Ct));

        // Assert: the saved flag was found before anything was handed out, and the keys are marked now
        Assert.Contains("stateless-only", refusal.Message);
        Assert.Equal(new ShrincsCounterState(1, true, ShrincsCounterDbStore.UnresolvedDataLossReason),
                     await Guard(restarted).GetStateAsync(publicKey, Ct));
        await Assert.ThrowsAsync<ShrincsStateException>(() => Store(restarted).RegisterKeyAsync(publicKey, Ct));
    }

    public async Task AClosedDataLossChannelNoLongerMarksNewKeysAsync()
    {
        // Arrange: the evidence is resolved (the channel closed) before a new key exists
        await using var first = BuildProcess();
        var channelId = await AddDataLossChannelAsync(first);
        var (_, early) = NewKey(first);

        // A database without a stateful key has nothing to mark: the key registers and signs in this process
        await Store(first).RegisterKeyAsync(early, Ct);
        Assert.Equal(0UL, await Store(first).ClaimAsync(early, 16, Digest(0), Ct));

        // While the channel is unresolved, the next start does not trust any counter of this database
        await using (var whileOpen = BuildProcess())
            await Assert.ThrowsAsync<ShrincsStateException>(() => Store(whileOpen).ClaimAsync(early, 16, Digest(1), Ct));
        Assert.True((await Guard(first).GetStateAsync(early, Ct))!.StatelessOnly);

        byte[] channelBytes = channelId;
        await using (var context = createContext())
        {
            await context.Channels.Where(c => c.ChannelId == channelBytes)
                         .ExecuteUpdateAsync(s => s.SetProperty(c => c.State,
                                                                (byte)Domain.Channels.Enums.ChannelState.Closed), Ct);
        }

        // Act & Assert: once it is closed, a new key keeps its counters across restarts
        await using var afterClose = BuildProcess();
        var (_, late) = NewKey(afterClose);
        await Store(afterClose).RegisterKeyAsync(late, Ct);
        Assert.Equal(0UL, await Store(afterClose).ClaimAsync(late, 16, Digest(0), Ct));
        await using var again = BuildProcess();
        Assert.Equal(1UL, await Store(again).ClaimAsync(late, 16, Digest(1), Ct));
    }

    public async Task AWriteInsideACallersTransactionOrUnitOfWorkIsRefusedAsync()
    {
        // Arrange (review C2): a claim must be committed when it returns, and must not flush a caller's changes
        await using var process = BuildProcess();
        var (_, publicKey) = NewKey(process);
        var (_, other) = NewKey(process);
        await Store(process).RegisterKeyAsync(publicKey, Ct);
        Assert.Equal(0UL, await Store(process).ClaimAsync(publicKey, 16, Digest(0), Ct));

        async Task AssertEveryWriteRefusesAsync(NLightningDbContext context)
        {
            var repository = new ShrincsCounterDbRepository(context);
            await Assert.ThrowsAsync<ShrincsStateException>(() => repository.ClaimAsync(publicKey, 16, Digest(1), Ct));
            await Assert.ThrowsAsync<ShrincsStateException>(() => repository.ClaimAsync(publicKey, 16, Digest(0), Ct));
            await Assert.ThrowsAsync<ShrincsStateException>(() => repository.RegisterAsync(other, Ct));
            await Assert.ThrowsAsync<ShrincsStateException>(
                () => repository.MarkStatelessOnlyAsync(publicKey, "import: test", Ct));
            await Assert.ThrowsAsync<ShrincsStateException>(
                () => repository.MarkAllStatelessOnlyAsync("restore: test", Ct));
        }

        // Act & Assert: inside a caller's transaction
        await using (var context = createContext())
        {
            await using var transaction = await context.Database.BeginTransactionAsync(Ct);
            await AssertEveryWriteRefusesAsync(context);
            await transaction.RollbackAsync(Ct);
        }

        // With staged changes of the caller: nothing of them is saved either
        await using (var context = createContext())
        {
            var staged = await context.ShrincsCounters.SingleAsync(e => e.PublicKey == publicKey, Ct);
            staged.StatelessOnlyReason = "a caller's unsaved change";
            await AssertEveryWriteRefusesAsync(context);
        }

        Assert.Equal(new ShrincsCounterState(1, false, null), await Guard(process).GetStateAsync(publicKey, Ct));
        Assert.Null(await Guard(process).GetStateAsync(other, Ct));
    }

    public async Task ADatabaseWithoutStatefulKeysIsNotWrittenByARestoreMarkAsync()
    {
        // Arrange (review C4): a fenced process over a database that never used SHRINCS
        var fence = new FakeNodeWriteFence { Refuse = true };
        await using var fenced = BuildProcess(fence, experimental: false, kind: ShrincsCounterStoreKind.None);

        // Act & Assert: the mark is a plain read, so a restore is not held up; with a stateful key it fails closed
        Assert.Equal(0, await Guard(fenced).MarkAllStatelessOnlyAsync("restore: test", Ct));
        Assert.Equal(0, fence.SaveChecks);

        await using var active = BuildProcess();
        var (_, publicKey) = NewKey(active);
        await Store(active).RegisterKeyAsync(publicKey, Ct);
        await Assert.ThrowsAsync<NodeFencedException>(() => Guard(fenced).MarkAllStatelessOnlyAsync("restore: test", Ct));
        Assert.Equal(1, await Guard(active).MarkAllStatelessOnlyAsync("restore: test", Ct));

        // Every key marked: again a plain read
        Assert.Equal(0, await Guard(fenced).MarkAllStatelessOnlyAsync("restore: test", Ct));
    }

    public async Task ARestoreMarkRacingClaimsStopsThemAllAsync()
    {
        // Arrange: two processes claim new counters as fast as they can
        await using var processA = BuildProcess();
        await using var processB = BuildProcess();
        var (_, publicKey) = NewKey(processA);
        await Store(processA).RegisterKeyAsync(publicKey, Ct);
        var stores = new[] { Store(processA), Store(processB) };
        var claimed = new ConcurrentBag<ulong>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var workers = Enumerable.Range(0, 4).Select(worker => Task.Run(async () =>
        {
            for (var i = 0; ; i++)
            {
                try
                {
                    claimed.Add((await stores[worker % 2].ClaimAsync(publicKey, 1UL << 20,
                                                                    Digest(100_000 * (worker + 1) + i), Ct))!.Value);
                }
                catch (ShrincsStateException)
                {
                    return;
                }

                if (claimed.Count >= 20)
                    started.TrySetResult();
            }
        }, Ct)).ToArray();

        // Act: a restore is detected in process B while the claims run
        await started.Task.WaitAsync(TimeSpan.FromMinutes(2), Ct);
        var marked = await Guard(processB).MarkAllStatelessOnlyAsync("restore: test", Ct);
        var atMark = (await Guard(processB).GetStateAsync(publicKey, Ct))!.NextCounter;
        await Task.WhenAll(workers).WaitAsync(TimeSpan.FromMinutes(2), Ct);

        // Assert: every worker was stopped, no counter was committed after the mark, and what was handed out before
        // it is gap-free and never doubled
        Assert.Equal(1, marked);
        Assert.Equal(new ShrincsCounterState(atMark, true, "restore: test"),
                     await Guard(processA).GetStateAsync(publicKey, Ct));
        Assert.Equal(Enumerable.Range(0, claimed.Count).Select(i => (ulong)i), claimed.Order());
        Assert.Equal(atMark, (ulong)claimed.Count);
        foreach (var store in stores)
            await Assert.ThrowsAsync<ShrincsStateException>(() => store.ClaimAsync(publicKey, 1UL << 20, Digest(1), Ct));
    }

    public async Task ConcurrentRegistrationsOfOneKeyRegisterItOnceAsync()
    {
        // Arrange
        await using var processA = BuildProcess();
        await using var processB = BuildProcess();
        var (_, publicKey) = NewKey(processA);
        var stores = new[] { Store(processA), Store(processB) };

        // Act: eight registrations of one key at once, from two processes
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
        {
            try
            {
                await stores[i % 2].RegisterKeyAsync(publicKey, Ct);
                return (Exception?)null;
            }
            catch (Exception e)
            {
                return e;
            }
        }, Ct)));

        // Assert: one wins; the others are told the key is not new (the primary key decides when two get that far)
        Assert.Single(outcomes, outcome => outcome is null);
        Assert.All(outcomes.Where(outcome => outcome is not null), outcome => Assert.IsType<ShrincsStateException>(outcome));
        Assert.Equal(new ShrincsCounterState(0, false, null), await Guard(processA).GetStateAsync(publicKey, Ct));
        Assert.Equal(0UL, await stores[1].ClaimAsync(publicKey, 16, Digest(0), Ct));
    }

    public async Task TheServiceSignsThroughTheDatabaseAsync()
    {
        // Arrange
        await using var process = BuildProcess();
        var service = process.GetRequiredService<IShrincsService>();
        var (secretKey, publicKey) = NewKey(process, depth: 2);
        await service.RegisterKeyAsync(secretKey, Ct);

        // Act & Assert: four counters, the same message again the same signature, then exhausted
        var signatures = new List<ShrincsSignature>();
        for (byte i = 0; i < 4; i++)
        {
            var signature = await service.SignStatefulAsync(secretKey, new[] { i }, "ctx"u8.ToArray(),
                                                            cancellationToken: Ct);
            Assert.Equal((ulong)i, signature.Counter);
            Assert.True(service.Verify(new[] { i }, signature.Signature, "ctx"u8, publicKey));
            signatures.Add(signature);
        }

        var again = await service.SignStatefulAsync(secretKey, new byte[] { 2 }, "ctx"u8.ToArray(),
                                                    cancellationToken: Ct);
        Assert.Equal(signatures[2].Counter, again.Counter);
        Assert.Equal(signatures[2].Signature, again.Signature);
        await Assert.ThrowsAsync<ShrincsStateException>(
            () => service.SignStatefulAsync(secretKey, new byte[] { 9 }, "ctx"u8.ToArray(), cancellationToken: Ct));
        var fallback = await service.SignStatefulAsync(secretKey, new byte[] { 9 }, "ctx"u8.ToArray(),
                                                       ShrincsExhaustionPolicy.Stateless, Ct);
        Assert.Null(fallback.Counter);
        Assert.Equal(ShrincsConstants.StatelessSignatureLen, fallback.Signature.Length);
    }
}