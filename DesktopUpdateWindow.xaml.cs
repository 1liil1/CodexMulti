using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace CodexMulti;

internal partial class DesktopUpdateWindow : Window
{
    private readonly Store store;
    private readonly CancellationTokenSource lifetime = new();
    private CancellationTokenSource? download;
    private DesktopRelease? release;
    private string? package;
    private Version? installed;
    private bool deploying;
    private bool systemInstaller;
    internal bool Working => deploying;

    internal DesktopUpdateWindow(Store store)
    {
        InitializeComponent();
        this.store = store;
        Badges.IsChecked = store.Data.ShowInstanceBadges;
        Loaded += async (_, _) => await CheckAsync();
        Closing += OnClosing;
        Closed += (_, _) => { lifetime.Cancel(); download?.Cancel(); };
    }

    private void BadgeClick(object sender, RoutedEventArgs e)
    {
        store.Data.ShowInstanceBadges = Badges.IsChecked == true;
        try { store.Save(); }
        catch (Exception ex) { Status.Text = Secrets.Redact(ex.Message); }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (!deploying) return;
        e.Cancel = true;
        Status.Text = "正在更新，请等待结果。";
    }

    private async void CheckClick(object sender, RoutedEventArgs e) => await CheckAsync();

    private async void AutoClick(object sender, RoutedEventArgs e) => await SelectProgram(null);

    private async Task SelectProgram(string? path)
    {
        var previous = store.Data.DesktopPath;
        store.Data.DesktopPath = path;
        try { store.Save(); }
        catch (Exception ex) { store.Data.DesktopPath = previous; Status.Text = Secrets.Redact(ex.Message); return; }
        await CheckAsync();
    }

    private async void PickClick(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog { Title = "选择 Codex 桌面程序或快捷方式", Filter = "桌面程序和快捷方式|*.exe;*.lnk", DereferenceLinks = false };
        if (picker.ShowDialog(this) != true) return;
        try
        {
            var path = Path.GetExtension(picker.FileName).Equals(".lnk", StringComparison.OrdinalIgnoreCase)
                ? DesktopDiscovery.ShortcutTarget(picker.FileName) : picker.FileName;
            if (!DesktopDiscovery.IsGui(path)) throw new IOException("请选择旁边有 resources/app.asar 的桌面程序，或直接指向它的快捷方式。");
            Pick.IsEnabled = Auto.IsEnabled = Check.IsEnabled = false;
            await Task.Run(() => Launcher.VerifyCompatibility(path!));
            await SelectProgram(path);
        }
        catch (Exception ex) { Status.Text = Secrets.Redact(ex.Message); }
        finally { Pick.IsEnabled = Check.IsEnabled = true; Auto.IsEnabled = store.Data.DesktopPath != null; }
    }

    private async Task CheckAsync()
    {
        Pick.IsEnabled = Auto.IsEnabled = Check.IsEnabled = Action.IsEnabled = Sync.IsEnabled = false;
        Action.Content = "下载安装包";
        package = null;
        systemInstaller = false;
        release = null;
        Versions.Text = "正在检查系统安装版本…";
        Status.Text = "正在读取安装包和实例插件清单…";
        try
        {
            var profiles = store.Data.Profiles.Where(p => !p.Archived && !p.PendingMigration).ToArray();
            var gui = await Task.Run(() => Launcher.FindGui(store));
            Versions.ToolTip = gui;
            try { installed = CodexDesktopUpdate.PackageVersion(gui); }
            catch (IOException)
            {
                installed = null;
                Versions.Text = "桌面客户端  ·  " + FileVersionInfo.GetVersionInfo(gui).ProductVersion;
                Details.Text = await Task.Run(() => Inventory(gui, profiles));
                Sync.IsEnabled = true;
                Status.Text = "已识别独立安装目录。此版本的客户端升级由原安装渠道提供。";
                return;
            }
            Details.Text = await Task.Run(() => Inventory(gui, profiles));
            Sync.IsEnabled = true;
            Versions.Text = $"已安装 {installed}";
            release = await CodexDesktopUpdate.Latest(lifetime.Token);
            Versions.Text += $"     /     镜像稳定版 {release.Version}";
            bool newer = release.Version > installed;
            Action.IsEnabled = newer;
            Status.Text = newer ? $"安装包 {release.Bytes / 1048576.0:N0} MB · 下载后可安装。旧窗口退出后，新启动的实例加载配套插件。"
                : "本机已达到镜像稳定版本。通过多开器重新启动旧版实例后，可重新检查插件缓存。";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) { if (Versions.Text == "正在检查系统安装版本…") Versions.Text = "请选择已安装的桌面程序"; Status.Text = "检查失败  " + Secrets.Redact(ex.Message); }
        finally { Check.IsEnabled = Pick.IsEnabled = true; Auto.IsEnabled = store.Data.DesktopPath != null; }
    }

    private static string Inventory(string gui, IEnumerable<Profile> profiles)
    {
        var plugins = DesktopPlugins.Bundled(gui);
        var text = new StringBuilder();
        foreach (var p in profiles)
        {
            using var live = Launcher.Live(p);
            string state = live == null ? "未运行" : "运行中";
            if (live != null && p.Process != null)
            {
                try { state += "  " + CodexDesktopUpdate.PackageVersion(p.Process.GuiPath); }
                catch (IOException) { state += " · 版本暂不可读"; }
            }
            text.AppendLine($"{p.Name}   ·   {state}");
            foreach (var plugin in plugins)
            {
                var cache = DesktopPlugins.Cached(p, plugin);
                if (cache == null && plugin.Name is not ("browser" or "chrome" or "computer-use" or "unified-computer-use")) continue;
                string value = cache == null ? $"未缓存（内置 {plugin.Version}）" : cache == plugin.Version ? $"{cache}  ✓" :
                    Version.TryParse(cache, out var old) && Version.TryParse(plugin.Version, out var bundled) && old > bundled
                        ? $"{cache}（高于安装包）" : $"{cache}  →  {plugin.Version}（可同步）";
                text.AppendLine($"    {plugin.Label}   {value}");
            }
            text.AppendLine();
        }
        return text.ToString().TrimEnd();
    }

    private void CancelClick(object sender, RoutedEventArgs e) => download?.Cancel();

    private async Task SyncProfiles(string gui)
    {
        var profiles = store.Data.Profiles.Where(p => !p.Archived && !p.PendingMigration).ToArray();
        var failures = new List<string>();
        var updated = 0;
        foreach (var profile in profiles)
        {
            Status.Text = $"正在同步 {profile.Name} 的内置插件…";
            try { updated += await Task.Run(() => DesktopPlugins.Stage(profile, gui)); }
            catch (Exception ex) { failures.Add($"{profile.Name} · {Secrets.Redact(ex.Message)}"); }
        }
        Details.Text = await Task.Run(() => Inventory(gui, profiles));
        if (failures.Count > 0) throw new IOException($"已同步 {updated} 项。请重试以下实例。\n" + string.Join("\n", failures));
        Status.Text = $"已校对 {profiles.Length} 个实例，更新 {updated} 项缓存。运行中的实例重新启动后生效。";
    }

    private async void SyncClick(object sender, RoutedEventArgs e)
    {
        Pick.IsEnabled = Auto.IsEnabled = Sync.IsEnabled = Check.IsEnabled = Action.IsEnabled = false;
        deploying = true;
        try { await SyncProfiles(await Task.Run(() => Launcher.FindGui(store))); }
        catch (Exception ex) { Status.Text = Secrets.Redact(ex.Message); }
        finally { deploying = false; Pick.IsEnabled = Sync.IsEnabled = Check.IsEnabled = true; Auto.IsEnabled = store.Data.DesktopPath != null; Action.IsEnabled = release != null && release.Version > installed; }
    }

    private async void ActionClick(object sender, RoutedEventArgs e)
    {
        if (release == null || !Action.IsEnabled) return;
        Pick.IsEnabled = Auto.IsEnabled = Action.IsEnabled = Check.IsEnabled = Sync.IsEnabled = false;
        try
        {
            if (package == null)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
                download = cts;
                Cancel.Visibility = Bar.Visibility = Visibility.Visible;
                Bar.Value = 0;
                Status.Text = "正在下载 Windows 安装包…";
                package = await CodexDesktopUpdate.Download(store.Root, release, new Progress<double>(p => Bar.Value = p), cts.Token);
                Action.Content = "安装客户端与配套插件";
                Status.Text = "安装包校验通过。Windows 将验证签名；窗口占用时可能延后注册。";
            }
            else if (systemInstaller)
            {
                Process.Start(new ProcessStartInfo(package) { UseShellExecute = true });
                Status.Text = "请在 Windows 安装程序中确认，完成后点击“重新检查”。下一次启动实例时会同步配套插件。";
            }
            else
            {
                deploying = true;
                Status.Text = "正在验证签名并提交 Windows 部署…";
                await CodexDesktopUpdate.Deploy(package, release);
                var gui = await Task.Run(() => Launcher.FindGui(store));
                installed = CodexDesktopUpdate.PackageVersion(gui);
                Versions.Text = $"已安装 {installed}     /     镜像稳定版 {release.Version}";
                if (installed >= release.Version) await SyncProfiles(gui);
                else Status.Text = "Windows 已受理安装。保存工作并退出旧窗口后，新启动的实例将同步配套插件。";
                release = null;
            }
        }
        catch (UnauthorizedAccessException ex) when (deploying && package != null)
        {
            systemInstaller = true;
            Action.Content = "打开 Windows 安装程序";
            Status.Text = ex.Message;
        }
        catch (OperationCanceledException) { Status.Text = download?.IsCancellationRequested == true ? "下载已取消，可重试。" : "下载超时，可重试。"; }
        catch (Exception ex) { Status.Text = Secrets.Redact(ex.Message); }
        finally
        {
            deploying = false;
            download = null;
            Cancel.Visibility = Bar.Visibility = Visibility.Collapsed;
            Check.IsEnabled = true;
            Pick.IsEnabled = true;
            Auto.IsEnabled = store.Data.DesktopPath != null;
            Sync.IsEnabled = true;
            Action.IsEnabled = release != null;
        }
    }
}
