using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace NLightning.Integration.Tests.Docker;

using Fixtures;
using Infrastructure.Persistence.Contexts;
using Infrastructure.Persistence.Enums;
using Infrastructure.Persistence.Providers;
using Persistence;

/// <summary>
/// NL-1438 on Postgres, the production backend: the database SHRINCS counter store's proofs
/// (<see cref="ShrincsCounterStoreProof"/>) with every "process" on connections of its own to one database of the
/// <c>postgres</c> collection's server (a pod of the cluster's <c>postgres</c> suite). The row lock a claim takes
/// first is what keeps two processes apart here. The SQLite run is <c>ShrincsCounterStoreSqliteTests</c>.
/// </summary>
[Collection("postgres")]
[Trait("Database", "Postgres")]
public class ShrincsCounterPostgresTests : IAsyncLifetime
{
    private readonly PostgresFixture _fixture;
    private readonly string _database = $"nltg_shrincs_{Guid.NewGuid():N}";
    private ShrincsCounterStoreProof _proof = null!;

    public ShrincsCounterPostgresTests(PostgresFixture fixture)
    {
        fixture.SkipIfUnavailable(); // the fixture runs on the cluster only (NL-866)
        _fixture = fixture;
    }

    public async ValueTask InitializeAsync()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var deadline = DateTime.UtcNow + PostgresFixture.ReadyTimeout;
        while (true)
        {
            try
            {
                await PostgresFixture.SelectOneAsync(_fixture.DbConnectionString, cancellationToken);
                break;
            }
            catch (Exception) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(100, cancellationToken);
            }
        }

        await using (var context = CreateContext())
            await context.Database.MigrateAsync(cancellationToken);
        _proof = new ShrincsCounterStoreProof(CreateContext);
    }

    public async ValueTask DisposeAsync()
    {
        await using (var pooled = new NpgsqlConnection(_fixture.ConnectionStringFor(_database)))
            NpgsqlConnection.ClearPool(pooled);
        await using var connection = new NpgsqlConnection(_fixture.DbConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"DROP DATABASE IF EXISTS {_database} WITH (FORCE)", connection);
        await command.ExecuteNonQueryAsync();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Given_ASessionWithAsynchronousCommit_When_TheStateIsWritten_Then_TheTransactionCommitsSynchronously()
    {
        // Arrange (review P2): every session of this process defaults to synchronous_commit = off, which would
        // let a claim return before its WAL record is flushed
        var cancellationToken = TestContext.Current.CancellationToken;
        var connectionString = new NpgsqlConnectionStringBuilder(_fixture.ConnectionStringFor(_database))
        {
            Options = "-c synchronous_commit=off"
        }.ToString();
        var seen = new List<string>();
        var fence = new NLightning.Tests.Utils.Mocks.FakeNodeWriteFence
        {
            OnSave = (connection, transaction) =>
            {
                using var command = connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "SHOW synchronous_commit";
                seen.Add((string)command.ExecuteScalar()!);
            }
        };
        var proof = new ShrincsCounterStoreProof(() => CreateContext(connectionString));
        await using var process = proof.BuildProcess(fence);
        var store = process.GetRequiredService<Domain.Crypto.Interfaces.IShrincsCounterStore>();
        var guard = process.GetRequiredService<Domain.Crypto.Interfaces.IShrincsRestoreGuard>();
        var key = System.Security.Cryptography.RandomNumberGenerator.GetBytes(48);
        var imported = System.Security.Cryptography.RandomNumberGenerator.GetBytes(48);
        string sessionDefault;
        await using (var context = CreateContext(connectionString))
        {
            await context.Database.OpenConnectionAsync(cancellationToken);
            await using var command = context.Database.GetDbConnection().CreateCommand();
            command.CommandText = "SHOW synchronous_commit";
            sessionDefault = (string)(await command.ExecuteScalarAsync(cancellationToken))!;
        }

        // Act: a registration, a new claim, the same claim again, an import and a mark of everything
        await store.RegisterKeyAsync(key, cancellationToken);
        await store.ClaimAsync(key, 16, new byte[32], cancellationToken);
        await store.ClaimAsync(key, 16, new byte[32], cancellationToken);
        await guard.ImportStatelessOnlyAsync(imported, "import: test", cancellationToken);
        await guard.MarkAllStatelessOnlyAsync("restore: test", cancellationToken);

        // Assert: each of the five transactions was checked by the fence with synchronous_commit on
        Assert.Equal("off", sessionDefault);
        Assert.Equal(["on", "on", "on", "on", "on"], seen);
    }

    private NLightningDbContext CreateContext() => CreateContext(_fixture.ConnectionStringFor(_database));

    private static NLightningDbContext CreateContext(string connectionString)
    {
        var options = new DbContextOptionsBuilder<NLightningDbContext>()
                     .UseNpgsql(connectionString,
                                x => x.MigrationsAssembly("NLightning.Infrastructure.Persistence.Postgres"))
                     .UseSnakeCaseNamingConvention()
                     .Options;
        return new NLightningDbContext(options, new DatabaseTypeProvider(DatabaseType.PostgreSql));
    }

    [Fact]
    public Task Given_ARegisteredKey_When_Claimed_Then_CountersAreGapFreeAndTheSameDigestKeepsItsCounter() =>
        _proof.ClaimsAreGapFreeAndIdempotentAsync();

    [Fact]
    public Task Given_AKeyWithEveryCounterUsed_When_Claimed_Then_NoCounterIsReturned() =>
        _proof.AnExhaustedKeyGetsNoCounterAsync();

    [Fact]
    public Task Given_AKnownAndAnUnknownKey_When_RegisteredAgainOrClaimed_Then_BothAreRefused() =>
        _proof.AKeyIsRegisteredOnceAndMissingStateRefusesAsync();

    [Fact]
    public Task Given_ARowThatDisagreesWithItsClaims_When_Claimed_Then_ItIsRefused() =>
        _proof.ADamagedRowRefusesAsync();

    [Fact]
    public Task Given_TwoProcessesOverOneDatabase_When_TheyRaceClaims_Then_NoCounterIsHandedOutTwice() =>
        _proof.TwoProcessesRacingNeverShareACounterAsync(perProcess: 200);

    [Fact]
    public Task Given_ACrashBetweenClaimAndSign_When_TheNodeRestarts_Then_TheCounterIsNeverReused() =>
        _proof.ACrashBetweenClaimAndSignBurnsTheCounterAsync();

    [Fact]
    public Task Given_AFencedProcess_When_ItClaims_Then_ItIsRefusedAndNothingIsWritten() =>
        _proof.AFencedProcessGetsNoCounterAsync();

    [Fact]
    public Task Given_AStatelessOnlyKey_When_SignedStatefully_Then_ItIsRefusedAndTheStatelessCallSigns() =>
        _proof.AStatelessOnlyKeySignsOnlyStatelesslyAsync();

    [Fact]
    public Task Given_TheExperimentalGateClosed_When_TheStoreIsUsed_Then_EveryCallRefuses() =>
        _proof.WithoutTheExperimentalGateNothingIsHandedOutAsync();

    [Fact]
    public Task Given_ARestoreMarkThatFails_When_Claimed_Then_TheProcessHandsOutNothing() =>
        _proof.ARestoreMarkThatCannotBeWrittenStopsStatefulSigningAsync();

    [Fact]
    public Task Given_ADataLossMarkThatFailed_When_TheNodeRestarts_Then_TheKeysAreMarkedBeforeAnyCounter() =>
        _proof.ADataLossMarkThatFailedIsWrittenAfterARestartAsync();

    [Fact]
    public Task Given_ADataLossChannel_When_ItIsClosed_Then_NewKeysKeepTheirCounters() =>
        _proof.AClosedDataLossChannelNoLongerMarksNewKeysAsync();

    [Fact]
    public Task Given_ACallersTransactionOrStagedChanges_When_TheStateIsWritten_Then_ItIsRefused() =>
        _proof.AWriteInsideACallersTransactionOrUnitOfWorkIsRefusedAsync();

    [Fact]
    public Task Given_NoStatefulKey_When_ARestoreMarksEverything_Then_NothingIsWrittenEvenWhenFenced() =>
        _proof.ADatabaseWithoutStatefulKeysIsNotWrittenByARestoreMarkAsync();

    [Fact]
    public Task Given_ClaimsRunningInTwoProcesses_When_ARestoreMarksEverything_Then_NoCounterIsCommittedAfterIt() =>
        _proof.ARestoreMarkRacingClaimsStopsThemAllAsync();

    [Fact]
    public Task Given_ConcurrentRegistrationsOfOneKey_When_TheyRace_Then_ItIsRegisteredOnce() =>
        _proof.ConcurrentRegistrationsOfOneKeyRegisterItOnceAsync();

    [Fact]
    public Task Given_TheShrincsService_When_ItSignsThroughTheDatabase_Then_CountersAndSignaturesAreRight() =>
        _proof.TheServiceSignsThroughTheDatabaseAsync();
}