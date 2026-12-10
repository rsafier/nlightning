using System.Security.Cryptography;
using NBitcoin;

namespace NLightning.Infrastructure.Bitcoin.P2mr.Wallet;

using Crypto.P521;
using Crypto.Shrincs;
using Domain.Crypto.Interfaces;
using Domain.Exceptions;
using Domain.Onchain.P2mr;

/// <summary>Which outputs a sweep moves to a fresh address.</summary>
public enum P2mrSweepKind
{
    /// <summary>Outputs of addresses whose ECC leaf keys a spend revealed.</summary>
    Exposed,

    /// <summary>Outputs of addresses that can only be signed statelessly (restored): rotates them to fresh keys.</summary>
    StatelessOnly,

    /// <summary>Everything.</summary>
    All
}

/// <summary>What <see cref="P2mrWallet.SendAsync"/> is asked to do.</summary>
public sealed record P2mrSendRequest
{
    /// <summary>The destination script.</summary>
    public required byte[] ScriptPubKey { get; init; }

    /// <summary>The amount; ignored with <see cref="SendAll"/>.</summary>
    public long AmountSat { get; init; }

    /// <summary>Send every selected output, minus the fee, with no change.</summary>
    public bool SendAll { get; init; }

    public decimal FeeRateSatPerVb { get; init; } = 1m;

    /// <summary>The leaf to spend through. Stateless-only addresses use the stateless form of it.</summary>
    public P2mrSpendPath Path { get; init; } = P2mrSpendPath.Shrincs;

    public bool SpendUnconfirmed { get; init; }

    /// <summary>Spend exactly these outputs (<c>txid:vout</c>) instead of selecting whole addresses.</summary>
    public IReadOnlyList<string>? OnlyCoins { get; init; }

    /// <summary>Whether the Tripwire is tripped (ECC leaves are then unspendable).</summary>
    public bool TripwireTripped { get; init; }

    /// <summary>Build and sign nothing: report the estimate.</summary>
    public bool DryRun { get; init; }
}

/// <summary>The outcome of a send.</summary>
public sealed record P2mrSendResult(P2mrSpendResult Spend, string? ChangeAddress, IReadOnlyList<P2mrSpendPath> Paths,
                                    IReadOnlyList<P2mrWalletCoin> ExposedSiblings, bool Broadcast,
                                    string? BroadcastError);

/// <summary>
/// The experimental hierarchical P2MR wallet (plan section 12): one master seed, a new address for every receive and
/// every change output, and SHRINCS counters that are never guessed.
/// <list type="bullet">
/// <item>Keys come from <see cref="P2mrKeyDerivation"/>. An address is a tree of a SHRINCS-only leaf, a hybrid leaf
/// and, unless left out, an ECC leaf, each with keys of its own.</item>
/// <item>The index of an address is saved before the address is returned, so none is handed out twice.</item>
/// <item>A key signs statefully only if this wallet directory derived it first and recorded it in its counter
/// journal. Every address a restore finds, and every index below the restore's horizon, signs statelessly for
/// good; funds are rotated to fresh keys with <see cref="SweepAsync"/>.</item>
/// <item>A spend through an ECC leaf marks its address exposed before anything is signed; the remaining outputs of
/// that address are reported and swept with <see cref="SweepAsync"/>.</item>
/// <item>One process at a time: the directory is locked for the life of the instance.</item>
/// </list>
/// </summary>
public sealed class P2mrWallet : IDisposable
{
    public const int DefaultGapLimit = 20;
    public const string SeedFileName = "seed";
    public const string StateFileName = "wallet.json";
    public const string CounterFileName = "shrincs-counters.state";
    public const string LockFileName = "wallet.lock";

    /// <summary>The marker of a retired directory: one whose seed was restored somewhere else.</summary>
    public const string RetiredFileName = "RETIRED";

    private readonly string _directory;
    private readonly byte[] _seed;
    private readonly FileStream _lock;
    private readonly IShrincsService _shrincs;
    private readonly IP2mrSigner _signer;
    private readonly P2mrWalletSpendBuilder _builder;
    private readonly Dictionary<(uint Chain, uint Index), P2mrAddressKeys> _keys = [];
    private readonly SemaphoreSlim _gate = new(1, 1);

    private P2mrWallet(string directory, byte[] seed, FileStream directoryLock, P2mrWalletState state)
    {
        _directory = directory;
        _seed = seed;
        _lock = directoryLock;
        State = state;
        _shrincs = new ShrincsService(new FileShrincsCounterStore(Path.Combine(directory, CounterFileName)));
        _signer = new P2mrSigner(_shrincs, new P521SchnorrService());
        _builder = new P2mrWalletSpendBuilder(_signer, _shrincs);
    }

    /// <summary>The state as last saved. Treat as read-only.</summary>
    public P2mrWalletState State { get; }

    /// <summary>
    /// Makes a new wallet in an empty (or missing) directory: a fresh random seed, an empty counter journal and the
    /// state file.
    /// </summary>
    public static P2mrWallet Create(string directory, string hrp, uint coinType, uint account = 0)
    {
        var (full, directoryLock) = PrepareNewDirectory(directory);
        try
        {
            var seed = RandomNumberGenerator.GetBytes(P2mrKeyDerivation.MinSeedLen);
            WriteSeed(full, seed);
            FileShrincsCounterStore.Create(Path.Combine(full, CounterFileName));
            var state = new P2mrWalletState { Hrp = hrp, CoinType = coinType, Account = account };
            P2mrWalletStateFile.Save(Path.Combine(full, StateFileName), state);
            return new P2mrWallet(full, seed, directoryLock, state);
        }
        catch
        {
            directoryLock.Dispose();
            throw;
        }
    }

    /// <summary>Opens an existing wallet directory, locking it against other processes.</summary>
    public static P2mrWallet Open(string directory)
    {
        var full = Path.GetFullPath(directory);
        var seedPath = Path.Combine(full, SeedFileName);
        var statePath = Path.Combine(full, StateFileName);
        if (!File.Exists(seedPath))
            throw new InvalidOperationException($"No wallet in {full}");
        if (!File.Exists(statePath))
            throw new InvalidOperationException(
                $"{full} has a seed but no {StateFileName}: restore the seed into a new directory instead");

        if (File.Exists(Path.Combine(full, RetiredFileName)))
            throw new InvalidOperationException(
                $"The wallet in {full} is retired (its seed was restored elsewhere): it must never sign again");

        var directoryLock = Lock(full);
        try
        {
            return new P2mrWallet(full, ReadSeed(seedPath), directoryLock, P2mrWalletStateFile.Load(statePath));
        }
        catch
        {
            directoryLock.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Restores a wallet from its seed into an empty directory. Both chains are scanned until
    /// <paramref name="gapLimit"/> indexes in a row have no history; every address found is stateless-only, and so
    /// is every index below the horizon (the end of the scanned range), whether it has history or not: the old
    /// wallet may have handed it out. New addresses start at the horizon with fresh counters. The old instance of
    /// the wallet must never sign again.
    /// </summary>
    public static async Task<P2mrWallet> RestoreAsync(string directory, ReadOnlyMemory<byte> seed, string hrp,
                                                      uint coinType, IP2mrChainSource chain,
                                                      int gapLimit = DefaultGapLimit, uint account = 0,
                                                      CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chain);
        ArgumentOutOfRangeException.ThrowIfLessThan(gapLimit, 1);
        if (seed.Length is < P2mrKeyDerivation.MinSeedLen or > P2mrKeyDerivation.MaxSeedLen)
            throw new ArgumentException("The seed has 32 to 64 bytes", nameof(seed));

        var (full, directoryLock) = PrepareNewDirectory(directory);
        try
        {
            var state = new P2mrWalletState
            {
                Hrp = hrp,
                CoinType = coinType,
                Account = account,
                GapLimit = gapLimit,
                Restored = true
            };

            // The scan needs keys but must not leave a usable wallet behind when it fails half way: the seed and
            // the journal are written only after it.
            var scanner = new P2mrWallet(full, seed.ToArray(), directoryLock, state);
            for (uint chainIndex = 0; chainIndex < 2; chainIndex++)
            {
                uint index = 0;
                var misses = 0;
                while (misses < gapLimit)
                {
                    var found = false;
                    foreach (var eccLeaf in new[] { true, false })
                    {
                        var tree = scanner.BuildTree(scanner.GetKeys(chainIndex, index), eccLeaf);
                        var address = tree.GetAddress(hrp);
                        var history = await chain.GetHistoryAsync(address, tree.ScriptPubKey, cancellationToken)
                                                 .ConfigureAwait(false);
                        if (!history.HasHistory)
                            continue;

                        found = true;
                        state.Addresses.Add(new P2mrWalletAddress
                        {
                            Chain = chainIndex,
                            Index = index,
                            EccLeaf = eccLeaf,
                            Address = address,
                            StatelessOnly = true,
                            Exposure = history.Exposure
                        });
                    }

                    misses = found ? 0 : misses + 1;
                    index++;
                }

                state.StatefulFrom[chainIndex] = index;
                state.Next[chainIndex] = index;
            }

            WriteSeed(full, seed.Span);
            FileShrincsCounterStore.Create(Path.Combine(full, CounterFileName));
            scanner.Save();
            await scanner.SyncAsync(chain, cancellationToken).ConfigureAwait(false);
            return scanner;
        }
        catch
        {
            directoryLock.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Retires a wallet directory for good: after its seed was restored elsewhere, two directories that both
    /// believe a key is fresh would use its one-time keys twice. A retired directory is never opened again.
    /// </summary>
    public static void Retire(string directory, string reason)
    {
        var full = Path.GetFullPath(directory);
        if (!File.Exists(Path.Combine(full, SeedFileName)))
            throw new InvalidOperationException($"No wallet in {full}");

        using var directoryLock = Lock(full);
        File.WriteAllText(Path.Combine(full, RetiredFileName), reason + "\n");
    }

    /// <summary>
    /// A new address of a chain (<see cref="P2mrKeyDerivation.ReceiveChain"/> or
    /// <see cref="P2mrKeyDerivation.ChangeChain"/>), never returned before and never again.
    /// </summary>
    public async Task<P2mrWalletAddress> GetNewAddressAsync(uint chain, bool eccLeaf = true,
                                                           CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await NewAddressAsync(chain, eccLeaf, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Refreshes the output cache from the chain source, sends pending spends again and forgets those the source
    /// has seen.
    /// </summary>
    public async Task SyncAsync(IP2mrChainSource chain, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chain);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var coins = new List<P2mrWalletCoin>();
            var unspent = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in State.Addresses)
            {
                var script = ScriptOf(entry);
                foreach (var coin in await chain.GetUnspentAsync(entry.Address, script, cancellationToken)
                                                .ConfigureAwait(false))
                {
                    if (!unspent.Add(OutPointOf(coin.TxId, coin.Vout)))
                        continue;

                    coins.Add(new P2mrWalletCoin
                    {
                        TxId = coin.TxId,
                        Vout = coin.Vout,
                        AmountSat = coin.AmountSat,
                        Confirmed = coin.Confirmed,
                        Address = entry.Address
                    });
                }
            }

            // A pending spend the source still does not know holds its inputs back and is sent again, as built.
            foreach (var pending in State.Pending.ToList())
            {
                if (!pending.Spends.Any(unspent.Contains))
                {
                    State.Pending.Remove(pending);
                    continue;
                }

                try
                {
                    await chain.BroadcastAsync(Convert.FromHexString(pending.Hex), cancellationToken)
                               .ConfigureAwait(false);
                }
                catch (Exception e) when (e is HttpRequestException or InvalidOperationException)
                {
                    // Sent again by the next sync.
                }
            }

            var held = State.Pending.SelectMany(p => p.Spends).ToHashSet(StringComparer.Ordinal);
            State.Coins = coins.Where(c => !held.Contains(OutPointOf(c.TxId, c.Vout))).ToList();
            Save();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The outputs of addresses whose ECC leaf keys are public: spendable by those keys alone.</summary>
    public IReadOnlyList<P2mrWalletCoin> GetExposedCoins() =>
        State.Coins.Where(c => EntryOf(c.Address).Exposure == P2mrExposure.EccLeafRevealed).ToList();

    /// <summary>
    /// Pays a script. Whole addresses are spent together (exposed ones first, then the largest), the change goes to
    /// a new change address, and the exposure a leaf choice causes is recorded before anything is signed.
    /// </summary>
    public async Task<P2mrSendResult> SendAsync(P2mrSendRequest request, IP2mrChainSource chain,
                                                CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(chain);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var candidates = State.Coins.Where(c => request.SpendUnconfirmed || c.Confirmed).ToList();
            if (request.OnlyCoins is { } only)
            {
                var wanted = only.ToHashSet(StringComparer.Ordinal);
                candidates = candidates.Where(c => wanted.Contains(OutPointOf(c.TxId, c.Vout))).ToList();
                if (candidates.Count != wanted.Count)
                    throw new InvalidOperationException("A chosen output is unknown, spent or unconfirmed");
            }

            return await SpendAsync(candidates, request, selectAll: request.OnlyCoins is not null || request.SendAll,
                                    chain, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Moves the outputs of a kind to one new change address through the SHRINCS-only leaf, which reveals no
    /// elliptic-curve key. Returns null when there is nothing to move.
    /// </summary>
    public async Task<P2mrSendResult?> SweepAsync(P2mrSweepKind kind, decimal feeRateSatPerVb, IP2mrChainSource chain,
                                                  bool spendUnconfirmed = false, bool eccLeaf = true,
                                                  bool dryRun = false,
                                                  CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(chain);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var coins = State.Coins.Where(c => spendUnconfirmed || c.Confirmed).Where(c =>
            {
                var entry = EntryOf(c.Address);
                return kind switch
                {
                    P2mrSweepKind.Exposed => entry.Exposure == P2mrExposure.EccLeafRevealed,
                    P2mrSweepKind.StatelessOnly => entry.StatelessOnly,
                    _ => true
                };
            }).ToList();
            if (coins.Count == 0)
                return null;

            // A dry run takes no address: the estimate only needs a script of the right size.
            var destination = dryRun
                                  ? null
                                  : await NewAddressAsync(P2mrKeyDerivation.ChangeChain, eccLeaf, cancellationToken)
                                       .ConfigureAwait(false);
            var request = new P2mrSendRequest
            {
                ScriptPubKey = destination is null ? P2mrScripts.ScriptPubKey(new byte[32]) : ScriptOf(destination),
                SendAll = true,
                FeeRateSatPerVb = feeRateSatPerVb,
                SpendUnconfirmed = spendUnconfirmed,
                DryRun = dryRun
            };
            var result = await SpendAsync(coins, request, selectAll: true, chain, cancellationToken)
                            .ConfigureAwait(false);
            return result with { ChangeAddress = destination?.Address };
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Dispose()
    {
        CryptographicOperations.ZeroMemory(_seed);
        _gate.Dispose();
        _lock.Dispose();
    }

    private async Task<P2mrSendResult> SpendAsync(List<P2mrWalletCoin> candidates, P2mrSendRequest request,
                                                  bool selectAll, IP2mrChainSource chain,
                                                  CancellationToken cancellationToken)
    {
        if (candidates.Count == 0)
            throw new InvalidOperationException("No spendable output");

        // Whole addresses, exposed ones first, then the largest.
        var groups = candidates.GroupBy(c => c.Address, StringComparer.Ordinal)
                               .OrderByDescending(g => EntryOf(g.Key).Exposure == P2mrExposure.EccLeafRevealed)
                               .ThenByDescending(g => g.Sum(c => c.AmountSat))
                               .Select(g => g.ToList()).ToList();
        var payments = new List<P2mrPayment> { new(request.ScriptPubKey, request.SendAll ? 0 : request.AmountSat) };

        // A placeholder change script of the real size: the change address is taken only when there is change.
        var placeholderChange = P2mrScripts.ScriptPubKey(new byte[32]);
        List<P2mrWalletInput>? inputs = null;
        P2mrSpendResult? estimate = null;
        var selected = new List<P2mrWalletCoin>();
        for (var take = selectAll ? groups.Count : 1; take <= groups.Count; take++)
        {
            selected = groups.Take(take).SelectMany(g => g).ToList();
            inputs = await PlanInputsAsync(selected, request.Path, cancellationToken).ConfigureAwait(false);
            try
            {
                estimate = await _builder.EstimateAsync(inputs, payments, placeholderChange, request.FeeRateSatPerVb,
                                                        request.SendAll, cancellationToken).ConfigureAwait(false);
                break;
            }
            catch (InvalidOperationException) when (take < groups.Count)
            {
                // Not enough yet: add the next address.
            }
        }

        var paths = inputs!.Select(i => i.Path).ToList();
        if (request.DryRun)
            return new P2mrSendResult(estimate!, null, paths, [], false, null);

        P2mrWalletAddress? change = null;
        var changeScript = placeholderChange;
        if (estimate!.ChangeSat > 0)
        {
            change = await NewAddressAsync(P2mrKeyDerivation.ChangeChain, eccLeaf: true, cancellationToken)
                        .ConfigureAwait(false);
            changeScript = ScriptOf(change);
        }

        // The exposure first: once signed, the transaction may reach the network by any path.
        for (var i = 0; i < inputs!.Count; i++)
        {
            var entry = EntryOf(selected[i].Address);
            var exposure = inputs[i].Path switch
            {
                P2mrSpendPath.Ecc => P2mrExposure.EccLeafRevealed,
                P2mrSpendPath.Hybrid or P2mrSpendPath.HybridStateless => P2mrExposure.HybridKeysRevealed,
                _ => P2mrExposure.None
            };
            if (exposure > entry.Exposure)
                entry.Exposure = exposure;
        }

        Save();

        var spend = await _builder.BuildAsync(inputs, payments, changeScript, request.FeeRateSatPerVb, request.SendAll,
                                              request.TripwireTripped, cancellationToken).ConfigureAwait(false);
        var spends = selected.Select(c => OutPointOf(c.TxId, c.Vout)).ToList();
        State.Pending.Add(new P2mrWalletPendingSpend
        {
            TxId = spend.TxId,
            Hex = Convert.ToHexStringLower(spend.Transaction),
            Spends = spends
        });
        State.Coins.RemoveAll(c => spends.Contains(OutPointOf(c.TxId, c.Vout)));
        AddOwnOutputs(spend);
        Save();

        string? error = null;
        try
        {
            await chain.BroadcastAsync(spend.Transaction, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is HttpRequestException or InvalidOperationException)
        {
            // The signed bytes are kept: the next sync sends them again.
            error = e.Message;
        }

        return new P2mrSendResult(spend, change?.Address, paths, GetExposedCoins(), error is null, error);
    }

    private async Task<List<P2mrWalletInput>> PlanInputsAsync(List<P2mrWalletCoin> coins, P2mrSpendPath preferred,
                                                              CancellationToken cancellationToken)
    {
        var remaining = new Dictionary<string, ulong>(StringComparer.Ordinal);
        var inputs = new List<P2mrWalletInput>(coins.Count);
        foreach (var coin in coins)
        {
            var entry = EntryOf(coin.Address);
            var keys = GetKeys(entry.Chain, entry.Index);
            var path = preferred;
            if (path == P2mrSpendPath.Ecc && !entry.EccLeaf)
                throw new InvalidOperationException($"{entry.Address} has no ECC leaf");

            if (path is P2mrSpendPath.Shrincs or P2mrSpendPath.Hybrid)
            {
                var stateless = path == P2mrSpendPath.Shrincs
                                    ? P2mrSpendPath.ShrincsStateless
                                    : P2mrSpendPath.HybridStateless;
                if (entry.StatelessOnly)
                {
                    path = stateless;
                }
                else
                {
                    // A key that is out of one-time signatures signs the rest statelessly. A key the journal does
                    // not know, or a missing journal, is an error here, never a silent fallback to counter 0.
                    var secret = (path == P2mrSpendPath.Shrincs ? keys.Shrincs : keys.Hybrid).GetShrincsSecretKey();
                    var id = Convert.ToHexString(_shrincs.GetPublicKey(secret));
                    if (!remaining.TryGetValue(id, out var left))
                    {
                        var next = await _shrincs.PeekNextCounterAsync(secret, cancellationToken)
                                                 .ConfigureAwait(false);
                        var capacity = _shrincs.GetStructure(secret).Capacity ?? ulong.MaxValue;
                        left = capacity - Math.Min(next, capacity);
                    }

                    if (left == 0)
                        path = stateless;
                    else
                        remaining[id] = left - 1;
                }
            }

            inputs.Add(new P2mrWalletInput(new P2mrCoin(coin.TxId, coin.Vout, coin.AmountSat),
                                           BuildTree(keys, entry.EccLeaf), keys, path));
        }

        return inputs;
    }

    private void AddOwnOutputs(P2mrSpendResult spend)
    {
        var transaction = Transaction.Load(spend.Transaction, Network.RegTest);
        for (var i = 0; i < transaction.Outputs.Count; i++)
        {
            var script = Convert.ToHexStringLower(transaction.Outputs[i].ScriptPubKey.ToBytes());
            var entry = State.Addresses.FirstOrDefault(a => Convert.ToHexStringLower(ScriptOf(a)) == script);
            if (entry is null)
                continue;

            State.Coins.Add(new P2mrWalletCoin
            {
                TxId = spend.TxId,
                Vout = (uint)i,
                AmountSat = transaction.Outputs[i].Value.Satoshi,
                Confirmed = false,
                Address = entry.Address
            });
        }
    }

    private async Task<P2mrWalletAddress> NewAddressAsync(uint chain, bool eccLeaf,
                                                         CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(chain, P2mrKeyDerivation.ChangeChain);
        var index = State.Next[chain];
        var keys = GetKeys(chain, index);
        var entry = new P2mrWalletAddress
        {
            Chain = chain,
            Index = index,
            EccLeaf = eccLeaf,
            Address = BuildTree(keys, eccLeaf).GetAddress(State.Hrp),
            StatelessOnly = true
        };

        // The index first, as a stateless-only address: a crash now loses an index, never hands one out twice.
        State.Next[chain] = checked(index + 1);
        State.Addresses.Add(entry);
        Save();

        // Then its counters. Only a key this directory derives for the first time, at or past the horizon, may sign
        // statefully; a key the journal already knows is not new, and the address stays stateless-only.
        if (index >= State.StatefulFrom[chain])
        {
            try
            {
                await _shrincs.RegisterKeyAsync(keys.Shrincs.GetShrincsSecretKey(), cancellationToken)
                              .ConfigureAwait(false);
                await _shrincs.RegisterKeyAsync(keys.Hybrid.GetShrincsSecretKey(), cancellationToken)
                              .ConfigureAwait(false);
                entry.StatelessOnly = false;
                Save();
            }
            catch (ShrincsStateException)
            {
                // No journal, or a key it has seen: the address works, statelessly.
            }
        }

        return entry;
    }

    private P2mrAddressKeys GetKeys(uint chain, uint index)
    {
        if (_keys.TryGetValue((chain, index), out var keys))
            return keys;

        keys = P2mrKeyDerivation.Derive(_seed, State.CoinType, State.Account, chain, index, _shrincs);
        _keys[(chain, index)] = keys;
        return keys;
    }

    private P2mrScriptTree BuildTree(P2mrAddressKeys keys, bool eccLeaf)
    {
        var leaves = new List<P2mrTreeNode>
        {
            P2mrTreeNode.PqcLeaf(_signer.GetPublicKey(keys.Shrincs)),
            P2mrTreeNode.PqcLeaf(_signer.GetPublicKey(keys.Hybrid))
        };
        if (eccLeaf)
            leaves.Add(P2mrTreeNode.EccLeaf(_signer.GetPublicKey(keys.Ecc)));

        return P2mrScriptTree.FromLeaves(leaves);
    }

    private P2mrWalletAddress EntryOf(string address) =>
        State.Addresses.FirstOrDefault(a => a.Address == address)
     ?? throw new InvalidOperationException($"The wallet does not know {address}");

    private static byte[] ScriptOf(P2mrWalletAddress entry) =>
        P2mrAddress.TryDecode(entry.Address, out _, out var root)
            ? P2mrScripts.ScriptPubKey(root)
            : throw new InvalidOperationException($"The state file holds the invalid address {entry.Address}");

    private static string OutPointOf(string txId, uint vout) => $"{txId}:{vout}";

    private void Save() => P2mrWalletStateFile.Save(Path.Combine(_directory, StateFileName), State);

    private static (string Directory, FileStream Lock) PrepareNewDirectory(string directory)
    {
        var full = Path.GetFullPath(directory);
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(full);
        else
            Directory.CreateDirectory(full, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var directoryLock = Lock(full);
        foreach (var name in (ReadOnlySpan<string>)[SeedFileName, StateFileName, CounterFileName])
        {
            if (!File.Exists(Path.Combine(full, name)))
                continue;

            directoryLock.Dispose();
            throw new InvalidOperationException($"{full} already holds a wallet ({name}): nothing is replaced");
        }

        return (full, directoryLock);
    }

    private static FileStream Lock(string directory)
    {
        try
        {
            return new FileStream(Path.Combine(directory, LockFileName), FileMode.OpenOrCreate, FileAccess.ReadWrite,
                                  FileShare.None);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException(
                $"The wallet in {directory} is in use by another process (or its lock cannot be taken)", e);
        }
    }

    private static void WriteSeed(string directory, ReadOnlySpan<byte> seed)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using var stream = new FileStream(Path.Combine(directory, SeedFileName), options);
        stream.Write(System.Text.Encoding.ASCII.GetBytes(Convert.ToHexStringLower(seed) + "\n"));
        stream.Flush(flushToDisk: true);
    }

    private static byte[] ReadSeed(string path)
    {
        if (!OperatingSystem.IsWindows()
         && (File.GetUnixFileMode(path) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
            throw new InvalidOperationException(
                $"{path} holds the wallet seed and is readable by others or executable: make it owner-only (chmod 600)");

        var seed = Convert.FromHexString(File.ReadAllText(path).Trim());
        return seed.Length is >= P2mrKeyDerivation.MinSeedLen and <= P2mrKeyDerivation.MaxSeedLen
                   ? seed
                   : throw new InvalidOperationException($"{path} does not hold a seed of 32 to 64 bytes");
    }
}