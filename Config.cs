using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Tomlyn;
using Tomlyn.Model;

namespace CodexMulti;

public static class Config
{
    public static TomlTable Parse(string text) => Toml.ToModel(text);
    public static string Str(TomlTable t, string key, string fallback = "") => t.TryGetValue(key, out var v) ? Convert.ToString(v) ?? fallback : fallback;
    public static void ReadExisting(Profile p, string? source = null)
    {
        source ??= p.Home; var file = Path.Combine(source, "config.toml");
        if (File.Exists(file))
        {
            var text = File.ReadAllText(file); var t = Parse(text);
            p.Model = Str(t, "model"); p.Effort = Str(t, "model_reasoning_effort", "high"); p.ProviderId = Str(t, "model_provider", "company");
            if (t.TryGetValue("windows", out var w) && w is TomlTable wt) p.Sandbox = Str(wt, "sandbox", "unelevated");
            if (t.TryGetValue("model_providers", out var v) && v is TomlTable providers && providers.TryGetValue(p.ProviderId, out var pt) && pt is TomlTable provider) p.BaseUrl = Str(provider, "base_url");
            if (p.AuthKind == "ApiKey") p.ProtectedProviderConfig = Secrets.Protect(ProviderOnly(text));
        }
        var auth = Path.Combine(source, "auth.json");
        if (p.AuthKind == "ApiKey" && File.Exists(auth))
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(auth));
            if (doc.RootElement.TryGetProperty("OPENAI_API_KEY", out var k)) p.ProtectedKey = Secrets.Protect(k.GetString() ?? "");
        }
    }
    public static string ProviderOnly(string text)
    {
        var t = Parse(text); var result = new TomlTable();
        foreach (var k in new[] { "model_provider", "model", "review_model", "model_reasoning_effort", "model_providers", "model_context_window", "model_auto_compact_token_limit", "service_tier" })
            if (t.TryGetValue(k, out var value)) result[k] = value;
        return Toml.FromModel(result);
    }
    public static void Validate(Profile p, string key)
    {
        if (string.IsNullOrWhiteSpace(p.Name)) throw new InvalidOperationException("请填写实例名称。");
        if (p.AuthKind != "ApiKey" && p.AuthKind != "ChatGPT") throw new InvalidOperationException("不支持的登录类型。");
        if (p.AuthKind == "ApiKey")
        {
            if (!Uri.TryCreate(p.BaseUrl, UriKind.Absolute, out var u) || (u.Scheme != "https" && u.Scheme != "http") || !string.IsNullOrEmpty(u.UserInfo)) throw new InvalidOperationException("请填写有效的 http/https 服务地址，不要在地址中包含密码。");
            if (string.IsNullOrWhiteSpace(key) || key.Any(char.IsControl)) throw new InvalidOperationException("请填写有效的 API Key。");
            if (string.IsNullOrWhiteSpace(p.Model)) throw new InvalidOperationException("请填写此服务支持的模型名称。");
        }
        if (!new[] { "none", "minimal", "low", "medium", "high", "xhigh", "max", "ultra" }.Contains(p.Effort)) throw new InvalidOperationException("推理强度无效。");
    }
    public static string Fingerprint(Profile p)
    {
        var value=string.Join("|",p.AuthKind,p.BaseUrl,p.Model,p.Effort,p.ProtectedKey,p.ProtectedProviderConfig);
        if(ModelCatalog.HasCatalog(p))value+="|"+p.ModelCatalogRevision;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
    public static void Apply(Profile p)
    {
        var key = Secrets.Unprotect(p.ProtectedKey); Validate(p, key);
        Directory.CreateDirectory(p.Home);
        var path = Path.Combine(p.Home, "config.toml"); var text = File.Exists(path) ? File.ReadAllText(path) : "";
        // Runtime-owned paths and pipes must be rebuilt by the desktop app for its own instance.
        text = RemoveRuntime(text);
        if (p.AuthKind == "ApiKey")
        {
            var custom = string.IsNullOrEmpty(p.ProtectedProviderConfig) ? new TomlTable() : Parse(Secrets.Unprotect(p.ProtectedProviderConfig));
            custom["model_provider"] = p.ProviderId;
            if (!custom.TryGetValue("model_providers", out var pr) || pr is not TomlTable) custom["model_providers"] = new TomlTable();
            var providers = (TomlTable)custom["model_providers"];
            if (!providers.TryGetValue(p.ProviderId, out var pv) || pv is not TomlTable) providers[p.ProviderId] = new TomlTable();
            var provider = (TomlTable)providers[p.ProviderId];
            provider["name"] = p.ProviderId; provider["base_url"] = p.BaseUrl; provider["wire_api"] = "responses"; provider["requires_openai_auth"] = true;
            foreach (var field in new[] { "env_key", "experimental_bearer_token", "auth", "gateway_oauth" }) provider.Remove(field);
            foreach (var kv in custom) text = SetValue(text, kv.Key, kv.Value);
        }
        else
        {
            text = RemoveSection(text, "model_providers");
            foreach (var k in new[] { "model_provider", "openai_base_url", "chatgpt_base_url", "forced_login_method" }) text = RemoveTop(text, k);
        }
        text = SetValue(text, "model_reasoning_effort", p.Effort);
        if (!string.IsNullOrWhiteSpace(p.Model)) text = SetValue(text, "model", p.Model);
        text = SetValue(text, "cli_auth_credentials_store", "file");
        if(ModelCatalog.HasCatalog(p)) text=SetValue(text,"model_catalog_json",ModelCatalog.CatalogPath(p));
        else if(Str(Parse(text),"model_catalog_json").Replace('\\','/').EndsWith("/codex-multi-models.json",StringComparison.OrdinalIgnoreCase)) text=RemoveTop(text,"model_catalog_json");
        text = SetSectionValue(text, "windows", "sandbox", p.Sandbox);
        _ = Parse(text);
        // Write config before replacing credentials; restore both if either write fails.
        var authPath = Path.Combine(p.Home, "auth.json"); var oldConfig = File.Exists(path) ? File.ReadAllBytes(path) : null; var oldAuth = File.Exists(authPath) ? File.ReadAllBytes(authPath) : null;
        try
        {
            Store.AtomicWrite(path, text);
            if (p.AuthKind == "ApiKey") Store.AtomicWrite(authPath, JsonSerializer.Serialize(new Dictionary<string, string> { ["OPENAI_API_KEY"] = key }));
        }
        catch
        {
            Restore(path, oldConfig); Restore(authPath, oldAuth); throw;
        }
        p.AppliedFingerprint = Fingerprint(p);
    }
    private static void Restore(string path, byte[]? bytes) { if (bytes == null) { if (File.Exists(path)) File.Delete(path); } else File.WriteAllBytes(path, bytes); }
    public static string RemoveRuntime(string text)
    {
        var parsed = Parse(text);
        if (parsed.TryGetValue("notify", out var n) && n is TomlArray a && a.Any(x => Convert.ToString(x)?.Contains("codex-computer-use", StringComparison.OrdinalIgnoreCase) == true)) text = RemoveTop(text, "notify");
        if (parsed.TryGetValue("mcp_servers", out var m) && m is TomlTable mt && mt.TryGetValue("node_repl", out var nr) && nr is TomlTable nt && Str(nt, "command").Contains("cua_node", StringComparison.OrdinalIgnoreCase)) text = RemoveSection(text, "mcp_servers.node_repl");
        return text;
    }
    public static string SetValue(string text, string key, object value)
    {
        if (value is TomlTable) { text = RemoveSection(text, key); return text.TrimEnd() + "\n\n" + Toml.FromModel(new TomlTable { [key] = value }); }
        text = RemoveTop(text, key);
        return Toml.FromModel(new TomlTable { [key] = value }) + text;
    }
    public static string RemoveTop(string text, string key)
    {
        // TOML-aware statement boundary: generated multiline arrays are removed as a unit.
        var syntax = Toml.Parse(text); if (syntax.HasErrors) throw new InvalidDataException("现有 TOML 配置有语法错误，文件未被改写。");
        foreach (var kv in syntax.KeyValues.Reverse()) if (kv.Key?.ToString()?.Trim() == key)
        { var start = kv.Span.Start.Offset; var end = kv.Span.End.Offset + 1; text = text.Remove(start, Math.Min(end - start, text.Length - start)); }
        return text;
    }
    public static string RemoveSection(string text, string section)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n'); var result = new StringBuilder(); bool skip = false;
        foreach (var line in lines)
        {
            var match = Regex.Match(line, @"^\s*\[([^\]]+)\]\s*(?:#.*)?$");
            if (match.Success) { var key = match.Groups[1].Value; skip = key == section || key.StartsWith(section + ".", StringComparison.Ordinal); }
            if (!skip) result.AppendLine(line);
        }
        return result.ToString();
    }
    public static string SetSectionValue(string text, string section, string key, string value)
    {
        var t = Parse(text); var sectionData = t.TryGetValue(section, out var w) && w is TomlTable wt ? wt : new TomlTable();
        sectionData[key] = value; return SetValue(text, section, sectionData);
    }
}
