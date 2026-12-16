using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace CodexMulti;

internal readonly record struct ActiveSpan(DateTimeOffset Start, DateTimeOffset End);

// Keep only counters and time ranges. The session log can rotate between turns of one thread.
internal sealed class DailyTurn(string id, DateTimeOffset start)
{
    public string Id { get; } = id;
    public DateTimeOffset Start { get; } = start;
    public DateTimeOffset LastSample { get; private set; } = start;
    public DateTimeOffset? End { get; set; }
    public long Output { get; private set; }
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
}

internal sealed class DailyUsage
{
    public static readonly DailyUsage Empty = new();
    private readonly List<ActiveSpan> spans = new();
    public long[] Hourly { get; } = new long[24];
    public long Output { get; private set; }
    public int Turns { get; private set; }
    public TimeSpan ActiveTime { get; private set; }
    public double Rate => Output / Math.Max(1, ActiveTime.TotalSeconds);
    public string Speed => Output == 0 ? "—" : Rate.ToString("N1", CultureInfo.InvariantCulture);
    public string Tokens => Output.ToString("N0", CultureInfo.InvariantCulture);
    public string Duration => ActiveTime.TotalHours >= 1
        ? $"{(int)ActiveTime.TotalHours} 小时 {ActiveTime.Minutes:00} 分"
        : ActiveTime.TotalMinutes >= 1 ? $"{ActiveTime.Minutes} 分 {ActiveTime.Seconds:00} 秒"
        : $"{(int)ActiveTime.TotalSeconds} 秒";

    public static DailyUsage ForInstance(IEnumerable<DailyTurn> turns, DateTimeOffset midnight, DateTimeOffset now)
    {
        var usage = new DailyUsage();
        // Replayed copies of a turn in a rotated file must count only once.
        foreach (var group in turns.GroupBy(turn => turn.Id))
        {
            var turn = group.MaxBy(t => t.Output)!;
            if (turn.Output == 0) continue;
            var start = turn.Start < midnight ? midnight : turn.Start;
            var end = turn.End ?? turn.LastSample;
            if (end > now) end = now;
            if (end < start) continue;
            usage.spans.Add(new ActiveSpan(start, end));
            usage.Output += turn.Output;
            usage.Turns++;
            usage.AddHours(turn.Hourly);
        }
        usage.MergeTime();
        return usage;
    }

    public static DailyUsage Combine(IEnumerable<DailyUsage> instances)
    {
        var usage = new DailyUsage();
        foreach (var instance in instances)
        {
            usage.Output += instance.Output;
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
