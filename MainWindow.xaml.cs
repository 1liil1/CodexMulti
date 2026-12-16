using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace CodexMulti;

public partial class MainWindow : Window
{
    private readonly Store store;
    private readonly Launcher launcher;
    private readonly Forms.NotifyIcon tray;
    private readonly DispatcherTimer timer;
    private ConversationWindow? conversationWindow;
    private bool exiting;
    private bool busy;
    public MainWindow(Store store)
    {
        InitializeComponent(); this.store = store; launcher = new Launcher(store);
        Height=Math.Min(Height,SystemParameters.WorkArea.Height-40);
        tray = new Forms.NotifyIcon { Icon = System.Drawing.SystemIcons.Application, Text = "Codex 多开管理器", Visible = true };
        var menu = new Forms.ContextMenuStrip(); menu.Items.Add("打开管理器", null, (_, _) => Dispatcher.Invoke(Reveal)); menu.Items.Add("退出管理器（保留 Codex 窗口）", null, (_, _) => Dispatcher.Invoke(ExitManager));
        tray.ContextMenuStrip = menu; tray.DoubleClick += (_, _) => Dispatcher.Invoke(Reveal);
        Closing += ClosingWindow;
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4) }; timer.Tick += (_, _) => UpdateStatuses(); timer.Start();
        foreach (var p in store.Data.Profiles.Where(p => !p.Archived && !p.PendingMigration)) { try { Launcher.Discover(p); } catch { } }
        RefreshCards(); store.Save();
    }
    public void Reveal() { Show(); WindowState = WindowState.Normal; Activate(); }
    private void ClosingWindow(object? sender, CancelEventArgs e) { if (!exiting) { e.Cancel = true; Hide(); } }
    public void ExitManager() { exiting = true; timer.Stop(); tray.Dispose(); System.Windows.Application.Current.Shutdown(); }
    public async Task HandleArguments(string[] args)
    {
        if (args.Length > 0 && args[0] == "--exit") { if(!busy) ExitManager(); return; }
        if (args.Length == 2 && args[0] == "--view-thread") { await ShowConversationWindow().OpenLink(args[1]); return; }
        if (args.Length >= 2 && args[0] == "--capture") { CaptureWindow(System.Windows.Application.Current.Windows.OfType<Window>().LastOrDefault(w=>w.IsVisible) ?? this,args[1]); return; }
        if (args.Length >= 2 && args[0] == "--launch") { await Guard(async () => await launcher.Launch(store.Get(args[1])), store.Data.Profiles.FirstOrDefault(p => p.Id == args[1])); }
        else if(args.Length>0 && args[0]=="--refresh-models") {await RefreshModelLists(args.Length>1 ? new[]{store.Get(args[1])} : store.Data.Profiles.Where(p=>!p.Archived && !p.PendingMigration).ToArray());}
        else if (args.Length >= 2 && args[0] == "--migrate-company") { var p=store.Get(args[1]);await Guard(async () => await Migration.Company(store,p),p); }
        else if (args.Length > 0 && args[0] == "--export") { Integration.Export(args.Length > 1 ? args[1] : null); }
        else if (args.Length > 0 && args[0] == "--import-api") { await Guard(() => { foreach (var p in Imports.Read().Where(p => p.AuthKind == "ApiKey" && p.Problem == null)) Imports.Apply(store,p); return Task.CompletedTask; }); }
        else if (args.Length >= 2 && args[0] == "--copy") { await Guard(() => { var p = JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(store.Get(args[1])))!; p.Id=Guid.NewGuid().ToString("N"); p.Name+=" · 副本"; p.Process=null; p.PendingMigration=false; p.SourceProviderId=""; p.AppliedFingerprint=""; p.LastError=""; p.Sandbox="unelevated"; store.SetDirectories(p); store.Data.Profiles.Add(p); store.Save(); return Task.CompletedTask; }); }
        else Reveal();
        RefreshCards();
    }
    private void UpdateStatuses()
    {
        if (busy) return;
        var running = 0;
        foreach (var p in store.Data.Profiles.Where(p => !p.Archived))
        {
            using var process = Launcher.Live(p);
            if (p.PendingMigration) p.Status = "等待迁移旧公司记录";
            else if (process != null) { running++; p.Status = p.AppliedFingerprint.Length > 0 && p.AppliedFingerprint != Config.Fingerprint(p) ? "运行中 · 配置待重启生效" : "运行中"; Launcher.SetWindowLabel(p); }
            else if (p.LastError.Length > 0) p.Status = "启动异常 · 查看日志";
            else if (p.AuthKind == "ChatGPT" && !File.Exists(Path.Combine(p.Home, "auth.json"))) p.Status = "未登录 · 启动后完成官方登录";
            else p.Status = "未启动";
        }
        Summary.Text = $"{store.Data.Profiles.Count(p => !p.Archived)} 个实例  ·  {running} 个运行中";
    }
    private void RefreshCards() { Cards.ItemsSource = null; Cards.ItemsSource = store.Data.Profiles.Where(p => !p.Archived).OrderBy(p=>p.PendingMigration).ToList(); MigrationBanner.Visibility = store.Data.Profiles.Any(p => p.PendingMigration && !p.Archived) ? Visibility.Visible : Visibility.Collapsed; UpdateStatuses(); }
    private static Profile Target(object sender) => (Profile)((FrameworkElement)sender).Tag;
    private async Task Guard(Func<Task> action, Profile? p = null)
    {
        if (busy) { Footer.Text = "正在处理上一个操作，请稍候。"; return; }
        busy = true;
        Cards.IsEnabled = false;
        try { await action(); Footer.Text = "操作完成。"; }
        catch (Exception ex)
        {
            var text = Secrets.Redact(ex.Message, p == null ? "" : Secrets.Unprotect(p.ProtectedKey));
            if (p != null) { store.Log(p, Secrets.Redact(ex.ToString(), Secrets.Unprotect(p.ProtectedKey))); p.Status = "操作失败 · 查看日志"; }
            Footer.Text = text;
        }
        finally { busy = false; Cards.IsEnabled = true; RefreshCards(); }
    }
    private async void LaunchClick(object sender, RoutedEventArgs e) { var p = Target(sender); await Guard(() => launcher.Launch(p), p); }
    private async Task RefreshModelLists(Profile[] profiles)
    {
        string? summary=null;
        await Guard(async ()=>
        {
            using var catalog=new ModelCatalog(store);var failures=new System.Collections.Generic.List<string>();var count=0;
            foreach(var p in profiles)
            {
                Footer.Text=$"正在刷新模型 {count+failures.Count+1}/{profiles.Length}：{p.Name}…";
                try{await catalog.Refresh(p);store.Save();count++;}
                catch(Exception ex){failures.Add(p.Name+"："+Secrets.Redact(ex.Message,Secrets.Unprotect(p.ProtectedKey)));}
            }
            summary=$"已刷新 {count} 个实例。可在“编辑”的模型列表中选择；运行中的 Codex 重启后加载新列表。";
            if(failures.Count>0)summary+="\n"+string.Join("\n",failures);
        });
        if(summary!=null)Footer.Text=summary;
    }
    private async void RefreshModelsClick(object sender,RoutedEventArgs e)=>await RefreshModelLists(new[]{Target(sender)});
    private async void RefreshAllModelsClick(object sender,RoutedEventArgs e)=>await RefreshModelLists(store.Data.Profiles.Where(p=>!p.Archived && !p.PendingMigration).ToArray());
    private async void StopClick(object sender, RoutedEventArgs e)
    {
        var p = Target(sender);
        if (MessageBox.Show(this, $"确定完全停止“{p.Name}”？\n\n此实例正在执行的任务会中断；聊天记录和登录会保留。", "停止实例", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Guard(async () => { await Launcher.Stop(p); store.Save(); }, p);
        if (p.Process == null && p.LastError.Length == 0) Footer.Text = $"“{p.Name}”已完全停止。";
    }
    private async void BatchClick(object sender, RoutedEventArgs e)
    {
        var chosen = store.Data.Profiles.Where(p => !p.Archived && p.Selected).ToList();
        if (chosen.Count == 0) { Footer.Text = "请先勾选要启动的实例。"; return; }
        await Guard(async () => { var failed = new System.Collections.Generic.List<string>(); foreach (var p in chosen) { try { await launcher.Launch(p); } catch (Exception ex) { store.Log(p, ex.Message); failed.Add(p.Name + "：" + p.LastError); } } if (failed.Count > 0) throw new InvalidOperationException(string.Join("\n", failed)); });
    }
    private void NewClick(object sender, RoutedEventArgs e) { if(busy) return; var p = store.Create("", "ApiKey"); if (new EditorWindow(p, false) { Owner = this }.ShowDialog() == true) { store.Data.Profiles.Add(p); store.Save(); RefreshCards(); } }
    private void EditClick(object sender, RoutedEventArgs e)
    {
        var p = Target(sender); if (new EditorWindow(p, true) { Owner = this }.ShowDialog() == true) { store.Save(); RefreshCards(); Footer.Text = "配置已保存，运行中的实例在下次启动时应用。"; }
    }
    private void CopyClick(object sender, RoutedEventArgs e)
    {
        var original = Target(sender); var p = JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(original))!;
        p.Id = Guid.NewGuid().ToString("N"); p.Name += " · 副本"; p.Process = null; p.PendingMigration = false; p.LastError = ""; p.SourceProviderId = ""; p.AppliedFingerprint = ""; p.Sandbox = "unelevated"; store.SetDirectories(p);
        if (new EditorWindow(p, false) { Owner = this }.ShowDialog() == true) { store.Data.Profiles.Add(p); store.Save(); RefreshCards(); Footer.Text = p.AuthKind == "ChatGPT" ? "副本已创建。启动后请使用同一账号重新完成官方登录。" : "副本已创建，聊天和配置独立保存。"; }
    }
    private async void ImportClick(object sender, RoutedEventArgs e)
    {
        await Guard(async () =>
        {
            var providers = await Task.Run(() => Imports.Read());
            var dialog = new ImportWindow(providers) { Owner = this };
            if (dialog.ShowDialog() != true) return;
            foreach (var p in dialog.Selected) Imports.Apply(store, p);
        });
    }
    private async void MigrateClick(object sender, RoutedEventArgs e) {var p=store.Get("company");await Guard(()=>Migration.Company(store,p),p);}
    private async void SyncClick(object sender, RoutedEventArgs e) => await Guard(() => { foreach (var p in store.Data.Profiles.Where(p => !p.Archived && !p.PendingMigration)) store.Sync(p); return Task.CompletedTask; });
    private void RefreshClick(object sender, RoutedEventArgs e) { if (busy) return; foreach (var p in store.Data.Profiles.Where(p => !p.Archived && !p.PendingMigration)) { try { Launcher.Discover(p); } catch { } } RefreshCards(); }
    private void DataClick(object sender, RoutedEventArgs e) { var p = Target(sender); var path = p.PendingMigration ? Path.Combine(Store.UserRoot, ".codex") : p.Home; Directory.CreateDirectory(path); Integration.Open(path); }
    private void SharedClick(object sender, RoutedEventArgs e) => Integration.Open(store.Shared);
    private void ShortcutClick(object sender, RoutedEventArgs e) { try { Integration.Shortcut(Target(sender)); Footer.Text = "已在桌面创建实例快捷方式。"; } catch (Exception ex) { Footer.Text = ex.Message; } }
    private void LogClick(object sender, RoutedEventArgs e) { var p = Target(sender); var f = Path.Combine(store.Root, "logs", p.Id + ".log"); if (File.Exists(f)) Integration.Open(f); else MessageBox.Show(this, string.IsNullOrEmpty(p.LastError) ? "此实例暂无错误日志。" : p.LastError, "实例日志"); }
    private ConversationWindow ShowConversationWindow()
    {
        Reveal();
        if (conversationWindow == null)
        {
            conversationWindow = new ConversationWindow(store) { Owner = this };
            conversationWindow.Closed += (_, _) => conversationWindow = null;
            conversationWindow.Show();
        }
        conversationWindow.Activate();
        return conversationWindow;
    }
    private void ViewConversationClick(object sender, RoutedEventArgs e) => ShowConversationWindow();
    private void ExportClick(object sender, RoutedEventArgs e) { try { Integration.Export(); } catch (Exception ex) { Footer.Text = ex.Message; } }
    private void ExitClick(object sender, RoutedEventArgs e) => ExitManager();
    private void MigrationInfoClick(object sender, RoutedEventArgs e) => MessageBox.Show(this, "迁移前请完全退出旧公司 Codex。个人实例保留原位置；公司聊天复制到独立目录，旧数据及 Git 工作树保留。\n\n迁移成功后自动接管旧快捷方式。回滚请先退出新公司实例，再运行安装目录中的 Rollback.ps1；新实例中产生的数据会保留。\n\n备份目录：" + Path.Combine(store.Root, "backups"), "迁移与回滚");
    private void MoreClick(object sender, RoutedEventArgs e)
    {
        var p = Target(sender); var menu = new ContextMenu();
        var force = new MenuItem { Header = "强制停止此实例…" }; force.Click += async (_, _) => { if (MessageBox.Show(this, "这会中断此实例中正在运行的任务。确定强制停止？", p.Name, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes) await Guard(async () => { await Launcher.Stop(p, true); store.Save(); }, p); }; menu.Items.Add(force);
        var archive = new MenuItem { Header = "移出列表（保留数据）" }; archive.Click += (_, _) => { using var process = Launcher.Live(p); if (process != null) { Footer.Text = "请先停止实例。"; return; } if (p.Id is "company" or "personal") { Footer.Text = "原有实例保留在列表中，以便迁移和回滚。"; return; } p.Archived = true; store.Save(); RefreshCards(); }; menu.Items.Add(archive);
        var exp = new MenuItem { Header = "导出此实例对话" }; exp.Click += (_, _) => Integration.Export(p.Id); menu.Items.Add(exp); menu.PlacementTarget=(FrameworkElement)sender; menu.Placement=System.Windows.Controls.Primitives.PlacementMode.Bottom; menu.IsOpen = true;
    }
    public void Capture(string file) => CaptureWindow(this,file);
    private static void CaptureWindow(Window window,string file)
    {
        window.UpdateLayout(); var visual=(FrameworkElement)window.Content;
        var bitmap = new RenderTargetBitmap((int)visual.ActualWidth, (int)visual.ActualHeight, 96, 96, PixelFormats.Pbgra32);
        var background=new DrawingVisual();using(var ctx=background.RenderOpen()){var bounds=new Rect(0,0,visual.ActualWidth,visual.ActualHeight);ctx.DrawRectangle(window.Background,null,bounds);ctx.DrawRectangle(new VisualBrush(visual),null,bounds);}bitmap.Render(background);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap)); Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!); using var stream = File.Create(file); encoder.Save(stream);
    }
}
