using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace CodexMulti;

internal readonly record struct ActiveSpan(DateTimeOffset Start, DateTimeOffset End);
internal readonly record struct FirstTokenSample(string TurnKey, DateTimeOffset Finished, long Milliseconds);

internal sealed class FirstTokenStats
{
    public FirstTokenSample[] Samples { get; }
    public double? MeanMs { get; }
    public string Average => MeanMs is { } mean ? Format(mean) : "—";
    public string Hint { get; }

    public FirstTokenStats(IEnumerable<FirstTokenSample> samples)
    {
        Samples = samples.ToArray();
        if (Samples.Length == 0)
        {
            Hint = "今天暂无首字耗时记录。回合完成后，Codex 上报的首个 token 耗时才会计入。";
            return;
        }
        var times = Samples.Select(s => s.Milliseconds).Order().ToArray();
        MeanMs = times.Average();
        var median = (times[(times.Length - 1) / 2] + (double)times[times.Length / 2]) / 2;
        var p95 = times[(int)Math.Ceiling(times.Length * 0.95) - 1];
        var latest = Samples.MaxBy(s => s.Finished);
        Hint = $"今日平均首字耗时 {Average}   ·   {times.Length} 轮\n" +
            $"中位数 {Format(median)}   ·   P95 {Format(p95)}\n" +
            $"最近一轮 {Format(latest.Milliseconds)}   ·   {latest.Finished.ToLocalTime():HH:mm}\n" +
            "仅统计今天完成且有首个 token 耗时记录的回合。";
    }

    public long? Find(string threadId, string turnId)
    {
        var key = $"{threadId}/{turnId}";
        foreach (var sample in Samples)
            if (sample.TurnKey == key) return sample.Milliseconds;
        return null;
    }

    public static string Format(double ms) => ms < 1000
        ? ms.ToString("0", CultureInfo.InvariantCulture) + " ms"
        : (ms / 1000).ToString("0.00", CultureInfo.InvariantCulture) + " 秒";
}

// Keep only counters and time ranges. The session log can rotate between turns of one thread.
internal sealed class DailyTurn(string id, DateTimeOffset start)
{
    public string Id { get; } = id;
    public DateTimeOffset Start { get; } = start;
    public DateTimeOffset LastSample { get; private set; } = start;
    public DateTimeOffset? End { get; set; }
    public long Output { get; private set; }
    public long InputTokens { get; private set; }
    public long TotalTokens { get; private set; }
    public long[] Hourly { get; } = new long[24];

    public void AddBatch(DateTimeOffset from, DateTimeOffset to, long tokens, DateTimeOffset midnight)
    {
        if (to < midnight || to < from) return;
        // A batch straddling midnight contributes only its estimated share for this day.
        if (from < midnight)
        {
            tokens = (long)Math.Round(tokens * ((to - midnight).TotalSeconds / (to - from).TotalSeconds));
        }
        if (tokens <= 0) return;
        Output += tokens;
        Hourly[to.ToLocalTime().Hour] += tokens;
        LastSample = to;
    }

    public void AddUsage(DateTimeOffset from, DateTimeOffset to, long totalTokens, long inputTokens, DateTimeOffset midnight)
    {
        if (to < midnight || to < from) return;
        double share = from < midnight && to > from
            ? (to - midnight).TotalSeconds / (to - from).TotalSeconds : 1;
        TotalTokens += Math.Max(0, (long)Math.Round(totalTokens * share));
        InputTokens += Math.Max(0, (long)Math.Round(inputTokens * share));
    }
}

internal sealed class DailyUsage
{
    public static readonly DailyUsage Empty = new();
    private readonly List<ActiveSpan> spans = new();
    public long[] Hourly { get; } = new long[24];
    public long Output { get; private set; }
    public long InputTokens { get; private set; }
    public long TotalTokens { get; private set; }
    public FirstTokenStats FirstToken { get; private init; } = new([]);
    public int Turns { get; private set; }
    public TimeSpan ActiveTime { get; private set; }
    public double Rate => Output / Math.Max(1, ActiveTime.TotalSeconds);
    public string Speed => Output == 0 ? "—" : Rate.ToString("N1", CultureInfo.InvariantCulture);
    public string Tokens => Output.ToString("N0", CultureInfo.InvariantCulture);
    public string Total => TotalTokens.ToString("N0", CultureInfo.InvariantCulture);
    public string Duration => ActiveTime.TotalHours >= 1
        ? $"{(int)ActiveTime.TotalHours} 小时 {ActiveTime.Minutes:00} 分"
        : ActiveTime.TotalMinutes >= 1 ? $"{ActiveTime.Minutes} 分 {ActiveTime.Seconds:00} 秒"
        : $"{(int)ActiveTime.TotalSeconds} 秒";

    public static DailyUsage ForInstance(IEnumerable<DailyTurn> turns, IEnumerable<FirstTokenSample> firstTokens,
        DateTimeOffset midnight, DateTimeOffset now)
    {
        var usage = new DailyUsage
        {
            FirstToken = new(firstTokens.Where(s => s.Finished >= midnight && s.Finished <= now)
                .DistinctBy(s => s.TurnKey))
        };
        // Replayed copies of a turn in a rotated file must count only once.
        foreach (var group in turns.GroupBy(turn => turn.Id))
        {
            var turn = group.MaxBy(t => t.Output)!;
            if (turn.Output == 0 && turn.InputTokens == 0 && turn.TotalTokens == 0) continue;
            var start = turn.Start < midnight ? midnight : turn.Start;
            var end = turn.End ?? turn.LastSample;
            if (end > now) end = now;
            if (end < start) continue;
            usage.spans.Add(new ActiveSpan(start, end));
            usage.Output += turn.Output;
            usage.InputTokens += turn.InputTokens;
            usage.TotalTokens += turn.TotalTokens > 0 ? turn.TotalTokens : turn.Output;
            usage.Turns++;
            usage.AddHours(turn.Hourly);
        }
        usage.MergeTime();
        return usage;
    }

    public static DailyUsage Combine(IEnumerable<DailyUsage> instances)
    {
        var all = instances.ToArray();
        // Pool individual turns so each has the same weight regardless of instance activity.
        var usage = new DailyUsage { FirstToken = new(all.SelectMany(i => i.FirstToken.Samples)) };
        foreach (var instance in all)
        {
            usage.Output += instance.Output;
            usage.InputTokens += instance.InputTokens;
            usage.TotalTokens += instance.TotalTokens;
            usage.Turns += instance.Turns;
            usage.spans.AddRange(instance.spans);
            usage.AddHours(instance.Hourly);
        }
        usage.MergeTime();
        return usage;
    }

    private void AddHours(long[] hours)
    {
        for (int i = 0; i < Hourly.Length; i++) Hourly[i] += hours[i];
    }

    private void MergeTime()
    {
        // Aggregate throughput uses wall time during which at least one turn was active.
        var end = DateTimeOffset.MinValue;
        foreach (var span in spans.OrderBy(s => s.Start))
        {
            if (span.End <= end) continue;
            ActiveTime += span.End - (span.Start > end ? span.Start : end);
            end = span.End;
        }
    }
}
