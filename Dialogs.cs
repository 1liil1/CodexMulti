using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace CodexMulti;

public sealed class EditorWindow : Window
{
    public EditorWindow(Profile target, bool editing)
    {
        Style = (Style)FindResource(typeof(Window));
        Title = editing ? "编辑实例" : "新建实例"; Width = 590; Height = 760; MinHeight = 600; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var outer = new DockPanel { Margin = new Thickness(28) }; Content = outer;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }; DockPanel.SetDock(buttons, Dock.Bottom); outer.Children.Add(buttons);
        var save = new Button { Content = "保存实例", Style = (Style)FindResource("Primary"), MinWidth = 110 }; var cancel = new Button { Content = "取消", IsCancel = true }; buttons.Children.Add(save); buttons.Children.Add(cancel);
        var stack = new StackPanel(); outer.Children.Add(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        stack.Children.Add(new TextBlock { Text = "给每个工作上下文一个名字", FontSize = 21, Margin = new Thickness(0,0,0,22) });
        TextBox Field(string label, string value) { stack.Children.Add(new TextBlock { Text = label }); var tb = new TextBox { Text = value }; stack.Children.Add(tb); return tb; }
        var name = Field("实例名称", target.Name);
        stack.Children.Add(new TextBlock { Text = "登录方式" });
        var kind = new ComboBox { ItemsSource = new[] { "API Key", "ChatGPT 官方账号" }, SelectedIndex = target.AuthKind == "ChatGPT" ? 1 : 0, Padding = new Thickness(8), Margin = new Thickness(0,4,0,15), IsEnabled = !editing }; stack.Children.Add(kind);
        var api = new StackPanel(); stack.Children.Add(api);
        TextBox ApiField(string label, string value) { api.Children.Add(new TextBlock { Text = label }); var tb = new TextBox { Text = value }; api.Children.Add(tb); return tb; }
        var url = ApiField("服务地址（Base URL）", target.BaseUrl);
        api.Children.Add(new TextBlock { Text = "API Key" + (target.ProtectedKey.Length > 0 ? " · 留空保留现有 " + target.KeyLabel : "") }); var key = new PasswordBox(); api.Children.Add(key);
        api.Children.Add(new TextBlock { Text = "协议：OpenAI Responses", Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0,0,0,14) });
        stack.Children.Add(new TextBlock { Text="模型（刷新后可直接选择，也可手动输入）" });
        var model=new ComboBox{IsEditable=true,ItemsSource=ModelCatalog.Choices(target),Text=target.Model,Padding=new Thickness(8),Margin=new Thickness(0,4,0,15)};
        System.Windows.Automation.AutomationProperties.SetAutomationId(model,"ModelChoices");stack.Children.Add(model);
        stack.Children.Add(new TextBlock { Text = "推理强度" }); var effort = new ComboBox { ItemsSource = new[] { "none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra" }, SelectedItem = target.Effort, Padding = new Thickness(8), Margin = new Thickness(0,4,0,15) }; stack.Children.Add(effort);
        stack.Children.Add(new TextBlock { Text = "实例颜色" }); var colors = new[] { "#5B8CFF", "#48C9B0", "#E9AE55", "#B792F8", "#EC87A6", "#6BC8DA" }; var color = new ComboBox { ItemsSource = colors, SelectedItem = colors.Contains(target.Color) ? target.Color : colors[0], Padding = new Thickness(8), Margin = new Thickness(0,4,0,15) }; stack.Children.Add(color);
        var hint = new TextBlock { Text = "每个实例独立保存登录和聊天。复制 ChatGPT 实例后，需要在新窗口完成一次官方登录。", TextWrapping = TextWrapping.Wrap, Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0,0,0,20), LineHeight = 22 }; stack.Children.Add(hint);
        void KindChanged() => api.Visibility = kind.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        kind.SelectionChanged += (_, _) => KindChanged(); KindChanged();
        save.Click += (_, _) =>
        {
            try
            {
                var copy = new Profile { Name = name.Text.Trim(), AuthKind = kind.SelectedIndex == 1 ? "ChatGPT" : "ApiKey", BaseUrl = url.Text.Trim(), Model = model.Text.Trim(), Effort = Convert.ToString(effort.SelectedItem) ?? "high" };
                var plaintext = key.Password.Length == 0 ? Secrets.Unprotect(target.ProtectedKey) : key.Password.Trim(); Config.Validate(copy, plaintext);
                target.Name = copy.Name; target.AuthKind = copy.AuthKind; target.BaseUrl = copy.BaseUrl; target.Model = copy.Model; target.Effort = copy.Effort; target.Color = (string)color.SelectedItem;
                if (target.AuthKind == "ApiKey" && key.Password.Length > 0) target.ProtectedKey = Secrets.Protect(plaintext);
                if (target.AuthKind == "ChatGPT") { target.ProtectedKey=""; target.ProtectedProviderConfig=""; target.BaseUrl=""; }
                DialogResult = true;
            }
            catch (Exception ex) { MessageBox.Show(this, Secrets.Redact(ex.Message), "请检查配置", MessageBoxButton.OK, MessageBoxImage.Information); }
        };
    }
}

public sealed class ImportWindow : Window
{
    private readonly List<(CheckBox Check, ProviderImport Item)> rows = new();
    public IEnumerable<ProviderImport> Selected => rows.Where(r => r.Check.IsChecked == true).Select(r => r.Item);
    public ImportWindow(List<ProviderImport> providers)
    {
        Style = (Style)FindResource(typeof(Window));
        Title = "从 CC Switch 导入"; Width = 780; Height = 630; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var dock = new DockPanel { Margin = new Thickness(26) }; Content = dock;
        var button = new Button { Content = "导入选中的配置", Style = (Style)FindResource("Primary"), HorizontalAlignment = HorizontalAlignment.Right }; DockPanel.SetDock(button, Dock.Bottom); dock.Children.Add(button);
        var stack = new StackPanel(); dock.Children.Add(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        stack.Children.Add(new TextBlock { Text = "选择要创建的 Codex 实例", FontSize = 22, Margin = new Thickness(0,0,0,10) });
        stack.Children.Add(new TextBlock { Text = "只读导入；不改变 CC Switch 当前供应商。官方账号只导入设置，启动后重新登录。", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,0,0,22), Foreground = (Brush)FindResource("Muted") });
        foreach (var p in providers)
        {
            var text = new StackPanel(); text.Children.Add(new TextBlock { Text = p.Name, FontSize = 16 });
            text.Children.Add(new TextBlock { Text = p.AuthKind == "ChatGPT" ? "ChatGPT · 需要独立登录" : p.BaseUrl + "  ·  " + p.Model + "  ·  " + Secrets.Mask(p.Key), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,8,0,0), Foreground = (Brush)FindResource("Muted") });
            if (p.Problem != null) text.Children.Add(new TextBlock { Text = p.Problem, Foreground = Brushes.Orange, TextWrapping = TextWrapping.Wrap });
            var check = new CheckBox { Content = text, IsChecked = p.AuthKind == "ApiKey" && p.Problem == null, IsEnabled = p.Problem == null, Margin = new Thickness(15) };
            rows.Add((check,p)); stack.Children.Add(new Border { Child = check, Background = (Brush)FindResource("Panel"), CornerRadius = new CornerRadius(8), Margin = new Thickness(0,0,0,12) });
        }
        button.Click += (_, _) => { if (!Selected.Any()) { MessageBox.Show(this, "请至少选择一个配置。"); return; } DialogResult = true; };
    }
}
