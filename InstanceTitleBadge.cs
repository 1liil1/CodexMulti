using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace CodexMulti;

// An owned, click-through window follows the Chromium title bar without modifying the client.
internal sealed class InstanceTitleBadge : Window
{
    internal IntPtr Target { get; }
    internal bool IsAlive => IsWindow(handle);
    private readonly TextBlock label;
    private readonly Border marker;
    private readonly IntPtr handle;
    private (int X, int Y, int Width, int Height) previous;
    private string? lastColor;

    internal InstanceTitleBadge(IntPtr target)
    {
        Target = target;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        SizeToContent = SizeToContent.Manual;
        Background = Brushes.Transparent;
        ShowActivated = false;
        ShowInTaskbar = false;
        Focusable = false;
        ResizeMode = ResizeMode.NoResize;
        Width = 200;
        Height = 23;
        Left = -30000;
        Top = -30000;
        label = new TextBlock { Foreground = Brushes.White, FontSize = 12, FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        marker = new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3), Margin = new Thickness(0,0,7,0),
            VerticalAlignment = VerticalAlignment.Center };
        var line = new DockPanel();
        line.Children.Add(marker);
        line.Children.Add(label);
        Content = new Border { Child = line, CornerRadius = new CornerRadius(8), Padding = new Thickness(9,0,9,0),
            Background = new SolidColorBrush(Color.FromArgb(226, 48, 51, 62)), IsHitTestVisible = false };
        var interop = new WindowInteropHelper(this) { Owner = target };
        handle = interop.EnsureHandle();
        const int extendedStyle = -20;
        SetWindowLongW(handle, extendedStyle, GetWindowLongW(handle, extendedStyle) | 0x08000000 | 0x20 | 0x80);
    }

    internal static string Caption(Profile p) =>
        $"{p.Name}  ·  {(p.AuthKind == "ChatGPT" ? "chatgpt.com" : p.EndpointHost)}";

    internal void SetProfile(Profile p)
    {
        var caption = Caption(p);
        if (label.Text != caption) { label.Text = caption; Title = caption; previous = default; }
        if (lastColor == p.Color) return;
        lastColor = p.Color;
        try { marker.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(p.Color)); }
        catch (FormatException) { marker.Background = Brushes.MediumPurple; }
    }

    internal void Track()
    {
        if (!IsWindowVisible(Target) || IsIconic(Target) || !GetClientRect(Target, out var rect) ||
            DwmGetWindowAttribute(Target, 14, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
        {
            if (IsVisible) Hide();
            return;
        }
        var origin = new Position();
        if (!ClientToScreen(Target, ref origin)) return;
        var scale = Math.Max(96, GetDpiForWindow(Target)) / 96d;
        var width = rect.Right / scale;
        var leftMargin = Math.Min(285, width * 0.38);
        var room = width - leftMargin - 155;
        if (room < 72) { if (IsVisible) Hide(); return; }
        label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        int w = (int)Math.Ceiling(Math.Min(Math.Min(room, 420), label.DesiredSize.Width + 36) * scale);
        int h = (int)Math.Round(22 * scale);
        int x = origin.X + Math.Max((int)(leftMargin * scale), (rect.Right - w) / 2);
        int y = origin.Y + (int)Math.Round(5 * scale);
        if (IsVisible && previous == (x, y, w, h)) return;
        if (!IsVisible) Show();
        if (SetWindowPos(handle, IntPtr.Zero, x, y, w, h, 0x0010 | 0x0004 | 0x0200))
            previous = (x, y, w, h);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct Position { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref Position pos);
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out int value, int size);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLongW(IntPtr hwnd, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);
}
