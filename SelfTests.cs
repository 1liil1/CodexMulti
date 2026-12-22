using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Tomlyn.Model;

namespace CodexMulti;

public static class SelfTests
{
    public static async Task<string> Run()
    {
        var results = new List<string>(); var root = Path.Combine(Path.GetTempPath(), "CodexMulti-tests-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        void Assert(bool condition, string message) { if (!condition) throw new Exception(message); }
        async Task Test(string name, Func<Task> test) { try { await test(); results.Add("PASS " + name); } catch (Exception ex) { results.Add("FAIL " + name + ": " + Secrets.Redact(ex.ToString())); } }
        var store = new Store(root); store.Load(false);
        await Test("Desktop discovery: registered layouts, portable override and CLI exclusion", () =>
        {
            var portable = Path.Combine(root, "portable client");
            var direct = Path.Combine(portable, "Codex.exe");
            Directory.CreateDirectory(portable);
            File.WriteAllText(direct, "");
            Assert(!DesktopDiscovery.IsGui(direct), "CLI misidentified as desktop");
            Directory.CreateDirectory(Path.Combine(portable, "resources"));
            File.WriteAllText(Path.Combine(portable, "resources", "app.asar"), "");
            Assert(DesktopDiscovery.Find(direct) == direct, "Custom GUI path was ignored");
            Assert(DesktopDiscovery.Layouts(portable).Contains(Path.Combine(portable, "app", "Codex.exe")) &&
                DesktopDiscovery.Layouts(portable).Contains(Path.Combine(portable, "ChatGPT.exe")), "Package layout missing");
            Assert(DesktopDiscovery.ShortcutTarget(Path.Combine(portable, "missing.lnk")) == null, "Missing shortcut accepted");
            var linkPath = Path.Combine(portable, "Codex.lnk");
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            dynamic shortcut = shell.CreateShortcut(linkPath);
            try
            {
                shortcut.TargetPath = direct;
                shortcut.Save();
                Assert(DesktopDiscovery.ShortcutTarget(linkPath) == direct, "Direct desktop shortcut did not resolve");
            }
            finally
            {
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shortcut);
                System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell);
            }
            return Task.CompletedTask;
        });
        await Test("Desktop update: same-version cache, new manifests and instance title privacy", () =>
        {
            var p = store.Create("Demo", "ApiKey");
            p.BaseUrl = "https://user:secret@example.invalid:8443/private?key=redacted";
            Assert(InstanceTitleBadge.Caption(p) == "Demo  ·  example.invalid:8443", "Title disclosed a path or credential");
            var gui = Path.Combine(root, "desktop", "ChatGPT.exe");
            var bundle = Path.Combine(root, "desktop/resources/plugins/openai-bundled/plugins");
            var cache = Path.Combine(p.Home, "plugins/cache/openai-bundled");
            void Manifest(string folder, string name, string version)
            {
                var dir = Path.Combine(folder, ".codex-plugin");
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "plugin.json"), JsonSerializer.Serialize(new { name, version }));
            }
            Manifest(Path.Combine(bundle, "browser"), "browser", "2.0.0");
            Manifest(Path.Combine(bundle, "chrome"), "chrome", "2.0.0");
            Manifest(Path.Combine(cache, "browser/1.0.0"), "browser", "1.0.0");
            File.WriteAllText(Path.Combine(bundle, "browser/helper.js"), "test");
            var start = Launcher.BuildStartInfo(p, gui);
            DesktopPlugins.PrepareStart(start, p, gui);
            Assert(start.Environment["CODEX_ELECTRON_BUNDLED_PLUGINS_FORCE_RELOAD"] == "browser", "Wrong reload set");
            Assert(DesktopPlugins.Stage(p, gui) == 1 && DesktopPlugins.Stage(p, gui) == 0, "Plugin update is not idempotent");
            Assert(File.Exists(Path.Combine(cache,"browser/2.0.0/helper.js")) && Directory.Exists(Path.Combine(cache,"browser/1.0.0")) &&
                !Directory.Exists(Path.Combine(cache,"chrome")), "Incorrect cache publication");
            return Task.CompletedTask;
        });
        await Test("Stable releases, GitHub fallback, checksum and extraction boundaries", () => UpdateTests.Run(root));
        await Test("Quota: wallet, optional cap, different weeks and manual override", QuotaTests.Wallet);
        await Test("Quota: personal, native subscription, key limits and stale data", QuotaTests.Limits);
        await Test("Quota: isolated requests, opt-in, unsupported responses and redirects", QuotaTests.Network);
        await Test("Daily usage: simultaneous work, idle gaps, duplicate events, archived and stopped instances", () =>
        {
            var first = store.Create("甲", "ChatGPT");
            var second = store.Create("乙", "ApiKey");
            var today = new DateTimeOffset(DateTime.Today);
            var now = today.AddMinutes(10);
            var sources = new[] { (first.Id, first.Home), (second.Id, second.Home) };
            var reader = new ActivityReader();
            string Event(int seconds, object payload) => JsonSerializer.Serialize(
                new { type = "event_msg", timestamp = today.AddSeconds(seconds), payload }) + "\n";
            string Count(int seconds, long total, long last) => Event(seconds, new
            {
                type = "token_count",
                info = new
                {
                    total_token_usage = new { output_tokens = total, input_tokens = 90000L, total_tokens = total + 90000L },
                    last_token_usage = new { output_tokens = last, input_tokens = 90000L, total_tokens = last + 90000L, reasoning_output_tokens = last / 2 }
                }
            });
            string Start(int seconds, string turn) => Event(seconds, new { type = "task_started", turn_id = turn });
            string End(int seconds, string turn) => Event(seconds, new { type = "task_complete", turn_id = turn });
            string Meta(Guid id) => JsonSerializer.Serialize(new { type = "session_meta", payload = new { id } }) + "\n";
            var thread = Guid.NewGuid();
            var live = Path.Combine(first.Home, "sessions", $"rollout-session-{thread}.jsonl");
            var archive = Path.Combine(second.Home, "archived_sessions", "rollout-archive.jsonl");
            var original = Meta(thread) + Start(10, "a") + Count(18, 10000, 100) + Count(19, 10000, 100) + End(20, "a");
            Store.AtomicWrite(live, original);
            Store.AtomicWrite(Path.Combine(first.Home, "sessions", $"rollout-copy-{thread}.jsonl"), original);
            Store.AtomicWrite(archive, Meta(Guid.NewGuid()) + Start(15, "b") + Count(25, 200, 200) + End(30, "b"));
            var stopped = new HashSet<string>();
            var results = reader.Poll(sources, now, stopped);
            var sum = DailyUsage.Combine(results.Select(x => x.Today));
            Assert(sum.Output == 300 && sum.Turns == 2 && sum.Hourly.Sum() == 300, "Daily output or turn deduplication failed");
            Assert(sum.InputTokens == 180000 && sum.TotalTokens == 180300,
                $"Input and total token aggregation failed ({sum.InputTokens},{sum.TotalTokens})");
            Assert(sum.ActiveTime.TotalSeconds == 20 && sum.Rate == 15, "Overlapping windows counted twice");
            Assert(results[0].Today.Rate == 10 && results[1].Today.Output == 200, "Stopped or archived work missing");
            File.AppendAllText(live, Start(300, "c") + Count(309, 10030, 30) + Event(310, new { type = "turn_aborted", turn_id = "c" }));
            var updated = reader.Poll(sources, now, stopped);
            var restarted = new ActivityReader().Poll(sources, now, stopped);
            foreach (var snapshot in new[] { updated, restarted })
            {
                var totals = DailyUsage.Combine(snapshot.Select(x => x.Today));
                Assert(totals.Output == 330 && totals.ActiveTime.TotalSeconds == 30 && totals.Rate == 11,
                    "Restart, incremental append, idle periods or interruption changed daily totals");
            }
            return Task.CompletedTask;
        });
        await Test("First token: completion time, replay, invalid samples, pooled mean and exact reminder", () =>
        {
            var a = store.Create("甲首字", "ChatGPT");
            var b = store.Create("乙首字", "ApiKey");
            var midnight = new DateTimeOffset(DateTime.Today);
            var now = midnight.AddHours(1);
            var thread = Guid.NewGuid().ToString();
            var meta = JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = thread } }) + "\n";
            string Event(int sec, string kind, string turn, object? latency = null) =>
                JsonSerializer.Serialize(new { type = "event_msg", timestamp = midnight.AddSeconds(sec),
                    payload = new { type = kind, turn_id = turn, time_to_first_token_ms = latency, duration_ms = 9000 } }) + "\n";
            var live = Path.Combine(a.Home, "sessions", "rollout-ttft.jsonl");
            var first = Event(2, "task_complete", "first", 750);
            Store.AtomicWrite(live, meta + Event(-5, "task_complete", "old", 800) + Event(-3, "task_started", "first") +
                first + Event(3, "turn_aborted", "aborted", 100) + Event(4, "turn_failed", "failed", 100) +
                Event(5, "task_complete", "null") + Event(6, "turn_complete", "negative", -10) +
                Event(7, "task_complete", "too-long", 9001) + Event(8, "task_complete", "string", "500") +
                Event(9, "task_started", "last", 500));
            Store.AtomicWrite(Path.Combine(a.Home, "archived_sessions", "rollout-replay.jsonl"), meta + first);
            Store.AtomicWrite(Path.Combine(b.Home, "archived_sessions", "rollout-ttft.jsonl"),
                meta + Event(10, "turn_complete", "first", 4000));
            var sources = new[] { (a.Id, a.Home), (b.Id, b.Home) };
            var reader = new ActivityReader();
            var snapshot = reader.Poll(sources, now);
            var usage = snapshot[0].Today;
            Assert(usage.FirstToken.Samples.Length == 1 && usage.FirstToken.Average == "750 ms" &&
                usage.Output == 0 && usage.Turns == 0, "Invalid or active turn mixed into first token stats");
            var item = new Completion(a.Id, thread, "last", "test", midnight.AddSeconds(20));
            a.ShowActivity(snapshot[0], 0);
            var pending = new Reminder(a, item);
            Assert(pending.Label == $"{a.Name}  ·  {pending.Time}", "Used a previous turn's first token for a pending reminder");
            File.AppendAllText(live, Event(20, "task_complete", "last", 1250));
            snapshot = reader.Poll(sources, now);
            var pooled = DailyUsage.Combine(snapshot.Select(s => s.Today)).FirstToken;
            Assert(pooled.MeanMs == 2000 && pooled.Samples.Length == 3 && pooled.Hint.Contains("中位数 1.25 秒") &&
                pooled.Hint.Contains("P95 4.00 秒") && pooled.Hint.Contains("最近一轮 1.25 秒"), "Incorrect pooled first token stats");
            a.ShowActivity(snapshot[0], 0);
            var updated = new Reminder(a, item);
            Assert(updated != pending && updated.Label.Contains("首字 1.25 秒") && a.DailyFirstToken == "1.00 秒",
                "Late first token was not associated with its own reminder");
            Assert(a.FirstTokenPoints.Count == 2, $"First token chart did not expose completed samples ({a.FirstTokenPoints.Count})");
            Assert(reader.Poll(sources, now.AddDays(1)).All(s => s.Today.FirstToken.Average == "—"), "Stale first tokens");
            return Task.CompletedTask;
        });
        await Test("Daily usage: midnight rollover, batch allocation and active turn", () =>
        {
            var profile = store.Create("跨日", "ChatGPT");
            var sources = new[] { (profile.Id, profile.Home) };
            var reader = new ActivityReader();
            var midnight = new DateTimeOffset(DateTime.Today);
            var file = Path.Combine(profile.Home, "sessions", "rollout-crossing.jsonl");
            string Event(int seconds, object payload) => JsonSerializer.Serialize(
                new { type = "event_msg", timestamp = midnight.AddSeconds(seconds), payload }) + "\n";
            string Count(int seconds, int tokens) => Event(seconds, new
            {
                type = "token_count", info = new { last_token_usage = new { output_tokens = tokens } }
            });
            Store.AtomicWrite(file, JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = Guid.NewGuid() } }) + "\n" +
                Event(-20, new { type = "task_started" }) + Count(-10, 200));
            Assert(reader.Poll(sources, midnight.AddSeconds(-5)).Single().Today.Output == 200, "Prior day total missing");
            File.AppendAllText(file, Count(10, 100));
            var active = reader.Poll(sources, midnight.AddSeconds(15)).Single();
            Assert(active.Today.Hourly[0] == 50 && active.Today.Output == 50 && active.Today.ActiveTime.TotalSeconds == 15,
                "Cross-midnight usage was not split at local midnight");
            File.AppendAllText(file, Event(20, new { type = "task_complete" }));
            var closed = reader.Poll(sources, midnight.AddMinutes(1)).Single();
            Assert(closed.Today.Rate == 2.5 && closed.Rate == 0, "Completion erased daily history or retained live speed");
            var empty = reader.Poll(sources, midnight.AddDays(1)).Single();
            Assert(empty.Today.Output == 0 && empty.Today.ActiveTime == TimeSpan.Zero && empty.Today.Speed == "—", "Stale data on a new day");
            return Task.CompletedTask;
        });
        await Test("Unread reminders follow latest successful turn, read receipt, restart and archive", () =>
        {
            var folder = Directory.CreateDirectory(Path.Combine(root, "提醒 #1")).FullName;
            using var state = new SqliteConnection(new SqliteConnectionStringBuilder
                { DataSource = Path.Combine(folder, "state_5.sqlite"), Pooling = false }.ToString());
            state.Open();
            using var setup = state.CreateCommand();
            setup.CommandText = """
                ATTACH DATABASE $path AS history;
                CREATE TABLE threads (id TEXT PRIMARY KEY, name TEXT, title TEXT, archived INTEGER, thread_source TEXT);
                CREATE TABLE thread_read_receipts (thread_id TEXT PRIMARY KEY, first_unread_turn TEXT);
                CREATE TABLE history.thread_turns (thread_id TEXT, turn_id TEXT, rollout_ordinal INTEGER, status TEXT, completed_at INTEGER);
                INSERT INTO threads VALUES ('chat', '已完成对话', 'old', 0, 'user'), ('archived', '归档对话', '', 1, 'user'),
                    ('aborted', '中止对话', '', 0, 'user'), ('internal', '后台', '', 0, 'guardian_review');
                INSERT INTO thread_read_receipts SELECT id, 't1' FROM threads;
                INSERT INTO history.thread_turns SELECT id, 't1', 1, 'completed', 1797387718 FROM threads;
                INSERT INTO history.thread_turns VALUES ('aborted','t2',2,'interrupted',1797387720);
                ALTER TABLE threads ADD COLUMN rollout_path TEXT;
                ALTER TABLE threads ADD COLUMN updated_at INTEGER DEFAULT 1797387818;
                """;
            setup.Parameters.AddWithValue("$path", Path.Combine(folder, "thread_history_1.sqlite"));
            setup.ExecuteNonQuery();
            var reader = new CompletionReader();
            var locations = new[] { ("profile", folder) };
            var now = DateTimeOffset.FromUnixTimeSeconds(1797387818);
            Assert(reader.Poll(locations, now).Single().Title == "已完成对话", "Incorrect unread filter");
            Assert(reader.Poll(locations, now.AddHours(24)).Length == 0, "Old unread conversation stayed visible");
            using var update = state.CreateCommand();
            update.CommandText = "UPDATE thread_read_receipts SET first_unread_turn = NULL WHERE thread_id='chat'";
            update.ExecuteNonQuery();
            Assert(reader.Poll(locations, now).Length == 0, "Reminder remained after read");
            update.CommandText = """
                UPDATE thread_read_receipts SET first_unread_turn = 'new' WHERE thread_id='chat';
                INSERT INTO history.thread_turns VALUES ('chat','new',2,'inProgress',NULL);
                """;
            update.ExecuteNonQuery();
            Assert(!reader.Poll(locations, now).Any(), "Running turn was presented as complete");
            update.CommandText = "UPDATE history.thread_turns SET status='completed', completed_at=1797387818 WHERE turn_id='new'";
            update.ExecuteNonQuery();
            Assert(new CompletionReader().Poll(locations, now).Single().TurnId == "new", "New notification lost across restarts");
            Assert(reader.Poll(locations, now.AddHours(24).AddSeconds(-1)).Length == 1, "Recent notification expired too soon");
            Assert(reader.Poll(locations, now.AddHours(24)).Length == 0, "Notification outlived the 24-hour window");
            var segment = Guid.NewGuid().ToString();
            update.CommandText = """
                UPDATE threads SET rollout_path = $path WHERE id='chat';
                UPDATE thread_read_receipts SET first_unread_turn=NULL WHERE thread_id='chat';
                INSERT INTO history.thread_turns VALUES ($segment,'continued',1,'inProgress',NULL);
                """;
            update.Parameters.AddWithValue("$path", $"rollout-fixture-chat_{segment}.jsonl");
            update.Parameters.AddWithValue("$segment", segment);
            update.ExecuteNonQuery();
            var minimized = new HashSet<string> { "profile" };
            var current = new CompletionReader(folder);
            Assert(current.Poll(locations, now, minimized).Length == 0, "Running continuation showed old turn");
            update.CommandText = "UPDATE history.thread_turns SET status='completed',completed_at=1797387820 WHERE turn_id='continued'";
            update.ExecuteNonQuery();
            var held = current.Poll(locations, now.AddSeconds(3), minimized).Single();
            Assert(held.TurnId == "continued" && held.ThreadId == "chat", "Minimized continuation was lost");
            var restarted = new CompletionReader(folder);
            Assert(restarted.Poll(locations, now.AddSeconds(4), minimized).Single() == held, "Pending notice vanished on restart");
            restarted.Dismiss(held);
            update.CommandText = "UPDATE thread_read_receipts SET first_unread_turn='continued' WHERE thread_id='chat'";
            update.ExecuteNonQuery();
            Assert(restarted.Poll(locations, now.AddSeconds(5), minimized).Length == 0, "Receipt restored a dismissed notice");
            Assert(new CompletionReader().Poll(locations, now.AddSeconds(5)).Single().TurnId == "continued", "Native unread continuation was missed");
            var startInfo = Launcher.ThreadStartInfo(store.Create("测试", "ChatGPT"), "ChatGPT.exe", Guid.Parse(segment));
            Assert(startInfo.ArgumentList[0].StartsWith("--user-data-dir=") &&
                startInfo.ArgumentList[1] == "--single-argument" && startInfo.ArgumentList[2] == "codex://threads/" + segment, "Wrong thread routing");
            return Task.CompletedTask;
        });
        await Test("Output rates: rolling window, partial writes, concurrent turns, stop and isolation", () =>
        {
            var now = DateTimeOffset.UtcNow;
            var a = store.Create("桌面", "ChatGPT");
            var b = store.Create("终端", "ApiKey");
            var scanner = new ActivityReader();
            var sources = new[] { (a.Id, a.Home), (b.Id, b.Home) };
            string Event(int seconds, object payload) => JsonSerializer.Serialize(new { timestamp = now.AddSeconds(seconds), type = "event_msg", payload }) + "\n";
            string Usage(int seconds, long total, long last) => Event(seconds, new
            {
                type = "token_count",
                info = new { total_token_usage = new { output_tokens = total }, last_token_usage = new { output_tokens = last, input_tokens = 999999 } }
            });
            string CreateTurn(Profile p, int seconds, string source)
            {
                var id = Guid.NewGuid();
                var path = Path.Combine(p.Home, "sessions", "2026", $"rollout-sample-{id}.jsonl");
                Store.AtomicWrite(path, JsonSerializer.Serialize(new { type = "session_meta", payload = new { id, source } }) + "\n" +
                    Event(seconds, new { type = "task_started", turn_id = "current" }));
                return path;
            }
            var first = CreateTurn(a, -80, "vscode");
            var second = CreateTurn(a, -10, "cli");
            var third = CreateTurn(b, -15, "cli");
            File.AppendAllText(first, Usage(-40, 5000, 400) + Usage(0, 5400, 400));
            File.AppendAllText(second, Usage(0, 300, 300) + Usage(0, 300, 300));
            var split = Usage(0, 90, 90);
            File.AppendAllText(third, split[..15]);
            var result = scanner.Poll(sources, now);
            Assert(result[0].Threads.Length == 2 && Math.Abs(result[0].Rate - 40) < 0.001,
                $"Concurrent rates or cumulative deduplication failed ({result[0].Rate}, {string.Join(";", result[0].Threads.Select(x => $"{x.Output}/{x.Rate:0.###}/{x.HasSample}"))})");
            Assert(result[0].Threads.Single(x => x.IsCli).Output == 300, "CLI thread detection failed");
            Assert(!result[1].Threads.Single().HasSample, "Partial event counted");
            File.AppendAllText(third, split[15..]);
            File.AppendAllText(first, Event(0, new { type = "task_complete", turn_id = "current" }));
            File.AppendAllText(second, Event(0, new { type = "turn_aborted", turn_id = "current" }));
            result = scanner.Poll(sources, now);
            Assert(result[0].Threads.Length == 0 && result[1].Rate == 6, "Completion, abort or split append failed");
            Assert(scanner.Poll(sources, now.AddSeconds(61))[1].Rate == 0, "Expired tokens retained");
            Assert(scanner.Poll(sources, now.AddMinutes(11))[1].Threads.Length == 0, "Abandoned turn still counted");
            return Task.CompletedTask;
        });
        await Test("CLI launch: isolated environment and directory argument", () =>
        {
            var p = store.Create("终端测试", "ApiKey");
            var folder = Directory.CreateDirectory(Path.Combine(root, "包含空格 & 项目")).FullName;
            var info = Launcher.BuildCliStartInfo(p, @"C:\test folder\codex.exe", folder, true);
            Assert(info.Environment["CODEX_HOME"] == p.Home && info.Environment["LOCALAPPDATA"] == p.LocalData, "Wrong CLI home");
            Assert(info.Environment["TERM"] != "dumb", "Non-interactive shell mode leaked into CLI");
            Assert(!info.Environment.ContainsKey("CODEX_ELECTRON_USER_DATA_PATH") &&
                !info.Environment.ContainsKey("OPENAI_API_KEY") && !info.Environment.ContainsKey("CODEX_APP_TOOLS_PIPE_PATH"), "Cross-instance credential or pipe");
            Assert(info.ArgumentList.SequenceEqual(new[] { @"C:\test folder\codex.exe", "--no-daemon", "--cd", folder }) &&
                !info.UseShellExecute && info.WorkingDirectory == folder, "Working directory or CLI routing changed");
            return Task.CompletedTask;
        });
        await Test("Cross-instance conversation links, archived records and read-only transcripts", () =>
        {
            var id = Guid.NewGuid();
            var link = $"codex://threads/{id:D}";
            Assert(ConversationHistory.TryParseLink(link, out var parsed) && parsed == id, "Copied URI did not parse");
            Assert(ConversationHistory.TryParseLink($"[聊天]({link}?view=review)", out parsed) && parsed == id, "Markdown URI did not parse");
            Assert(ConversationHistory.TryParseLink($"复制内容：\n{link}?profile=company。", out parsed) && parsed == id, "Embedded URI did not parse");
            Assert(ConversationHistory.TryParseLink($"codex://thread/{id:N}?source=codex", out parsed) && parsed == id, "Compact thread URI did not parse");
            Assert(ConversationHistory.TryParseLink($"codex://threads?id={id:D}", out parsed) && parsed == id, "Query thread URI did not parse");
            Assert(!ConversationHistory.TryParseLink($"https://threads/{id:D}", out _), "Unexpected protocol accepted");
            Assert(!ConversationHistory.TryParseLink($"codex://user@threads/{id:D}", out _), "Unexpected authority accepted");
            Assert(ConversationHistory.TryParseLink($"codex://threads/{id:D}/extra", out parsed) && parsed == id, "Path suffix URI did not parse");

            var running = store.Create("第一实例", "ChatGPT");
            var archived = store.Create("第二实例", "ApiKey");
            store.Data.Profiles.AddRange(new[] { running, archived });
            var archivePath = Path.Combine(archived.Home, "archived_sessions", $"rollout-fixture-{id:D}.jsonl");
            const string transcript = """
                {"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"request"}]}}
                {"type":"response_item","payload":{"type":"message","role":"user","content":[{"type":"input_text","text":"<environment_context>hidden</environment_context>"}]}}
                {"type":"response_item","payload":{"type":"message","role":"assistant","content":[{"type":"output_text","text":"answer"}]}}
                {"type":"response_item","payload":{"type":"reasoning","role":"assistant","content":[{"type":"output_text","text":"hidden"}]}}
                {"type":"response_item","payload":{"type":"message","role":"developer","content":[{"type":"input_text","text":"hidden"}]}}
                {"type":
                """;
            Store.AtomicWrite(archivePath, transcript);
            Store.AtomicWrite(Path.Combine(archived.Home, "session_index.jsonl"),
                JsonSerializer.Serialize(new { id, thread_name = "归档对话" }));
            using (var liveWriter = new FileStream(archivePath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            {
                var match = ConversationHistory.Find(ConversationHistory.Locations(store), id).Single();
                Assert(match.Instance == archived.Name && match.Title == "归档对话", "Link did not resolve to its archived instance");
                var text = ConversationHistory.ReadTranscript(match);
                Assert(text.Contains("request") && text.Contains("answer") && !text.Contains("hidden"), "Transcript included hidden content or missed a visible message");
            }
            Assert(File.ReadAllText(archivePath) == transcript, "Reading changed the source session");

            var renamedId = Guid.NewGuid();
            var renamedPath = Path.Combine(archived.Home, "sessions", "rollout-renamed.jsonl");
            Store.AtomicWrite(renamedPath, JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = renamedId } }) + "\n" + transcript);
            Store.AtomicWrite(Path.Combine(running.Home, "sessions", "rollout-link-mention.jsonl"),
                JsonSerializer.Serialize(new { type = "session_meta", payload = new { id = Guid.NewGuid() } }) + "\n" +
                JsonSerializer.Serialize(new { type = "response_item", payload = new { text = $"codex://threads/{renamedId:D}" } }));
            Assert(ConversationHistory.Find(ConversationHistory.Locations(store), renamedId).Single().SessionPath == renamedPath,
                "A link mentioned in another session matched the requested conversation");

            Store.AtomicWrite(Path.Combine(running.Home, "sessions", "2026", $"rollout-fixture-{id:D}.jsonl"), transcript);
            Assert(ConversationHistory.Find(ConversationHistory.Locations(store), id).Length == 2, "Duplicate profile records were lost");
            Assert(ConversationHistory.Find(ConversationHistory.Locations(store), Guid.NewGuid()).Length == 0, "Missing ID found unrelated history");
            store.Data.Profiles.RemoveAll(profile => profile == running || profile == archived);
            return Task.CompletedTask;
        });
        await Test("Editor model preview: unsaved profiles, fallback, cancellation and changed credentials",()=>ModelCatalogTests.Preview(root));
        await Test("Model refresh: endpoint fallback, catalog compatibility, future IDs, failure preservation, credential isolation",()=>ModelCatalogTests.Run(root));
        await Test("Stopping one instance tree also closes orphaned helpers and preserves another tree", async () =>
        {
            var shell=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),"WindowsPowerShell/v1.0/powershell.exe");
            async Task<(Process Parent,Process Child)> StartTree()
            {
                var info=new ProcessStartInfo(shell){UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true};
                info.ArgumentList.Add("-NoProfile");info.ArgumentList.Add("-Command");
                info.ArgumentList.Add("$child=Start-Process -FilePath '"+shell.Replace("'","''")+"' -ArgumentList '-NoProfile -Command Start-Sleep -Seconds 90' -WindowStyle Hidden -PassThru; [Console]::WriteLine($child.Id); Start-Sleep -Seconds 90");
                var process=Process.Start(info)!;
                try {var id=await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));return(process,Process.GetProcessById(int.Parse(id!)));}
                catch {if(!process.HasExited)process.Kill(true);process.Dispose();throw;}
            }
            var target=await StartTree();var keeper=await StartTree();
            try
            {
                // Simulate a desktop app exiting normally while its helper stays alive.
                await Task.Run(()=>Launcher.StopProcessTree(target.Parent,false,p=>p.Kill()));
                Assert(target.Parent.HasExited && target.Child.HasExited,"Orphaned helper survived normal stop");
                Assert(!keeper.Parent.HasExited && !keeper.Child.HasExited,"Another instance was stopped");
                var replacement=await StartTree();
                try {await Task.Run(()=>Launcher.StopProcessTree(replacement.Parent,false));Assert(replacement.Parent.HasExited && replacement.Child.HasExited,"Windowless/background stop failed");}
                finally {if(!replacement.Parent.HasExited)replacement.Parent.Kill(true);if(!replacement.Child.HasExited)replacement.Child.Kill(true);replacement.Parent.Dispose();replacement.Child.Dispose();}
                var profile=store.Create("PID mismatch fixture","ChatGPT");
                profile.Process=new ProcessRecord{Pid=keeper.Parent.Id,StartTicks=keeper.Parent.StartTime.ToUniversalTime().Ticks,GuiPath=shell};
                profile.LastError="old failure";
                await Launcher.Stop(profile);
                Assert(!keeper.Parent.HasExited && !keeper.Child.HasExited,"Unrelated/stale PID was terminated");
                Assert(profile.Process==null && profile.LastError=="","Already stopped metadata was not cleared");
            }
            finally
            {
                foreach(var process in new[]{target.Parent,target.Child,keeper.Parent,keeper.Child})
                {try {if(!process.HasExited)process.Kill(true);}finally{process.Dispose();}}
            }
        });
        await Test("Atomic registry replacement tolerates short external read locks", async () =>
        {
            var file=Path.Combine(root,"external-read.json");Store.AtomicWrite(file,"before");
            var handle=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read);var release=Task.Run(async()=>{await Task.Delay(140);handle.Dispose();});
            Store.AtomicWrite(file,"after");await release;Assert(File.ReadAllText(file)=="after","Atomic replacement failed");
        });
        await Test("DPAPI / registry / secret redaction", () =>
        {
            var key = "fixture-company-credential-with-special-$`-characters";
            var p = store.Create("测试", "ApiKey"); p.ProtectedKey = Secrets.Protect(key); store.Data.Profiles.Add(p); store.Save();
            Assert(!File.ReadAllText(store.RegistryPath).Contains(key), "Plaintext key leaked");
            Assert(Secrets.Unprotect(p.ProtectedKey) == key, "DPAPI roundtrip failed");
            Assert(!Secrets.Redact("failure " + key, key).Contains(key), "Redaction failed");
            var loaded = new Store(root); loaded.Load(false); Assert(loaded.Get(p.Id).Name == "测试", "Registry reload failed"); return Task.CompletedTask;
        });
        await Test("Three real child environments / caller environment unchanged", () =>
        {
            var vars = new Dictionary<string,string?>();
            var fixture = new Dictionary<string,string> { ["OPENAI_API_KEY"] = "fixture-credential", ["CODEX_APP_TOOLS_PIPE_PATH"] = "fixture-ipc", ["CODEX_CLI_PATH"] = "fixture-cli", ["LOCALAPPDATA"] = "C:\\fixture-local", ["SOME_PROVIDER_API_KEY"] = "fixture-other-provider" };
            try
            {
                foreach (var kv in fixture) { vars[kv.Key] = Environment.GetEnvironmentVariable(kv.Key); Environment.SetEnvironmentVariable(kv.Key, kv.Value); }
                var homes = new HashSet<string>(); var ui = new HashSet<string>(); var local = new HashSet<string>();
                foreach (var i in Enumerable.Range(0,3))
                {
                    var p = store.Create("环境" + i, i == 0 ? "ChatGPT" : "ApiKey");
                    var info = Launcher.BuildStartInfo(p, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell/v1.0/powershell.exe"));
                    info.ArgumentList.Clear(); foreach (var a in new[] { "-NoProfile", "-Command", "[pscustomobject]@{home=$env:CODEX_HOME;ui=$env:CODEX_ELECTRON_USER_DATA_PATH;local=$env:LOCALAPPDATA;key=[bool]$env:OPENAI_API_KEY;other=[bool]$env:SOME_PROVIDER_API_KEY;pipe=[bool]$env:CODEX_APP_TOOLS_PIPE_PATH;cli=[bool]$env:CODEX_CLI_PATH}|ConvertTo-Json -Compress" }) info.ArgumentList.Add(a);
                    info.RedirectStandardOutput = true; info.CreateNoWindow = true;
                    using var process = Process.Start(info)!; var json = process.StandardOutput.ReadToEnd(); process.WaitForExit(); Assert(process.ExitCode == 0, "Child failed");
                    using var doc = JsonDocument.Parse(json); var r = doc.RootElement;
                    Assert(r.GetProperty("home").GetString() == p.Home && r.GetProperty("local").GetString() == p.LocalData && r.GetProperty("ui").GetString() == p.UserData, "Wrong directory binding");
                    foreach (var k in new[] { "key", "other", "pipe", "cli" }) Assert(!r.GetProperty(k).GetBoolean(), "Inherited " + k);
                    homes.Add(p.Home); ui.Add(p.UserData); local.Add(p.LocalData);
                }
                Assert(homes.Count == 3 && ui.Count == 3 && local.Count == 3, "Instance paths collided");
                foreach (var kv in fixture) Assert(Environment.GetEnvironmentVariable(kv.Key) == kv.Value, "Caller environment mutated");
            }
            finally { foreach (var kv in vars) Environment.SetEnvironmentVariable(kv.Key,kv.Value); }
            return Task.CompletedTask;
        });
        await Test("Config preservation / runtime removal / independent API credentials", () =>
        {
            var p = store.Create("配置", "ApiKey"); p.BaseUrl = "http://127.0.0.1:12345/v1"; p.Model = "fixture-model"; p.ProtectedKey = Secrets.Protect("fixture-valid-key");
            Directory.CreateDirectory(p.Home);
            Store.AtomicWrite(Path.Combine(p.Home,"config.toml"), "# user comment\ncustom_option = true\nnotify = [\n  'C:/cua_node/codex-computer-use.exe',\n  'turn-ended'\n]\n[mcp_servers.node_repl]\ncommand = 'C:/cua_node/node_repl.exe'\n[mcp_servers.node_repl.env]\nCODEX_HOME = 'C:/other-home'\n[mcp_servers.user_tool]\ncommand = 'user-tool'\n[windows]\nsandbox = 'elevated'\n");
            Config.Apply(p); var text = File.ReadAllText(Path.Combine(p.Home,"config.toml")); var t = Config.Parse(text);
            Assert(text.Contains("# user comment") && t.ContainsKey("custom_option"), "Custom content lost");
            Assert(!t.ContainsKey("notify") && !text.Contains("C:/other-home") && !text.Contains("node_repl.exe"), "Runtime path leaked");
            Assert(((TomlTable)t["mcp_servers"]).ContainsKey("user_tool"), "User MCP removed");
            Assert(Config.Str((TomlTable)t["windows"],"sandbox") == "unelevated", "Wrong sandbox");
            using var j = JsonDocument.Parse(File.ReadAllText(Path.Combine(p.Home,"auth.json"))); Assert(j.RootElement.GetProperty("OPENAI_API_KEY").GetString() == "fixture-valid-key", "Wrong key");
            var first = File.ReadAllText(Path.Combine(p.Home,"config.toml")); Config.Apply(p); Assert(Config.Parse(File.ReadAllText(Path.Combine(p.Home,"config.toml"))).Count == Config.Parse(first).Count,"Repeated config application changed keys");
            return Task.CompletedTask;
        });
        await Test("Read-only CC Switch import / selected provider mapping", () =>
        {
            var dbPath = Path.Combine(root,"cc-switch.db");
            using (var db = new SqliteConnection("Data Source="+dbPath+";Pooling=False"))
            {
                db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "CREATE TABLE providers(id TEXT,name TEXT,settings_config TEXT,app_type TEXT,sort_index INT,created_at INT);INSERT INTO providers VALUES('a','fixture',$settings,'codex',0,0)";
                cmd.Parameters.AddWithValue("$settings", JsonSerializer.Serialize(new { auth = new { OPENAI_API_KEY = "fixture-import-key" }, config = "model_provider='gateway'\nmodel='fixture-model'\n[model_providers.gateway]\nbase_url='https://example.invalid/v1'\nwire_api='responses'\n[mcp_servers.old_runtime]\ncommand='do-not-copy'\n" })); cmd.ExecuteNonQuery();
            }
            var before = File.ReadAllBytes(dbPath); var list = Imports.Read(dbPath); Assert(list.Count == 1 && list[0].Key == "fixture-import-key", "Import mapping failed");
            Assert(!list[0].Config.Contains("do-not-copy"), "Unrelated settings copied");
            Imports.Apply(store,list[0]); Imports.Apply(store,list[0]); Assert(store.Data.Profiles.Count(p=>p.SourceProviderId=="a") == 1,"Duplicate import produced duplicate instance");
            Assert(before.SequenceEqual(File.ReadAllBytes(dbPath)),"CC Switch database modified"); return Task.CompletedTask;
        });
        await Test("History relocation / worktree preservation / pins / SQLite integrity", () =>
        {
            var source = Path.Combine(root,"old-home"); var target = Path.Combine(root,"copied-home"); var final = Path.Combine(root,"final-home"); Directory.CreateDirectory(source); Directory.CreateDirectory(target);
            using (var db = new SqliteConnection("Data Source="+Path.Combine(source,"state_5.sqlite")+";Pooling=False"))
            {
                db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "CREATE TABLE threads(id TEXT,rollout_path TEXT,cwd TEXT,agent_path TEXT);INSERT INTO threads VALUES('t',$rollout,$cwd,NULL);CREATE TABLE project_roots(path TEXT);INSERT INTO project_roots VALUES('D:/external-project');";
                cmd.Parameters.AddWithValue("$rollout",Path.Combine(source,"sessions/t.jsonl")); cmd.Parameters.AddWithValue("$cwd",Path.Combine(source,"worktrees/existing")); cmd.ExecuteNonQuery();
            }
            File.Copy(Path.Combine(source,"state_5.sqlite"),Path.Combine(target,"state_5.sqlite"));
            Store.AtomicWrite(Path.Combine(target,".codex-global-state.json"),JsonSerializer.Serialize(new Dictionary<string,object> { ["pinned-thread-ids"] = new[]{"t"}, ["session_path"] = Path.Combine(source,"sessions/t.jsonl") }));
            Migration.RewriteHistory(target,source,final); Migration.ValidateHistory(source,target);
            using var verify = new SqliteConnection("Data Source="+Path.Combine(target,"state_5.sqlite")+";Pooling=False"); verify.Open(); using var q=verify.CreateCommand(); q.CommandText="SELECT rollout_path,cwd FROM threads"; using var r=q.ExecuteReader(); r.Read();
            Assert(Path.GetFullPath(r.GetString(0))==Path.GetFullPath(Path.Combine(final,"sessions/t.jsonl")),"Rollout not relocated"); Assert(r.GetString(1)==Path.Combine(source,"worktrees/existing"),"Worktree was moved");
            Assert(File.ReadAllText(Path.Combine(target,".codex-global-state.json")).Contains("pinned-thread-ids"),"Pins lost"); return Task.CompletedTask;
        });
        await Test("Shared skills exclude built-ins / stale PID rejection", () =>
        {
            Directory.CreateDirectory(Path.Combine(store.Shared,"skills/custom")); Store.AtomicWrite(Path.Combine(store.Shared,"skills/custom/SKILL.md"),"fixture-skill"); Store.AtomicWrite(Path.Combine(store.Shared,"AGENTS.md"),"fixture-rules");
            var p=store.Create("共享","ChatGPT"); store.Sync(p); Assert(File.Exists(Path.Combine(p.Home,"skills/custom/SKILL.md")),"Missing shared skill"); Assert(!Directory.Exists(Path.Combine(p.Home,"skills/.system")),"Builtins copied");
            using var self=Process.GetCurrentProcess(); p.Process=new ProcessRecord{Pid=self.Id,StartTicks=self.StartTime.ToUniversalTime().Ticks+1,GuiPath=self.MainModule!.FileName!}; Assert(Launcher.Live(p)==null,"Stale PID accepted"); return Task.CompletedTask;
        });
        await Test("Existing company snapshot / real schema / preserved pinning", () =>
        {
            var original=Path.Combine(Store.UserRoot,".codex"); var source=Path.Combine(original,"state_5.sqlite");
            if(!File.Exists(source)) return Task.CompletedTask;
            var target=Path.Combine(root,"existing-company-audit"); Directory.CreateDirectory(target);
            using(var from=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=source,Mode=SqliteOpenMode.ReadOnly,Pooling=false}.ToString()))
            using(var to=new SqliteConnection(new SqliteConnectionStringBuilder{DataSource=Path.Combine(target,"state_5.sqlite"),Pooling=false}.ToString())) {from.Open();to.Open();from.BackupDatabase(to);}
            var global=Path.Combine(original,".codex-global-state.json");
            if(File.Exists(global)) File.Copy(global,Path.Combine(target,".codex-global-state.json"));
            var before=Migration.ThreadCount(target); Migration.RewriteHistory(target,original,target); Assert(Migration.ThreadCount(target)==before,"Real thread count changed");
            Migration.ValidateHistory(target,target);
            using var db=new SqliteConnection("Data Source="+Path.Combine(target,"state_5.sqlite")+";Pooling=False"); db.Open(); using var cmd=db.CreateCommand();cmd.CommandText="SELECT rollout_path FROM threads";using var reader=cmd.ExecuteReader();
            while(reader.Read()) Assert(!reader.GetString(0).Replace('/','\\').StartsWith(original+"\\",StringComparison.OrdinalIgnoreCase),"A rollout still points to old home");
            if(File.Exists(global)) {using var a=JsonDocument.Parse(File.ReadAllText(global));using var b=JsonDocument.Parse(File.ReadAllText(Path.Combine(target,".codex-global-state.json")));if(a.RootElement.TryGetProperty("pinned-thread-ids",out var pins))Assert(JsonElement.DeepEquals(pins,b.RootElement.GetProperty("pinned-thread-ids")),"Real pins changed");}
            return Task.CompletedTask;
        });
        results.Add("Fixtures: " + root); return string.Join(Environment.NewLine,results);
    }
}
