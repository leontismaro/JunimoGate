using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace JunimoGate.Core;

// The parent is the launcher's external files directory (Saves) or private user-data (Mods).
public sealed class SyncSnapshot(string parent, SyncScope scope)
{
    internal const int MaxFiles = 100_000;
    internal const long MaxBytes = 2L * 1024 * 1024 * 1024;
    private static readonly object CommitLock = new();
    private readonly string[] roots = scope == SyncScope.Saves ? ["Saves"] : ["mods", "profiles"];
    private readonly string work = Path.Combine(parent, ".webdav-" + scope);
    public string Stage => Path.Combine(work, "incoming");
    private string Backup => Path.Combine(work, "previous");
    private string Journal => Path.Combine(work, "switching");
    public bool CanUndo => Directory.Exists(Backup) && roots.All(x => Directory.Exists(Path.Combine(Backup, x)));

    internal static bool SafeName(string name) =>
        !string.IsNullOrWhiteSpace(name) && name != "." && name != ".." &&
        name.IndexOfAny(['/', '\\', ':']) < 0 && !name.Any(char.IsControl) && Encoding.UTF8.GetByteCount(name) <= 255;

    private static void CheckLink(string path)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Link rejected.");
    }

    private bool Allowed(string key)
    {
        var parts = key.Split('/');
        if (parts.Length is < 2 or > 48 || parts.Any(x => !SafeName(x)) || Encoding.UTF8.GetByteCount(key) > 2048)
            return false;
        if (scope == SyncScope.Saves) return parts[0] == "Saves";
        return parts[0] switch
        {
            "mods" => parts[1] is "library" or "translations" ||
                (parts.Length == 2 && parts[1] is "library-index.json" or "bundle-catalog.json"),
            "profiles" => parts[1] != ".staging" && !parts[1].EndsWith(".lock", StringComparison.Ordinal),
            _ => false
        };
    }

    private IEnumerable<string> Walk(string root, string key)
    {
        var dir = Path.Combine(root, key);
        CheckLink(dir);
        foreach (var item in Directory.EnumerateFileSystemEntries(dir))
        {
            var child = key + "/" + Path.GetFileName(item);
            CheckLink(item);
            if (child is "mods/staging" or "profiles/.staging" or "mods/.library-operation.lock")
            {
                if (Directory.Exists(item) && Directory.EnumerateFileSystemEntries(item).Any())
                    throw new IOException("Unfinished operation.");
                continue;
            }
            if (!Allowed(child)) throw new InvalidDataException("Unknown data path.");
            if (!Directory.Exists(item)) yield return child;
            else foreach (var value in Walk(root, child)) yield return value;
        }
    }

    public Task<(string? Hash, int Files)> IdentifyAsync(string root, CancellationToken token) =>
        IdentifyAsync(root, roots, token);

    internal Task<(string? Hash, int Files)> IdentifySlotAsync(string root, string slot, CancellationToken token)
    {
        if (scope != SyncScope.Saves || !SafeName(slot)) throw new InvalidDataException();
        return IdentifyAsync(root, ["Saves/" + slot], token);
    }

    private async Task<(string? Hash, int Files)> IdentifyAsync(string root, string[] paths, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        long total = 0;
        var files = new SortedSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in paths)
        {
            if (!Directory.Exists(Path.Combine(root, name))) continue;
            foreach (var key in Walk(root, name))
            {
                token.ThrowIfCancellationRequested();
                if (!names.Add(key) || !files.Add(key) || files.Count > MaxFiles) throw new InvalidDataException();
            }
        }
        foreach (var key in files)
        {
            token.ThrowIfCancellationRequested();
            using var input = File.OpenRead(Path.Combine(root, key));
            if (input.Length > MaxBytes - total) throw new InvalidDataException();
            total += input.Length;
            hash.AppendData(Encoding.UTF8.GetBytes(key + "\0"));
            hash.AppendData(await SHA256.HashDataAsync(input, token));
        }
        return (files.Count == 0 ? null : Convert.ToHexString(hash.GetHashAndReset()), files.Count);
    }

    public async Task<DavHead> PackAsync(string path, string expected, CancellationToken token)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        int count = 0;
        long remaining = MaxBytes;
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create, true))
        {
            foreach (var name in roots)
            {
                if (!Directory.Exists(Path.Combine(parent, name))) continue;
                foreach (var key in Walk(parent, name))
                {
                    if (++count > MaxFiles) throw new InvalidDataException();
                    var source = Path.Combine(parent, key);
                    using var input = File.OpenRead(source);
                    if (input.Length > remaining) throw new InvalidDataException();
                    remaining -= input.Length;
                    var entry = zip.CreateEntry(key, CompressionLevel.Fastest);
                    var modified = File.GetLastWriteTime(source);
                    if (modified.Year is >= 1980 and <= 2107) entry.LastWriteTime = modified;
                    using var output = entry.Open();
                    await CopyExactAsync(input, output, input.Length, token);
                }
            }
        }
        if ((await IdentifyAsync(parent, token)).Hash != expected) throw new SyncChangedException();
        file.Position = 0;
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(file, token));
        return new DavHead(Guid.NewGuid().ToString("N"), expected, digest, file.Length, count, DateTimeOffset.UtcNow);
    }

    internal static async Task CopyExactAsync(Stream input, Stream output, long size, CancellationToken token)
    {
        var buffer = new byte[(int)Math.Min(size + 1, 65536)];
        int n;
        while ((n = await input.ReadAsync(buffer, token)) > 0)
        {
            if (n > size) throw new InvalidDataException();
            await output.WriteAsync(buffer.AsMemory(0, n), token);
            size -= n;
        }
        if (size != 0) throw new InvalidDataException();
    }

    public async Task ExtractAsync(string path, DavHead head, CancellationToken token)
    {
        head.Validate();
        Directory.CreateDirectory(work);
        CheckLink(work);
        ClearStage();
        foreach (var name in roots) Directory.CreateDirectory(Path.Combine(Stage, name));
        using var archive = ZipFile.OpenRead(path);
        if (archive.Entries.Count != head.Files) throw new InvalidDataException();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long remaining = MaxBytes;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var key = entry.FullName;
            if (!Allowed(key) || !seen.Add(key) || entry.Length > remaining ||
                ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                throw new InvalidDataException("Unsafe sync entry.");
            remaining -= entry.Length;
            var target = Path.Combine(Stage, key);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            using (var input = entry.Open())
            using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await CopyExactAsync(input, output, entry.Length, token);
            File.SetLastWriteTime(target, entry.LastWriteTime.LocalDateTime);
        }
        if ((await IdentifyAsync(Stage, token)).Hash != head.Content) throw new InvalidDataException("Invalid snapshot.");
    }

    public void ClearStage()
    {
        if (Directory.Exists(work)) CheckLink(work);
        if (Directory.Exists(Stage) && !File.Exists(Journal)) Directory.Delete(Stage, true);
    }

    // All moves stay on the same volume. A leftover marker means restore the pre-switch directories.
    public void Recover()
    {
        lock (CommitLock)
        {
            if (!File.Exists(Journal)) return;
            CheckLink(work);
            CheckLink(Backup);
            foreach (var name in roots)
            {
                var old = Path.Combine(Backup, name);
                if (!Directory.Exists(old)) continue;
                var live = Path.Combine(parent, name);
                CheckLink(old);
                if (Directory.Exists(live)) Directory.Move(live, Path.Combine(work, Guid.NewGuid().ToString("N")));
                Directory.Move(old, live);
            }
            File.Delete(Journal);
        }
    }

    public void Commit(bool undo = false)
    {
        lock (CommitLock)
        {
            Recover();
            CheckLink(work);
            if (undo)
            {
                if (!CanUndo) throw new InvalidOperationException();
                ClearStage();
                Directory.Move(Backup, Stage);
            }
            CheckLink(Stage);
            foreach (var name in roots)
            {
                CheckLink(Path.Combine(Stage, name));
                CheckLink(Directory.CreateDirectory(Path.Combine(parent, name)).FullName);
            }
            if (Directory.Exists(Backup)) Directory.Delete(Backup, true);
            Directory.CreateDirectory(Backup);
            File.WriteAllText(Journal, "1");
            try
            {
                foreach (var name in roots)
                {
                    var live = Path.Combine(parent, name);
                    Directory.Move(live, Path.Combine(Backup, name));
                    Directory.Move(Path.Combine(Stage, name), live);
                }
                File.Delete(Journal);
            }
            catch
            {
                Recover();
                throw;
            }
        }
    }
}
