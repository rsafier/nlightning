using System.Globalization;

namespace NLightning.Infrastructure.Bitcoin.Crypto.Shrincs;

using Domain.Crypto.Interfaces;
using Domain.Exceptions;

/// <summary>
/// An <see cref="IShrincsCounterStore"/> in one file, for a single-user tool: a text file of
/// <c>public key hex, next counter</c> lines. A claim holds an exclusive lock file, writes the raised counter to a
/// temporary file, flushes it to disk and renames it over the state file before it returns, so a crash at any point
/// leaves either the old state (the counter was never handed out) or the new one (the counter is spent).
/// </summary>
/// <remarks>
/// The file is the only record of which one-time keys are spent. <b>Never restore it from a backup or copy it to
/// another machine</b>: an older copy hands out counters that were already signed with. A lost or doubtful file
/// means the keys it names must only sign statelessly from then on (delete the key file's stateful use, or pass
/// the stateless policy). The node itself will keep this state in its database under the write fence
/// (<c>docs/agents/P2MR_PQC_PLAN.md</c>).
/// </remarks>
public sealed class FileShrincsCounterStore : IShrincsCounterStore
{
    private static readonly TimeSpan s_lockRetry = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan s_lockTimeout = TimeSpan.FromSeconds(30);

    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="path">The state file. Its directory must exist.</param>
    public FileShrincsCounterStore(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
    }

    /// <inheritdoc/>
    public async Task<ulong?> ClaimNextAsync(ReadOnlyMemory<byte> publicKey, ulong capacity,
                                             CancellationToken cancellationToken = default)
    {
        var key = Convert.ToHexStringLower(publicKey.Span);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var fileLock = await AcquireLockAsync(cancellationToken).ConfigureAwait(false);
            var state = Read();
            var next = state.GetValueOrDefault(key);
            if (next >= capacity)
                return null;

            state[key] = next + 1;
            Write(state);
            return next;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            throw new ShrincsStateException($"The SHRINCS counter file {_path} could not be updated", e);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc/>
    public async Task<ulong> PeekNextAsync(ReadOnlyMemory<byte> publicKey,
                                           CancellationToken cancellationToken = default)
    {
        var key = Convert.ToHexStringLower(publicKey.Span);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return Read().GetValueOrDefault(key);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or FormatException)
        {
            throw new ShrincsStateException($"The SHRINCS counter file {_path} could not be read", e);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<FileStream> AcquireLockAsync(CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + s_lockTimeout;
        while (true)
        {
            try
            {
                // The lock file is never deleted: deleting it on close would let a waiter lock the unlinked file
                // while a third process creates and locks a new one.
                return new FileStream(_path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(s_lockRetry, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    private Dictionary<string, ulong> Read()
    {
        var state = new Dictionary<string, ulong>(StringComparer.Ordinal);
        if (!File.Exists(_path))
            return state;

        foreach (var line in File.ReadAllLines(_path))
        {
            if (line.Length == 0)
                continue;

            var parts = line.Split(' ');
            if (parts.Length != 2)
                throw new FormatException("Malformed SHRINCS counter line");

            state[parts[0]] = ulong.Parse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture);
        }

        return state;
    }

    private void Write(Dictionary<string, ulong> state)
    {
        var temporary = _path + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using var writer = new StreamWriter(stream);
            foreach (var (key, next) in state.OrderBy(e => e.Key, StringComparer.Ordinal))
                writer.Write(string.Create(CultureInfo.InvariantCulture, $"{key} {next}\n"));
            writer.Flush();
            stream.Flush(flushToDisk: true);
        }

        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        File.Move(temporary, _path, overwrite: true);
    }
}