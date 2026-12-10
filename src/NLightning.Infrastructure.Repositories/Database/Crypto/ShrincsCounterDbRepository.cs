using Microsoft.EntityFrameworkCore;

namespace NLightning.Infrastructure.Repositories.Database.Crypto;

using Domain.Channels.Enums;
using Domain.Crypto.Interfaces;
using Domain.Crypto.Models;
using Domain.Exceptions;
using Domain.Node.Fencing;
using Helpers;
using Persistence.Contexts;
using Persistence.Entities.Crypto;
using Persistence.EntityConfiguration.Crypto;

/// <summary>
/// The one-time counters of SHRINCS keys (NL-1438, tables <c>ShrincsCounters</c> and <c>ShrincsCounterClaims</c>).
/// </summary>
/// <remarks>
/// <para>
/// <b>A claim</b> is one transaction: a write to the key's row that changes nothing takes the row's write lock (in
/// SQLite the database's), so claims of one key run one after the other across connections and processes; under
/// the lock the row is checked (registered, not stateless-only, consistent with its claims), the claim of the same
/// digest is returned when there is one, and otherwise the counter is moved by a conditional update
/// (<c>NextCounter = c + 1 WHERE NextCounter = c</c>) and its claim row inserted. The node write fence is asked on
/// that transaction before the commit (NL-1342, <see cref="FencedWrite"/>), also for a claim that only reads: a
/// fenced process gets no counter, new or old. The transaction is committed before the call returns, so a counter
/// is durable before the signature that uses it exists, and a crash after the commit loses the counter, never
/// reuses it.
/// </para>
/// <para>
/// Three things keep a counter from being handed out twice even if the code above were wrong: the conditional
/// update, the primary key (<c>PublicKey</c>, <c>Counter</c>) of the claims, and the consistency check (the highest
/// claimed counter is <c>NextCounter - 1</c>), which refuses a row whose counter was lowered or whose claims were
/// removed.
/// </para>
/// <para>
/// <b>Only on a context of its own.</b> Every write refuses (<see cref="ShrincsStateException"/>) when the context
/// already has an open transaction or staged changes: inside a caller's transaction the claim would not be
/// committed when the call returns (a rollback after the signature would hand the counter out again), and the
/// claim's save would flush the caller's changes. <see cref="ShrincsCounterDbStore"/> opens a scope per call.
/// </para>
/// <para>
/// <b>Durable when it returns.</b> On Postgres every write transaction runs <c>SET LOCAL synchronous_commit = on</c>,
/// whatever the session or the server default is, so the commit waits for the WAL flush (and for a synchronous
/// standby when one is configured). SQLite connections run <c>synchronous=FULL</c>. On SQL Server the database must
/// not use delayed durability (<c>DELAYED_DURABILITY = FORCED</c> would return before the log is flushed).
/// </para>
/// </remarks>
public class ShrincsCounterDbRepository : IShrincsCounterDbRepository
{
    private const string NotRegistered =
        "The SHRINCS key has no counter state in this database: it was never registered here, or the state was lost";

    private readonly NLightningDbContext _context;
    private readonly INodeWriteFence? _writeFence;

    public ShrincsCounterDbRepository(NLightningDbContext context, INodeWriteFence? writeFence = null)
    {
        _context = context ?? throw new ArgumentNullException(nameof(context));
        _writeFence = writeFence;
    }

    /// <inheritdoc />
    public Task RegisterAsync(ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken = default)
    {
        var key = CheckedKey(publicKey);
        RequireOwnContext();
        return FencedWrite.RunAsync(_context, _writeFence, async () =>
        {
            await RequireDurableCommitAsync(cancellationToken);
            if (await _context.ShrincsCounters.AsNoTracking().AnyAsync(e => e.PublicKey == key, cancellationToken))
                throw new ShrincsStateException("The SHRINCS key already has counter state: it is not a new key");

            await InsertAsync(new ShrincsCounterEntity { PublicKey = key, NextCounter = 0, StatelessOnly = false },
                              "The SHRINCS key already has counter state: it is not a new key", cancellationToken);
        }, transactional: true, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public Task<ulong?> ClaimAsync(ReadOnlyMemory<byte> publicKey, ulong capacity,
                                   ReadOnlyMemory<byte> messageDigest, CancellationToken cancellationToken = default)
    {
        var key = CheckedKey(publicKey);
        if (messageDigest.Length != ShrincsCounterEntityConfiguration.MessageDigestLength)
            throw new ArgumentException("A SHRINCS claim digest is 32 bytes", nameof(messageDigest));

        var digest = messageDigest.ToArray();
        RequireOwnContext();
        return FencedWrite.RunAsync(_context, _writeFence, async () =>
        {
            await RequireDurableCommitAsync(cancellationToken);

            // The write lock of the row first: from here to the commit no other claim of this key runs
            var locked = await _context.ShrincsCounters
                                       .Where(e => e.PublicKey == key)
                                       .ExecuteUpdateAsync(s => s.SetProperty(e => e.NextCounter, e => e.NextCounter),
                                                           cancellationToken);
            if (locked == 0)
                throw new ShrincsStateException(NotRegistered);

            var row = await ReadCheckedAsync(key, cancellationToken);
            if (row.StatelessOnly)
                throw new ShrincsStateException(
                    "The SHRINCS key is stateless-only (" + (row.StatelessOnlyReason ?? "no reason stored")
                  + "): its counters are not trusted, sign with the explicit stateless call");

            var claimed = await _context.ShrincsCounterClaims.AsNoTracking()
                                        .Where(c => c.PublicKey == key && c.MessageDigest == digest)
                                        .Select(c => (long?)c.Counter)
                                        .SingleOrDefaultAsync(cancellationToken);
            if (claimed is { } again)
                return (ulong?)again;

            var next = row.NextCounter;
            if ((ulong)next >= capacity || next == long.MaxValue)
                return null;

            var moved = await _context.ShrincsCounters
                                      .Where(e => e.PublicKey == key && e.NextCounter == next && !e.StatelessOnly)
                                      .ExecuteUpdateAsync(s => s.SetProperty(e => e.NextCounter, next + 1),
                                                          cancellationToken);
            if (moved != 1)
                throw new ShrincsStateException("The SHRINCS counter moved under its own lock: nothing was claimed");

            await InsertAsync(new ShrincsCounterClaimEntity { PublicKey = key, Counter = next, MessageDigest = digest },
                              $"SHRINCS counter {next} was already claimed: nothing was claimed", cancellationToken);
            return (ulong?)next;
        }, transactional: true, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public async Task<ShrincsCounterState?> GetStateAsync(ReadOnlyMemory<byte> publicKey,
                                                          CancellationToken cancellationToken = default)
    {
        var key = CheckedKey(publicKey);
        if (!await _context.ShrincsCounters.AsNoTracking().AnyAsync(e => e.PublicKey == key, cancellationToken))
            return null;

        var row = await ReadCheckedAsync(key, cancellationToken);
        return new ShrincsCounterState((ulong)row.NextCounter, row.StatelessOnly, row.StatelessOnlyReason);
    }

    /// <inheritdoc />
    public Task MarkStatelessOnlyAsync(ReadOnlyMemory<byte> publicKey, string reason,
                                       CancellationToken cancellationToken = default)
    {
        var key = CheckedKey(publicKey);
        var stored = Reason(reason);
        RequireOwnContext();
        return FencedWrite.RunAsync(_context, _writeFence, async () =>
        {
            await RequireDurableCommitAsync(cancellationToken);
            if (await MarkAsync(key, stored, cancellationToken))
                return;

            try
            {
                await InsertAsync(new ShrincsCounterEntity
                {
                    PublicKey = key,
                    NextCounter = 0,
                    StatelessOnly = true,
                    StatelessOnlyReason = stored
                }, "The SHRINCS key was stored by another writer", cancellationToken);
            }
            catch (ShrincsStateException)
            {
                // Another writer stored the row first (as a new key or as an import): mark that one
                if (!await MarkAsync(key, stored, cancellationToken))
                    throw;
            }
        }, transactional: true, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public Task<int> MarkAllStatelessOnlyAsync(string reason, CancellationToken cancellationToken = default)
    {
        var stored = Reason(reason);
        RequireOwnContext();
        return FencedWrite.RunAsync(_context, _writeFence, async () =>
        {
            await RequireDurableCommitAsync(cancellationToken);
            return await _context.ShrincsCounters
                                 .Where(e => !e.StatelessOnly)
                                 .ExecuteUpdateAsync(s => s.SetProperty(e => e.StatelessOnly, true)
                                                           .SetProperty(e => e.StatelessOnlyReason, stored),
                                                     cancellationToken);
        }, transactional: true, cancellationToken: cancellationToken);
    }

    /// <inheritdoc />
    public Task<int> CountStatefulKeysAsync(CancellationToken cancellationToken = default) =>
        _context.ShrincsCounters.AsNoTracking().CountAsync(e => !e.StatelessOnly, cancellationToken);

    /// <inheritdoc />
    public Task<bool> HasUnresolvedDataLossAsync(CancellationToken cancellationToken = default)
    {
        const byte closed = (byte)ChannelState.Closed;
        return _context.Channels.AsNoTracking()
                       .AnyAsync(c => c.DataLossDetected && c.State < closed, cancellationToken);
    }

    /// <summary>
    /// Refuses a write on a context that is in a caller's transaction or holds staged changes: the write would not
    /// be committed when the call returns, and its save would flush what the caller staged.
    /// </summary>
    private void RequireOwnContext()
    {
        if (_context.Database.CurrentTransaction is not null)
            throw new ShrincsStateException(
                "The SHRINCS counter state is never written inside another transaction: a claim must be committed "
              + "before its signature exists");
        if (_context.ChangeTracker.HasChanges())
            throw new ShrincsStateException(
                "The SHRINCS counter state is never written through a unit of work with staged changes");
    }

    /// <summary>
    /// Makes the commit of the current transaction wait for durable storage on Postgres, whatever
    /// <c>synchronous_commit</c> the session or the server default to.
    /// </summary>
    private async Task RequireDurableCommitAsync(CancellationToken cancellationToken)
    {
        if (_context.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true)
            await _context.Database.ExecuteSqlRawAsync("SET LOCAL synchronous_commit = on", cancellationToken);
    }

    /// <summary>Marks an existing row; true when the key has a row (marked now or before).</summary>
    private async Task<bool> MarkAsync(byte[] key, string reason, CancellationToken cancellationToken)
    {
        await _context.ShrincsCounters
                      .Where(e => e.PublicKey == key && !e.StatelessOnly)
                      .ExecuteUpdateAsync(s => s.SetProperty(e => e.StatelessOnly, true)
                                                .SetProperty(e => e.StatelessOnlyReason, reason), cancellationToken);
        return await _context.ShrincsCounters.AsNoTracking()
                             .AnyAsync(e => e.PublicKey == key && e.StatelessOnly, cancellationToken);
    }

    /// <summary>The row of a key, refused when it is missing or does not agree with its claims.</summary>
    private async Task<ShrincsCounterEntity> ReadCheckedAsync(byte[] key, CancellationToken cancellationToken)
    {
        var row = await _context.ShrincsCounters.AsNoTracking()
                                .SingleOrDefaultAsync(e => e.PublicKey == key, cancellationToken)
               ?? throw new ShrincsStateException(NotRegistered);
        var highest = await _context.ShrincsCounterClaims.AsNoTracking()
                                    .Where(c => c.PublicKey == key)
                                    .MaxAsync(c => (long?)c.Counter, cancellationToken);
        if (row.NextCounter < 0 || (highest ?? -1) != row.NextCounter - 1)
            throw new ShrincsStateException(
                $"The SHRINCS counter state is damaged (next counter {row.NextCounter}, highest claimed "
              + $"{highest?.ToString() ?? "none"}): refusing to hand out a counter");

        return row;
    }

    /// <summary>
    /// Inserts one row and saves it; a constraint violation (another writer stored it first) is a refusal. Inside
    /// the transaction the save runs under a savepoint EF creates, so the transaction stays usable.
    /// </summary>
    private async Task InsertAsync<TEntity>(TEntity entity, string refusal, CancellationToken cancellationToken)
        where TEntity : class
    {
        _context.Add(entity);
        try
        {
            await _context.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException e)
        {
            throw new ShrincsStateException(refusal, e);
        }
        finally
        {
            _context.Entry(entity).State = EntityState.Detached;
        }
    }

    private static byte[] CheckedKey(ReadOnlyMemory<byte> publicKey)
    {
        if (publicKey.Length != ShrincsCounterEntityConfiguration.PublicKeyLength)
            throw new ArgumentException("A SHRINCS public key is 48 bytes", nameof(publicKey));

        return publicKey.ToArray();
    }

    private static string Reason(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return reason.Length <= ShrincsCounterEntityConfiguration.ReasonMaxLength
                   ? reason
                   : reason[..ShrincsCounterEntityConfiguration.ReasonMaxLength];
    }
}