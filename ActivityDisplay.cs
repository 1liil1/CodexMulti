using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;

namespace CodexMulti;

internal sealed class HourBar(int hour) : System.ComponentModel.INotifyPropertyChanged
{
    public int Hour { get; } = hour;
    public double Height { get; private set; } = 2;
    public string Fill { get; private set; } = "#343241";
    public string Hint { get; private set; } = "";
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    public void Update(long output, long peak, int currentHour)
    {
        double height = output == 0 ? 2 : Math.Max(4, 37.0 * output / Math.Max(1, peak));
        string fill = Hour == currentHour ? "#E1D7FF" : output > 0 ? "#AC97F6" :
            Hour < currentHour ? "#5A536E" : "#383747";
        string hint = $"{Hour:00}:00 – {Hour + 1:00}:00    {output:N0} token";
        if (Hint == hint && Fill == fill && Height == height) return;
        Height = height;
        Fill = fill;
        Hint = hint;
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(null));
    }
}

public sealed partial class Profile
{
    private InstanceActivity activity = new("", []);
    private long totalOutput;
    [JsonIgnore] internal DailyUsage Today => activity.Today;
    [JsonIgnore] public string DailySpeed => Today.Speed;
    [JsonIgnore] public string DailyFirstToken => Today.FirstToken.Average;
    [JsonIgnore] public string DailyTotalTokens => Today.Total;
    [JsonIgnore] public PointCollection FirstTokenPoints =>
        Graph.Points(Today.FirstToken.Samples.OrderBy(sample => sample.Finished).Select(sample => sample.Milliseconds / 1000.0), 74, 18, 12);
    [JsonIgnore] public string FirstTokenHint => Available ? Today.FirstToken.Hint : "部分本地记录暂时无法读取\n" + Today.FirstToken.Hint;
    [JsonIgnore] public string DailyOutput => Today.Output > 0 ? Today.Tokens : "—";
    [JsonIgnore] public double Share => totalOutput > 0 ? (double)Today.Output / totalOutput : 0;
    [JsonIgnore] public string DailyHint => !Available ? "部分本地记录暂时无法读取" : Today.Output == 0
        ? "今天暂无输出记录"
        : $"今日输出 {Today.Tokens} token，占总输出的 {Share:P1}\n" +
          $"输入 {Today.InputTokens:N0} · 输出 {Today.Output:N0} · 总 token {Today.Total:N0}\n" +
          $"活跃 {Today.Duration}，共 {Today.Turns} 轮有输出";
    private readonly Queue<double> trend = new();
    [JsonIgnore] public bool DesktopRunning { get; private set; }
    [JsonIgnore] public bool CliRunning { get; private set; }
    [JsonIgnore] public bool Running => DesktopRunning || CliRunning;
    [JsonIgnore] public string LaunchLabel => DesktopRunning ? "定位" : "启动";
    [JsonIgnore] public string CliHint => CliRunning ? "定位 CLI 终端" : "选择工作目录并打开此实例的 Codex CLI";
    [JsonIgnore] public string EndpointHost => AuthKind == "ChatGPT" ? "ChatGPT" :
        Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri) ? uri.Authority : "待配置";
    [JsonIgnore] public string Avatar => string.IsNullOrWhiteSpace(Name) ? "C" : StringInfo.GetNextTextElement(Name.Trim()).ToUpperInvariant();
    [JsonIgnore] public string ModelName => string.IsNullOrWhiteSpace(Model) ? "自动" : Model;
    private bool expanded;
    [JsonIgnore] public bool Expanded { get => expanded; set { expanded = value; Notify(); } }
    [JsonIgnore] public bool Active => activity.Threads.Length > 0;
    [JsonIgnore] public bool Available => !activity.Unavailable;
    [JsonIgnore] public bool Listed => Running || Active;
    [JsonIgnore] public double Rate => activity.Rate;
    [JsonIgnore] public string RateText => activity.Unavailable && !Active ? "—" :
        Active && activity.Threads.All(row => !row.HasSample) ? "…" : Rate.ToString("0.0", CultureInfo.InvariantCulture);
    [JsonIgnore] public string Detail => Status.Contains("待重启") ? "配置待重启" : !Available && !Active ? "记录暂不可读" :
        Active ? $"{activity.Threads.Length} 条对话执行中" : "空闲";
    [JsonIgnore] public string LiveStatus => DesktopRunning && CliRunning ? "桌面 + CLI" :
        CliRunning ? "CLI 运行中" : DesktopRunning ? "运行中" : Status;
    [JsonIgnore] public string ActivityColor => Active ? "#58E5C1" : Running ? "#B3A5FF" : "#8791A1";
    [JsonIgnore] public PointCollection Points { get; private set; } = new();
    [JsonIgnore] internal int Count => activity.Threads.Length;
    [JsonIgnore] public IReadOnlyList<ThreadDisplay> Conversations { get; private set; } = [];

    internal void SetRunning(bool desktop, bool cli)
    {
        DesktopRunning = desktop;
        CliRunning = cli;
        foreach (var field in new[] { nameof(DesktopRunning), nameof(CliRunning), nameof(Running),
                     nameof(LaunchLabel), nameof(CliHint), nameof(LiveStatus), nameof(ActivityColor), nameof(Listed) })
            Notify(field);
    }

    internal void ShowActivity(InstanceActivity sample, long allOutput)
    {
        activity = sample;
        totalOutput = allOutput;
        trend.Enqueue(sample.Rate);
        if (trend.Count > 31) trend.Dequeue();
        Points = Graph.Points(trend, 84, 24);
        var previous = Conversations.ToDictionary(x => x.Id);
        var next = sample.Threads.Select(row =>
        {
            if (!previous.TryGetValue(row.Id, out var display)) display = new ThreadDisplay(this, row.Id);
            display.Update(row);
            return display;
        }).ToArray();
        if (!Conversations.SequenceEqual(next))
        {
            Conversations = next;
            Notify(nameof(Conversations));
        }
        foreach (var field in new[] { nameof(Rate), nameof(RateText), nameof(Active), nameof(Listed),
                     nameof(Available), nameof(Detail), nameof(ActivityColor), nameof(Points),
                     nameof(DailyFirstToken), nameof(FirstTokenHint),
                     nameof(DailyTotalTokens), nameof(FirstTokenPoints), nameof(DailySpeed), nameof(DailyOutput), nameof(Share), nameof(DailyHint) })
            Notify(field);
    }
}

public sealed class ThreadDisplay(Profile profile, string id) : System.ComponentModel.INotifyPropertyChanged
{
    public Profile Instance { get; } = profile;
    public string Id { get; } = id;
    public string Title { get; private set; } = "";
    public string Rate { get; private set; } = "";
    public string Extra { get; private set; } = "";
    public bool Cli { get; private set; }
    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    internal void Update(ThreadRate row)
    {
        Title = row.Title;
        Cli = row.IsCli;
        Rate = row.HasSample ? $"{row.Rate:0.0}" : "…";
        Extra = string.Join("   ·   ", new[] { row.IsCli ? "CLI" : "", row.Model,
            row.HasSample ? $"本轮 {row.Output:N0} token" : "等待首次用量" }.Where(value => value.Length > 0));
        PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(null));
    }
}

internal static class Graph
{
    internal static PointCollection Points(IEnumerable<double> source, double width, double height, int slots = 31)
    {
        var values = source.TakeLast(Math.Max(1, slots)).ToArray();
        var top = Math.Max(1, values.DefaultIfEmpty().Max() * 1.12);
        var result = new PointCollection();
        var count = Math.Max(1, slots);
        for (var i = 0; i < values.Length; i++)
            result.Add(new Point(values.Length == 1 ? width / 2 : width * (count - values.Length + i) / Math.Max(1, count - 1),
                height - 1 - values[i] / top * (height - 2)));
        return result;
    }
}
