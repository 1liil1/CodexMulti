using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace CodexMulti;

public sealed class EditorWindow : Window
{
    public EditorWindow(Store store, Profile target, bool editing)
    {
        Style = (Style)FindResource(typeof(Window));
        Title = editing ? "编辑实例" : "新建实例"; Width = 590; Height = Math.Min(910, SystemParameters.WorkArea.Height - 40); MinHeight = 580; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var outer = new DockPanel { Margin = new Thickness(28) }; Content = outer;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }; DockPanel.SetDock(buttons, Dock.Bottom); outer.Children.Add(buttons);
        var save = new Button { Content = "保存实例", Style = (Style)FindResource("Primary"), MinWidth = 110 };
        var cancel = new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0,0,10,0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        var stack = new StackPanel(); outer.Children.Add(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        stack.Children.Add(new TextBlock { Text = Title, FontSize = 21, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0,0,0,22) });
        TextBox Field(string label, string value) { stack.Children.Add(new TextBlock { Text = label }); var tb = new TextBox { Text = value }; stack.Children.Add(tb); return tb; }
        var name = Field("实例名称", target.Name);
        stack.Children.Add(new TextBlock { Text = "登录方式" });
        var kind = new ComboBox { ItemsSource = new[] { "API Key", "ChatGPT 官方账号" }, SelectedIndex = target.AuthKind == "ChatGPT" ? 1 : 0, Padding = new Thickness(8), Margin = new Thickness(0,4,0,15), IsEnabled = !editing }; stack.Children.Add(kind);
        var api = new StackPanel(); stack.Children.Add(api);
        TextBox ApiField(string label, string value) { api.Children.Add(new TextBlock { Text = label }); var tb = new TextBox { Text = value }; api.Children.Add(tb); return tb; }
        var url = ApiField("服务地址（Base URL）", target.BaseUrl);
        AutomationProperties.SetAutomationId(url, "ServiceAddress");
        api.Children.Add(new TextBlock { Text = "API Key" + (target.ProtectedKey.Length > 0 ? " · 留空保留现有 " + target.KeyLabel : "") }); var key = new PasswordBox(); api.Children.Add(key);
        AutomationProperties.SetAutomationId(key, "ServiceKey");
        api.Children.Add(new TextBlock { Text = "协议：OpenAI Responses", Foreground = (Brush)FindResource("Muted"), Margin = new Thickness(0,0,0,14) });
        var usage = new CheckBox { Content = "查询额度和钱包余额（每 5 分钟）", IsChecked = target.QueryApiQuota };
        var options = new StackPanel();
        options.Children.Add(usage);
        options.Children.Add(new TextBlock { Text = "使用该实例的 Key 查询同一服务的 /v1/usage。建议使用可信的 HTTPS 地址。", TextWrapping = TextWrapping.Wrap,
            Style = (Style)FindResource("Small"), Margin = new Thickness(0,6,0,12) });
        options.Children.Add(new TextBlock { Text = "自定义周上限（USD，可选）" });
        var weekly = new TextBox { Text = target.WeeklyLimitUsd?.ToString(CultureInfo.InvariantCulture) ?? "", Margin = new Thickness(0,5,0,6) };
        System.Windows.Automation.AutomationProperties.SetAutomationId(weekly, "WeeklyLimitUsd");
        options.Children.Add(weekly);
        options.Children.Add(new TextBlock { Text = "优先使用服务端周配额。未返回时按本机周一零点起的 Key 消费估算，留空不估算。",
            Style = (Style)FindResource("Small"), TextWrapping = TextWrapping.Wrap });
        api.Children.Add(new Border { Child = options, Background = (Brush)FindResource("Panel"),
            CornerRadius = new CornerRadius(9), Padding = new Thickness(14), Margin = new Thickness(0,0,0,14) });
        weekly.TextChanged += (_, _) => { if (!string.IsNullOrWhiteSpace(weekly.Text)) usage.IsChecked = true; };
        url.TextChanged += (_, _) =>
        {
            if (url.Text.Trim().TrimEnd('/') == target.BaseUrl.TrimEnd('/')) return;
            usage.IsChecked = false;
            weekly.Clear();
        };
        var heading = new DockPanel();
        heading.Children.Add(new TextBlock { Text = "模型", Margin = new Thickness(0,0,12,0) });
        var hint = new TextBlock { Style = (Style)FindResource("Small"), HorizontalAlignment = HorizontalAlignment.Right,
            Text = "展开自动刷新，也可手动输入" };
        AutomationProperties.SetAutomationId(hint, "ModelHint");
        heading.Children.Add(hint);
        stack.Children.Add(heading);
        var model = new ComboBox { IsEditable = true, IsTextSearchEnabled = false,
            ItemsSource = ModelCatalog.Choices(target), Text = target.Model, Margin = new Thickness(0,6,0,15) };
        AutomationProperties.SetAutomationId(model,"ModelChoices");
        model.ItemsPanel = (ItemsPanelTemplate)FindResource("ModelListPanel");
        VirtualizingPanel.SetVirtualizationMode(model, VirtualizationMode.Recycling);
        model.Tag = hint.Text;
        stack.Children.Add(model);

        ModelPreview? preview = null;
        CancellationTokenSource? loading = null;
        void Message(string text, bool warning = false)
        {
            hint.Text = text;
            model.Tag = text;
            hint.ToolTip = text;
            hint.Foreground = warning ? Brushes.LightSalmon : (Brush)FindResource("Muted");
        }
        void SetChoices(IReadOnlyList<string> items)
        {
            var typed = model.Text;
            model.ItemsSource = items;
            model.Text = typed;
        }
        void InvalidateChoices()
        {
            loading?.Cancel();
            loading = null;
            preview = null;
            SetChoices([]);
            Message("展开自动刷新，也可手动输入");
        }
        url.TextChanged += (_, _) => InvalidateChoices();
        key.PasswordChanged += (_, _) => InvalidateChoices();
        kind.SelectionChanged += (_, _) => InvalidateChoices();
        Closed += (_, _) => { loading?.Cancel(); loading = null; };

        Profile Draft()
        {
            bool apiKey = kind.SelectedIndex == 0;
            var address = apiKey ? url.Text.Trim() : "";
            var secret = apiKey ? target.ProtectedKey : "";
            if (apiKey && key.Password.Length != 0) secret = Secrets.Protect(key.Password.Trim());
            else if (apiKey && secret.Length > 0 && !ModelCatalog.SameService(target.BaseUrl, address))
                throw new InvalidOperationException("服务地址已变更，请重新填写该服务的 API Key。");
            return new Profile
            {
                Home = target.Home, LocalData = target.LocalData, UserData = target.UserData,
                PendingMigration = target.PendingMigration, AuthKind = apiKey ? "ApiKey" : "ChatGPT",
                BaseUrl = address, ProtectedKey = secret, Name = name.Text.Trim(), Model = model.Text.Trim()
            };
        }
        async Task LoadChoices()
        {
            if (loading != null) return;
            using var request = new CancellationTokenSource();
            loading = request;
            try
            {
                var draft = Draft();
                if (draft.AuthKind == "ApiKey" && (draft.BaseUrl == "" || draft.ProtectedKey == ""))
                {
                    Message("请先填写服务地址和 API Key", true);
                    return;
                }
                if (draft.AuthKind == "ChatGPT" && !System.IO.File.Exists(System.IO.Path.Combine(draft.Home, "auth.json")))
                {
                    Message("可留空使用默认模型，登录后再选");
                    return;
                }
                Message("正在获取模型…");
                using var catalog = new ModelCatalog(store);
                var list = await Task.Run(() => catalog.Preview(draft, request.Token), request.Token);
                if (loading != request) return;
                preview = list;
                SetChoices(list.Choices);
                Message(draft.AuthKind == "ApiKey" && list.Catalog == null
                    ? $"已获取 {list.Choices.Count} 个模型 · 启动 Codex 后可刷新完整目录"
                    : $"已获取 {list.Choices.Count} 个模型 · 可手动输入");
            }
            catch (Exception ex)
            {
                if (loading != request) return;
                Message(ex switch
                {
                    OperationCanceledException => "查询超时，请重新展开或手动输入",
                    System.Net.Http.HttpRequestException => "无法连接服务，请检查地址或手动输入",
                    InvalidOperationException => Secrets.Redact(ex.Message, key.Password),
                    _ => "无法获取模型，请重新展开或手动输入"
                }, true);
            }
            finally { if (loading == request) loading = null; }
        }
        model.DropDownOpened += async (_, _) => await LoadChoices();
        // Clicking the editable text area does not normally open a WPF ComboBox.
        model.PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (!model.IsDropDownOpen && e.OriginalSource is DependencyObject source &&
                model.Template.FindName("PART_EditableTextBox", model) is TextBox box && box.IsAncestorOf(source))
                model.IsDropDownOpen = true;
        };
        stack.Children.Add(new TextBlock { Text = "推理强度" }); var effort = new ComboBox { ItemsSource = new[] { "none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra" }, SelectedItem = target.Effort, Padding = new Thickness(8), Margin = new Thickness(0,4,0,15) }; stack.Children.Add(effort);
        stack.Children.Add(new TextBlock { Text = "实例颜色" });
        var colors = new[] { "#5B8CFF", "#48C9B0", "#E9AE55", "#B792F8", "#EC87A6", "#6BC8DA" };
        var selectedColor = target.Color;
        var palette = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0,8,0,16) };
        var swatches = new List<Button>();
        foreach (var hex in colors)
        {
            var chip = new Button
            {
                Width = 34, Height = 32, Margin = new Thickness(0,0,10,0), Padding = new Thickness(0),
                Background = (Brush)new BrushConverter().ConvertFromString(hex)!,
                Foreground = Brushes.Black, Tag = hex, ToolTip = hex,
                Content = selectedColor == hex ? "✓" : ""
            };
            chip.Click += (_, _) =>
            {
                selectedColor = hex;
                foreach (var item in swatches) item.Content = item == chip ? "✓" : "";
            };
            swatches.Add(chip);
            palette.Children.Add(chip);
        }
        stack.Children.Add(palette);
        void KindChanged() => api.Visibility = kind.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        kind.SelectionChanged += (_, _) => KindChanged(); KindChanged();
        save.Click += (_, _) =>
        {
            try
            {
                var copy = Draft();
                copy.Effort = Convert.ToString(effort.SelectedItem) ?? "high";
                Config.Validate(copy, Secrets.Unprotect(copy.ProtectedKey));
                var enabled = copy.AuthKind == "ApiKey" && usage.IsChecked == true;
                if (enabled) _ = QuotaClient.Endpoint(copy.BaseUrl);
                var cap = copy.AuthKind == "ApiKey" ? QuotaParser.ParseLimit(weekly.Text) : null;
                if (preview != null)
                {
                    preview.Apply(copy);
                    target.AvailableModels = copy.AvailableModels;
                    target.ModelsSource = copy.ModelsSource;
                    target.ModelsRefreshedAt = copy.ModelsRefreshedAt;
                    target.ModelCatalogRevision = copy.ModelCatalogRevision;
                }
                target.QueryApiQuota = enabled;
                target.WeeklyLimitUsd = cap;
                target.Name = copy.Name; target.AuthKind = copy.AuthKind; target.BaseUrl = copy.BaseUrl; target.Model = copy.Model; target.Effort = copy.Effort; target.Color = selectedColor;
                target.ProtectedKey = copy.ProtectedKey;
                if (target.AuthKind == "ChatGPT") { target.ProtectedKey=""; target.ProtectedProviderConfig=""; target.BaseUrl=""; }
                DialogResult = true;
            }
            catch (Exception ex) { MessageBox.Show(this, Secrets.Redact(ex.Message, key.Password), "请检查配置", MessageBoxButton.OK, MessageBoxImage.Information); }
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
