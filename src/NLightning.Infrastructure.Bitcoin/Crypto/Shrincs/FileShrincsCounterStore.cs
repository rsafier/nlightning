using System.Globalization;
using System.Text;

namespace NLightning.Infrastructure.Bitcoin.Crypto.Shrincs;

using Domain.Crypto.Constants;
using Domain.Crypto.Interfaces;
using Domain.Exceptions;

/// <summary>
/// An <see cref="IShrincsCounterStore"/> in one append-only journal file, for a single-user tool or test peer:
/// <code>
/// nltg-shrincs-counters 1
/// key &lt;public key hex&gt;
/// claim &lt;public key hex&gt; &lt;counter&gt; &lt;message digest hex&gt;
/// </code>
/// A claim appends one line and flushes it to disk before it returns; nothing is ever rewritten or renamed, so
/// there is no window in which an older state can reappear. The next counter of a key is one more than the largest
/// counter claimed for it (duplicates and reordering cannot lower it), and keys compare case-insensitively.
/// </summary>
/// <remarks>
/// <para>
/// <b>Missing state is a refusal.</b> The file is made once by <see cref="Create"/> and a key gets its line once by
/// <see cref="RegisterKeyAsync"/>, both when the keys are generated. A missing or empty file, a file without the
/// header, a damaged line or a key without a line makes every claim throw
/// <see cref="ShrincsStateException"/>: the store never starts a key over at counter 0. A last line without its
/// newline is a claim that was being written when the process died: its signature never existed, so the line is
/// dropped.
/// </para>
/// <para>
/// Two processes are kept apart by a lock file created exclusively (<c>&lt;path&gt;.lock</c>, holding the owner
/// process id) and removed after the claim. A process that dies while holding it leaves the file behind: claims then
/// refuse until someone has checked that no signer is running and removed it.
/// </para>
/// <para>
/// <b>Never restore the file from a backup or copy it to another machine</b>: an older copy hands out counters that
/// were already signed with. The node itself will keep this state in its database under the write fence
/// (<c>docs/agents/P2MR_PQC_PLAN.md</c> §7).
/// </para>
/// </remarks>
public sealed class FileShrincsCounterStore : IShrincsCounterStore
{
    private const string Header = "nltg-shrincs-counters 1";
    private const int DigestLen = 32;
    private const byte NewLine = (byte)'\n';
    private static readonly TimeSpan s_lockRetry = TimeSpan.FromMilliseconds(25);

    private readonly string _path;
    private readonly TimeSpan _lockTimeout;
    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <param name="path">The journal file, made by <see cref="Create"/>.</param>
    /// <param name="lockTimeout">How long a claim waits for another process; 30 s when null.</param>
    public FileShrincsCounterStore(string path, TimeSpan? lockTimeout = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _lockTimeout = lockTimeout ?? TimeSpan.FromSeconds(30);
    }

    /// <summary>
    /// Makes a new, empty journal. It refuses an existing file: a journal is made once, with the keys it will guard.
    /// </summary>
    /// <exception cref="ShrincsStateException">The file exists or cannot be written.</exception>
    public static FileShrincsCounterStore Create(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path);
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using var stream = new FileStream(full, options);
            stream.Write(Encoding.ASCII.GetBytes(Header + "\n"));
            stream.Flush(flushToDisk: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ShrincsStateException($"The SHRINCS counter journal {full} could not be created", e);
        }

        return new FileShrincsCounterStore(full);
    }

    /// <inheritdoc/>
    public Task RegisterKeyAsync(ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken = default)
    {
        var key = KeyOf(publicKey.Span);
        return WithJournalAsync<object?>(journal =>
        {
            if (journal.Next.ContainsKey(key))
                throw new ShrincsStateException("The SHRINCS key already has counter state: it is not a new key");

            journal.Append($"key {key}");
            return null;
        }, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<ulong?> ClaimAsync(ReadOnlyMemory<byte> publicKey, ulong capacity, ReadOnlyMemory<byte> messageDigest,
                                   CancellationToken cancellationToken = default)
    {
        var key = KeyOf(publicKey.Span);
        if (messageDigest.Length != DigestLen)
            throw new ArgumentException("A message digest is 32 bytes", nameof(messageDigest));

        var digest = Convert.ToHexStringLower(messageDigest.Span);
        return WithJournalAsync<ulong?>(journal =>
        {
            if (!journal.Next.TryGetValue(key, out var next))
                throw Unknown();
            if (journal.Claims.TryGetValue((key, digest), out var claimed))
                return claimed < capacity ? claimed : throw new ShrincsStateException("A recorded counter is out of range");
            if (next >= capacity)
                return null;

            journal.Append(string.Create(CultureInfo.InvariantCulture, $"claim {key} {next} {digest}"));
            return next;
        }, cancellationToken);
    }

    /// <inheritdoc/>
    public Task<ulong> PeekNextAsync(ReadOnlyMemory<byte> publicKey, CancellationToken cancellationToken = default)
    {
        var key = KeyOf(publicKey.Span);
        return WithJournalAsync(journal => journal.Next.TryGetValue(key, out var next) ? next : throw Unknown(),
                                cancellationToken);
    }

    private static ShrincsStateException Unknown() =>
        new("The SHRINCS key has no counter state here: its one-time keys may be spent. Sign statelessly or not at all");

    private static string KeyOf(ReadOnlySpan<byte> publicKey) =>
        publicKey.Length == ShrincsConstants.PubKeyLen
            ? Convert.ToHexStringLower(publicKey)
            : throw new ArgumentException("A SHRINCS public key is 48 bytes", nameof(publicKey));

    /// <summary>Runs <paramref name="action"/> on the journal under the in-process gate and the lock file.</summary>
    private async Task<T> WithJournalAsync<T>(Func<Journal, T> action, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var lockPath = await AcquireLockAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                using var journal = Journal.Open(_path);
                return action(journal);
            }
            finally
            {
                File.Delete(lockPath);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new ShrincsStateException($"The SHRINCS counter journal {_path} could not be used", e);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// An exclusive create is atomic on every file system we run on; share modes and advisory locks are not relied on.
    /// </summary>
    private async Task<string> AcquireLockAsync(CancellationToken cancellationToken)
    {
        var lockPath = _path + ".lock";
        var deadline = DateTime.UtcNow + _lockTimeout;
        while (true)
        {
            try
            {
                await using var stream = new FileStream(lockPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                stream.Write(Encoding.ASCII.GetBytes(Environment.ProcessId.ToString(CultureInfo.InvariantCulture)));
                return lockPath;
            }
            catch (IOException) when (Directory.Exists(Path.GetDirectoryName(lockPath)))
            {
                // Another claim holds the lock, or held it a moment ago (it may be gone again already): try again.
                if (DateTime.UtcNow >= deadline)
                    throw new ShrincsStateException(
                        $"The SHRINCS counter journal is locked ({lockPath}). If no signer is running, a process died "
                      + "while claiming: remove the lock file by hand");

                await Task.Delay(s_lockRetry, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>The journal, read whole and open for one append.</summary>
    private sealed class Journal : IDisposable
    {
        private readonly FileStream _stream;

        private Journal(FileStream stream)
        {
            _stream = stream;
        }

        /// <summary>The next unused counter of every registered key.</summary>
        public Dictionary<string, ulong> Next { get; } = new(StringComparer.Ordinal);

        /// <summary>The counter claimed for a key and a message digest.</summary>
        public Dictionary<(string Key, string Digest), ulong> Claims { get; } = [];

        public static Journal Open(string path)
        {
            FileStream stream;
            try
            {
                stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
            }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
            {
                throw new ShrincsStateException(
                    $"The SHRINCS counter journal {path} is missing: the one-time keys it guarded may be spent", e);
            }

            var journal = new Journal(stream);
            try
            {
                journal.Read(path);
                return journal;
            }
            catch
            {
                stream.Dispose();
                throw;
            }
        }

        public void Append(string line)
        {
            _stream.Seek(0, SeekOrigin.End);
            _stream.Write(Encoding.ASCII.GetBytes(line + "\n"));
            _stream.Flush(flushToDisk: true);
        }

        public void Dispose() => _stream.Dispose();

        private void Read(string path)
        {
            var bytes = new byte[_stream.Length];
            _stream.ReadExactly(bytes);

            // A last line without its newline was being written when the process died: the claim never returned.
            var end = Array.LastIndexOf(bytes, NewLine) + 1;
            var lines = Encoding.ASCII.GetString(bytes, 0, end).Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0 || lines[0] != Header)
                throw new ShrincsStateException(
                    $"The SHRINCS counter journal {path} is empty or not a journal: the one-time keys it guarded may be spent");

            if (end != bytes.Length)
            {
                _stream.SetLength(end);
                _stream.Flush(flushToDisk: true);
            }

            foreach (var line in lines.Skip(1))
            {
                var parts = line.Split(' ');
                if (parts is ["key", var registered] && IsHex(registered, 2 * ShrincsConstants.PubKeyLen))
                {
                    Next.TryAdd(registered.ToLowerInvariant(), 0);
                }
                else if (parts is ["claim", var key, var counterText, var digest]
                      && IsHex(key, 2 * ShrincsConstants.PubKeyLen) && IsHex(digest, 2 * DigestLen)
                      && ulong.TryParse(counterText, NumberStyles.None, CultureInfo.InvariantCulture, out var counter)
                      && counter < ulong.MaxValue && Next.TryGetValue(key.ToLowerInvariant(), out var next))
                {
                    key = key.ToLowerInvariant();
                    Next[key] = Math.Max(next, counter + 1);
                    Claims.TryAdd((key, digest.ToLowerInvariant()), counter);
                }
                else
                {
                    throw new ShrincsStateException(
                        $"The SHRINCS counter journal {path} has a damaged line: refusing to guess");
                }
            }
        }

        private static bool IsHex(string text, int length) => text.Length == length && text.All(char.IsAsciiHexDigit);
    }
}