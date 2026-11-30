using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Baxy.App;

namespace Baxy.Installer;

/// <summary>
/// ARR2 (P1; VIVR1 on the GTX 1650: the first start read the 5.5 GB of the runtime again to check their SHA-256, 148 s on a
/// hard disk, before it launched anything): the installer hashes each file as it unpacks it (the bytes pass through it
/// anyway, nothing is read twice) and, once the folder is in its place, leaves those hashes in the App's own store beside
/// the registration (<see cref="RuntimeFileHashCache"/>), for the files the registration names, the ones the App checks.
/// The App still checks every one against the registration's hash; it only does not read again a file whose identity
/// (size, creation and last write) is the one the installer wrote, under the store's rule (<see cref="RuntimeFileHashCache.Vouch"/>).
/// An update also keeps what the replaced BAXY's store knew (its kept files are hard links, <see cref="FileDelta.Place"/>).
/// Nothing here can fail an install: a store not written is the first start reading, as before.
/// </summary>
internal static class RuntimeHashSeed
{
    internal const string Registration = "mind-runtime-v1.json";

    /// <summary>A file the installer wrote, by its path under the installation, with its hash and its identity at close.</summary>
    internal sealed record Unpacked(string Relative, string Sha256, RuntimeFileHashCache.WrittenFile Written);

    /// <summary>Copies <paramref name="source"/> to <paramref name="target"/> and returns the SHA-256 of what it wrote.</summary>
    internal static async Task<string> CopyHashingAsync(Stream source, Stream target, CancellationToken cancellation)
    {
        using IncrementalHash hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1 << 20];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellation).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            await target.WriteAsync(buffer.AsMemory(0, read), cancellation).ConfigureAwait(false);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>Leaves the hashes of <paramref name="unpacked"/> that the registration in <paramref name="root"/> names in
    /// the App's store there, and what <paramref name="previous"/>'s store knew. Returns how many were vouched for. It runs
    /// after the swap: a cancellation then does not undo a finished install, so it takes none.</summary>
    internal static async Task<int> SeedAsync(string root, string? previous, IReadOnlyList<Unpacked> unpacked)
    {
        try
        {
            string registration = Path.Combine(root, Registration);
            HashSet<string> named = Named(registration);
            List<Unpacked> vouched = [.. unpacked.Where(file => named.Contains(Path.GetFullPath(Path.Combine(root, file.Relative))))];
            // The store's rule takes a file last written RacyWindow ago: the last ones unpacked wait for it, at most 2 s.
            if (vouched.Count > 0)
            {
                TimeSpan wait = vouched.Max(static file => file.Written.LastWriteUtc) + RuntimeFileHashCache.RacyWindow - DateTime.UtcNow;
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait + TimeSpan.FromMilliseconds(50)).ConfigureAwait(false);
                }
            }

            RuntimeFileHashCache store = RuntimeFileHashCache.ForRegistration(registration, Sha256File);
            int count = vouched.Count(file => store.Vouch(Path.Combine(root, file.Relative), file.Written, file.Sha256));
            if (previous is not null && File.Exists(Path.Combine(previous, RuntimeFileHashCache.FileName)))
            {
                store.Adopt(Path.Combine(previous, RuntimeFileHashCache.FileName));
            }

            store.Save();
            return count;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or JsonException
            or ArgumentException or NotSupportedException)
        {
            Program.Log(failure.ToString());
            return 0;
        }
    }

    /// <summary>The files the registration has the App check (MindRuntimeDiscovery): each «key» with a «key_sha256», and
    /// the files directly in each «name_dir» with a «name_sha256», inside the installation.</summary>
    private static HashSet<string> Named(string registration)
    {
        HashSet<string> named = new(StringComparer.OrdinalIgnoreCase);
        if (!File.Exists(registration) || JsonNode.Parse(File.ReadAllText(registration)) is not JsonObject document)
        {
            return named;
        }

        string folder = Path.GetFullPath(Path.GetDirectoryName(registration)!);
        foreach ((string key, JsonNode? value) in document)
        {
            bool directory = key.EndsWith("_dir", StringComparison.Ordinal);
            string hashKey = (directory ? key[..^4] : key) + "_sha256";
            if (value is not JsonValue text || !text.TryGetValue(out string? relative) || !document.ContainsKey(hashKey))
            {
                continue;
            }

            string path = Path.GetFullPath(Path.Combine(folder, relative));
            if (!path.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!directory)
            {
                named.Add(path);
            }
            else if (Directory.Exists(path))
            {
                named.UnionWith(Directory.EnumerateFiles(path).Select(Path.GetFullPath));
            }
        }

        return named;
    }

    private static string Sha256File(string path)
    {
        using FileStream file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    }
}
