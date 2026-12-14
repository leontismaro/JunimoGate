namespace JunimoGate.Core;

public sealed record SaveDifference(string Slot, LiveSaveGameEntry? Local, LiveSaveGameEntry? Remote)
{
    // One Stardew year has four 28-day seasons. Play time and device clocks cannot break ties.
    public static long? DayNumber(SaveGameMetadata? value) =>
        value is { Year: > 0, Season: >= 0 and <= 3, Day: >= 1 and <= 28 }
            ? (value.Year.Value - 1L) * 112 + value.Season.Value * 28 + value.Day.Value
            : null;

    public long? DaysAhead => DayNumber(Local?.Metadata) - DayNumber(Remote?.Metadata);
}

public sealed class SaveSyncComparison(string parent, SyncSnapshot snapshot)
{
    private static Dictionary<string, LiveSaveGameEntry> Catalog(string root)
    {
        var path = Path.Combine(root, "Saves");
        var saves = LiveSaveGameCatalog.Read(path).ToDictionary(x => x.DirectoryName, StringComparer.Ordinal);
        // Never silently discard root files or hidden data while merging slots.
        if (saves.Count > 256 || saves.Values.Any(x => x.Status != SaveGameEntryStatus.Ready)
            || Directory.EnumerateFileSystemEntries(path).Any(p => !saves.ContainsKey(Path.GetFileName(p))))
            throw new InvalidDataException("Incomplete save set.");
        return saves;
    }

    public async Task<IReadOnlyList<SaveDifference>> CompareAsync(CancellationToken token)
    {
        var local = Catalog(parent);
        var cloud = Catalog(snapshot.Stage);
        var changes = new List<SaveDifference>();
        foreach (var name in local.Keys.Union(cloud.Keys).Order(StringComparer.Ordinal))
        {
            token.ThrowIfCancellationRequested();
            local.TryGetValue(name, out var a);
            cloud.TryGetValue(name, out var b);
            if (a != null && b != null &&
                await snapshot.IdentifySlotAsync(parent, name, token) ==
                await snapshot.IdentifySlotAsync(snapshot.Stage, name, token)) continue;
            changes.Add(new(name, a, b));
        }
        return changes;
    }

    // Only the staged copy is changed. Each chosen farmer travels with all sidecar and old files.
    public async Task MergeAsync(IEnumerable<string> takeLocal, CancellationToken token)
    {
        foreach (var slot in takeLocal)
        {
            if (!SyncSnapshot.SafeName(slot)) throw new InvalidDataException();
            var source = Path.Combine(parent, "Saves", slot);
            var target = Path.Combine(snapshot.Stage, "Saves", slot);
            if (Directory.Exists(target)) Directory.Delete(target, true);
            await CopyTreeAsync(source, target, token);
        }
    }

    private static async Task CopyTreeAsync(string source, string destination, CancellationToken token)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
        Directory.CreateDirectory(destination);
        foreach (var item in Directory.EnumerateFileSystemEntries(source))
        {
            token.ThrowIfCancellationRequested();
            var attributes = File.GetAttributes(item);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
            var target = Path.Combine(destination, Path.GetFileName(item));
            if ((attributes & FileAttributes.Directory) != 0) await CopyTreeAsync(item, target, token);
            else
            {
                using (var input = File.OpenRead(item))
                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    await input.CopyToAsync(output, token);
                File.SetLastWriteTimeUtc(target, File.GetLastWriteTimeUtc(item));
            }
        }
    }
}
