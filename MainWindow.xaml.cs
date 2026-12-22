using System;
using System.Collections.Generic;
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
    private readonly Dictionary<string, InstanceTitleBadge> titleBadges = new();
    private readonly DispatcherTimer badgeTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private DesktopUpdateWindow? desktopUpdate;
    private readonly Forms.NotifyIcon tray;
    private readonly DispatcherTimer timer;
    private readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromHours(6) };
    private Task<ManagerRelease>? releaseCheck;
    private UpdateWindow? updateWindow;
    private readonly ActivityReader activityReader = new();
    private readonly CompletionReader completionReader;
    private readonly Queue<double> rateTrend = new();
    private readonly SpeedWindow monitor;
    private Profile[] profiles = [];
    private string? sortMetric;
    private bool ascending;
    private readonly HourBar[] hours = Enumerable.Range(0, 24).Select(hour => new HourBar(hour)).ToArray();
    private bool sampling;
    internal bool IsExiting => exiting;
    private ConversationWindow? conversationWindow;
    private bool exiting;
    private bool busy;
    public MainWindow(Store store, bool smoke = false)
    {
        InitializeComponent(); this.store = store; launcher = new Launcher(store);
        completionReader = new CompletionReader(smoke ? null : store.Root);
        DailyChart.ItemsSource = hours;
        VersionLabel.Text = "v" + typeof(MainWindow).Assembly.GetName().Version?.ToString(3);
        Height=Math.Min(Height,SystemParameters.WorkArea.Height-40);
        Width = Math.Min(Width, SystemParameters.WorkArea.Width - 30);
        InitializeColumns();
        monitor = new SpeedWindow(this, store);
        using var image = Application.GetResourceStream(new Uri("Assets/CodexMulti.ico", UriKind.Relative)).Stream;
        tray = new Forms.NotifyIcon { Icon = new System.Drawing.Icon(image, 32, 32), Text = "Codex 多开管理器", Visible = true };
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("打开管理器", null, (_, _) => Dispatcher.Invoke(Reveal));
        menu.Items.Add("检查更新", null, (_, _) => Dispatcher.Invoke(ShowUpdates));
        menu.Items.Add("Codex 客户端与插件", null, (_, _) => Dispatcher.Invoke(ShowDesktopUpdate));
        menu.Items.Add("显示 / 隐藏速度悬浮窗", null, (_, _) => Dispatcher.Invoke(() => SetMonitor(!monitor.IsVisible)));
        menu.Items.Add("退出管理器（保留 Codex 窗口）", null, (_, _) => Dispatcher.Invoke(ExitManager));
        tray.ContextMenuStrip = menu; tray.DoubleClick += (_, _) => Dispatcher.Invoke(Reveal);
        Closing += ClosingWindow;
        timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        timer.Tick += async (_, _) => await SampleAsync();
        foreach (var p in store.Data.Profiles.Where(p => !p.Archived && !p.PendingMigration)) { try { Launcher.Discover(p); } catch { } }
        RefreshCards();
        if (!smoke) store.Save();
        Loaded += async (_, _) =>
        {
            if (!smoke)
            {
                SetMonitor(store.Data.MonitorVisible, false);
                quotaReady = true;
                badgeTimer.Tick += (_, _) =>
                {
                    foreach (var badge in titleBadges.Values)
                        if (store.Data.ShowInstanceBadges) badge.Track(); else badge.Hide();
                };
                badgeTimer.Start();
                PollQuotas();
            }
            await SampleAsync();
            timer.Start();
            if (!smoke && !exiting)
            {
                updateTimer.Tick += async (_, _) => await CheckInBackground();
                updateTimer.Start();
                await CheckInBackground();
            }
        };
    }
    public void Reveal() { Show(); WindowState = WindowState.Normal; Activate(); }
    private void ClosingWindow(object? sender, CancelEventArgs e) { if (!exiting) { e.Cancel = true; Hide(); } }
    public void ExitManager()
    {
        if (desktopUpdate?.Working == true) { desktopUpdate.Activate(); return; }
        if (updateWindow?.InProgress == true && !updateWindow.HandedOff) { updateWindow.Activate(); return; }
        exiting = true;
        quotaShutdown.Cancel();
        quotaClient.Dispose();
        timer.Stop();
        badgeTimer.Stop();
        foreach (var badge in titleBadges.Values) badge.Close();
        titleBadges.Clear();
        updateTimer.Stop();
        var icon = tray.Icon;
        tray.Dispose();
        icon?.Dispose();
        Application.Current.Shutdown();
    }

    private void UpdateClick(object sender, RoutedEventArgs e) => ShowUpdates();
    private void DesktopUpdateClick(object sender, RoutedEventArgs e) => ShowDesktopUpdate();
    private void ShowDesktopUpdate()
    {
        if (desktopUpdate != null) { desktopUpdate.Activate(); return; }
        if (busy) return;
        Reveal();
        desktopUpdate = new DesktopUpdateWindow(store) { Owner = this };
        try { desktopUpdate.ShowDialog(); }
        finally { desktopUpdate = null; }
    }

    private void SyncTitleBadge(Profile p, Process? process)
    {
        var target = store.Data.ShowInstanceBadges && quotaReady ? process?.MainWindowHandle ?? IntPtr.Zero : IntPtr.Zero;
        titleBadges.TryGetValue(p.Id, out var badge);
        if (badge != null && (badge.Target != target || !badge.IsAlive))
        {
            titleBadges.Remove(p.Id);
            badge.Close();
            badge = null;
        }
        if (target == IntPtr.Zero) return;
        if (badge == null)
        {
            badge = new InstanceTitleBadge(target);
            titleBadges[p.Id] = badge;
        }
        badge.SetProfile(p);
        badge.Track();
    }

    private void ShowUpdates()
    {
        if (updateWindow != null) { updateWindow.Activate(); return; }
        if (busy) { Footer.Text = "请等待当前操作完成再检查更新。"; return; }
        Reveal();
        busy = true;
        try
        {
            updateWindow = new UpdateWindow(this, store);
            updateWindow.ShowDialog();
        }
        finally { updateWindow = null; busy = false; }
    }

    private async Task CheckInBackground()
    {
        try { await CheckRelease(); }
        catch (Exception ex) { Debug.WriteLine(ex.GetType().Name); }
    }

    internal Task<ManagerRelease> CheckRelease()
    {
        if (releaseCheck is { IsCompleted: false }) return releaseCheck;
        releaseCheck = FetchRelease();
        return releaseCheck;
    }

    private async Task<ManagerRelease> FetchRelease()
    {
        using var client = new ReleaseClient();
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(40));
        var latest = await client.Check(timeout.Token);
        bool newer = latest.Version > ReleaseClient.Current;
        UpdateLabel.Text = newer ? "升级 " + latest.Tag : "检查更新";
        UpdateButton.Foreground = (Brush)FindResource(newer ? "Green" : "Muted");
        return latest;
    }
    internal void SavePanelSettings()
    {
        if (busy) return;
        try { store.Save(); }
        catch (Exception ex) { Footer.Text = "保存悬浮窗设置失败 " + Secrets.Redact(ex.Message); }
    }
    internal void SetMonitor(bool visible, bool persist = true)
    {
        if (visible) monitor.Show(); else monitor.Hide();
        store.Data.MonitorVisible = visible;
        MonitorCaption.Text = visible ? "隐藏悬浮窗" : "显示悬浮窗";
        if (persist) SavePanelSettings();
    }
    private void MonitorClick(object sender, RoutedEventArgs e) => SetMonitor(!monitor.IsVisible);
    internal void ExpandClick(object sender, RoutedEventArgs e)
    {
        var profile = Target(sender);
        profile.Expanded = !profile.Expanded;
    }
    internal async void JumpClick(object sender, RoutedEventArgs e)
    {
        var tag = ((FrameworkElement)sender).Tag;
        var conversation = tag as ThreadDisplay;
        var profile = conversation?.Instance ?? (tag as Reminder)?.Instance ?? (Profile)tag;
        var thread = (tag as Reminder)?.Item.ThreadId ?? conversation?.Id;
        if (thread != null && conversation?.Cli != true && Guid.TryParse(thread, out var threadId))
        {
            await Guard(async () =>
            {
                await launcher.Launch(profile, threadId);
                if (tag is Reminder reminder) completionReader.Dismiss(reminder.Item);
            });
            return;
        }
        using var desktop = Launcher.Live(profile);
        using var terminal = Launcher.LiveCli(profile);
        var target = conversation?.Cli == true ? terminal ?? desktop : desktop ?? terminal;
        if (target != null && (target == terminal ? Launcher.ActivateCli(profile, target) : Launcher.Activate(target.Id))) return;
        if (target != null)
        {
            Reveal();
            Footer.Text = $"“{profile.Name}”仍在运行，暂时未找到可定位的窗口。";
            return;
        }
        await Guard(() => launcher.Launch(profile), profile);
    }
    internal void DismissReminder(Reminder reminder)
    {
        try { completionReader.Dismiss(reminder.Item); }
        catch (Exception ex) { Footer.Text = "保存提醒状态失败 " + Secrets.Redact(ex.Message); }
    }
    private async Task SampleAsync()
    {
        if (sampling || exiting) return;
        sampling = true;
        try
        {
            PollQuotas();
            UpdateStatuses();
            var tracking = profiles;
            var running = tracking.Where(p => p.Running).Select(p => p.Id).ToHashSet();
            var minimized = tracking.Where(p => p.DesktopRunning && Launcher.IsMinimized(p)).Select(p => p.Id).ToHashSet();
            var all = tracking.Where(p => !p.PendingMigration).Select(p => (p.Id, p.Home)).ToArray();
            var now = DateTimeOffset.UtcNow;
            var (samples, completed) = await Task.Run(() =>
                (activityReader.Poll(all, now, running), completionReader.Poll(all, now, minimized)));
            if (exiting || tracking != profiles) return;
            var daily = DailyUsage.Combine(samples.Select(sample => sample.Today));
            foreach (var p in tracking)
                p.ShowActivity(samples.FirstOrDefault(s => s.Id == p.Id) ?? new InstanceActivity(p.Id, []), daily.Output);
            ShowDaily(daily, now, samples.Any(sample => sample.Unavailable));
            if (sortMetric != null) ApplySort();
            var rate = tracking.Sum(p => p.Rate);
            var count = tracking.Sum(p => p.Count);
            rateTrend.Enqueue(rate);
            if (rateTrend.Count > 31) rateTrend.Dequeue();
            TrendLine.Points = Graph.Points(rateTrend, 300, 38);
            var area = new PointCollection(TrendLine.Points);
            area.Add(new Point(300, 38));
            area.Add(new Point(area[0].X, 38));
            TrendArea.Points = area;
            TotalRate.Text = rate.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            ConversationCount.Text = $"{count} 条执行中";
            monitor.Refresh(tracking, TotalRate.Text, count, daily);
            monitor.ShowReminders(tracking, completed);
        }
        catch (Exception ex) { Footer.Text = "速度统计暂不可用 " + Secrets.Redact(ex.Message); }
        finally { sampling = false; }
    }
    private void ShowDaily(DailyUsage daily, DateTimeOffset now, bool incomplete)
    {
        var local = now.ToLocalTime();
        TodayRate.Text = daily.Speed;
        TodayOutput.Text = daily.Tokens;
        TodayTotal.Text = $"总 token {daily.Total:N0}";
        TodayDuration.Text = daily.Duration;
        TodayFirstToken.Text = daily.FirstToken.Average;
        FirstTokenPanel.ToolTip = daily.FirstToken.Hint;
        TodaySummary.Text = incomplete ? $"部分记录暂不可读   ·   总 token {daily.Total:N0}" :
            $"{local:MM/dd}   ·   {daily.Turns} 轮有输出   ·   总 token {daily.Total:N0}";
        var peak = daily.Hourly.Max();
        foreach (var hour in hours) hour.Update(daily.Hourly[hour.Hour], peak, local.Hour);
    }

    private void SortClick(object sender, RoutedEventArgs e)
    {
        var metric = (string)((Button)sender).Tag;
        bool fastestFirst = metric == "ttft";
        if (sortMetric != metric) { sortMetric = metric; ascending = fastestFirst; }
        else if (ascending == fastestFirst) ascending = !ascending;
        else sortMetric = null;
        ApplySort();
    }

    private string SortGlyph(string metric) => sortMetric != metric ? "\uE8CB" : ascending ? "\uE74A" : "\uE74B";

    private void ApplySort()
    {
        SpeedSortIcon.Text = SortGlyph("speed");
        FirstTokenSortIcon.Text = SortGlyph("ttft");
        OutputSortIcon.Text = SortGlyph("output");
        double? Metric(Profile row) => sortMetric switch
        {
            "ttft" => row.Today.FirstToken.MeanMs,
            _ when row.Today.Output == 0 => null,
            "output" => row.Today.Output,
            _ => row.Today.Rate
        };
        var order = sortMetric == null ? profiles :
            profiles.OrderBy(p => Metric(p) == null).ThenBy(p => ascending ? Metric(p) : -Metric(p)).ToArray();
        if (Cards.ItemsSource is not Profile[] current || !current.SequenceEqual(order)) Cards.ItemsSource = order;
    }
    private void SelectAllClick(object sender, RoutedEventArgs e)
    {
        foreach (var p in profiles) p.Selected = SelectEvery.IsChecked == true;
        Cards.Items.Refresh();
    }
    private void SelectOneClick(object sender, RoutedEventArgs e) => SelectEvery.IsChecked = profiles.All(p => p.Selected);
    public async Task HandleArguments(string[] args)
    {
        if (args.Length > 0 && args[0] == "--exit") { if(!busy) ExitManager(); return; }
        if (args.Length >= 2 && args[0] == "--cli")
        {
            var p = store.Get(args[1]);
            var folder = args.Length > 2 ? args[2] : Directory.Exists(p.CliDirectory) ? p.CliDirectory : Store.UserRoot;
            await Guard(() => launcher.LaunchCli(p, folder), p);
            return;
        }
        if (args.Length == 2 && args[0] == "--view-thread") { await ShowConversationWindow().OpenLink(args[1]); return; }
        if (args.Length >= 2 && args[0] == "--capture")
        {
            Window target = args.Length > 2 && args[2] == "monitor" ? monitor :
                System.Windows.Application.Current.Windows.OfType<Window>().LastOrDefault(w => w.IsVisible && w != monitor && w is not InstanceTitleBadge) ?? this;
            CaptureWindow(target, args[1]);
            return;
        }
        if (args.Length >= 2 && args[0] == "--launch") { await Guard(async () => await launcher.Launch(store.Get(args[1])), store.Data.Profiles.FirstOrDefault(p => p.Id == args[1])); }
        else if(args.Length>0 && args[0]=="--refresh-models") {await RefreshModelLists(args.Length>1 ? new[]{store.Get(args[1])} : store.Data.Profiles.Where(p=>!p.Archived && !p.PendingMigration).ToArray());}
        else if (args.Length >= 2 && args[0] == "--migrate-company") { var p=store.Get(args[1]);await Guard(async () => await Migration.Company(store,p),p); }
        else if (args.Length > 0 && args[0] == "--export") { Integration.Export(args.Length > 1 ? args[1] : null); }
        else if (args.Length > 0 && args[0] == "--import-api") { await Guard(() => { foreach (var p in Imports.Read().Where(p => p.AuthKind == "ApiKey" && p.Problem == null)) Imports.Apply(store,p); return Task.CompletedTask; }); }
        else if (args.Length >= 2 && args[0] == "--copy")
        {
            await Guard(() =>
            {
                store.Data.Profiles.Add(Duplicate(store.Get(args[1])));
                store.Save();
                return Task.CompletedTask;
            });
        }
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
            using var terminal = Launcher.LiveCli(p);
            SyncTitleBadge(p, process);
            if (p.PendingMigration) p.Status = "等待迁移旧公司记录";
            else if (process != null || terminal != null)
            {
                running++;
                p.Status = p.AppliedFingerprint.Length > 0 && p.AppliedFingerprint != Config.Fingerprint(p) ? "运行中 · 配置待重启生效" : "运行中";
                if (process != null) Launcher.SetWindowLabel(p);
            }
            else if (p.LastError.Length > 0) p.Status = "启动异常 · 查看日志";
            else if (p.AuthKind == "ChatGPT" && !File.Exists(Path.Combine(p.Home, "auth.json"))) p.Status = "未登录 · 启动后完成官方登录";
            else p.Status = "未启动";
            p.SetRunning(process != null, terminal != null);
        }
        RunningCount.Text = running.ToString();
        Summary.Text = $"/ {profiles.Length} 运行中";
    }
    private void RefreshCards()
    {
        profiles = store.Data.Profiles.Where(p => !p.Archived).OrderBy(p => p.PendingMigration).ToArray();
        PollQuotas();
        Cards.ItemsSource = null;
        ApplySort();
        SelectEvery.IsChecked = profiles.Length > 0 && profiles.All(p => p.Selected);
        MigrationBanner.Visibility = profiles.Any(p => p.PendingMigration) ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatuses();
        monitor.Refresh(profiles, TotalRate.Text, profiles.Sum(p => p.Count), DailyUsage.Combine(profiles.Select(p => p.Today)));
    }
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
    private async void CliClick(object sender, RoutedEventArgs e)
    {
        var p = Target(sender);
        if (p.CliRunning)
        {
            await Guard(() => launcher.LaunchCli(p, p.CliDirectory), p);
            return;
        }
        var picker = new Microsoft.Win32.OpenFolderDialog
        {
            Title = $"选择 {p.Name} 的 CLI 工作目录",
            InitialDirectory = Directory.Exists(p.CliDirectory) ? p.CliDirectory : Store.UserRoot
        };
        if (picker.ShowDialog(this) == true) await Guard(() => launcher.LaunchCli(p, picker.FolderName), p);
    }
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
        if (MessageBox.Show(this, $"确定停止“{p.Name}”的桌面窗口和 CLI？\n\n该实例正在执行的任务将中断。", "停止实例", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Guard(async () => { await Launcher.Stop(p); store.Save(); }, p);
        if (p.Process == null && p.LastError.Length == 0) Footer.Text = $"“{p.Name}”已完全停止。";
    }
    private async void BatchClick(object sender, RoutedEventArgs e)
    {
        var chosen = store.Data.Profiles.Where(p => !p.Archived && p.Selected).ToList();
        if (chosen.Count == 0) { Footer.Text = "请先勾选要启动的实例。"; return; }
        await Guard(async () => { var failed = new System.Collections.Generic.List<string>(); foreach (var p in chosen) { try { await launcher.Launch(p); } catch (Exception ex) { store.Log(p, ex.Message); failed.Add(p.Name + "：" + p.LastError); } } if (failed.Count > 0) throw new InvalidOperationException(string.Join("\n", failed)); });
    }
    private void NewClick(object sender, RoutedEventArgs e) { if(busy) return; var p = store.Create("", "ApiKey"); if (new EditorWindow(store, p, false) { Owner = this }.ShowDialog() == true) { store.Data.Profiles.Add(p); store.Save(); RefreshCards(); } }
    private void EditClick(object sender, RoutedEventArgs e)
    {
        var p = Target(sender); if (new EditorWindow(store, p, true) { Owner = this }.ShowDialog() == true) { store.Save(); RefreshCards(); Footer.Text = "配置已保存。额度设置立即生效，连接和模型设置在下次启动时应用。"; }
    }
    private void CopyClick(object sender, RoutedEventArgs e)
    {
        var p = Duplicate(Target(sender));
        if (new EditorWindow(store, p, false) { Owner = this }.ShowDialog() == true) { store.Data.Profiles.Add(p); store.Save(); RefreshCards(); Footer.Text = p.AuthKind == "ChatGPT" ? "副本已创建。启动后请使用同一账号重新完成官方登录。" : "副本已创建，聊天和配置独立保存。"; }
    }
    private Profile Duplicate(Profile original)
    {
        var copy = JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(original))!;
        copy.Id = Guid.NewGuid().ToString("N");
        copy.Name += " · 副本";
        copy.Process = null;
        copy.CliProcess = null;
        copy.PendingMigration = false;
        copy.LastError = "";
        copy.SourceProviderId = "";
        copy.AppliedFingerprint = "";
        copy.Sandbox = "unelevated";
        store.SetDirectories(copy);
        return copy;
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
        void AddAction(string title, RoutedEventHandler action)
        {
            var item = new MenuItem { Header = title, Tag = p };
            item.Click += action;
            menu.Items.Add(item);
        }
        AddAction("复制实例", CopyClick);
        AddAction("刷新模型", RefreshModelsClick);
        AddAction("打开数据目录", DataClick);
        AddAction("创建桌面快捷方式", ShortcutClick);
        AddAction("查看日志", LogClick);
        if (p.CliRunning)
        {
            AddAction("仅关闭 CLI 终端…", async (_, _) =>
            {
                if (MessageBox.Show(this, $"关闭“{p.Name}”的 CLI 将中断终端中的任务，确定关闭？", "关闭 CLI",
                    MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                await Guard(async () => { await Launcher.Stop(p, cliOnly: true); store.Save(); }, p);
            });
        }
        var force = new MenuItem { Header = "强制停止此实例…" }; force.Click += async (_, _) => { if (MessageBox.Show(this, "这会中断此实例中正在运行的任务。确定强制停止？", p.Name, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes) await Guard(async () => { await Launcher.Stop(p, true); store.Save(); }, p); }; menu.Items.Add(force);
        var archive = new MenuItem { Header = "移出列表（保留数据）" };
        archive.Click += (_, _) =>
        {
            using var process = Launcher.Live(p);
            using var cli = Launcher.LiveCli(p);
            if (process != null || cli != null) { Footer.Text = "请先停止实例。"; return; }
            if (p.Id is "company" or "personal") { Footer.Text = "原有实例保留在列表中，以便迁移和回滚。"; return; }
            p.Archived = true;
            store.Save();
            RefreshCards();
        };
        menu.Items.Add(archive);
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
