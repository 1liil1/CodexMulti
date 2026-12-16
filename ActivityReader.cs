using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CodexMulti;

internal sealed record ThreadRate(string Id, string Title, string Model, bool IsCli, double Rate, long Output, bool HasSample);
internal sealed record InstanceActivity(string Id, ThreadRate[] Threads, bool Unavailable = false)
{
    public double Rate => Threads.Sum(row => row.Rate);
}

// Accumulate only the current turn. An output count already includes any reasoning tokens.
internal sealed class TurnMeter
{
    private sealed record Interval(DateTimeOffset From, DateTimeOffset To, long Tokens);
    private readonly Queue<Interval> intervals = new();
    private DateTimeOffset started;
    private DateTimeOffset previous;
    private long? cumulative;
    private string? turnId;
    public bool Running { get; private set; }
    public long Output { get; private set; }
    public bool Sampled { get; private set; }
    public DateTimeOffset LastEvent { get; private set; }

    public void Accept(JsonElement entry)
    {
        if (!entry.TryGetProperty("type", out var kind) || !kind.ValueEquals("event_msg") ||
            !entry.TryGetProperty("payload", out var payload) || !payload.TryGetProperty("type", out var action) ||
            !entry.TryGetProperty("timestamp", out var time) || !time.TryGetDateTimeOffset(out var at)) return;

        var id = payload.TryGetProperty("turn_id", out var tid) ? tid.GetString() : null;
        LastEvent = at;
        switch (action.GetString())
        {
            case "task_started":
            case "turn_started":
                if (Running && id != null && turnId == id) break;
                intervals.Clear();
                started = previous = at;
                Running = true;
                Sampled = false;
                Output = 0;
                turnId = id;
                break;
            case "task_complete":
            case "turn_complete":
            case "turn_aborted":
            case "task_aborted":
            case "turn_failed":
                if (id == null || turnId == null || id == turnId) Running = false;
                break;
            case "token_count":
                if (!payload.TryGetProperty("info", out var info) || info.ValueKind != JsonValueKind.Object) return;
                var total = Tokens(info, "total_token_usage");
                var last = Tokens(info, "last_token_usage");
                var delta = cumulative.HasValue && total >= cumulative ? total - cumulative : last;
                cumulative = total;
                if (!Running || delta is not > 0 || at < previous) break;
                intervals.Enqueue(new Interval(previous, at, delta.Value));
                Output += delta.Value;
                previous = at;
                Sampled = true;
                break;
        }
    }

    private static long? Tokens(JsonElement info, string key)
    {
        if (info.TryGetProperty(key, out var usage) && usage.ValueKind == JsonValueKind.Object &&
            usage.TryGetProperty("output_tokens", out var value) && value.TryGetInt64(out var tokens) && tokens >= 0)
            return tokens;
        return null;
    }

    public double Rate(DateTimeOffset now)
    {
        if (!Running || !Sampled) return 0;
        var cutoff = now.AddSeconds(-60);
        while (intervals.TryPeek(out var first) && first.To <= cutoff) intervals.Dequeue();
        double tokens = 0;
        foreach (var interval in intervals)
        {
            // The log reports usage in batches. Prorate the batch crossing the rolling window.
            var fraction = interval.From >= cutoff ? 1 :
                (interval.To - cutoff).TotalSeconds / (interval.To - interval.From).TotalSeconds;
            tokens += fraction * interval.Tokens;
        }
        return tokens / Math.Clamp((now - started).TotalSeconds, 1, 60);
    }
}

internal sealed class ActivityReader
{
    private sealed class Session
    {
        public required string Id;
        public required string FilePath;
        public required string Title;
        public string Model = "";
        public bool Cli;
        public long Offset;
        public TurnMeter Meter = new();
        public DateTimeOffset TitleRead;

        public void ReadChanges()
        {
            using var file = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length == Offset) return;
            if (file.Length < Offset)
            {
                Offset = 0;
                Meter = new TurnMeter();
            }
            file.Position = Offset;
            using var reader = new StreamReader(file, Encoding.UTF8, false, 65536);
            while (reader.ReadLine() is { } line)
            {
                // The last record may be in the middle of an append. Only advance to a committed newline.
                if (!line.AsSpan(0, Math.Min(line.Length, 180)).Contains("\"event_msg\"", StringComparison.Ordinal)) continue;
                try
                {
                    using var json = JsonDocument.Parse(line);
                    Meter.Accept(json.RootElement);
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException) { }
            }
            var end = file.Position;
            if (end > 0)
            {
                file.Position = end - 1;
                if (file.ReadByte() != '\n')
                {
                    // Retry only the unfinished line on the next poll.
                    var bytes = new byte[4096];
                    while (end > Offset)
                    {
                        var length = (int)Math.Min(bytes.Length, end - Offset);
                        file.Position = end - length;
                        file.ReadExactly(bytes, 0, length);
                        var newline = Array.LastIndexOf(bytes, (byte)'\n', length - 1, length);
                        end -= length;
                        if (newline >= 0) { end += newline + 1; break; }
                    }
                }
            }
            Offset = end;
        }
    }

    private readonly Dictionary<string, Session> sessions = new(StringComparer.OrdinalIgnoreCase);
    private static readonly EnumerationOptions FileOptions = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint
    };

    public InstanceActivity[] Poll((string Id, string Home)[] profiles, DateTimeOffset now)
    {
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var snapshots = new List<InstanceActivity>();
        foreach (var profile in profiles)
        {
            try { snapshots.Add(ReadInstance(profile.Id, profile.Home, now, keep)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                snapshots.Add(new InstanceActivity(profile.Id, [], true));
            }
        }
        foreach (var key in sessions.Keys.Where(key => !keep.Contains(key)).ToList()) sessions.Remove(key);
        return snapshots.ToArray();
    }

    private InstanceActivity ReadInstance(string id, string home, DateTimeOffset now, HashSet<string> keep)
    {
        var folder = Path.Combine(home, "sessions");
        if (!Directory.Exists(folder)) return new InstanceActivity(id, []);
        var locks = Path.Combine(home, "thread-writer-locks");
        var writers = Directory.Exists(locks)
            ? Directory.EnumerateFiles(locks, "*.lock").Select(Path.GetFileNameWithoutExtension).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string?>();
        var rows = new Dictionary<string, ThreadRate>();
        var unavailable = false;
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("rollout-*.jsonl", FileOptions))
        {
            var path = file.FullName;
            if (!sessions.TryGetValue(path, out var session))
            {
                if (file.LastWriteTimeUtc < now.UtcDateTime.AddMinutes(-10) &&
                    !writers.Any(writer => writer?.Length == 36 && file.Name.Contains(writer, StringComparison.OrdinalIgnoreCase))) continue;
                session = NewSession(path);
                if (session == null) continue;
                sessions[path] = session;
                ReadMetadata(home, session, now, true);
            }
            if (file.LastWriteTimeUtc < now.UtcDateTime.AddMinutes(-10) && !writers.Contains(session.Id) &&
                !session.Meter.Running && file.Length == session.Offset) continue;
            keep.Add(path);
            try
            {
                session.ReadChanges();
                var meter = session.Meter;
                if (!meter.Running || now - meter.LastEvent > TimeSpan.FromMinutes(10)) continue;
                if (now - session.TitleRead > TimeSpan.FromSeconds(20)) ReadMetadata(home, session, now, false);
                rows[session.Id] = new ThreadRate(session.Id, session.Title, session.Model, session.Cli,
                    meter.Rate(now), meter.Output, meter.Sampled);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { unavailable = true; }
        }
        return new InstanceActivity(id, rows.Values.ToArray(), unavailable);
    }

    private static Session? NewSession(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            if (reader.ReadLine() is not { } first) return null;
            using var json = JsonDocument.Parse(first);
            var payload = json.RootElement.GetProperty("payload");
            if (!Guid.TryParse(payload.GetProperty("id").GetString(), out var id)) return null;
            var cli = payload.TryGetProperty("source", out var source) && source.ToString() == "cli";
            return new Session { Id = id.ToString(), FilePath = path, Title = "对话 " + id.ToString()[..8], Cli = cli };
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static SqliteConnection OpenReadOnly(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
        }.ToString());
        try
        {
            db.Open();
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static void ReadMetadata(string home, Session session, DateTimeOffset now, bool first)
    {
        session.TitleRead = now;
        var state = Directory.EnumerateFiles(home, "state_*.sqlite").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
        if (state == null) return;
        try
        {
            using var db = OpenReadOnly(state);
            using var command = db.CreateCommand();
            command.CommandText = "SELECT COALESCE(NULLIF(name,''),title),model,source,rollout_path FROM threads WHERE id=$id";
            command.Parameters.AddWithValue("$id", session.Id);
            using var reader = command.ExecuteReader();
            if (!reader.Read()) return;
            if (!reader.IsDBNull(0))
            {
                string title = reader.GetString(0).ReplaceLineEndings(" ").Trim();
                if (title.Length > 0) session.Title = title[..Math.Min(120, title.Length)];
            }
            if (!reader.IsDBNull(1)) session.Model = reader.GetString(1);
            session.Cli = !reader.IsDBNull(2) && reader.GetString(2) == "cli";
            if (!first || reader.IsDBNull(3) ||
                !Path.GetFileName(reader.GetString(3)).Equals(Path.GetFileName(session.FilePath), StringComparison.OrdinalIgnoreCase)) return;
            var history = Directory.EnumerateFiles(home, "thread_history_*.sqlite").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (history == null) return;
            using var turns = OpenReadOnly(history);
            using var latest = turns.CreateCommand();
            latest.CommandText = "SELECT rollout_byte_offset FROM thread_turns WHERE thread_id=$id ORDER BY rollout_ordinal DESC LIMIT 1";
            latest.Parameters.AddWithValue("$id", session.Id);
            if (latest.ExecuteScalar() is long offset && offset > 0)
            {
                using var file = new FileStream(session.FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (offset >= file.Length) return;
                file.Position = offset;
                using var lines = new StreamReader(file);
                var line = lines.ReadLine();
                if (line != null && line.Contains("\"task_started\"", StringComparison.Ordinal)) session.Offset = offset;
            }
        }
        catch (SqliteException) { /* The rollout remains usable while the index is being rebuilt. */ }
        catch (IOException) { }
    }
}
