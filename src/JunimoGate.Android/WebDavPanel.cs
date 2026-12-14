using Android.App;
using Android.Content;
using Android.Text;
using Android.Views;
using Android.Widget;
using JunimoGate.Core;
using JunimoGate.Mods;
using System.Text.Json;
using OperationCanceledException = System.OperationCanceledException;
using View = Android.Views.View;

namespace JunimoGate.Android;

public static class WebDavPanel
{
    private static readonly SemaphoreSlim Exclusive = new(1, 1);
    private const string Nutstore = "https://dav.jianguoyun.com/dav/";

    private static string Text(Context c, string zh, string en) =>
        c.Resources?.Configuration?.Locales?.Get(0)?.Language == "zh" ? zh : en;

    public static void Attach(View view)
    {
        if (view is not ScrollView scroll || scroll.GetChildAt(0) is not LinearLayout layout) return;
        var c = view.Context!;
        var button = new Button(c) { Text = Text(c, "WebDAV 同步 · 存档和 Mod", "WebDAV sync · Saves and Mods") };
        button.SetAllCaps(false);
        button.Click += (_, _) => Show(c);
        layout.AddView(button, Math.Min(2, layout.ChildCount));
    }

    private static Activity? ActivityOf(Context c)
    {
        while (c is ContextWrapper wrapper && c is not Activity && wrapper.BaseContext is { } next && next != c)
            c = next;
        return c as Activity;
    }

    private static void Show(Context c)
    {
        string T(string zh, string en) => Text(c, zh, en);
        var prefs = c.GetSharedPreferences("private-webdav", FileCreationMode.Private)!;
        DavCredentials? saved = null;
        var warning = "";
        try { saved = DavCredentials.Load(prefs); }
        catch { warning = T("无法解密，请重新填写连接信息。", "Re-enter the connection details."); }
        var body = new LinearLayout(c) { Orientation = Orientation.Vertical };
        int pad = (int)(20 * c.Resources!.DisplayMetrics!.Density);
        body.SetPadding(pad, pad / 2, pad, pad);
        var scroll = new ScrollView(c);
        scroll.AddView(body);
        var dialog = new AlertDialog.Builder(c).SetTitle(T("WebDAV 同步", "WebDAV sync"))!
            .SetView(scroll)!.SetNegativeButton(T("关闭", "Close"), (_, _) => { })!.Create()!;
        var inputs = new List<View>();
        TextView Label(string text)
        {
            var label = new TextView(c) { Text = text };
            label.SetPadding(0, pad / 3, 0, pad / 4);
            body.AddView(label);
            return label;
        }
        EditText Field(string title, string? text, InputTypes type = InputTypes.ClassText)
        {
            Label(title);
            var field = new EditText(c) { InputType = type, Text = text, SaveEnabled = false,
                ImportantForAutofill = ImportantForAutofill.NoExcludeDescendants };
            field.SetSingleLine(true);
            body.AddView(field);
            inputs.Add(field);
            return field;
        }
        Button Add(string text, Action run)
        {
            var b = new Button(c) { Text = text };
            b.SetAllCaps(false);
            b.Click += (_, _) => run();
            body.AddView(b);
            inputs.Add(b);
            return b;
        }

        Label(T("坚果云请使用账号邮箱和应用密码。其他服务请填写 HTTPS WebDAV 地址。",
            "For Nutstore, use your email and app password. Other WebDAV servers require HTTPS."));
        var address = Field(T("服务器地址", "Server URL"), saved?.Address ?? Nutstore, InputTypes.ClassText | InputTypes.TextVariationUri);
        var user = Field(T("账号", "Username"), saved?.User);
        var secret = Field(T("应用密码", "App password"), saved?.Password, InputTypes.ClassText | InputTypes.TextVariationPassword);
        var folder = Field(T("远端目录", "Remote folder"), saved?.Folder ?? "JunimoGate");
        address.TextChanged += (_, _) => secret.Text = "";
        user.TextChanged += (_, _) => secret.Text = "";
        var status = Label(warning.Length > 0 ? warning :
            prefs.GetString("last", T("手动同步，先比较再确认。", "Manual sync. Review changes before applying."))!);
        var progress = new ProgressBar(c) { Visibility = ViewStates.Gone };
        body.AddView(progress);
        var life = new CancellationTokenSource();
        CancellationTokenSource? active = null;
        var stop = Add(T("取消操作", "Cancel operation"), () => active?.Cancel());
        inputs.Remove(stop);
        stop.Visibility = ViewStates.Gone;
        dialog.DismissEvent += (_, _) => life.Cancel();

        async Task Run(SyncScope? scope, bool undo = false)
        {
            if (!Exclusive.Wait(0)) { status.Text = T("同步进行中", "Sync in progress"); return; }
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(life.Token);
            active = cancel;
            cancel.CancelAfter(TimeSpan.FromMinutes(20));
            var token = cancel.Token;
            foreach (var v in inputs) v.Enabled = false;
            progress.Visibility = stop.Visibility = ViewStates.Visible;
            dialog.SetCancelable(false);
            scroll.Post(() => scroll.ScrollTo(0, Math.Max(0, status.Top - pad)));
            dialog.GetButton((int)DialogButtonType.Negative)!.Enabled = false;
            bool restart = false;
            try
            {
                var value = new DavCredentials(address.Text!.Trim(), user.Text!.Trim(), secret.Text!, folder.Text!.Trim());
                using var dav = undo ? null : new WebDavSync(value.Address, value.User, value.Password, value.Folder);
                if (dav != null)
                {
                    status.Text = T("检查连接和目录…", "Checking connection and folder…");
                    await Task.Run(() => dav.EnsureFolderAsync(token), token);
                    if (scope is null)
                    {
                        value.Save(prefs);
                        status.Text = T("连接成功，已加密保存。", "Connected. Settings saved with encryption.");
                        return;
                    }
                }
                var kind = scope!.Value;
                string label = kind == SyncScope.Saves ? T("存档", "Saves") : T("Mod 库和分组", "Mods and profiles");
                var parent = kind == SyncScope.Saves
                    ? Path.GetDirectoryName(AndroidPrivateStorage.GetGameSaveRoot(c))!
                    : AndroidPrivateStorage.GetUserDataRoot(c);
                var data = new SyncSnapshot(parent, kind);
                var syncKey = dav?.AccountKey + "-" + kind;
                var file = Path.Combine(c.CacheDir!.AbsolutePath, "dav-" + Guid.NewGuid().ToString("N") + ".zip");
                try
                {
                    // Resolve the public host gates at runtime to avoid a circular GameHost -> Android reference.
                    var running = HostMethod<Func<Context, bool>>("GameSessionRegistry", "IsGameProcessActive");
                    var acquire = HostMethod<Func<Context, CancellationToken, ValueTask<IAsyncDisposable>>>(
                        "GameLaunchRegistry", "AcquireModLibraryCoordinationAsync");
                    await using var lease = await acquire(c, token);
                    if (running(c)) { status.Text = T("请先退出游戏。", "Exit the game first."); return; }
                    data.Recover();
                    if (undo)
                    {
                        if (!data.CanUndo) { status.Text = T("暂无本地备份。", "No local backup."); return; }
                        if (await Ask(c, label, T("用上次下载前的本地备份替换当前数据？", "Replace current data with the previous local backup?"),
                            T("恢复", "Restore"), null, token) != 1) throw new OperationCanceledException();
                        await Task.Run(() => data.Commit(undo: true), token);
                        restart = true;
                        return;
                    }

                    status.Text = T("比较本地和云端…", "Comparing local and remote data…");
                    var local = await Task.Run(() => data.IdentifyAsync(parent, token), token);
                    var remote = await dav!.ReadAsync(kind, token);
                    var plan = DavHead.Compare(local.Hash, remote?.Head.Content, prefs.GetString(syncKey, null));
                    if (plan == SyncPlan.Empty) { status.Text = T("两端均无数据。", "Both sides are empty."); return; }
                    string? common = local.Hash;
                    if (kind == SyncScope.Saves && remote != null && plan != SyncPlan.Same)
                    {
                        status.Text = T("读取云端农场进度…", "Reading cloud farm progress…");
                        var comparison = new SaveSyncComparison(parent, data);
                        var changes = await Task.Run(async () =>
                        {
                            await dav.DownloadAsync(kind, remote.Head, file, token);
                            await data.ExtractAsync(file, remote.Head, token);
                            File.Delete(file);
                            return await comparison.CompareAsync(token);
                        }, token);
                        var choices = await new SaveProgressDialog(c).ChooseAsync(changes, token);
                        if (choices is null) throw new OperationCanceledException();
                        status.Text = T("正在同步所选农场…", "Syncing selected farms…");
                        common = await Task.Run(async () =>
                        {
                            await comparison.MergeAsync(choices, token);
                            var staged = new SyncSnapshot(data.Stage, kind);
                            var merged = (await staged.IdentifyAsync(data.Stage, token)).Hash ?? throw new InvalidDataException();
                            await ValidateAsync(kind, data.Stage, token);
                            if ((await data.IdentifyAsync(parent, token)).Hash != local.Hash || running(c))
                                throw new SyncChangedException();
                            if (merged != remote.Head.Content)
                            {
                                var head = await staged.PackAsync(file, merged, token);
                                await dav.UploadAsync(kind, remote, head, file, token);
                            }
                            else if ((await dav.ReadAsync(kind, token))?.Head != remote.Head)
                                throw new SyncChangedException();
                            if (merged != local.Hash)
                            {
                                if ((await data.IdentifyAsync(parent, token)).Hash != local.Hash || running(c))
                                    throw new SyncChangedException();
                                token.ThrowIfCancellationRequested();
                                data.Commit();
                            }
                            return merged;
                        }, token);
                        restart = common != local.Hash;
                    }
                    else if (plan != SyncPlan.Same)
                    {
                        var hint = plan switch
                        {
                            SyncPlan.Conflict => T("首次同步或两端都有更改，请选择保留哪一端。", "First sync or both sides changed. Choose which copy to keep."),
                            SyncPlan.Upload => T("建议上传本地数据。", "Upload recommended."),
                            _ => T("建议下载云端数据。", "Download recommended.")
                        };
                        var info = T($"本地 {local.Files} 个文件 · 云端 {remote?.Head.Files ?? 0} 个文件",
                                     $"Local {local.Files} files · Remote {remote?.Head.Files ?? 0} files");
                        if (remote != null) info += "\n" + remote.Head.Created.ToLocalTime().ToString("g") + $" · {remote.Head.Size / 1048576d:F1} MiB";
                        var note = remote == null
                            ? T("云端暂无数据，将创建首份快照。", "Create the first cloud snapshot.")
                            : T("整组替换，不合并。下载前保留一份本地备份。", "Replaces the entire set. One local backup is kept on download.");
                        if (kind == SyncScope.Mods) note += T(" Mod 可执行代码，仅下载可信来源。", " Mods run code. Only download trusted files.");
                        var choice = await Ask(c, label, $"{hint}\n\n{info}\n\n{note}",
                            local.Hash == null ? null : remote == null ? T("上传", "Upload") : T("上传覆盖云端", "Replace remote"),
                            remote == null ? null : T("下载覆盖本地", "Replace local"), token);
                        if (choice == 0) throw new OperationCanceledException();
                        if (choice == 1)
                        {
                            status.Text = T("打包并上传…", "Packing and uploading…");
                            var head = await Task.Run(async () =>
                            {
                                await ValidateAsync(kind, parent, token);
                                return await data.PackAsync(file, local.Hash!, token);
                            }, token);
                            await Task.Run(() => dav.UploadAsync(kind, remote, head, file, token), token);
                        }
                        else
                        {
                            status.Text = T("下载并校验…", "Downloading and verifying…");
                            await Task.Run(async () =>
                            {
                                await dav.DownloadAsync(kind, remote!.Head, file, token);
                                await data.ExtractAsync(file, remote.Head, token);
                                await ValidateAsync(kind, data.Stage, token);
                                if ((await dav.ReadAsync(kind, token))?.Head != remote.Head ||
                                    (await data.IdentifyAsync(parent, token)).Hash != local.Hash || running(c))
                                    throw new SyncChangedException();
                                token.ThrowIfCancellationRequested();
                                data.Commit();
                            }, token);
                            common = remote!.Head.Content;
                            restart = true;
                        }
                    }
                    var result = label + (plan == SyncPlan.Same ? T(" 已一致", " up to date") : T(" 同步完成", " synced")) +
                        " · " + DateTime.Now.ToString("g");
                    prefs.Edit()!.PutString(syncKey, common)!.PutString("last", result)!.Apply();
                    status.Text = result;
                }
                finally
                {
                    try { await Task.Run(() => { File.Delete(file); data.ClearStage(); }); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception ex)
            {
                status.Text = ex switch
                {
                    OperationCanceledException => T("已取消或超时。", "Cancelled or timed out."),
                    ArgumentException => T("检查 HTTPS 地址、账号、密码和目录。", "Check HTTPS URL, account, password and folder."),
                    SyncChangedException => T("同步期间数据已变化，请重新比较。", "Data changed during sync. Compare again."),
                    HttpRequestException e when (int?)e.StatusCode is 401 or 403 => T("请检查应用密码和目录权限。", "Check app password and folder access."),
                    HttpRequestException e => T("WebDAV 请求失败，请检查网络和地址。", "WebDAV request failed. Check network and URL.") + " " + e.StatusCode,
                    InvalidDataException or JsonException => T("数据不完整、超限或格式错误。", "Invalid, incomplete or oversized snapshot."),
                    _ => T("操作失败，请检查可用空间和文件状态。", "Operation failed. Check storage and file access.")
                };
            }
            finally
            {
                Exclusive.Release();
                active = null;
                if (dialog.IsShowing)
                {
                    foreach (var v in inputs) v.Enabled = true;
                    progress.Visibility = stop.Visibility = ViewStates.Gone;
                    dialog.SetCancelable(true);
                    dialog.GetButton((int)DialogButtonType.Negative)!.Enabled = true;
                    if (restart && ActivityOf(c) is { IsFinishing: false, IsDestroyed: false })
                    {
                        Toast.MakeText(c, T("已恢复，正在刷新启动器。", "Restored. Refreshing launcher."), ToastLength.Long)!.Show();
                        dialog.Dismiss();
                        ActivityOf(c)?.Recreate();
                    }
                }
            }
        }

        Add(T("测试连接并保存", "Test connection and save"), () => _ = Run(null));
        Add(T("同步存档", "Sync saves"), () => _ = Run(SyncScope.Saves));
        Add(T("同步 Mod 和分组", "Sync mods and profiles"), () => _ = Run(SyncScope.Mods));
        Label(T("存档按农场选择，Mod 整组替换。云端 ZIP 未加密，请只使用私人目录。", "Choose saves per farm. Mods replace the full set. Use a private folder for unencrypted ZIP files."));
        Add(T("撤销上次存档恢复", "Undo save restore"), () => _ = Run(SyncScope.Saves, true));
        Add(T("撤销上次 Mod 恢复", "Undo mod restore"), () => _ = Run(SyncScope.Mods, true));
        Add(T("清除本机连接信息", "Forget connection"), () =>
        {
            prefs.Edit()!.Clear()!.Apply();
            address.Text = Nutstore;
            user.Text = secret.Text = "";
            folder.Text = "JunimoGate";
            status.Text = T("已清除本机配置。", "Connection removed.");
        });
        dialog.Show();
    }

    private static T HostMethod<T>(string type, string method) where T : Delegate =>
        Type.GetType($"JunimoGate.GameHost.{type}, JunimoGate.GameHost", true)!.GetMethod(method)!.CreateDelegate<T>();

    private static async Task<int> Ask(Context c, string title, string message, string? upload, string? download, CancellationToken token)
    {
        var answer = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = new AlertDialog.Builder(c).SetTitle(title)!.SetMessage(message)!
            .SetNegativeButton(Text(c, "取消", "Cancel"), (_, _) => answer.TrySetResult(0))!;
        if (upload != null) builder.SetPositiveButton(upload, (_, _) => answer.TrySetResult(1));
        if (download != null) builder.SetNeutralButton(download, (_, _) => answer.TrySetResult(2));
        using var prompt = builder.Create()!;
        prompt.DismissEvent += (_, _) => answer.TrySetResult(0);
        prompt.Show();
        try { return await answer.Task.WaitAsync(token); }
        finally { prompt.Dismiss(); }
    }

    private static async Task ValidateAsync(SyncScope scope, string root, CancellationToken token)
    {
        if (scope == SyncScope.Saves)
        {
            var saves = LiveSaveGameCatalog.Read(Path.Combine(root, "Saves"));
            if (saves.Count is 0 or > 256 || saves.Any(x => x.Status != SaveGameEntryStatus.Ready) ||
                Directory.EnumerateFileSystemEntries(Path.Combine(root, "Saves")).Count() != saves.Count)
                throw new InvalidDataException();
            return;
        }
        var library = new ModLibraryRepository(Path.Combine(root, "mods"));
        var index = await library.ReadAsync(token);
        foreach (var item in index.Items)
        {
            if (!File.Exists(Path.Combine(root, "mods", item.RelativeStoragePath, "manifest.json")))
                throw new InvalidDataException();
        }
        var profileRoot = Path.Combine(root, "profiles");
        var profiles = await new ModProfileV2Repository(profileRoot).ListAsync(token);
        if (File.Exists(Path.Combine(profileRoot, "active-profile.json")))
        {
            var active = await new ActiveModProfileSelectionRepository(profileRoot).ReadAsync(token);
            if (!profiles.Any(x => x.Id == active.ActiveProfileId)) throw new InvalidDataException();
        }
    }
}
