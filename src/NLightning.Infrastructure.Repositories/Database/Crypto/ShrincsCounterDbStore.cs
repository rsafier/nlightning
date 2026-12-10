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
/// A scope whose unit of work stores no SHRINCS counters (a test double: the interface default throws) refuses
/// too, as does any database or fence failure: the SHRINCS service turns every exception of its store into a
/// refusal to sign.
/// </para>
/// </remarks>
public sealed class ShrincsCounterDbStore : IShrincsCounterStore, IShrincsRestoreGuard
{
    private const string Disabled =
        "The database SHRINCS counter store is off: stateful SHRINCS signing is refused (experimental; it needs "
      + "Shrincs:CounterStore=Database and Features:AllowExperimentalFeatures=true)";

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly bool _enabled;
    private volatile string? _unmarkedRestore;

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
        });

    /// <inheritdoc />
    public Task<ulong?> ClaimAsync(ReadOnlyMemory<byte> publicKey, ulong capacity,
                                   ReadOnlyMemory<byte> messageDigest, CancellationToken cancellationToken = default) =>
        RunGatedAsync(repository => repository.ClaimAsync(publicKey, capacity, messageDigest, cancellationToken));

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
        });

    /// <inheritdoc />
    /// <remarks>
    /// Fails closed: from the call until its write is committed, and for the rest of the process when the write
    /// fails (a fenced process, a database error), this store hands out no counter at all. What found the restore
    /// finds it again after a restart and marks then.
    /// </remarks>
    public async Task<int> MarkAllStatelessOnlyAsync(string reason, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        _unmarkedRestore = reason;
        var marked = await RunAsync(repository => repository.MarkAllStatelessOnlyAsync(reason, cancellationToken))
                          .ConfigureAwait(false);
        _unmarkedRestore = null;
        return marked;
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

    private Task<T> RunGatedAsync<T>(Func<IShrincsCounterDbRepository, Task<T>> action)
    {
        if (!_enabled)
            return Task.FromException<T>(new ShrincsStateException(Disabled));
        if (_unmarkedRestore is { } reason)
            return Task.FromException<T>(new ShrincsStateException(
                $"A restore was detected ({reason}) and the SHRINCS keys could not be marked stateless-only yet: "
              + "stateful SHRINCS signing is refused"));

        return RunAsync(action);
    }

    private async Task<T> RunAsync<T>(Func<IShrincsCounterDbRepository, Task<T>> action)
    {
        using var scope = _scopeFactory.CreateScope();
        var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
        return await action(unitOfWork.ShrincsCounterDbRepository).ConfigureAwait(false);
    }
}