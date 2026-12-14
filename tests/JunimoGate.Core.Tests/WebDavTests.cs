using JunimoGate.Core;
using JunimoGate.Tests;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;

internal static class WebDavTests
{
    private static readonly CancellationToken CT = CancellationToken.None;

    public static void Config()
    {
        foreach (var url in new[] { "http://example.test/", "https://name:password@example.test/", "https://example.test/?q=1" })
            TestHarness.Throws<ArgumentException>(() => new WebDavSync(url, "a", "b", "c"));
        foreach (var folder in new[] { "../a", "a//b", "/", "a\\b", "a/." })
            TestHarness.Throws<ArgumentException>(() => new WebDavSync("https://example.test/dav/", "a", "b", folder));
        TestHarness.Equal(SyncPlan.Conflict, DavHead.Compare("l", "r", "p"));
        TestHarness.Equal(SyncPlan.Conflict, DavHead.Compare("l", "r", null));
        TestHarness.Equal(SyncPlan.Download, DavHead.Compare("l", "r", "l"));
        TestHarness.Equal(SyncPlan.Upload, DavHead.Compare("l", "r", "r"));
        TestHarness.Equal(SyncPlan.Same, DavHead.Compare("x", "x", null));
    }

    public static void Dates()
    {
        static SaveGameMetadata Date(int year, int season, int day, int hours) =>
            new("A", "B", null, day, season, year, TimeSpan.FromHours(hours));
        TestHarness.Equal(1L, SaveDifference.DayNumber(Date(2, 0, 1, 1)) - SaveDifference.DayNumber(Date(1, 3, 28, 99)));
        TestHarness.Equal(0L, SaveDifference.DayNumber(Date(1, 2, 1, 1)) - SaveDifference.DayNumber(Date(1, 2, 1, 100)));
        TestHarness.Equal(null, SaveDifference.DayNumber(Date(1, 4, 2, 1)));
        TestHarness.Equal(null, SaveDifference.DayNumber(Date(1, 2, 29, 1)));
        TestHarness.Equal(null, SaveDifference.DayNumber(null));
    }

    private sealed class Workspace : IDisposable
    {
        public readonly string Root = Directory.CreateTempSubdirectory("jg-dav-").FullName;
        public void Dispose() => Directory.Delete(Root, true);
        public string Write(string path, string value)
        {
            var file = Path.Combine(Root, path);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, value);
            return file;
        }
        public string Save(string slot, int day, string content)
        {
            var dir = "Saves/" + slot + "/";
            Write(dir + "SaveGameInfo", $"<Farmer><name>A</name><farmName>Rain</farmName><yearForSaveGame>2</yearForSaveGame><seasonForSaveGame>1</seasonForSaveGame><dayOfMonthForSaveGame>{day}</dayOfMonthForSaveGame></Farmer>");
            Write(dir + "sidecar", content);
            return Write(dir + slot, content);
        }
    }

    public static async Task Merge()
    {
        using var a = new Workspace();
        using var b = new Workspace();
        var first = a.Save("A_1", 19, "local");
        var second = a.Save("B_2", 4, "old");
        a.Save("C_3", 3, "same");
        a.Save("F_6", 3, "same date");
        a.Save("D_4", 2, "one");
        b.Save("A_1", 18, "older");
        b.Save("B_2", 5, "cloud");
        b.Save("C_3", 3, "same");
        b.Save("F_6", 3, "different contents");
        b.Save("E_5", 3, "two");
        var local = new SyncSnapshot(a.Root, SyncScope.Saves);
        var cloud = new SyncSnapshot(b.Root, SyncScope.Saves);
        string zip = Path.Combine(b.Root, "remote.zip");
        var head = await cloud.PackAsync(zip, (await cloud.IdentifyAsync(b.Root, CT)).Hash!, CT);
        await local.ExtractAsync(zip, head, CT);
        var comparer = new SaveSyncComparison(a.Root, local);
        var rows = await comparer.CompareAsync(CT);
        TestHarness.Equal(5, rows.Count);
        TestHarness.Equal(0L, rows[4].DaysAhead);
        TestHarness.Equal(1L, rows[0].DaysAhead);
        TestHarness.Equal(-1L, rows[1].DaysAhead);
        TestHarness.True(rows[2].Remote == null && rows[3].Local == null);
        await comparer.MergeAsync(["A_1", "D_4"], CT);
        TestHarness.Equal("old", File.ReadAllText(second));
        local.Commit();
        TestHarness.Equal("local", File.ReadAllText(first));
        TestHarness.Equal("cloud", File.ReadAllText(second));
        TestHarness.Equal("cloud", File.ReadAllText(Path.Combine(a.Root, "Saves/B_2/sidecar")));
        TestHarness.Equal(6, LiveSaveGameCatalog.Read(Path.Combine(a.Root, "Saves")).Count);
        local.Commit(undo: true);
        TestHarness.Equal("old", File.ReadAllText(second));
        TestHarness.Equal(5, LiveSaveGameCatalog.Read(Path.Combine(a.Root, "Saves")).Count);
    }

    public static async Task Mods()
    {
        using var source = new Workspace();
        using var target = new Workspace();
        source.Write("mods/library/id/files/config.json", "new");
        source.Write("mods/.library-operation.lock", "");
        source.Write("profiles/active-profile.json", "selected");
        source.Write("settings/ignore", "excluded");
        var item = target.Write("mods/library/id/files/config.json", "old");
        var selected = target.Write("profiles/active-profile.json", "previous");
        var mods = new SyncSnapshot(source.Root, SyncScope.Mods);
        var local = new SyncSnapshot(target.Root, SyncScope.Mods);
        var path = Path.Combine(source.Root, "mods.zip");
        var head = await mods.PackAsync(path, (await mods.IdentifyAsync(source.Root, CT)).Hash!, CT);
        TestHarness.Equal(2, head.Files);
        await local.ExtractAsync(path, head, CT);
        local.Commit();
        TestHarness.Equal("new", File.ReadAllText(item));
        TestHarness.Equal("selected", File.ReadAllText(selected));
        // Simulate process death before finalizing a two-directory switch.
        target.Write(".webdav-Mods/switching", "1");
        local.Recover();
        TestHarness.Equal("old", File.ReadAllText(item));
        TestHarness.Equal("previous", File.ReadAllText(selected));
        local.Recover();
        TestHarness.Equal("previous", File.ReadAllText(selected));
    }

    public static void UnsafePaths()
    {
        using var a = new Workspace();
        var current = a.Save("A_1", 1, "keep");
        var local = new SyncSnapshot(a.Root, SyncScope.Saves);
        foreach (var name in new[] { "Saves/../../x", "mods/x", "/Saves/x", "Saves/..\\x", "Saves/A", "Saves/a" })
        {
            var path = Path.Combine(a.Root, Guid.NewGuid() + ".zip");
            using (var zip = ZipFile.Open(path, ZipArchiveMode.Create))
            {
                zip.CreateEntry("Saves/A");
                zip.CreateEntry(name);
            }
            var head = new DavHead(Guid.NewGuid().ToString("N"), new string('A', 64), new string('B', 64), 100, 2, DateTimeOffset.UtcNow);
            TestHarness.Throws<InvalidDataException>(() => local.ExtractAsync(path, head, CT).GetAwaiter().GetResult());
            TestHarness.Equal("keep", File.ReadAllText(current));
        }
    }

    private sealed class Server : HttpMessageHandler
    {
        public Dictionary<string, byte[]> Files { get; } = new();
        public bool RejectHead;
        public bool FailUpload;
        public int Created;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken token)
        {
            TestHarness.Equal("Basic", req.Headers.Authorization!.Scheme);
            var path = req.RequestUri!.AbsolutePath;
            TestHarness.True(path.StartsWith("/dav/", StringComparison.Ordinal));
            switch (req.Method.Method)
            {
                case "PROPFIND":
                    TestHarness.Equal("0", req.Headers.GetValues("Depth").Single());
                    if (path != "/dav/" && !Files.ContainsKey(path)) return new(HttpStatusCode.NotFound);
                    return new(HttpStatusCode.MultiStatus)
                    {
                        Content = new StringContent("<d:multistatus xmlns:d='DAV:'><d:response><d:propstat><d:prop><d:resourcetype><d:collection/></d:resourcetype></d:prop></d:propstat></d:response></d:multistatus>")
                    };
                case "MKCOL":
                    Files[path] = [];
                    Created++;
                    return new(HttpStatusCode.Created);
                case "PUT":
                    if (path.EndsWith(".json"))
                    {
                        if (Files.ContainsKey(path))
                            TestHarness.Equal("\"v1\"", req.Headers.IfMatch.Single().Tag);
                        else TestHarness.Equal("*", req.Headers.IfNoneMatch.Single().Tag);
                        if (RejectHead) return new(HttpStatusCode.PreconditionFailed);
                    }
                    else if (FailUpload) return new(HttpStatusCode.InsufficientStorage);
                    Files[path] = await req.Content!.ReadAsByteArrayAsync(token);
                    return new(HttpStatusCode.Created);
                case "GET":
                    if (!Files.TryGetValue(path, out var data)) return new(HttpStatusCode.NotFound);
                    var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) };
                    response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
                    return response;
                default: throw new InvalidOperationException();
            }
        }
    }

    public static async Task Dav()
    {
        using var a = new Workspace();
        var server = new Server();
        using var dav = new WebDavSync("https://example.test/dav", "test", "example", "私人目录/Game Saves", server);
        await dav.EnsureFolderAsync(CT);
        await dav.EnsureFolderAsync(CT);
        TestHarness.Equal(2, server.Created);
        a.Save("A_1", 5, "1234");
        var local = new SyncSnapshot(a.Root, SyncScope.Saves);
        string zip = Path.Combine(a.Root, "snapshot.zip");
        var head = await local.PackAsync(zip, (await local.IdentifyAsync(a.Root, CT)).Hash!, CT);
        await dav.UploadAsync(SyncScope.Saves, null, head, zip, CT);
        var remote = await dav.ReadAsync(SyncScope.Saves, CT);
        TestHarness.Equal(head, remote!.Head);
        TestHarness.True(await dav.ReadAsync(SyncScope.Mods, CT) == null);
        await dav.DownloadAsync(SyncScope.Saves, head, zip + "2", CT);
        TestHarness.Throws<SyncChangedException>(() => dav.UploadAsync(SyncScope.Saves, null, head, zip, CT).GetAwaiter().GetResult());
        server.RejectHead = true;
        TestHarness.Throws<SyncChangedException>(() => dav.UploadAsync(SyncScope.Saves, remote, head, zip, CT).GetAwaiter().GetResult());
        server.FailUpload = true;
        TestHarness.Throws<HttpRequestException>(() => dav.UploadAsync(SyncScope.Saves, remote, head, zip, CT).GetAwaiter().GetResult());
        TestHarness.Equal(head, (await dav.ReadAsync(SyncScope.Saves, CT))!.Head);
        server.Files.Single(p => p.Key.EndsWith(".zip")).Value[0] ^= 1;
        TestHarness.Throws<InvalidDataException>(() => dav.DownloadAsync(SyncScope.Saves, head, zip + "3", CT).GetAwaiter().GetResult());
    }
}
