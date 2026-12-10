namespace NLightning.Integration.Tests.Persistence;

/// <summary>
/// NL-1438 on SQLite: the database SHRINCS counter store over one database file, each "process" with connections of
/// its own (<see cref="SqliteFileTestDatabase"/>), so SQLite's file locking is what keeps two processes apart.
/// </summary>
public sealed class ShrincsCounterStoreSqliteTests : IDisposable
{
    private readonly SqliteFileTestDatabase _database = new();
    private readonly ShrincsCounterStoreProof _proof;

    public ShrincsCounterStoreSqliteTests()
    {
        _proof = new ShrincsCounterStoreProof(_database.CreateContext);
    }

    public void Dispose() => _database.Dispose();

    [Fact]
    public Task Given_TheNodesRegistrations_When_Resolved_Then_TheCounterStoreIsTheDatabaseStore() =>
        _proof.TheNodesContainerUsesTheDatabaseStoreAsync();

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
        _proof.TwoProcessesRacingNeverShareACounterAsync(perProcess: 40);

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