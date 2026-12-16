using System;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace CodexMulti;

internal partial class UpdateWindow : Window
{
    private readonly Store store;
    private readonly MainWindow manager;
    private readonly CancellationTokenSource cancellation = new();
    private ManagerRelease? release;
    private bool downloading;
    private bool installing;
    internal bool InProgress => downloading;
    internal bool HandedOff { get; private set; }

    internal UpdateWindow(MainWindow owner, Store store)
    {
        InitializeComponent();
        manager = owner;
        Owner = owner;
        this.store = store;
        VersionText.Text = $"当前版本  v{ReleaseClient.Current}";
        Loaded += async (_, _) => await Check();
        Closing += ClosingWindow;
        Closed += (_, _) => cancellation.Cancel();
    }

    private async Task Check()
    {
        release = null;
        Heading.Text = "正在检查更新…";
        Status.Text = "正在连接 GitHub 发行页…";
        Notes.Visibility = ActionButton.Visibility = Visibility.Collapsed;
        Dismiss.Content = "取消";
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        try
        {
            var latest = await manager.CheckRelease();
            if (cancellation.IsCancellationRequested) return;
            Progress.Visibility = Visibility.Collapsed;
            Dismiss.Content = "关闭";
            VersionText.Text = $"当前版本  v{ReleaseClient.Current}     ·     最新正式版  {latest.Tag}";
            if (latest.Version <= ReleaseClient.Current)
            {
                Heading.Text = "已是最新版本";
                Status.Text = "当前版本已包含最新正式版的功能。";
                Notice.Text = $"上次检查   {DateTime.Now:MM-dd HH:mm}";
            }
            else
            {
                release = latest;
                Heading.Text = "发现新版本 " + latest.Tag;
                Status.Text = latest.Size.HasValue ? $"更新内容     ·     {latest.Size.Value / 1048576.0:0.0} MB" : "更新内容";
                ActionButton.Content = "立即升级";
                ActionButton.Visibility = Visibility.Visible;
                Dismiss.Content = "稍后";
            }
            if (latest.Notes.Length > 0)
            {
                Notes.Text = latest.Notes;
                Notes.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex) { Failure(ex); }
    }

    private void Failure(Exception ex)
    {
        Heading.Text = downloading ? "升级未完成" : "暂时无法检查更新";
        Status.Text = ex switch
        {
            OperationCanceledException or TimeoutException => "连接超时，请稍后重试。",
            HttpRequestException => "无法访问 GitHub，请检查网络连接后重试。",
            InvalidDataException or InvalidOperationException => ex.Message,
            IOException or UnauthorizedAccessException => "请检查安装目录的可写权限和磁盘可用空间。",
            _ => "更新信息或安装包格式异常，请稍后重试。"
        };
        Progress.Visibility = Notes.Visibility = Visibility.Collapsed;
        release = null;
        installing = downloading = false;
        Dismiss.IsEnabled = true;
        Dismiss.Content = "关闭";
        ActionButton.Content = "重新检查";
        ActionButton.Visibility = Visibility.Visible;
    }

    private async void ActionClick(object sender, RoutedEventArgs e)
    {
        if (release == null) { await Check(); return; }
        var latest = release;
        downloading = true;
        Heading.Text = "正在升级至 " + latest.Tag;
        Notes.Visibility = ActionButton.Visibility = Visibility.Collapsed;
        Progress.Visibility = Visibility.Visible;
        Progress.IsIndeterminate = true;
        Status.Text = "正在连接下载服务…";
        Dismiss.Content = "取消下载";
        var progress = new Progress<UpdateProgress>(item =>
        {
            if (!downloading) return;
            Status.Text = item.Message;
            Progress.IsIndeterminate = item.Percent < 0;
            Progress.Value = Math.Max(0, item.Percent);
            if (item.Percent >= 100) { installing = true; Dismiss.IsEnabled = false; }
        });
        try
        {
            var token = cancellation.Token;
            await Task.Run(() => ManagerUpdate.Install(store.Root, latest, progress, token));
            HandedOff = true;
            manager.ExitManager();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            downloading = false;
            Close();
        }
        catch (Exception ex) { Failure(ex); }
    }

    private void ClosingWindow(object? sender, CancelEventArgs e)
    {
        if (manager.IsExiting || !downloading) return;
        e.Cancel = true;
        if (!installing)
        {
            Dismiss.IsEnabled = false;
            cancellation.Cancel();
            Status.Text = "正在取消…";
        }
    }

    private void DismissClick(object sender, RoutedEventArgs e) => Close();
    private void ReleaseClick(object sender, RoutedEventArgs e)
    {
        try { Integration.Open(ReleaseClient.Releases + "/latest"); }
        catch (Exception) { Status.Text = "无法打开浏览器，请检查默认浏览器设置。"; }
    }
}
