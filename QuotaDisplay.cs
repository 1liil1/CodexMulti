using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;

namespace CodexMulti;

public sealed record QuotaLine(string Label, string Amount, string Color, double? Percent = null)
{
    public bool Meter => Percent.HasValue;
    public string Text => string.IsNullOrEmpty(Label) ? Amount : $"{Label} {Amount}";
}

public sealed class QuotaDisplay
{
    private const string Muted = "#A2A7B7";
    private static string Color(int level) => level switch { 2 => "#FF939D", 1 => "#FFD084", _ => "#6DDFC2" };
    private static string Money(decimal amount) => "$" + amount.ToString("0.00", CultureInfo.InvariantCulture);

    public string Hint { get; }
    public IReadOnlyList<QuotaLine> Lines { get; } = [];
    public IReadOnlyList<QuotaLine> Compact { get; } = [];
    public string Short { get; } = "";
    public string Accent { get; } = Muted;
    public bool Show => Compact.Count > 0;
    internal int Level { get; }
    internal bool Stale { get; }

    internal QuotaDisplay(string message, string? help = null)
    {
        Lines = [new("", message, Muted)];
        Hint = help ?? message;
    }

    internal QuotaDisplay(QuotaSnapshot data, DateTimeOffset now, string? error = null)
    {
        var lines = new List<QuotaLine>();
        var details = new List<string>();
        var limits = data.Limits;
        var lowest = limits.MinBy(l => l.Remaining);
        var expired = limits.Any(l => l.Reset <= now);
        bool stale = error != null || expired || now - data.At > TimeSpan.FromMinutes(7);
        Stale = stale;
        if (stale) details.Add($"上次数据 · {error ?? (expired ? "已到重置时间" : "等待刷新")}");
        if (lowest != null)
        {
            Level = stale ? 0 : limits.Max(l => l.Level);
            Accent = stale ? Muted : Color(Level);
            Short = stale ? "待刷新" : data.Personal ? $"余 {lowest.Amount}" :
                $"{lowest.Mark}{Money(Math.Max(0, lowest.Remaining))}";
            if (!stale) details.Add(data.Personal ? "ChatGPT · 剩余额度" : $"预计可用 {Short}   ·   取已知限制中的最低金额");
            foreach (var limit in limits)
            {
                var value = limit.Amount;
                var text = $"{limit.Label}  {value}";
                if (!data.Personal && limit.Limit is { } cap)
                    text += $"   ·   剩余 {Money(limit.Remaining)} / {Money(cap)}";
                if (limit.Reset is { } reset)
                {
                    var left = reset - now;
                    var countdown = left <= TimeSpan.Zero ? "待刷新" :
                        left.TotalDays >= 1 ? $"{left.Days} 天 {left.Hours} 小时" :
                        left.TotalHours >= 1 ? $"{left.Hours} 小时 {left.Minutes} 分" : $"{Math.Ceiling(left.TotalMinutes)} 分钟";
                    text += $"\n    {reset.ToLocalTime():MM/dd HH:mm} 重置   ·   {countdown}";
                }
                details.Add(text);
                lines.Add(new(limit.Label, value, stale ? Muted : Color(limit.Level),
                    limit.Percent is { } percent ? (double)percent : null));
            }
            if (lines.Count > 2)
            {
                // Preserve the binding constraint in narrow rows. The tooltip includes every limit.
                var second = limits.IndexOf(lowest);
                lines = [lines[0], lines[second > 0 ? second : 1]];
            }
        }
        if (data.Today is { } today) details.Add($"本 Key 今日消费   {Money(today)}");
        if (data.Week is { } week) details.Add($"本周消费   {Money(week)}");
        if (lines.Count == 0)
        {
            lines.Add(new("今日用", data.Today is { } cost ? Money(cost) : "—", Muted));
            lines.Add(new("本周用", data.Week is { } sum ? Money(sum) : "—", Muted));
        }
        if (data.Note != null) details.Add(data.Note);
        details.Add($"更新于 {data.At.ToLocalTime():MM/dd HH:mm}   ·   每 5 分钟刷新");
        Hint = string.Join("\n", details);
        Compact = stale ? [new("", "上次额度 · 待刷新", Muted)] : lines;
        if (stale) lines = [new("", "待刷新 · 上次数据", Muted), lines[0]];
        Lines = lines;
    }
}

public sealed partial class Profile
{
    private QuotaDisplay quota = new("待查询");
    [JsonIgnore] public QuotaDisplay Quota { get => quota; internal set { quota = value; Notify(); } }
}
