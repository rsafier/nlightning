using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace NLightning.Infrastructure.Repositories.Database.Crypto;

using Domain.Crypto.Interfaces;
using Domain.Crypto.Models;
using Domain.Exceptions;
using Domain.Node.Options;
using Domain.Persistence.Interfaces;

/// <summary>
/// The node's <see cref="IShrincsCounterStore"/> and <see cref="IShrincsRestoreGuard"/> over its database
/// (NL-1438): each call opens a scope of its own and goes through
/// <see cref="IUnitOfWork.ShrincsCounterDbRepository"/>, so the singleton SHRINCS service never holds a unit of
/// work, and a claim is committed, under the node write fence, when it returns.
/// </summary>
/// <remarks>
/// <para>
/// <b>Behind the experimental gate.</b> Counters are handed out and keys registered only with
/// <c>Shrincs:CounterStore=Database</c> and <c>Features:AllowExperimentalFeatures=true</c>
/// (<see cref="ShrincsOptions.IsDatabaseStoreEnabled"/>); otherwise every call of the counter store refuses, as
/// the node's store did before it had a database one, and the database is not touched. The restore guard is not
/// gated: marking keys stateless-only only ever removes the ability to sign statefully.
/// </para>
/// <para>
/// <b>The restore latch.</b> While a mark of every key is being written, and after one failed until a later one is
/// committed, this store hands out nothing (<see cref="MarkAllStatelessOnlyAsync"/>). Before its first counter of a
/// process it also looks for evidence that survived a restart: a channel that is not closed yet and carries the
/// data-loss flag (a peer proved the database older than the node's history, or the channel was restored from a
/// backup) while a key may still sign statefully means an earlier mark was never written, and every key is
/// marked then.
/// </para>
/// <para>
/// A scope whose unit of work stores no SHRINCS counters (a test double: the interface default throws) refuses
/// too, as does any database or fence failure: the SHRINCS service turns every exception of its store into a
/// refusal to sign.
/// </para>
/// </remarks>
public sealed class ShrincsCounterDbStore : IShrincsCounterStore, IShrincsRestoreGuard, IShrincsSigningGate
{
    /// <summary>The reason stored when the evidence check of a start marks the keys.</summary>
    public const string UnresolvedDataLossReason =
        "restore: a channel carries the data-loss flag and the keys were not marked before the restart";

    private const string Disabled =
        "The database SHRINCS counter store is off: stateful SHRINCS signing is refused (experimental; it needs "
      + "Shrincs:CounterStore=Database and Features:AllowExperimentalFeatures=true)";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly bool _enabled;
    private readonly Lock _latch = new();
    private readonly SemaphoreSlim _evidenceCheck = new(1, 1);
    private long _markSequence;
    private long _failedThrough;
    private long _committedThrough;
    private int _pendingMarks;
    private string? _restoreReason;
    private volatile bool _evidenceChecked;

    public ShrincsCounterDbStore(IServiceScopeFactory scopeFactory, IOptions<ShrincsOptions>? options = null,
                                 IOptions<NodeOptions>? nodeOptions = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _enabled = options?.Value is { } shrincs && nodeOptions?.Value is { } node
                                                 && shrincs.IsDatabaseStoreEnabled(node.Features);
    }

    /// <summary>Whether the experimental gate lets this store hand out counters.</summary>
    public bool IsEnabled => _enabled;

    /// <inheritdoc />
    public Task RegisterKeyAsync(ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken = default) =>
        RunGatedAsync(async repository =>
        {
            await repository.RegisterAsync(publicKey, cancellationToken);
            return true;
        }, cancellationToken);

    /// <inheritdoc />
    public Task<ulong?> ClaimAsync(ReadOnlyMemory<byte> publicKey, ulong capacity,
                                   ReadOnlyMemory<byte> messageDigest, CancellationToken cancellationToken = default) =>
        RunGatedAsync(repository => repository.ClaimAsync(publicKey, capacity, messageDigest, cancellationToken),
                      cancellationToken);

    /// <inheritdoc />
    public Task<ulong> PeekNextAsync(ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken = default) =>
        RunGatedAsync(async repository =>
        {
            var state = await repository.GetStateAsync(publicKey, cancellationToken)
                     ?? throw new ShrincsStateException("The SHRINCS key has no counter state in this database");
            if (state.StatelessOnly)
                throw new ShrincsStateException(
                    "The SHRINCS key is stateless-only (" + (state.StatelessOnlyReason ?? "no reason stored") + ")");

            return state.NextCounter;
        }, cancellationToken);

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// Fails closed: from the call until its write is committed this store hands out no counter, and when the write
    /// fails (a fenced process, a database error) it stays closed until a mark that started later is committed.
    /// Marks that run at once never reopen it for each other: each has a sequence number, and the store is open
    /// only when none is pending and the latest failure is older than the latest commit.
    /// </para>
    /// <para>
    /// A database without a key that may still sign statefully needs no write: the mark is then one plain read,
    /// without a transaction or the fence, so a node that never used SHRINCS is not held up by it.
    /// </para>
    /// </remarks>
    public async Task<int> MarkAllStatelessOnlyAsync(string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        long sequence;
        lock (_latch)
        {
            sequence = ++_markSequence;
            _pendingMarks++;
            _restoreReason = reason;
        }

        try
        {
            var marked = await RunAsync(async repository =>
                             await repository.CountStatefulKeysAsync(cancellationToken) == 0
                                 ? 0
                                 : await repository.MarkAllStatelessOnlyAsync(reason, cancellationToken))
                            .ConfigureAwait(false);
            lock (_latch)
                _committedThrough = Math.Max(_committedThrough, sequence);

            return marked;
        }
        catch
        {
            lock (_latch)
                _failedThrough = Math.Max(_failedThrough, sequence);

            throw;
        }
        finally
        {
            lock (_latch)
                _pendingMarks--;
        }
    }

    /// <inheritdoc />
    public Task ImportStatelessOnlyAsync(ReadOnlyMemory<byte> publicKey, string reason,
                                         CancellationToken cancellationToken = default) =>
        RunAsync(async repository =>
        {
            await repository.MarkStatelessOnlyAsync(publicKey, reason, cancellationToken);
            return true;
        });

    /// <inheritdoc />
    public Task<ShrincsCounterState?> GetStateAsync(ReadOnlyMemory<byte> publicKey,
                                                    CancellationToken cancellationToken = default) =>
        RunAsync(repository => repository.GetStateAsync(publicKey, cancellationToken));

    /// <inheritdoc />
    public void ThrowIfStatefulSigningStopped()
    {
        if (!_enabled)
            throw new ShrincsStateException(Disabled);

        lock (_latch)
        {
            if (_pendingMarks > 0 || _failedThrough > _committedThrough)
                throw new ShrincsStateException(
                    $"A restore was detected ({_restoreReason}) and the SHRINCS keys are not marked stateless-only "
                  + "yet: stateful SHRINCS signing is refused");
        }
    }

    private async Task<T> RunGatedAsync<T>(Func<IShrincsCounterDbRepository, Task<T>> action,
                                           CancellationToken cancellationToken)
    {
        ThrowIfStatefulSigningStopped();
        await EnsureEvidenceCheckedAsync(cancellationToken).ConfigureAwait(false);
        ThrowIfStatefulSigningStopped();
        return await RunAsync(action).ConfigureAwait(false);
    }

    /// <summary>
    /// Once per process, before the first counter: a channel with the data-loss flag that is not closed yet, while
    /// a key may still sign statefully, is a restore whose mark was never written (the process stopped, or the
    /// write failed, before it was). The keys are marked now; until this check has passed nothing is handed out.
    /// </summary>
    private async Task EnsureEvidenceCheckedAsync(CancellationToken cancellationToken)
    {
        if (_evidenceChecked)
            return;

        await _evidenceCheck.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_evidenceChecked)
                return;

            var unmarked = await RunAsync(async repository =>
                               await repository.CountStatefulKeysAsync(cancellationToken) > 0
                            && await repository.HasUnresolvedDataLossAsync(cancellationToken)).ConfigureAwait(false);
            if (unmarked)
                await MarkAllStatelessOnlyAsync(UnresolvedDataLossReason, cancellationToken).ConfigureAwait(false);

            _evidenceChecked = true;
        }
        finally
        {
            _evidenceCheck.Release();
        }
    }

    private async Task<T> RunAsync<T>(Func<IShrincsCounterDbRepository, Task<T>> action)
    {
        using var scope = _scopeFactory.CreateScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        return await action(unitOfWork.ShrincsCounterDbRepository).ConfigureAwait(false);
    }
}