using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace JunimoGate.Core;

public enum SyncScope { Saves, Mods }
public enum SyncPlan { Empty, Same, Upload, Download, Conflict }

public sealed record DavHead(string Revision, string Content, string Archive, long Size, int Files, DateTimeOffset Created)
{
    public static SyncPlan Compare(string? local, string? remote, string? previous)
    {
        if (local == remote) return local is null ? SyncPlan.Empty : SyncPlan.Same;
        if (local is null) return SyncPlan.Download;
        if (remote is null) return SyncPlan.Upload;
        if (local == previous) return SyncPlan.Download;
        if (remote == previous) return SyncPlan.Upload;
        return SyncPlan.Conflict;
    }

    public void Validate()
    {
        static bool Digest(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
        if (!Guid.TryParseExact(Revision, "N", out _) || !Digest(Content) || !Digest(Archive)
            || Size is <= 0 or > SyncSnapshot.MaxBytes || Files is <= 0 or > SyncSnapshot.MaxFiles || Created == default)
            throw new InvalidDataException("Invalid WebDAV snapshot.");
    }
}

public sealed record DavVersion(DavHead Head, EntityTagHeaderValue? ETag);

public sealed class WebDavSync : IDisposable
{
    private readonly HttpClient client;
    private readonly Uri root;
    private readonly string[] parts;
    private readonly Uri folder;
    public string AccountKey { get; }

    public WebDavSync(string address, string user, string password, string directory, HttpMessageHandler? transport = null)
    {
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https"
            || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.Query.Length != 0
            || string.IsNullOrWhiteSpace(user) || user.Contains(':') || user.Any(char.IsControl)
            || string.IsNullOrEmpty(password))
            throw new ArgumentException("Invalid WebDAV configuration.");
        root = new Uri(uri.AbsoluteUri.TrimEnd('/') + "/");
        parts = directory.Trim().Trim('/').Split('/');
        if (parts.Length > 6 || parts.Any(x => !SyncSnapshot.SafeName(x) || x.Length > 100))
            throw new ArgumentException("Invalid WebDAV folder.");
        folder = new Uri(root, string.Join('/', parts.Select(Uri.EscapeDataString)) + "/");
        AccountKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(folder.AbsoluteUri + "\n" + user)));
        // Android's URLConnection handler can reject extended WebDAV methods.
        client = new HttpClient(transport ?? new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(20)
        }) { Timeout = TimeSpan.FromMinutes(15) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password)));
    }

    public void Dispose() => client.Dispose();

    private async Task<bool> IsDirectoryAsync(Uri uri, CancellationToken token)
    {
        using var request = new HttpRequestMessage(new HttpMethod("PROPFIND"), uri);
        request.Headers.Add("Depth", "0");
        request.Content = new StringContent("<propfind xmlns='DAV:'><prop><resourcetype/></prop></propfind>",
            Encoding.UTF8, "application/xml");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return false;
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.MultiStatus)
            throw new InvalidDataException("Expected DAV multi-status.");
        using var stream = await response.Content.ReadAsStreamAsync(token);
        using var xml = System.Xml.XmlReader.Create(stream, new System.Xml.XmlReaderSettings
        {
            Async = true, DtdProcessing = System.Xml.DtdProcessing.Prohibit, MaxCharactersInDocument = 262144
        });
        while (await xml.ReadAsync().WaitAsync(token))
            if (xml.NodeType == System.Xml.XmlNodeType.Element && xml.LocalName == "collection" && xml.NamespaceURI == "DAV:")
                return true;
        throw new InvalidDataException("WebDAV endpoint is not a directory.");
    }

    public async Task EnsureFolderAsync(CancellationToken token)
    {
        var current = root;
        if (!await IsDirectoryAsync(root, token))
            throw new HttpRequestException("Missing DAV root.", null, HttpStatusCode.NotFound);
        foreach (var part in parts)
        {
            current = new Uri(current, Uri.EscapeDataString(part) + "/");
            if (await IsDirectoryAsync(current, token)) continue;
            using var request = new HttpRequestMessage(new HttpMethod("MKCOL"), current);
            using var response = await client.SendAsync(request, token);
            if (response.StatusCode != HttpStatusCode.MethodNotAllowed) response.EnsureSuccessStatusCode();
            if (!await IsDirectoryAsync(current, token)) throw new IOException("Missing DAV folder.");
        }
    }

    private Uri FileUri(SyncScope scope, string suffix) =>
        new(folder, (scope == SyncScope.Saves ? "saves" : "mods") + suffix);

    public async Task<DavVersion?> ReadAsync(SyncScope scope, CancellationToken token)
    {
        using var response = await client.GetAsync(FileUri(scope, ".json"), HttpCompletionOption.ResponseHeadersRead, token);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync(token);
        var buffer = new byte[8193];
        int size = await input.ReadAtLeastAsync(buffer, buffer.Length, false, token);
        if (size == buffer.Length) throw new InvalidDataException("Oversized WebDAV head.");
        var head = JsonSerializer.Deserialize<DavHead>(buffer.AsSpan(0, size)) ?? throw new InvalidDataException();
        head.Validate();
        return new DavVersion(head, response.Headers.ETag);
    }

    public async Task UploadAsync(SyncScope scope, DavVersion? expected, DavHead head, string path, CancellationToken token)
    {
        head.Validate();
        using var file = File.OpenRead(path);
        using var content = new StreamContent(file);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        using var uploaded = await client.PutAsync(FileUri(scope, "-" + head.Archive + ".zip"), content, token);
        uploaded.EnsureSuccessStatusCode();

        // Publish only after a complete blob upload. A concurrent writer never changes our blob.
        var current = await ReadAsync(scope, token);
        if (current?.Head != expected?.Head) throw new SyncChangedException();
        using var request = new HttpRequestMessage(HttpMethod.Put, FileUri(scope, ".json"));
        if (current is null) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
        else if (current.ETag is { IsWeak: false } tag) request.Headers.IfMatch.Add(tag);
        request.Content = new StringContent(JsonSerializer.Serialize(head), Encoding.UTF8, "application/json");
        using var sent = await client.SendAsync(request, token);
        if (sent.StatusCode == HttpStatusCode.PreconditionFailed) throw new SyncChangedException();
        sent.EnsureSuccessStatusCode();
        if ((await ReadAsync(scope, token))?.Head != head) throw new SyncChangedException();
    }

    public async Task DownloadAsync(SyncScope scope, DavHead head, string path, CancellationToken token)
    {
        head.Validate();
        using var response = await client.GetAsync(FileUri(scope, "-" + head.Archive + ".zip"),
            HttpCompletionOption.ResponseHeadersRead, token);
        response.EnsureSuccessStatusCode();
        using var input = await response.Content.ReadAsStreamAsync(token);
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        await SyncSnapshot.CopyExactAsync(input, file, head.Size, token);
        file.Position = 0;
        if (Convert.ToHexString(await SHA256.HashDataAsync(file, token)) != head.Archive)
            throw new InvalidDataException("WebDAV archive digest mismatch.");
    }
}

public sealed class SyncChangedException : IOException;
