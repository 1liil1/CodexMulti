using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace CodexMulti;

internal static class ManagerUpdate
{
    internal static async Task Install(string root, ManagerRelease release, IProgress<UpdateProgress> progress, CancellationToken token)
    {
        if (release.Version <= ReleaseClient.Current) throw new InvalidOperationException("当前已是最新版本。");
        var installed = Path.Combine(root, "app", "CodexMulti.exe");
        if (!string.Equals(installed, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请从桌面快捷方式打开已安装的多开管理器，再进行升级。");
        var ticket = Guid.NewGuid().ToString("N");
        var stage = Path.Combine(root, "updates", ticket);
        Directory.CreateDirectory(stage);
        var handedOff = false;
        try
        {
            using var client = new ReleaseClient();
            await client.Prepare(release, stage, progress, token);
            File.Delete(Path.Combine(stage, "package.zip"));
            token.ThrowIfCancellationRequested();
            var script = Path.Combine(stage, "Apply-Update.ps1");
            File.Copy(Path.Combine(AppContext.BaseDirectory, "tools", "Apply-Update.ps1"), script);
            progress.Report(new("正在重启多开管理器…", 100));
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, @"Local\CodexMulti-Ready-" + ticket);
            using var manager = Process.GetCurrentProcess();
            var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = stage
            };
            foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script,
                "-ManagerPid", manager.Id.ToString(), "-ManagerStartTicks", manager.StartTime.ToUniversalTime().Ticks.ToString(),
                "-Version", release.Version.ToString() })
                info.ArgumentList.Add(arg);
            using var worker = Process.Start(info) ?? throw new InvalidOperationException("无法启动更新助手。");
            var deadline = Environment.TickCount64 + 15000;
            while (!ready.WaitOne(100))
            {
                if (worker.HasExited) throw new InvalidOperationException("更新助手未能启动。请检查安装目录和 Windows PowerShell。");
                if (Environment.TickCount64 > deadline)
                {
                    worker.Kill();
                    throw new TimeoutException("更新助手启动超时，请重试。");
                }
            }
            handedOff = true;
        }
        finally
        {
            if (!handedOff) CleanStage(root, ticket);
        }
    }

    internal static void CleanStage(string root, string ticket)
    {
        if (!Guid.TryParseExact(ticket, "N", out _)) return;
        var parent = Path.GetFullPath(Path.Combine(root, "updates"));
        var path = Path.GetFullPath(Path.Combine(parent, ticket));
        if (Path.GetDirectoryName(path) != parent || !Directory.Exists(path)) return;
        try
        {
            if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
            Directory.Delete(path, true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static async Task Acknowledge(MainWindow main, Store store, string[] args)
    {
        if (args.Length != 2 || !Guid.TryParseExact(args[1], "N", out _)) return;
        if (args[0] == "--update-failed")
        {
            main.Footer.Text = "升级失败，已恢复旧版。请稍后重新检查更新。";
            return;
        }
        if (args[0] != "--updated") return;
        var ticket = args[1];
        if (!EventWaitHandle.TryOpenExisting(@"Local\CodexMulti-Boot-" + ticket, out var ready)) return;
        using (ready)
        {
            await main.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            ready.Set();
        }
        main.Footer.Text = $"已升级至 v{ReleaseClient.Current}。";
        await Task.Delay(2500);
        var result = Path.Combine(store.Root, "updates", ticket, "result.txt");
        if (File.Exists(result)) CleanStage(store.Root, ticket);
    }
}
