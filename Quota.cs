using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;

namespace CodexMulti;

// The money unit for API limits is USD. Personal limits use 100 as their scale.
internal sealed record QuotaLimit(string Label, decimal Remaining, decimal? Limit = null,
    DateTimeOffset? Reset = null, bool Estimated = false)
{
    public decimal? Percent => Limit is > 0 ? Math.Clamp(Remaining, 0, Limit.Value) / Limit.Value * 100 : null;
    public int Level => (Percent ?? Remaining) switch { < 10 => 2, < 30 => 1, _ => 0 };
    public string Mark => Estimated ? "≈" : "";
    public string Amount => Percent is { } pct ? Mark + (pct is > 0 and < 1 ? "<1%" : $"{Math.Floor(pct)}%")
        : "$" + Remaining.ToString("0.00", CultureInfo.InvariantCulture);
}

internal sealed record QuotaSnapshot(DateTimeOffset At, bool Personal, List<QuotaLimit> Limits,
    decimal? Today = null, decimal? Week = null, string? Note = null);

internal static class QuotaParser
{
    public static decimal? ParseLimit(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (decimal.TryParse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var value)
            && value is > 0 and <= 999999999 && decimal.Round(value, 2) == value) return value;
        throw new InvalidOperationException("周上限请留空或输入大于零的美元金额，最多两位小数。");
    }

    private static decimal? Number(JsonNode? node)
    {
        if (node is JsonValue v && decimal.TryParse(v.ToString(), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var value) && value is >= -1000000000000m and <= 1000000000000m)
            return value;
        return null;
    }

    private static DateTimeOffset? Time(JsonNode? node)
    {
        if (Number(node) is > 0 and < 253402300800m and var seconds)
            return DateTimeOffset.FromUnixTimeSeconds((long)seconds);
        if (node is JsonValue && DateTimeOffset.TryParse(node.ToString(), CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var stamp)) return stamp;
        return null;
    }

    public static QuotaSnapshot? Personal(JsonObject response, DateTimeOffset now)
    {
        var result = new List<QuotaLimit>();
        var limits = response["rateLimitsByLimitId"]?["codex"] ?? response["rateLimits"];
        foreach (var key in new[] { "primary", "secondary" })
        {
            if (limits?[key] is not JsonObject window || Number(window["usedPercent"]) is not { } used || used < 0) continue;
            var label = Number(window["windowDurationMins"]) switch
            {
                300 => "5 小时", 10080 => "每周", 1440 => "每日",
                { } m when m > 0 => $"{m} 分", _ => key == "primary" ? "主要" : "次要"
            };
            result.Add(new(label, Math.Max(0, 100 - used), 100, Time(window["resetsAt"])));
        }
        return result.Count == 0 ? null : new(now, true, result);
    }

    private static DateTime Monday(DateTimeOffset now)
    {
        var date = now.LocalDateTime.Date;
        return date.AddDays(-(((int)date.DayOfWeek + 6) % 7));
    }

    private static decimal? WeeklyCost(JsonArray? days, DateTimeOffset now, decimal? today)
    {
        if (days == null) return null;
        var until = now.LocalDateTime.Date;
        var start = Monday(now);
        var costs = new Dictionary<DateTime, decimal>();
        foreach (var item in days)
        {
            if (item is not JsonObject day || !DateTime.TryParseExact(day["date"]?.ToString(), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return null;
            if (date < start || date > until) continue;
            if (Number(day["actual_cost"] ?? day["cost"]) is not { } cost || cost < 0 ||
                !costs.TryAdd(date, cost)) return null;
        }
        // Inactive days are omitted. Today's aggregate may arrive before the per-day series.
        if (today >= 0) costs[until] = Math.Max(today.Value, costs.GetValueOrDefault(until));
        return costs.Count > 0 || days.Count > 0 ? costs.Values.Sum() : null;
    }

    public static QuotaSnapshot? Api(JsonObject data, decimal? customLimit, DateTimeOffset now)
    {
        if (string.Equals(data["isValid"]?.ToString(), "false", StringComparison.OrdinalIgnoreCase) || data["error"] != null ||
            data["unit"] is { } unit && !unit.ToString().Equals("USD", StringComparison.OrdinalIgnoreCase)) return null;
        var limits = new List<QuotaLimit>();
        var today = Number(data["usage"]?["today"]?["actual_cost"] ?? data["usage"]?["today"]?["cost"]);
        var week = WeeklyCost(data["daily_usage"] as JsonArray, now, today);
        var sub = data["subscription"] as JsonObject;
        var nativeWeek = Number(sub?["weekly_limit_usd"]);
        if (nativeWeek > 0 && Number(sub?["weekly_usage_usd"]) is >= 0 and var used)
        {
            week = used;
            limits.Add(new("每周", Math.Max(0, nativeWeek.Value - used), nativeWeek,
                Time(sub?["weekly_window_start"])?.AddDays(7)));
        }
        if (Number(data["balance"]) is { } balance) limits.Add(new("钱包", balance));
        foreach (var (field, label) in new[] { ("daily", "每日"), ("monthly", "每月") })
            if (Number(sub?[field + "_limit_usd"]) is > 0 and var cap &&
                Number(sub?[field + "_usage_usd"]) is >= 0 and var spent)
                limits.Add(new(label, Math.Max(0, cap - spent), cap));
        if (data["quota"] is JsonObject quota && Number(quota["limit"]) is > 0 and var total)
        {
            var left = Number(quota["remaining"]) ?? total - Number(quota["used"]);
            if (left.HasValue) limits.Add(new("Key", Math.Max(0, left.Value), total));
        }
        if (data["rate_limits"] is JsonArray windows)
        {
            foreach (var window in windows.OfType<JsonObject>())
            {
                var label = window["window"]?.ToString() switch { "5h" => "5 小时", "1d" => "每日", "7d" => "7 天", _ => null };
                if (label != null && Number(window["limit"]) is > 0 and var cap &&
                    (Number(window["remaining"]) ?? cap - Number(window["used"])) is { } left)
                    limits.Add(new(label, Math.Max(0, left), cap, Time(window["reset_at"] ?? window["resets_at"])));
            }
        }
        bool hasWeek = limits.Any(l => l.Label is "每周" or "7 天");
        if (!hasWeek && customLimit > 0 && week.HasValue)
            limits.Insert(0, new("每周", Math.Max(0, customLimit.Value - week.Value), customLimit,
                new DateTimeOffset(Monday(now).AddDays(7)), true));
        if (Number(data["remaining"]) is { } remaining &&
            (limits.All(x => x.Estimated) || limits.Where(x => !x.Estimated).Min(x => x.Remaining) > remaining))
            limits.Add(new("可用", remaining));
        if (limits.Count == 0 && today == null && week == null) return null;
        var note = limits.Any(l => l.Estimated) ? "按自定义上限和本 Key 自周一零点起的消费估算，其他 Key 的消费未计入。" :
            !hasWeek && customLimit > 0 && week == null ? "服务未提供本周明细，无法估算周剩余。" :
            !hasWeek && week != null ? "可在编辑实例中填写自定义周上限。" : null;
        return new(now, false, limits, today, week, note);
    }
}
