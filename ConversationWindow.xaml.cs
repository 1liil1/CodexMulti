using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace CodexMulti;

public partial class ConversationWindow : Window
{
    private readonly Store store;
    private int readVersion;

    internal ConversationWindow(Store store)
    {
        InitializeComponent();
        this.store = store;
        Loaded += (_, _) => LinkField.Focus();
        Closed += (_, _) => readVersion++;
    }

    internal async Task OpenLink(string input)
    {
        if (!OpenButton.IsEnabled) return;
        LinkField.Text = input;
        readVersion++;
        Matches.ItemsSource = null;
        Matches.Visibility = Visibility.Collapsed;
        Transcript.Clear();

        if (!ConversationHistory.TryParseLink(input, out var id))
        {
            Status.Text = "请输入有效的 codex://threads/ 对话链接。";
            LinkField.Focus();
            return;
        }

        OpenButton.IsEnabled = false;
        var version = readVersion;
        Status.Text = "正在查找本机对话…";
        try
        {
            var locations = ConversationHistory.Locations(store).ToArray();
            var matches = await Task.Run(() => ConversationHistory.Find(locations, id));
            if (version != readVersion) return;
            if (matches.Length == 0)
            {
                Status.Text = "本机受管理的实例中没有找到该对话。";
                return;
            }
            Matches.ItemsSource = matches;
            Matches.Visibility = Visibility.Visible;
            Matches.SelectedIndex = 0;
        }
        catch (Exception ex)
        {
            if (version == readVersion) Status.Text = "查找失败：" + Secrets.Redact(ex.Message);
        }
        finally { OpenButton.IsEnabled = true; }
    }

    private async void OpenClick(object sender, RoutedEventArgs e) => await OpenLink(LinkField.Text);

    private async void MatchChanged(object sender, SelectionChangedEventArgs e)
    {
        if (Matches.SelectedItem is not ConversationMatch match) return;
        var version = ++readVersion;
        Transcript.Clear();
        Status.Text = "正在读取对话…";
        try
        {
            var text = await Task.Run(() => ConversationHistory.ReadTranscript(match));
            if (version != readVersion) return;
            Transcript.Text = text;
            Transcript.ScrollToHome();
            Status.Text = text.Length == 0 ? "这条对话暂无可见文字消息。" : "只读";
        }
        catch (Exception ex)
        {
            if (version == readVersion) Status.Text = "读取失败：" + Secrets.Redact(ex.Message);
        }
    }
}
