using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexMulti;

internal sealed record Completion(string ProfileId, string ThreadId, string TurnId, string Title, DateTimeOffset Finished);
internal sealed record Reminder(Profile Instance, Completion Item)
{
    // Capture the value so a late rollout append refreshes the existing reminder.
    private readonly long? firstTokenMs = Instance.Today.FirstToken.Find(Item.ThreadId, Item.TurnId);
    public string Title => Item.Title;
    public string Time => Item.Finished.ToLocalTime().ToString(
        Item.Finished.LocalDateTime.Date == DateTime.Today ? "HH:mm" : "MM/dd HH:mm");
    private string Timing => firstTokenMs is { } ms ? $"  ·  首字 {FirstTokenStats.Format(ms)}" : "";
    public string Label => $"{Instance.Name}  ·  {Time}{Timing}";
    public string Hint => $"在 {Instance.Name} 中打开此对话{Timing}\n{Title}";
}

// Only track local reminders; the desktop owns its own read receipts.
internal sealed class CompletionReader
{
    private sealed record LocalNotice(long Finished, bool Dismissed, bool ReportedUnread = false);
    private readonly string? file;
    private readonly Dictionary<string, LocalNotice> notices = new();
    private readonly HashSet<string> observedRunning = new();
    private readonly Dictionary<string, long> lastScans = new();
    private readonly Dictionary<string, Completion[]> cached = new();
    private bool dirty;

    public CompletionReader(string? root = null)
    {
        if (root == null) return;
        file = Path.Combine(root, "completion-notices.json");
        try
        {
            if (File.Exists(file))
                notices = JsonSerializer.Deserialize<Dictionary<string, LocalNotice>>(File.ReadAllText(file)) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
    }

    private static string Key(Completion item) => $"{item.ProfileId}/{item.ThreadId}/{item.TurnId}";

    internal void Dismiss(Completion item)
    {
        lock (notices)
        {
            notices[Key(item)] = new LocalNotice(item.Finished.ToUnixTimeSeconds(), true);
            dirty = true;
            Save();
        }
    }

    private void Save()
    {
        if (!dirty || file == null) return;
        Store.AtomicWrite(file, JsonSerializer.Serialize(notices));
        dirty = false;
    }

    internal Completion[] Poll((string Id, string Home)[] profiles, DateTimeOffset now, IReadOnlySet<string>? minimized = null)
    {
        var cutoff = now.AddHours(-24);
        var result = new List<Completion>();
        foreach (var (id, home) in profiles)
        {
            try
            {
                cached[id] = Read(id, home, now, minimized?.Contains(id) == true);
                lastScans[id] = now.ToUnixTimeSeconds();
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                // Keep the last successful snapshot while the app updates or migrates its index.
            }
            if (cached.TryGetValue(id, out var list))
                result.AddRange(list.Where(item => item.Finished > cutoff && item.Finished <= now));
        }
        lock (notices)
        {
            foreach (var key in notices.Where(k => k.Value.Finished <= cutoff.ToUnixTimeSeconds()).Select(k => k.Key).ToArray())
                dirty |= notices.Remove(key);
            Save();
            return result.Where(item => !notices.TryGetValue(Key(item), out var notice) || !notice.Dismissed)
                .OrderByDescending(item => item.Finished).ToArray();
        }
    }

    private Completion[] Read(string profileId, string home, DateTimeOffset now, bool minimized)
    {
        if (!Directory.Exists(home)) return [];
        var state = Directory.EnumerateFiles(home, "state_*.sqlite").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        var history = Directory.EnumerateFiles(home, "thread_history_*.sqlite").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (state == null || history == null) return [];

        using var db = ActivityReader.OpenReadOnly(state);
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT t.id, COALESCE(NULLIF(t.name,''), NULLIF(t.title,''), '未命名对话'),
                   t.rollout_path, COALESCE(receipt.first_unread_turn, '')
            FROM threads AS t LEFT JOIN thread_read_receipts AS receipt ON t.id = receipt.thread_id
            WHERE t.archived = 0 AND (t.thread_source = 'user' OR t.thread_source IS NULL)
              AND (t.updated_at >= $cutoff OR receipt.first_unread_turn IS NOT NULL)
            """;
        command.Parameters.AddWithValue("$cutoff", now.AddHours(-24).ToUnixTimeSeconds());
        using var turns = ActivityReader.OpenReadOnly(history);
        using var latest = turns.CreateCommand();
        latest.CommandText = """
            SELECT turn_id, completed_at, status FROM thread_turns
            WHERE thread_id IN ($thread, $segment)
            ORDER BY (thread_id = $segment) DESC, rollout_ordinal DESC LIMIT 1
            """;
        var thread = latest.Parameters.Add("$thread", SqliteType.Text);
        var segment = latest.Parameters.Add("$segment", SqliteType.Text);
        var items = new List<Completion>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var threadId = rows.GetString(0);
            thread.Value = threadId;
            segment.Value = SegmentId(threadId, rows.IsDBNull(2) ? "" : rows.GetString(2));
            using var turn = latest.ExecuteReader();
            if (!turn.Read()) continue;
            var key = $"{profileId}/{threadId}/{turn.GetString(0)}";
            if (turn.GetString(2) == "inProgress")
            {
                observedRunning.Add(key);
                continue;
            }
            var wasRunning = observedRunning.Remove(key);
            if (turn.IsDBNull(1) || turn.GetString(2) != "completed") continue;
            long time = turn.GetInt64(1);
            if (time <= now.AddHours(-24).ToUnixTimeSeconds() || time > now.ToUnixTimeSeconds()) continue;
            var unread = rows.GetString(3).Length > 0;
            var justFinished = wasRunning || lastScans.TryGetValue(profileId, out var last) && time >= last;
            lock (notices)
            {
                if (notices.TryGetValue(key, out var notice) && notice.Dismissed) continue;
                if ((minimized && (justFinished || unread) && notice == null) ||
                    (unread && notice is { ReportedUnread: false }))
                {
                    notices[key] = new LocalNotice(time, false, unread);
                    dirty = true;
                }
                if (!minimized && !unread && notice is { ReportedUnread: true } && notices.Remove(key)) dirty = true;
                if (!unread && !notices.ContainsKey(key)) continue;
            }
            var title = rows.GetString(1).ReplaceLineEndings(" ").Trim();
            items.Add(new Completion(profileId, rows.GetString(0), turn.GetString(0),
                title[..Math.Min(120, title.Length)], DateTimeOffset.FromUnixTimeSeconds(time)));
        }
        return items.ToArray();
    }

    internal static string SegmentId(string threadId, string path)
    {
        // Continued rollouts are named ...-<conversation>_<segment>.jsonl.
        // Receipts use the conversation ID, but turn history may use the segment ID.
        var stem = Path.GetFileNameWithoutExtension(path);
        int suffix = stem.LastIndexOf('_');
        if (suffix > 0 && stem[..suffix].EndsWith("-" + threadId, StringComparison.OrdinalIgnoreCase) &&
            Guid.TryParseExact(stem[(suffix + 1)..], "D", out var segment)) return segment.ToString("D");
        return threadId;
    }
}
