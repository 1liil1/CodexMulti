using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace CodexMulti;

internal sealed record Completion(string ProfileId, string ThreadId, string TurnId, string Title, DateTimeOffset Finished);
internal sealed record Reminder(Profile Instance, Completion Item)
{
    public string Title => Item.Title;
    public string Time => Item.Finished.ToLocalTime().ToString(
        Item.Finished.LocalDateTime.Date == DateTime.Today ? "HH:mm" : "MM/dd HH:mm");
    public string Label => $"{Instance.Name}  ·  {Time}";
    public string Hint => $"定位 {Instance.Name}\n{Title}";
}

// Read receipts belong to Codex. Opening a window does not mark a conversation as read.
internal sealed class CompletionReader
{
    private readonly Dictionary<string, Completion[]> cached = new();

    internal Completion[] Poll((string Id, string Home)[] profiles, DateTimeOffset now)
    {
        var cutoff = now.AddHours(-24);
        var result = new List<Completion>();
        foreach (var (id, home) in profiles)
        {
            try
            {
                cached[id] = Read(id, home);
            }
            catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
            {
                // Keep the last successful snapshot while the app updates or migrates its index.
            }
            if (cached.TryGetValue(id, out var list))
                result.AddRange(list.Where(item => item.Finished > cutoff && item.Finished <= now));
        }
        return result.OrderByDescending(item => item.Finished).ToArray();
    }

    private static Completion[] Read(string profileId, string home)
    {
        if (!Directory.Exists(home)) return [];
        var state = Directory.EnumerateFiles(home, "state_*.sqlite").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        var history = Directory.EnumerateFiles(home, "thread_history_*.sqlite").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (state == null || history == null) return [];

        using var db = ActivityReader.OpenReadOnly(state);
        using var command = db.CreateCommand();
        command.CommandText = """
            SELECT t.id, COALESCE(NULLIF(t.name,''), NULLIF(t.title,''), '未命名对话')
            FROM thread_read_receipts AS receipt
            JOIN threads AS t ON t.id = receipt.thread_id
            WHERE receipt.first_unread_turn IS NOT NULL AND receipt.first_unread_turn <> ''
              AND t.archived = 0 AND (t.thread_source = 'user' OR t.thread_source IS NULL)
            """;
        using var turns = ActivityReader.OpenReadOnly(history);
        using var latest = turns.CreateCommand();
        latest.CommandText = """
            SELECT turn_id, completed_at, status FROM thread_turns
            WHERE thread_id = $thread ORDER BY rollout_ordinal DESC LIMIT 1
            """;
        var thread = latest.Parameters.Add("$thread", SqliteType.Text);
        var items = new List<Completion>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            thread.Value = rows.GetString(0);
            using var turn = latest.ExecuteReader();
            if (!turn.Read() || turn.IsDBNull(1) || turn.GetString(2) != "completed") continue;
            long time = turn.GetInt64(1);
            if (time is <= 0 or > 253402300799) continue;
            var title = rows.GetString(1).ReplaceLineEndings(" ").Trim();
            items.Add(new Completion(profileId, rows.GetString(0), turn.GetString(0),
                title[..Math.Min(120, title.Length)], DateTimeOffset.FromUnixTimeSeconds(time)));
        }
        return items.ToArray();
    }
}
