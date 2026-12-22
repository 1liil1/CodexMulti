using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace CodexMulti;

public sealed partial class Profile : INotifyPropertyChanged
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "新实例";
    public string Color { get; set; } = "#5B8CFF";
    public string AuthKind { get; set; } = "ApiKey";
    public string Home { get; set; } = "";
    public string UserData { get; set; } = "";
    public string LocalData { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public bool QueryApiQuota { get; set; }
    public decimal? WeeklyLimitUsd { get; set; }
    public string Model { get; set; } = "";
    public string Effort { get; set; } = "high";
    public string ProviderId { get; set; } = "company";
    public string ProtectedKey { get; set; } = "";
    public string ProtectedProviderConfig { get; set; } = "";
    public string SourceProviderId { get; set; } = "";
    public bool PendingMigration { get; set; }
    public bool Archived { get; set; }
    public string Sandbox { get; set; } = "unelevated";
    public string AppliedFingerprint { get; set; } = "";
    public string LastError { get; set; } = "";
    public List<string> AvailableModels { get; set; } = new();
    public string ModelsSource { get; set; } = "";
    public string ModelCatalogRevision { get; set; } = "";
    public DateTimeOffset? ModelsRefreshedAt { get; set; }
    [JsonIgnore] public string ModelsLabel => ModelCatalog.IsCurrent(this) && ModelsRefreshedAt is { } at ? $"{AvailableModels.Count} 个模型 · {at:MM-dd HH:mm} 刷新" : "模型列表尚未刷新";
    public ProcessRecord? Process { get; set; }
    public ProcessRecord? CliProcess { get; set; }
    public string CliDirectory { get; set; } = "";
    private string status = "未启动";
    [JsonIgnore] public string Status { get => status; set { status = value; Notify(); } }
    [JsonIgnore] public bool Selected { get; set; }
    [JsonIgnore] public string KindLabel => AuthKind == "ChatGPT" ? "个人 · ChatGPT" : "公司 · API Key";
    [JsonIgnore] public string EndpointLabel => AuthKind == "ChatGPT" ? "官方账号登录" : BaseUrl;
    [JsonIgnore] public string KeyLabel => AuthKind == "ChatGPT" ? "独立登录" : Secrets.Mask(Secrets.Unprotect(ProtectedKey));
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Notify([CallerMemberName] string? n = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

public sealed class ProcessRecord
{
    public int Pid { get; set; }
    public long StartTicks { get; set; }
    public string GuiPath { get; set; } = "";
}

public sealed class Registry
{
    public string? DesktopPath { get; set; }
    public bool ShowInstanceBadges { get; set; } = true;
    public HashSet<string> HiddenMetrics { get; set; } = ["speed", "output"];
    public bool MonitorVisible { get; set; } = true;
    public bool MonitorPinned { get; set; } = true;
    public int MonitorOpacity { get; set; } = 65;
    public double? MonitorLeft { get; set; }
    public double? MonitorTop { get; set; }
    public int SchemaVersion { get; set; } = 1;
    public List<Profile> Profiles { get; set; } = new();
    public bool LegacyShortcutsSwitched { get; set; }
    public string? MigrationBackup { get; set; }
}

public sealed record ProviderImport(string Id, string Name, string AuthKind, string BaseUrl,
    string Model, string Effort, string ProviderId, string Key, string Config, string? Problem);
