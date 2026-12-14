using Android.App;
using Android.Content;
using Android.Graphics.Drawables;
using Android.Views;
using Android.Widget;
using JunimoGate.Core;
using Color = Android.Graphics.Color;

namespace JunimoGate.Android;

internal sealed class SaveProgressDialog(Context context)
{
    private readonly bool zh = context.Resources?.Configuration?.Locales?.Get(0)?.Language == "zh";
    private readonly float density = context.Resources!.DisplayMetrics!.Density;
    private string T(string cn, string en) => zh ? cn : en;
    private int Dp(int value) => (int)(density * value);

    private TextView Label(LinearLayout layout, string text, int size, bool bold = false)
    {
        var label = new TextView(context) { Text = text, TextSize = size };
        if (bold) label.SetTypeface(label.Typeface, global::Android.Graphics.TypefaceStyle.Bold);
        label.SetPadding(0, Dp(3), 0, Dp(3));
        layout.AddView(label);
        return label;
    }

    private string Describe(LiveSaveGameEntry save)
    {
        var m = save.Metadata;
        string[] seasons = zh ? ["春", "夏", "秋", "冬"] : ["Spring", "Summer", "Fall", "Winter"];
        var date = SaveDifference.DayNumber(m) == null ? T("日期未知", "Date unknown") :
            T($"第 {m.Year} 年 · {seasons[m.Season!.Value]} {m.Day} 日", $"Year {m.Year} · {seasons[m.Season.Value]} {m.Day}");
        var duration = m.PlayTime is { } time
            ? T($"{(long)time.TotalHours} 小时 {time.Minutes} 分", $"{(long)time.TotalHours}h {time.Minutes}m")
            : T("时长未知", "Time unknown");
        return $"{date}\n{m.PlayerName ?? "—"} · {duration}\n{m.FarmName ?? "—"} · {m.GameVersion ?? "—"}";
    }

    public async Task<List<string>?> ChooseAsync(IReadOnlyList<SaveDifference> changes, CancellationToken token)
    {
        var result = new TaskCompletionSource<List<string>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var body = new LinearLayout(context) { Orientation = Orientation.Vertical };
        body.SetPadding(Dp(20), Dp(6), Dp(20), Dp(12));
        var scroll = new ScrollView(context);
        scroll.AddView(body);
        var local = new List<string>();
        var decisions = new List<(string Slot, RadioGroup Group, int LocalId)>();
        Label(body, T("按游戏日期比较，时长仅供参考。仅一端有的农场会保留。确认后两端同步为所选版本。",
            "Compare in-game dates. One-sided farms are kept. Your choices update both devices via WebDAV."), 14);
        var summary = Label(body, "", 14, true);
        using var dialog = new AlertDialog.Builder(context).SetTitle(T("选择农场进度", "Choose farm progress"))!
            .SetView(scroll)!.SetNegativeButton(T("取消", "Cancel"), (_, _) => result.TrySetResult(null))!
            .SetPositiveButton(T("同步所选", "Sync selected"), (_, _) =>
            {
                local.AddRange(decisions.Where(x => x.Group.CheckedRadioButtonId == x.LocalId).Select(x => x.Slot));
                result.TrySetResult(local);
            })!.Create()!;

        void Update()
        {
            int remaining = decisions.Count(x => x.Group.CheckedRadioButtonId == -1);
            summary.Text = T($"共 {changes.Count} 个农场有变化 · 还需选择 {remaining} 个",
                             $"{changes.Count} changed · {remaining} undecided");
            if (dialog.IsShowing) dialog.GetButton((int)DialogButtonType.Positive)!.Enabled = remaining == 0;
        }

        foreach (var row in changes.OrderByDescending(x => x.Local != null && x.Remote != null))
        {
            var card = new LinearLayout(context) { Orientation = Orientation.Vertical };
            card.SetPadding(Dp(12), Dp(10), Dp(12), Dp(10));
            var shape = new GradientDrawable();
            shape.SetColor(Color.Argb(18, 83, 148, 92));
            shape.SetCornerRadius(Dp(14));
            shape.SetStroke(Dp(1), Color.Argb(80, 83, 148, 92));
            card.Background = shape;
            body.AddView(card, new LinearLayout.LayoutParams(-1, -2) { TopMargin = Dp(10) });
            Label(card, (row.Local ?? row.Remote)!.Metadata.FarmName ?? row.Slot, 18, true);
            Label(card, row.Slot, 12);
            if (row.Local == null || row.Remote == null)
            {
                if (row.Local != null) local.Add(row.Slot);
                Label(card, row.Local != null ? T("仅本地 · 将上传", "Local only · Upload") :
                    T("仅云端 · 将下载", "Cloud only · Download"), 15, true);
                Label(card, Describe((row.Local ?? row.Remote)!), 14);
                continue;
            }

            var gap = row.DaysAhead;
            Label(card, gap switch
            {
                null => T("日期不全 · 请手动选择", "Missing dates · Choose manually"),
                0 => T("同一天，内容不同 · 请确认", "Same day, different data"),
                > 0 => T($"本地领先 {gap} 天", $"Local ahead by {gap} days"),
                _ => T($"云端领先 {-gap} 天", $"Cloud ahead by {-gap} days")
            }, 15, true);
            var group = new RadioGroup(context) { Orientation = Orientation.Vertical };
            card.AddView(group);
            int Option(string side, LiveSaveGameEntry save, bool ahead)
            {
                var radio = new RadioButton(context) { Id = View.GenerateViewId(), TextSize = 14,
                    Text = side + (ahead ? T(" · 日期较新", " · Later date") : "") + "\n" + Describe(save) };
                radio.SetPadding(Dp(6), Dp(8), Dp(2), Dp(8));
                group.AddView(radio);
                return radio.Id;
            }
            int id = Option(T("本地", "Local"), row.Local, gap > 0);
            Option(T("云端", "Cloud"), row.Remote, gap < 0);
            decisions.Add((row.Slot, group, id));
            group.CheckedChange += (_, _) => Update();
        }
        dialog.DismissEvent += (_, _) => result.TrySetResult(null);
        dialog.Show();
        Update();
        try { return await result.Task.WaitAsync(token); }
        finally { dialog.Dismiss(); }
    }
}
