using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace CodexMulti;

public static class Migration
{
    public static async Task Company(Store store, Profile p)
    {
        if (!p.PendingMigration) { if(!store.Data.LegacyShortcutsSwitched && store.Data.MigrationBackup != null) Integration.SwitchLegacyShortcuts(store); return; }
        if (Launcher.LegacyCompanyRunning()) throw new InvalidOperationException("旧公司 Codex 仍在运行。请先在旧公司界面完成任务并完全退出，再迁移；个人界面无需关闭。");
        p.LastError="";store.Save();
        await Task.Run(() =>
        {
            var source = Path.Combine(Store.UserRoot, ".codex");
            var backup = Path.Combine(store.Root, "backups", "migration-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            Directory.CreateDirectory(backup);
            var stage = Path.GetDirectoryName(p.Home)! + ".staging-" + Guid.NewGuid().ToString("N");
            var home = Path.Combine(stage, "codex"); var userData = Path.Combine(stage, "user-data");
            bool Skip(string path)
            {
                var name = Path.GetFileName(path);
                return new[] { "worktrees", ".sandbox", ".sandbox-bin", ".sandbox-secrets", "thread-writer-locks", "project-metadata-locks", "process_manager", "tmp", ".tmp", "cache", "node_repl", "computer-use" }.Contains(name)
                    || name.EndsWith("-wal") || name.EndsWith("-shm") || name.EndsWith(".lock") || name.EndsWith(".sqlite") || name.EndsWith(".guard");
            }
            Store.CopyTree(source, home, Skip);
            System.Collections.Generic.IEnumerable<string> Databases(string folder)
            {
                foreach (var f in Directory.GetFiles(folder,"*.sqlite")) yield return f;
                foreach (var dir in Directory.GetDirectories(folder).Where(d => !Skip(d) && (File.GetAttributes(d)&FileAttributes.ReparsePoint)==0)) foreach (var f in Databases(dir)) yield return f;
            }
            foreach (var dbFile in Databases(source))
            {
                var rel = Path.GetRelativePath(source, dbFile); var target = Path.Combine(home, rel); Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var from = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbFile, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
                using var to = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = target, Pooling = false }.ToString()); from.Open(); to.Open(); from.BackupDatabase(to);
            }
            RewriteHistory(home, source, p.Home);
            var cfg = Path.Combine(home, "config.toml"); if (File.Exists(cfg)) Store.AtomicWrite(cfg, Config.RemoveRuntime(File.ReadAllText(cfg)));
            var packaged = Path.Combine(Store.PhysicalLocal, "Packages/OpenAI.Codex_2p2nqsd0c76g0/LocalCache/Roaming/Codex");
            var uiSource = Directory.Exists(packaged) ? packaged : Path.Combine(Store.PhysicalRoaming, "Codex");
            if (Directory.Exists(uiSource)) Store.CopyTree(uiSource, userData, f => new[] { "Cache", "Code Cache", "GPUCache", "Crashpad", "SingletonLock", "SingletonCookie", "SingletonSocket", "LOCK" }.Contains(Path.GetFileName(f)));
            else Directory.CreateDirectory(userData);
            // Worktrees remain at their registered Git locations and are referenced as existing workspaces.
            ValidateHistory(source, home);
            if (Launcher.LegacyCompanyRunning()) throw new InvalidOperationException("迁移过程中旧公司实例重新启动。尚未切换入口，请退出后重试。");
            if (Directory.Exists(Path.GetDirectoryName(p.Home)!)) Directory.Move(Path.GetDirectoryName(p.Home)!, Path.Combine(backup, "previous-target"));
            Directory.Move(stage, Path.GetDirectoryName(p.Home)!);
            Directory.CreateDirectory(p.LocalData); Store.Restrict(p.Home); Store.Restrict(p.UserData);
            // Originals remain untouched; the backup records exactly which source and destination belong together.
            Store.AtomicWrite(Path.Combine(backup, "migration.json"), System.Text.Json.JsonSerializer.Serialize(new { Source = source, Target = p.Home, UiSource = uiSource, UiTarget = p.UserData, WorktreesRetained = Path.Combine(source, "worktrees"), Threads = ThreadCount(p.Home) }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
            store.Data.MigrationBackup = backup;
        });
        p.PendingMigration = false; p.LastError="";store.Save();
        Integration.SwitchLegacyShortcuts(store);
    }
    public static long ThreadCount(string home)
    {
        var f = Directory.GetFiles(home, "state_*.sqlite").OrderByDescending(x => x).FirstOrDefault(); if (f == null) return 0;
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = f, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT count(*) FROM threads"; return Convert.ToInt64(cmd.ExecuteScalar());
    }
    public static void ValidateHistory(string source, string target)
    {
        if (ThreadCount(source) != ThreadCount(target)) throw new InvalidDataException("聊天数量校验失败，未切换旧入口。");
        foreach (var f in Directory.GetFiles(target, "*.sqlite", SearchOption.AllDirectories))
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = f, Pooling = false }.ToString()); db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA quick_check";
            if (Convert.ToString(cmd.ExecuteScalar()) != "ok") throw new InvalidDataException("迁移数据库校验失败：" + Path.GetFileName(f));
        }
    }
    public static void RewriteHistory(string targetHome, string sourceHome, string finalHome)
    {
        string Map(string path)
        {
            var prefix = sourceHome.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            var normalized = path.Replace('/', Path.DirectorySeparatorChar);
            if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return path;
            var rel = normalized[prefix.Length..];
            // Keep physical worktrees (including Git registration), user repositories and external output folders in place.
            if (rel.StartsWith("worktrees" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return path;
            return Path.Combine(finalHome, rel);
        }
        foreach (var file in Directory.GetFiles(targetHome, "state_*.sqlite"))
        {
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString()); db.Open();
            foreach (var table in new[] { "threads", "rollout_migration_skipped_rollouts", "project_roots" })
            {
                using var schema = db.CreateCommand(); schema.CommandText = "PRAGMA table_info(\"" + table + "\")";
                using var reader = schema.ExecuteReader(); var columns = new System.Collections.Generic.List<string>(); while (reader.Read()) columns.Add(reader.GetString(1)); reader.Close();
                foreach (var column in columns.Where(c => c is "rollout_path" or "cwd" or "agent_path" or "path"))
                {
                    using var select = db.CreateCommand(); select.CommandText = "SELECT rowid,\"" + column + "\" FROM \"" + table + "\" WHERE \"" + column + "\" IS NOT NULL";
                    using var rows = select.ExecuteReader(); var changes = new System.Collections.Generic.List<(long, string)>();
                    while (rows.Read()) { var original = rows.GetString(1); var mapped = Map(original); if (mapped != original) changes.Add((rows.GetInt64(0), mapped)); } rows.Close();
                    using var tx = db.BeginTransaction();
                    foreach (var (id, path) in changes) { using var update = db.CreateCommand(); update.Transaction = tx; update.CommandText = "UPDATE \"" + table + "\" SET \"" + column + "\"=$path WHERE rowid=$id"; update.Parameters.AddWithValue("$path", path); update.Parameters.AddWithValue("$id", id); update.ExecuteNonQuery(); } tx.Commit();
                }
            }
        }
        var global = Path.Combine(targetHome, ".codex-global-state.json");
        if (File.Exists(global))
        {
            var node = JsonNode.Parse(File.ReadAllText(global));
            JsonNode? Walk(JsonNode? n)
            {
                if (n is JsonObject obj) { var mapped=new JsonObject(); foreach(var kv in obj) mapped[kv.Key]=Walk(kv.Value); return mapped; }
                else if (n is JsonArray a) { var mapped=new JsonArray(); foreach(var item in a) mapped.Add(Walk(item)); return mapped; }
                else if (n is JsonValue v && v.TryGetValue<string>(out var s)) return JsonValue.Create(Map(s));
                return n?.DeepClone();
            }
            Store.AtomicWrite(global, Walk(node)!.ToJsonString());
        }
    }
}
