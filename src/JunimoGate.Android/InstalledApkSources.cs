using JunimoGate.Core;

namespace JunimoGate.Android;

/// <summary>Maps PackageManager fields to the exact set of installed APK files.</summary>
internal static class InstalledApkSources
{
    internal static IReadOnlyList<PackageApkSourceSnapshot> Read(
        string? basePath,
        IList<string>? splitNames,
        IList<string>? splitSourceDirs)
    {
        if (string.IsNullOrWhiteSpace(basePath))
        {
            throw new InvalidOperationException("The base APK source metadata is missing.");
        }

        var sources = new List<PackageApkSourceSnapshot>
        {
            CreateSourceSnapshot(basePath, isBase: true, splitName: null),
        };
        // Android 16 can expose an empty PackageInfo.splitNames but null
        // ApplicationInfo.splitSourceDirs for the same base-only installation.
        splitNames ??= Array.Empty<string>();
        splitSourceDirs ??= Array.Empty<string>();
        if (splitNames.Count != splitSourceDirs.Count)
        {
            throw new InvalidOperationException("Split APK names and source paths are not aligned.");
        }

        for (var index = 0; index < splitNames.Count; index++)
        {
            if (string.IsNullOrWhiteSpace(splitNames[index]) ||
                string.IsNullOrWhiteSpace(splitSourceDirs[index]))
            {
                throw new InvalidOperationException("Split APK metadata contains a missing name or source path.");
            }

            sources.Add(CreateSourceSnapshot(
                splitSourceDirs[index],
                isBase: false,
                splitNames[index]));
        }

        return sources;
    }

    private static PackageApkSourceSnapshot CreateSourceSnapshot(string sourcePath, bool isBase, string? splitName)
    {
        var file = new FileInfo(sourcePath);
        if (!file.Exists)
        {
            throw new InvalidOperationException("An installed APK source is missing.");
        }

        return new PackageApkSourceSnapshot(
            file.FullName,
            isBase,
            splitName,
            file.Length,
            new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeMilliseconds());
    }
}
