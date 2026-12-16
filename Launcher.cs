using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace CodexMulti;

public sealed class Launcher
{
    private readonly Store store;
    public Launcher(Store store) { this.store = store; }
    public static readonly string[] ClearedVariables = {
        "CODEX_HOME", "CODEX_ELECTRON_USER_DATA_PATH", "CODEX_CLI_PATH", "CODEX_MCP_NODE_PATH", "CODEX_APP_TOOLS_PIPE_PATH",
        "CODEX_WINDOWS_REGISTERED_CORE", "CODEX_WINDOWS_SANDBOX_PACKAGE_FAMILY", "SKY_CUA_SERVICE_PATH", "SKY_CUA_SERVICE_NATIVE_PIPE_PATH", "SKY_CUA_NATIVE_PIPE_DIRECTORY", "SKY_CUA_NATIVE_PIPE",
        "OPENAI_API_KEY", "CODEX_API_KEY", "CODEX_ACCESS_TOKEN", "OPENAI_BASE_URL", "OPENAI_IDENTITY_TOKEN_FILE", "OPENAI_IDENTITY_TOKEN", "OPENAI_IDENTITY_TOKEN_AUDIENCE",
        "NODE_REPL_NODE_PATH", "NODE_REPL_TRUSTED_SERVICES", "NODE_REPL_TRUSTED_CODE_PATHS", "CODEX_INTERNAL_ORIGINATOR_OVERRIDE"
    };
    private static ProcessStartInfo IsolatedProcess(Profile p, string executable)
    {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = Store.UserRoot, WindowStyle = ProcessWindowStyle.Normal };
        foreach (var name in ClearedVariables) info.Environment.Remove(name);
        // Provider-specific env_key credentials must not leak into a different profile.
        foreach (var name in info.Environment.Keys.Where(k => k.EndsWith("_API_KEY", StringComparison.OrdinalIgnoreCase) || k.StartsWith("CODEX_APP_", StringComparison.OrdinalIgnoreCase)).ToArray()) info.Environment.Remove(name);
        info.Environment["APPDATA"] = Store.PhysicalRoaming;
        info.Environment["LOCALAPPDATA"] = p.LocalData;
        info.Environment["CODEX_HOME"] = p.Home;
        return info;
    }

    public static ProcessStartInfo BuildStartInfo(Profile p, string gui)
    {
        var info = IsolatedProcess(p, gui);
        info.Environment["CODEX_ELECTRON_USER_DATA_PATH"] = p.UserData;
        info.ArgumentList.Add("--user-data-dir=" + p.UserData);
        return info;
    }
    public static string FindGui()
    {
        // Query registered package first: an old running binary may no longer be activatable after Store updates.
        var ps = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell/v1.0/powershell.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        ps.ArgumentList.Add("-NoProfile"); ps.ArgumentList.Add("-Command");
        ps.ArgumentList.Add("[Console]::OutputEncoding=[Text.Encoding]::UTF8; Get-AppxPackage OpenAI.Codex | Sort-Object Version -Descending | ForEach-Object { Join-Path $_.InstallLocation 'app/ChatGPT.exe' }");
        using var proc = Process.Start(ps)!; var output = proc.StandardOutput.ReadToEnd(); proc.WaitForExit(15000);
        foreach (var path in output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()))
            if (File.Exists(path) && File.Exists(Path.Combine(Path.GetDirectoryName(path)!, "resources/app.asar"))) return path;
        throw new InvalidOperationException("未找到完整的官方 Codex 安装包，请先安装或修复 Codex。");
    }
    public static void VerifyCompatibility(string gui)
    {
        var bytes = File.ReadAllBytes(Path.Combine(Path.GetDirectoryName(gui)!, "resources/app.asar"));
        var code = Encoding.UTF8.GetString(bytes);
        foreach (var hook in new[] { "CODEX_ELECTRON_USER_DATA_PATH", "LOCALAPPDATA", "cua_node", "requestSingleInstanceLock" })
            if (!code.Contains(hook, StringComparison.Ordinal)) throw new InvalidOperationException("此 Codex 版本未通过多开兼容检查：" + hook + "。未启动实例。");
    }
    public static Process? Live(Profile p) => LiveRecord(p.Process, false);
    public static Process? LiveCli(Profile p) => LiveRecord(p.CliProcess, true);

    private static Process? LiveRecord(ProcessRecord? r, bool cli)
    {
        if (r == null) return null;
        Process? process = null;
        try
        {
            process = Process.GetProcessById(r.Pid);
            var expected = cli ? process.ProcessName.Equals("conhost", StringComparison.OrdinalIgnoreCase)
                : process.ProcessName.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase) || process.ProcessName.Equals("Codex", StringComparison.OrdinalIgnoreCase);
            if (expected && process.StartTime.ToUniversalTime().Ticks == r.StartTicks &&
                string.Equals(process.MainModule?.FileName, r.GuiPath, StringComparison.OrdinalIgnoreCase))
                return process;
        }
        catch { }
        process?.Dispose();
        return null;
    }
    public static void Discover(Profile p)
    {
        if (Live(p) is { } alive) { alive.Dispose(); return; }
        using var searcher = new ManagementObjectSearcher("SELECT ProcessId,CommandLine,ExecutablePath FROM Win32_Process WHERE Name='ChatGPT.exe' OR Name='Codex.exe'");
        foreach (ManagementObject item in searcher.Get())
        {
            using (item)
            {
                var command = item["CommandLine"] as string ?? "";
                if (!command.Contains("--user-data-dir", StringComparison.OrdinalIgnoreCase) || !command.Contains(p.UserData, StringComparison.OrdinalIgnoreCase) || command.Contains("--type=", StringComparison.OrdinalIgnoreCase)) continue;
                try { using var process = Process.GetProcessById(Convert.ToInt32(item["ProcessId"])); p.Process = Record(process, item["ExecutablePath"] as string); return; } catch { }
            }
        }
        p.Process = null;
    }
    public static bool LegacyCompanyRunning()
    {
        using var searcher = new ManagementObjectSearcher("SELECT CommandLine,ExecutablePath FROM Win32_Process WHERE Name='ChatGPT.exe' OR Name='Codex.exe'");
        foreach (ManagementObject item in searcher.Get()) using (item)
        {
            var command = item["CommandLine"] as string ?? ""; var path = item["ExecutablePath"] as string ?? "";
            if (path.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase) && !command.Contains("--type=") && !command.Contains("--user-data-dir", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
    private static ProcessRecord Record(Process process, string? knownPath)
    {
        // The loader can report a null MainModule for the first few milliseconds.
        var path = knownPath ?? process.MainModule?.FileName;
        if (string.IsNullOrEmpty(path)) throw new InvalidOperationException("暂时无法读取实例进程路径，请刷新状态。");
        return new ProcessRecord { Pid = process.Id, StartTicks = process.StartTime.ToUniversalTime().Ticks, GuiPath = path };
    }

    private void PrepareProfile(Profile p)
    {
        foreach (var directory in new[] { p.Home, p.UserData, p.LocalData })
            Directory.CreateDirectory(directory);
        Store.Restrict(p.Home);
        Store.Restrict(p.UserData);
        store.Sync(p);
        Config.Apply(p);
    }

    internal static ProcessStartInfo BuildCliStartInfo(Profile p, string executable, string folder, bool standalone)
    {
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException("请选择有效的 CLI 工作目录。");
        var info = IsolatedProcess(p, Path.Combine(Environment.SystemDirectory, "conhost.exe"));
        info.WorkingDirectory = Path.GetFullPath(folder);
        // Hosts started by an agent can inherit non-interactive terminal hints.
        info.Environment["TERM"] = "xterm-256color";
        foreach (var name in new[] { "CODEX_THREAD_ID", "CODEX_TURN_ID", "CODEX_SHELL", "CODEX_INTERNAL_ORIGINATOR_OVERRIDE", "NO_COLOR" })
            info.Environment.Remove(name);
        info.ArgumentList.Add(executable);
        if (standalone) info.ArgumentList.Add("--no-daemon");
        info.ArgumentList.Add("--cd");
        info.ArgumentList.Add(info.WorkingDirectory);
        return info;
    }

    private static bool SupportsStandalone(Profile p, string executable)
    {
        var help = IsolatedProcess(p, executable);
        help.CreateNoWindow = true;
        help.RedirectStandardOutput = true;
        help.ArgumentList.Add("--help");
        using var probe = Process.Start(help) ?? throw new InvalidOperationException("无法检查 Codex CLI 版本。");
        var output = probe.StandardOutput.ReadToEndAsync();
        if (!probe.WaitForExit(5000))
        {
            probe.Kill(true);
            throw new TimeoutException("Codex CLI 版本检查超时。");
        }
        return output.GetAwaiter().GetResult().Contains("--no-daemon", StringComparison.Ordinal);
    }

    public async Task LaunchCli(Profile p, string folder)
    {
        if (p.PendingMigration) throw new InvalidOperationException("请先完成实例迁移。");
        using var current = LiveCli(p);
        if (current != null)
        {
            if (!ActivateCli(p, current)) throw new InvalidOperationException("CLI 正在启动，稍后可再次定位。");
            return;
        }
        var record = await Task.Run(() =>
        {
            var cli = ModelCatalog.FindCli(p, store);
            var info = BuildCliStartInfo(p, cli, folder, SupportsStandalone(p, cli));
            Discover(p);
            using var gui = Live(p);
            if (gui == null) PrepareProfile(p);
            // A running desktop keeps ownership of auth/config and its runtime MCP entries.
            using var terminal = Process.Start(info) ?? throw new InvalidOperationException("无法打开终端。");
            if (terminal.WaitForExit(1100))
                throw new InvalidOperationException($"CLI 已退出（{terminal.ExitCode}），请检查实例登录和工作目录。");
            return Record(terminal, info.FileName);
        });
        p.CliProcess = record;
        p.CliDirectory = Path.GetFullPath(folder);
        p.LastError = "";
        store.Save();
        using var opened = LiveCli(p);
        if (opened != null) ActivateCli(p, opened);
    }

    public static bool ActivateCli(Profile profile, Process host)
    {
        if (host.HasExited) return false;
        // Windows may assign the console window to either conhost or its client.
        var candidates = new HashSet<int> { host.Id };
        using var searcher = new ManagementObjectSearcher(
            $"SELECT ProcessId FROM Win32_Process WHERE ParentProcessId={host.Id} AND Name='codex.exe'");
        foreach (ManagementObject row in searcher.Get())
        {
            using (row) candidates.Add(Convert.ToInt32(row["ProcessId"]));
        }
        IntPtr console = IntPtr.Zero;
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var owner);
            if (!candidates.Contains((int)owner)) return true;
            var kind = new StringBuilder(64);
            GetClassName(handle, kind, kind.Capacity);
            if (kind.ToString() != "ConsoleWindowClass") return true;
            console = handle;
            return false;
        }, IntPtr.Zero);
        if (console == IntPtr.Zero || host.HasExited) return false;
        SetWindowText(console, "Codex CLI · " + profile.Name);
        return FocusWindow(console);
    }
    public static bool IsMinimized(Profile profile)
    {
        using var process = Live(profile);
        if (process == null) return false;
        var handle = process.MainWindowHandle;
        return handle == IntPtr.Zero || IsIconic(handle) || !IsWindowVisible(handle);
    }

    internal static ProcessStartInfo ThreadStartInfo(Profile profile, string gui, Guid threadId)
    {
        var info = BuildStartInfo(profile, gui);
        info.ArgumentList.Add("--single-argument");
        info.ArgumentList.Add($"codex://threads/{threadId:D}");
        return info;
    }

    public async Task Launch(Profile p, Guid? threadId = null)
    {
        if (p.PendingMigration) throw new InvalidOperationException("旧公司数据尚未迁移。请先完全退出旧公司 Codex，再点击“迁移旧公司”。当前个人窗口可以继续使用。");
        p.Status = "正在启动…";
        var record = await Task.Run(() =>
        {
            using var mutex = new Mutex(false, "Local\\CodexMulti-Launch-" + WindowsIdentity.GetCurrent().User!.Value + "-" + p.Id);
            bool owned; try { owned = mutex.WaitOne(15000); } catch (AbandonedMutexException) { owned = true; }
            if (!owned) throw new InvalidOperationException("此实例的另一个启动操作尚未结束。");
            try
            {
                Discover(p);
                using var existing = Live(p);
                if (existing != null)
                {
                    if (threadId.HasValue)
                    {
                        // Deliver the URI through this profile's Electron single-instance lock.
                        var target = p.Process!.GuiPath;
                        if (!File.Exists(target)) target = FindGui();
                        using var relay = Process.Start(ThreadStartInfo(p, target, threadId.Value))
                            ?? throw new InvalidOperationException("无法将对话链接发送到该实例。");
                        if (!relay.WaitForExit(9000) || relay.ExitCode != 0)
                            throw new InvalidOperationException("Codex 尚未确认对话跳转，请稍后重试。");
                    }
                    Activate(existing.Id);
                    return p.Process!;
                }
                var gui = FindGui(); VerifyCompatibility(gui);
                using var terminal = LiveCli(p);
                if (terminal == null) PrepareProfile(p);
                var start = threadId.HasValue ? ThreadStartInfo(p, gui, threadId.Value) : BuildStartInfo(p, gui);
                using var process = Process.Start(start) ?? throw new InvalidOperationException("Windows 没有返回启动进程。");
                var r = Record(process, gui);
                if (process.WaitForExit(1800)) throw new InvalidOperationException("Codex 提前退出，退出码 " + process.ExitCode + "。请查看实例日志，数据和登录均已保留。");
                return r;
            }
            finally { mutex.ReleaseMutex(); }
        });
        p.Process = record; p.LastError = ""; p.Status = "运行中"; store.Save();
    }
    public static bool Activate(int pid)
    {
        var candidates = new List<(IntPtr Handle,bool Visible,string Title)>();
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var owner);
            if (owner != pid) return true;
            var title = new StringBuilder(1024); GetWindowText(handle, title, title.Capacity);
            if (title.Length == 0 && !IsWindowVisible(handle)) return true;
            candidates.Add((handle,IsWindowVisible(handle),title.ToString())); return true;
        }, IntPtr.Zero);
        var selected = candidates.Where(w => w.Visible || w.Title.StartsWith("Codex") || w.Title == "ChatGPT")
            .OrderByDescending(w => w.Visible)
            .ThenByDescending(w => w.Title.StartsWith("Codex") || w.Title == "ChatGPT")
            .FirstOrDefault();
        return FocusWindow(selected.Handle);
    }

    private static bool FocusWindow(IntPtr handle)
    {
        if (handle == IntPtr.Zero) return false;
        if (IsIconic(handle) || !IsWindowVisible(handle)) ShowWindowAsync(handle, IsIconic(handle) ? 9 : 5);
        SetForegroundWindow(handle);
        return true;
    }
    public static async Task Stop(Profile p, bool force = false, bool cliOnly = false)
    {
        p.Status = "正在停止…";
        await Task.Run(() =>
        {
            using var mutex = new Mutex(false, "Local\\CodexMulti-Launch-" + WindowsIdentity.GetCurrent().User!.Value + "-" + p.Id);
            bool owned; try { owned = mutex.WaitOne(15000); } catch (AbandonedMutexException) { owned = true; }
            if (!owned) throw new InvalidOperationException("此实例的启动操作尚未结束，请稍后重试停止。");
            try
            {
                if (!cliOnly)
                {
                    Discover(p);
                    using var process = Live(p);
                    if (process != null) StopProcessTree(process, force);
                }
                using var terminal = LiveCli(p);
                if (terminal != null) StopProcessTree(terminal, force);
            }
            finally { mutex.ReleaseMutex(); }
        });
        if (!cliOnly) p.Process = null;
        p.CliProcess = null;
        p.LastError = "";
        p.Status = cliOnly ? "CLI 已停止" : "已停止";
    }
    private sealed record TrackedProcess(int Id, long StartTicks);
    private static Process? OpenTracked(TrackedProcess tracked)
    {
        try
        {
            var process = Process.GetProcessById(tracked.Id);
            if (!process.HasExited && process.StartTime.ToUniversalTime().Ticks == tracked.StartTicks) return process;
            process.Dispose();
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        return null;
    }
    private static void TrackDescendants(Dictionary<int, TrackedProcess> tracked)
    {
        using var searcher = new ManagementObjectSearcher("SELECT ProcessId,ParentProcessId FROM Win32_Process");
        var children = new Dictionary<int,List<int>>();
        foreach (ManagementObject item in searcher.Get()) using (item)
        {
            var parent = Convert.ToInt32(item["ParentProcessId"]); var id = Convert.ToInt32(item["ProcessId"]);
            if (!children.TryGetValue(parent,out var list)) children[parent] = list = new();
            list.Add(id);
        }
        var queue = new Queue<TrackedProcess>(tracked.Values);
        while(queue.TryDequeue(out var parent))
        {
            // A reused parent PID must never pull another instance into the shutdown set.
            using var owner = OpenTracked(parent);
            if (owner == null || !children.TryGetValue(parent.Id,out var ids)) continue;
            foreach(var id in ids)
            {
                if(tracked.ContainsKey(id)) continue;
                try
                {
                    using var child = Process.GetProcessById(id);
                    var ticks = child.StartTime.ToUniversalTime().Ticks;
                    if(child.HasExited || ticks < parent.StartTicks) continue;
                    var record = new TrackedProcess(id,ticks); tracked[id] = record; queue.Enqueue(record);
                }
                catch(ArgumentException) { }
                catch(InvalidOperationException) { }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 5)
                {
                    // A candidate from the process snapshot may already have exited or its PID
                    // may have been reused. Only track children with a verified start time.
                }
            }
        }
    }
    internal static void StopProcessTree(Process root, bool force, Action<Process>? requestClose = null)
    {
        var tracked = new Dictionary<int,TrackedProcess> { [root.Id] = new(root.Id,root.StartTime.ToUniversalTime().Ticks) };
        // Capture helpers before closing the UI: Electron can exit while its CLI/MCP children stay alive.
        TrackDescendants(tracked);
        if(!force && !root.HasExited)
        {
            try
            {
                if(requestClose != null) requestClose(root);
                else root.CloseMainWindow();
            }
            catch(InvalidOperationException) when(root.HasExited) { }
            root.WaitForExit(1500);
        }
        TrackDescendants(tracked);
        var deadline = Environment.TickCount64 + 5000;
        do
        {
            foreach(var item in tracked.Values)
            {
                using var process = OpenTracked(item);
                if(process == null) continue;
                try { process.Kill(entireProcessTree:true); }
                catch(InvalidOperationException) { }
                catch(System.ComponentModel.Win32Exception) when(process.HasExited) { }
            }
            var remaining = tracked.Values.Where(item => {using var process=OpenTracked(item);return process!=null;}).ToArray();
            if(remaining.Length == 0) return;
            Thread.Sleep(80);
        } while(Environment.TickCount64 < deadline);
        throw new InvalidOperationException("此实例的部分后台进程尚未退出，请重试停止。PID：" + string.Join(", ",tracked.Values.Where(item=>{using var process=OpenTracked(item);return process!=null;}).Select(item=>item.Id)));
    }
    public static void SetWindowLabel(Profile p)
    {
        using var process = Live(p); if (process == null) return;
        EnumWindows((h, _) => { GetWindowThreadProcessId(h, out var id); if (id == process.Id && IsWindowVisible(h)) { var b = new StringBuilder(1024); GetWindowText(h, b, 1024); if (b.ToString() is "ChatGPT" or "Codex" || b.ToString().StartsWith("Codex · ")) SetWindowText(h, "Codex · " + p.Name); } return true; }, IntPtr.Zero);
    }
    private delegate bool EnumCallback(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumCallback callback, IntPtr data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(IntPtr hwnd, int command);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int count);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] private static extern bool SetWindowText(IntPtr hwnd, string text);
}
