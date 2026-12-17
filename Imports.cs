using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Tomlyn.Model;

namespace CodexMulti;

public static class Imports
{
    public static List<ProviderImport> Read(string? path = null)
    {
        path ??= Path.Combine(Store.UserRoot, ".cc-switch/cc-switch.db");
        if (!File.Exists(path)) throw new FileNotFoundException("未找到 CC Switch 数据库。", path);
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()); db.Open();
        using var cmd = db.CreateCommand(); cmd.CommandText = "SELECT id,name,settings_config FROM providers WHERE app_type='codex' ORDER BY COALESCE(sort_index,999999),created_at";
        using var reader = cmd.ExecuteReader(); var result = new List<ProviderImport>();
        while (reader.Read())
        {
            var id = reader.GetString(0); var name = reader.GetString(1);
            try
            {
                using var j = JsonDocument.Parse(reader.GetString(2)); var r = j.RootElement;
                var raw = r.TryGetProperty("config", out var config) ? config.GetString() ?? "" : "";
                var t = Config.Parse(raw); var providerId = Config.Str(t, "model_provider", "openai");
                var url = ""; var protocol = "responses";
                if (t.TryGetValue("model_providers", out var v) && v is TomlTable providers && providers.TryGetValue(providerId, out var pt) && pt is TomlTable provider)
                { url = Config.Str(provider, "base_url"); protocol = Config.Str(provider, "wire_api", "responses"); }
                var key = "";
                if (r.TryGetProperty("auth", out var a) && a.ValueKind == JsonValueKind.Object && a.TryGetProperty("OPENAI_API_KEY", out var k) && k.ValueKind == JsonValueKind.String) key = k.GetString() ?? "";
                var kind = key.Length > 0 ? "ApiKey" : "ChatGPT";
                string? problem = null;
                if (kind == "ApiKey" && protocol != "responses") problem = "此配置不是 Responses 协议，请先配置兼容网关。";
                if (kind == "ApiKey" && string.IsNullOrWhiteSpace(url)) problem = "缺少服务地址，请手动新建并填写。";
                result.Add(new(id, name, kind, url, Config.Str(t, "model"), Config.Str(t, "model_reasoning_effort", "high"), providerId, key, Config.ProviderOnly(raw), problem));
            }
            catch { result.Add(new(id, name, "ApiKey", "", "", "high", "company", "", "", "此条配置无法解析，原数据库未修改。")); }
        }
        return result;
    }
    public static Profile Apply(Store store, ProviderImport item, bool createCopy = false)
    {
        if (item.Problem != null) throw new InvalidOperationException(item.Problem);
        var p = createCopy ? null : store.Data.Profiles.FirstOrDefault(p => p.SourceProviderId == item.Id && !p.Archived);
        var fresh = p == null; p ??= store.Create(item.Name, item.AuthKind);
        if (!fresh && p.AuthKind != item.AuthKind) throw new InvalidOperationException("供应商的登录类型已变化，请创建新实例。");
        if (p.BaseUrl.TrimEnd('/') != item.BaseUrl.TrimEnd('/'))
        {
            p.QueryApiQuota = false;
            p.WeeklyLimitUsd = null;
        }
        p.Name = item.Name; p.BaseUrl = item.BaseUrl; p.Model = item.Model; p.Effort = item.Effort; p.ProviderId = item.ProviderId;
        p.ProtectedKey = Secrets.Protect(item.Key); p.ProtectedProviderConfig = Secrets.Protect(item.Config); p.SourceProviderId = item.Id;
        Config.Validate(p, item.Key);
        if (fresh) store.Data.Profiles.Add(p); store.Save(); return p;
    }
}
