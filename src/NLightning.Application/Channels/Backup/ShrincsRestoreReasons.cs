using Microsoft.Extensions.Logging;

namespace NLightning.Application.Channels.Backup;

using Domain.Crypto.Interfaces;

/// <summary>
/// The events that show this database does not hold the node's whole signing history, each of which marks every
/// SHRINCS key of the database stateless-only (NL-1438, <see cref="IShrincsRestoreGuard"/>): a counter must never
/// come back from a backup. The reason is stored with the mark.
/// </summary>
public static class ShrincsRestoreReasons
{
    /// <summary><c>restorechanbackup</c> and LND gRPC <c>RestoreChannelBackups</c> restored a channel.</summary>
    public const string ChannelBackupRestore = "restore: a channel backup was restored (restorechanbackup)";

    /// <summary>The start found channels in <c>channel.backup</c> that the database lacks.</summary>
    public const string BackupFileAhead = "restore: channel.backup holds channels the database lacks";

    /// <summary>A peer handed back a peer storage backup of ours naming channels the database lacks.</summary>
    public const string PeerStorageAhead = "restore: a peer storage backup of ours names channels the database lacks";

    /// <summary>A peer's <c>channel_reestablish</c> proved that our channel state is older than the peer's.</summary>
    public const string DataLoss = "restore: channel_reestablish proved data loss (the database is older than a peer's state)";

    /// <summary>
    /// Marks every key, for a caller that cannot stop what it is doing: a failure is logged, and the store itself
    /// refuses every stateful signature until a later mark is committed. The guard is resolved inside the same
    /// guard against failures, so a container that cannot build it never breaks the caller either.
    /// </summary>
    public static async Task MarkAllAsync(Func<IShrincsRestoreGuard?> resolveGuard, string reason, ILogger logger,
                                          CancellationToken cancellationToken = default)
    {
        try
        {
            if (resolveGuard() is not { } guard)
                return;

            var marked = await guard.MarkAllStatelessOnlyAsync(reason, cancellationToken);
            if (marked > 0)
                logger.LogWarning("{Count} SHRINCS key(s) are stateless-only from now on ({Reason}): their one-time "
                                + "counters are not trusted", marked, reason);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Could not mark the SHRINCS keys stateless-only ({Reason}): stateful SHRINCS signing is "
                             + "refused until the mark is written", reason);
        }
    }
}