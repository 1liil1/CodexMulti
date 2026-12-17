using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Forms = System.Windows.Forms;

namespace CodexMulti;

public partial class MainWindow
{
    private sealed class QuotaState(Profile profile)
    {
        // Snapshot the connection so an edit cannot send an old key to a new service.
        public readonly Profile Source = new()
        {
            AuthKind = profile.AuthKind, Home = profile.Home, LocalData = profile.LocalData,
            UserData = profile.UserData, BaseUrl = profile.BaseUrl, ProtectedKey = profile.ProtectedKey,
            QueryApiQuota = profile.QueryApiQuota, WeeklyLimitUsd = profile.WeeklyLimitUsd
        };
        public bool Matches(Profile p) => p.AuthKind == Source.AuthKind && p.Home == Source.Home &&
            p.BaseUrl == Source.BaseUrl && p.ProtectedKey == Source.ProtectedKey &&
            p.QueryApiQuota == Source.QueryApiQuota && p.WeeklyLimitUsd == Source.WeeklyLimitUsd;

        public bool Reading;
        public DateTimeOffset Next;
        public DateTimeOffset Redraw;
        public QuotaSnapshot? Last;
        public string? Error;
        public Dictionary<string, int> Alerts = new();
    }

    private readonly Dictionary<Profile, QuotaState> quotas = new();
    private readonly QuotaClient quotaClient = new();
    private readonly CancellationTokenSource quotaShutdown = new();
    private bool quotaReady;

    private void SetMetricWidths()
    {
        Resources["ModelWidth"] = ActualWidth < 1210 ? new GridLength(0) : new GridLength(1.06, GridUnitType.Star);
        Resources["OutputWidth"] = new GridLength(ActualWidth < 1050 ? 0 : 98);
    }

    private void QuotaClick(object sender, RoutedEventArgs e) => PollQuotas(true);

    private void PollQuotas(bool force = false)
    {
        if (!quotaReady || exiting) return;
        foreach (var removed in quotas.Keys.Except(profiles).ToArray()) quotas.Remove(removed);
        var now = DateTimeOffset.Now;
        foreach (var p in profiles)
        {
            if (!quotas.TryGetValue(p, out var state) || !state.Matches(p))
            {
                quotas[p] = state = new QuotaState(p);
                p.Quota = p.PendingMigration ? new("待迁移") :
                    p.AuthKind == "ApiKey" && !p.QueryApiQuota ? new("未开启", "在编辑实例中开启余额查询，周上限可选填。") : new("查询中…");
            }
            if (p.PendingMigration || p.AuthKind == "ApiKey" && !p.QueryApiQuota) continue;
            if (state.Last != null && (now >= state.Redraw || now >= state.Next && !state.Reading))
            {
                p.Quota = new(state.Last, now, state.Error);
                state.Redraw = now.AddMinutes(1);
            }
            if (!state.Reading && (force || now >= state.Next))
                _ = ReadQuota(p, state);
        }
        UpdateQuotaButton();
    }

    private void UpdateQuotaButton()
    {
        bool running = quotas.Values.Any(s => s.Reading);
        QuotaRefresh.IsEnabled = !running;
        QuotaRefresh.Content = running ? "查询中…" : "刷新额度";
    }

    private async Task ReadQuota(Profile p, QuotaState state)
    {
        state.Reading = true;
        try
        {
            string? cli = null;
            if (state.Source.AuthKind == "ChatGPT")
            {
                try { cli = ModelCatalog.FindCli(state.Source, store); }
                catch (Exception) { /* Report missing CLI in this row. */ }
            }
            var result = await Task.Run(() => quotaClient.Read(state.Source, cli, quotaShutdown.Token));
            if (exiting || !quotas.TryGetValue(p, out var current) || current != state || !state.Matches(p)) return;
            var now = DateTimeOffset.Now;
            state.Error = result.Error;
            state.Last = result.Data ?? state.Last;
            state.Redraw = now.AddMinutes(1);
            state.Next = now.AddMinutes(5);
            if (state.Last == null)
            {
                p.Quota = new(result.Error ?? "额度不可用");
                return;
            }
            foreach (var limit in state.Last.Limits)
                if (limit.Reset is { } reset && reset > now && reset < state.Next) state.Next = reset;
            p.Quota = new(state.Last, now, state.Error);
            if (result.Data == null || p.Quota.Stale) return;
            var warnings = new List<string>();
            var alerts = new Dictionary<string, int>();
            foreach (var limit in state.Last.Limits)
            {
                alerts[limit.Label] = Math.Max(alerts.GetValueOrDefault(limit.Label), limit.Level);
                if (limit.Level <= state.Alerts.GetValueOrDefault(limit.Label)) continue;
                warnings.Add($"{limit.Label}剩余 {limit.Amount}");
            }
            state.Alerts = alerts;
            if (warnings.Count > 0)
            {
                try { tray.ShowBalloonTip(5000, "Codex Multi · 额度提醒", $"{p.Name}   ·   {string.Join("、", warnings)}", Forms.ToolTipIcon.Warning); }
                catch (Exception) { /* The highlighted limits remain visible without system notifications. */ }
            }
        }
        catch (OperationCanceledException) when (exiting) { }
        finally
        {
            state.Reading = false;
            if (!exiting) UpdateQuotaButton();
        }
    }
}
