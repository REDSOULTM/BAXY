using System.IO;
using System.Text.Json;

namespace Baxy.App;

/// <summary>
/// Remembers the SHA-256 of large runtime files (model, server, interpreter)
/// by (path, size, creation and last-write time), so a start whose files did
/// not change since the last verified start does not read gigabytes again.
/// The store lives beside the runtime registration, which already names the
/// expected hashes: it is trusted exactly as much as that registration, and
/// it only says what a file hashed to, never whether it is accepted. A file
/// written within <see cref="RacyWindow"/> of its hashing is never remembered,
/// so a rewrite that keeps size and timestamp tick cannot reuse an old hash.
/// </summary>
internal sealed class RuntimeFileHashCache
{
    internal const string Schema = "baxy-runtime-hash-cache-v1";
    internal const string FileName = "mind-runtime-v1.hash-cache.json";
    internal static readonly TimeSpan RacyWindow = TimeSpan.FromSeconds(2);
    private const int MaximumEntries = 64;
    private const int MaximumStoreBytes = 64 * 1024;

    private readonly string? _storePath;
    private readonly Func<string, string> _hasher;
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    // The paths this start read: a full store keeps them before older ones (earlier runtimes and models).
    private readonly HashSet<string> _read = new(StringComparer.OrdinalIgnoreCase);
    private bool _dirty;

    internal RuntimeFileHashCache(
        string? storePath,
        Func<string, string> hasher)
    {
        _storePath = storePath;
        _hasher = hasher;
        Load();
    }

    internal static RuntimeFileHashCache ForRegistration(
        string registrationPath,
        Func<string, string> hasher)
    {
        string? directory = Path.GetDirectoryName(registrationPath);
        return new RuntimeFileHashCache(
            string.IsNullOrEmpty(directory) ? null : Path.Combine(directory, FileName),
            hasher);
    }

    /// <summary>The file's SHA-256 (lower-case hex), read only when its identity changed.</summary>
    internal string Sha256(string path)
    {
        var before = new FileInfo(path);
        _read.Add(before.FullName);
        Entry? identity = Identify(before);
        if (identity is not null
            && _entries.TryGetValue(before.FullName, out Entry? known)
            && known.SameIdentity(identity))
        {
            return known.Sha256;
        }

        DateTime hashedAt = DateTime.UtcNow;
        string digest = _hasher(path);
        Entry? after = Identify(new FileInfo(path));
        if (identity is not null
            && after is not null
            && identity.SameIdentity(after)
            && hashedAt - identity.LastWriteUtc >= RacyWindow)
        {
            _entries[before.FullName] = identity with { Sha256 = digest };
            _dirty = true;
        }
        else if (_entries.Remove(before.FullName))
        {
            _dirty = true;
        }

        return digest;
    }

    /// <summary>ARR2 (P1): an installer's own hash of a file it just wrote (<paramref name="sha256"/>, of the bytes it
    /// wrote), for the identity the file had when it closed it (<paramref name="written"/>, <see cref="Written"/>).
    /// Remembered under this class's own rule: the file's identity now is that one (a write since, a copy or another file
    /// at its path changes it), and it was last written at least <see cref="RacyWindow"/> ago. The App's first start then
    /// does not read again what the installer read as it wrote it; everything else it reads, as on any start.</summary>
    internal bool Vouch(string path, WrittenFile written, string sha256)
    {
        var info = new FileInfo(path);
        Entry? now = Identify(info);
        if (now is null
            || sha256 is not { Length: 64 }
            || !sha256.All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f')
            || !now.SameIdentity(new Entry(written.Length, written.CreationUtc, written.LastWriteUtc, string.Empty))
            || DateTime.UtcNow - now.LastWriteUtc < RacyWindow)
        {
            return false;
        }

        _read.Add(info.FullName);
        _entries[info.FullName] = now with { Sha256 = sha256 };
        _dirty = true;
        return true;
    }

    /// <summary>ARR2 (P1): what another store remembered (the BAXY an update replaced), for the paths this one does not
    /// know. Its paths are the same folder's, and an entry is used only for a file whose identity is still the one it
    /// names: an update's kept file (a hard link) keeps it; a file the update changed does not.</summary>
    internal void Adopt(string otherStorePath)
    {
        foreach ((string path, Entry entry) in new RuntimeFileHashCache(otherStorePath, _hasher)._entries)
        {
            if (_entries.TryAdd(path, entry))
            {
                _dirty = true;
            }
        }
    }

    /// <summary>ARR2 (P1): a file's identity as this class compares it, read when its writer closed it.</summary>
    internal static WrittenFile? Written(string path)
    {
        Entry? identity = Identify(new FileInfo(path));
        return identity is null ? null : new WrittenFile(identity.Length, identity.CreationUtc, identity.LastWriteUtc);
    }

    internal readonly record struct WrittenFile(long Length, DateTime CreationUtc, DateTime LastWriteUtc);

    internal void Save()
    {
        if (!_dirty || _storePath is null)
        {
            return;
        }

        try
        {
            var document = new StoreDocument(
                Schema,
                _entries
                    .OrderBy(pair => _read.Contains(pair.Key) ? 0 : 1)
                    .ThenBy(static pair => pair.Key, StringComparer.Ordinal)
                    .Take(MaximumEntries)
                    .Select(static pair => new StoreEntry(
                        pair.Key,
                        pair.Value.Length,
                        pair.Value.CreationUtc.Ticks,
                        pair.Value.LastWriteUtc.Ticks,
                        pair.Value.Sha256))
                    .ToArray());
            string temporary = _storePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(document));
            global::Baxy.Kernel.AtomicFileReplacement.ReplaceOrCreate(temporary, _storePath);
            _dirty = false;
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or NotSupportedException)
        {
            // A store that cannot be written only costs the next start a re-read.
        }
    }

    private void Load()
    {
        if (_storePath is null)
        {
            return;
        }

        try
        {
            var info = new FileInfo(_storePath);
            if (!info.Exists || info.Length is <= 0 or > MaximumStoreBytes)
            {
                return;
            }

            StoreDocument? document = JsonSerializer.Deserialize<StoreDocument>(
                File.ReadAllBytes(_storePath));
            if (document is not { Schema: Schema, Entries: { Length: <= MaximumEntries } entries })
            {
                return;
            }

            foreach (StoreEntry entry in entries)
            {
                if (entry is { Path: { Length: > 0 } path, Sha256: { Length: 64 } sha256 }
                    && entry.Length >= 0
                    && sha256.All(static character => character is >= '0' and <= '9' or >= 'a' and <= 'f')
                    && entry.CreationTicks is >= 0 and <= 3155378975999999999
                    && entry.LastWriteTicks is >= 0 and <= 3155378975999999999)
                {
                    _entries[path] = new Entry(
                        entry.Length,
                        new DateTime(entry.CreationTicks, DateTimeKind.Utc),
                        new DateTime(entry.LastWriteTicks, DateTimeKind.Utc),
                        sha256);
                }
            }
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or JsonException
            or ArgumentException
            or NotSupportedException)
        {
            _entries.Clear();
        }
    }

    private static Entry? Identify(FileInfo info)
    {
        info.Refresh();
        return info.Exists
            ? new Entry(info.Length, info.CreationTimeUtc, info.LastWriteTimeUtc, string.Empty)
            : null;
    }

    private sealed record Entry(long Length, DateTime CreationUtc, DateTime LastWriteUtc, string Sha256)
    {
        internal bool SameIdentity(Entry other) =>
            Length == other.Length
            && CreationUtc == other.CreationUtc
            && LastWriteUtc == other.LastWriteUtc;
    }

    private sealed record StoreDocument(string Schema, StoreEntry[] Entries);

    private sealed record StoreEntry(
        string Path,
        long Length,
        long CreationTicks,
        long LastWriteTicks,
        string Sha256);
}
