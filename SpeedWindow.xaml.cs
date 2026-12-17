using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Forms = System.Windows.Forms;

namespace CodexMulti;

internal partial class SpeedWindow : Window
{
    private readonly MainWindow manager;
    private readonly Store store;
    private Profile[] displayed = [];
    private Reminder[] reminders = [];

    public SpeedWindow(MainWindow manager, Store store)
    {
        this.manager = manager;
        this.store = store;
        InitializeComponent();
        var screen = SystemParameters.WorkArea;
        Left = store.Data.MonitorLeft ?? screen.Right - Width - 26;
        Top = store.Data.MonitorTop ?? screen.Top + 70;
        UpdatePin();
        ApplyOpacity();
        Loaded += (_, _) => ClampPosition();
        SizeChanged += (_, _) => { if (IsLoaded) ClampPosition(); };
        Closing += (_, e) =>
        {
            if (manager.IsExiting) return;
            e.Cancel = true;
            manager.SetMonitor(false);
        };
    }

    internal void ShowReminders(Profile[] profiles, Completion[] completed)
    {
        var owners = profiles.ToDictionary(p => p.Id);
        var next = completed.Where(item => owners.TryGetValue(item.ProfileId, out var owner) &&
                !owner.Conversations.Any(thread => thread.Id == item.ThreadId))
            .Select(item => new Reminder(owners[item.ProfileId], item)).ToArray();
        if (next.SequenceEqual(reminders)) return;
        var arrived = next.Select(r => r.Item).Except(reminders.Select(r => r.Item)).Any();
        reminders = next;
        if (arrived) RowsScroll.ScrollToHome();
        RenderReminders();
    }

    private void RenderReminders()
    {
        var count = reminders.Length;
        ReminderPanel.Visibility = Badge.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ReminderHeading.Text = $"已完成 · 待查看  {count}";
        BadgeText.Text = count > 99 ? "99+" : count.ToString();
        Badge.ToolTip = $"最近 24 小时有 {count} 条完成的对话待查看";
        ReminderRows.ItemsSource = reminders;
    }

    private void ApplyOpacity()
    {
        var alpha = (byte)Math.Round(255 * Math.Clamp(store.Data.MonitorOpacity, 35, 95) / 100.0);
        Glass.Background = new SolidColorBrush(Color.FromArgb(alpha, 14, 16, 24));
    }

    private void OpacityClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (UIElement)sender, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var percent in new[] { 35, 50, 65, 80, 95 })
        {
            var check = store.Data.MonitorOpacity == percent ? "  ✓" : "";
            var item = new MenuItem { Header = $"背景不透明度 {percent}%{check}" };
            item.Click += (_, _) =>
            {
                store.Data.MonitorOpacity = percent;
                ApplyOpacity();
                manager.SavePanelSettings();
            };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    private void ClampPosition()
    {
        var screen = Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle).WorkingArea;
        var scale = VisualTreeHelper.GetDpi(this);
        var area = new Rect(screen.X / scale.DpiScaleX, screen.Y / scale.DpiScaleY,
            screen.Width / scale.DpiScaleX, screen.Height / scale.DpiScaleY);
        RowsScroll.MaxHeight = Math.Clamp(area.Height - 115, 110, 510);
        Left = Math.Clamp(Left, area.Left, Math.Max(area.Left, area.Right - Width));
        Top = Math.Clamp(Top, area.Top, Math.Max(area.Top, area.Bottom - ActualHeight));
    }

    public void Refresh(Profile[] profiles, string rate, int count, DailyUsage daily)
    {
        var current = profiles.Where(row => row.Listed).ToArray();
        if (!displayed.SequenceEqual(current))
        {
            displayed = current;
            Rows.ItemsSource = displayed;
        }
        Empty.Visibility = current.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Caption.Text = $"{count} 条执行中  ·  今日均速 {daily.Speed} tok/s  ·  首字 {daily.FirstToken.Average}";
        Caption.ToolTip = "顶部显示最近 60 秒速度。今日均速按总输出量和活跃时长计算。\n" + daily.FirstToken.Hint;
        Total.Text = rate;
    }

    private void DragPanel(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2) { manager.Reveal(); return; }
        if (e.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
        ClampPosition();
        store.Data.MonitorLeft = Left;
        store.Data.MonitorTop = Top;
        manager.SavePanelSettings();
    }

    private void UpdatePin()
    {
        Topmost = store.Data.MonitorPinned;
        Pin.Content = Topmost ? "\uE77A" : "\uE718";
        Pin.Foreground = (Brush)FindResource(Topmost ? "Accent" : "Muted");
        Pin.ToolTip = Topmost ? "取消置顶" : "始终置顶";
    }

    private void PinClick(object sender, RoutedEventArgs e)
    {
        store.Data.MonitorPinned = !store.Data.MonitorPinned;
        UpdatePin();
        manager.SavePanelSettings();
    }

    private void FoldClick(object sender, RoutedEventArgs e)
    {
        var hide = Body.Visibility == Visibility.Visible;
        Body.Visibility = hide ? Visibility.Collapsed : Visibility.Visible;
        Fold.Content = hide ? "\uE70D" : "\uE70E";
    }

    private void ManagerClick(object sender, RoutedEventArgs e) => manager.Reveal();
    private void HideClick(object sender, RoutedEventArgs e) => manager.SetMonitor(false);
    private void DismissClick(object sender, RoutedEventArgs e)
    {
        var row = (Reminder)((Button)sender).Tag;
        manager.DismissReminder(row);
        reminders = reminders.Where(item => item != row).ToArray();
        RenderReminders();
    }
    private void ExpandClick(object sender, RoutedEventArgs e) => manager.ExpandClick(sender, e);
    private void JumpClick(object sender, RoutedEventArgs e) => manager.JumpClick(sender, e);
}
