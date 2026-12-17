using System;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace CodexMulti;

internal sealed record QuotaResult(QuotaSnapshot? Data, string? Error = null);

internal sealed class QuotaClient : IDisposable
{
    private readonly HttpClient http;
    private readonly SemaphoreSlim slots = new(4);

    internal QuotaClient(HttpMessageHandler? handler = null)
    {
        http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 * 1024 * 1024
        };
    }

    internal static Uri Endpoint(string baseUrl)
    {
        if (!Uri.TryCreate(baseUrl.TrimEnd('/') + "/", UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("https" or "http") || uri.UserInfo.Length > 0 || uri.Fragment.Length > 0 ||
            uri.Query.Length > 0 || string.IsNullOrWhiteSpace(uri.Host))
            throw new InvalidOperationException("额度查询需要不含用户名、密码、查询参数和片段的 HTTP 或 HTTPS 服务地址。");
        return new Uri(uri, uri.AbsolutePath.EndsWith("/v1/", StringComparison.OrdinalIgnoreCase) ? "usage" : "v1/usage");
    }

    public async Task<QuotaResult> Read(Profile profile, string? executable, CancellationToken token)
    {
        await slots.WaitAsync(token);
        try
        {
            if (profile.AuthKind == "ChatGPT")
            {
                if (!File.Exists(Path.Combine(profile.Home, "auth.json"))) return new(null, "登录后可查询");
                if (executable == null) return new(null, "未找到 Codex CLI");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(TimeSpan.FromSeconds(25));
                var data = await NativeModels.RateLimits(profile, executable, timeout.Token);
                return QuotaParser.Personal(data, DateTimeOffset.Now) is { } value
                    ? new(value) : new(null, "账号未返回额度");
            }
            if (profile.AuthKind != "ApiKey" || !profile.QueryApiQuota) return new(null, "未开启查询");
            var key = Secrets.Unprotect(profile.ProtectedKey);
            if (string.IsNullOrWhiteSpace(key)) return new(null, "未配置 Key");
            using var request = new HttpRequestMessage(HttpMethod.Get, Endpoint(profile.BaseUrl));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response = await http.SendAsync(request, token);
            if (!response.IsSuccessStatusCode)
                return new(null, (int)response.StatusCode switch
                {
                    401 or 403 => "Key 无查询权限",
                    404 or 405 => "服务不支持查询",
                    429 => "请求频繁，稍后重试",
                    _ => $"查询失败 HTTP {(int)response.StatusCode}"
                });
            var json = JsonNode.Parse(await response.Content.ReadAsStreamAsync(token));
            return json is JsonObject obj && QuotaParser.Api(obj, profile.WeeklyLimitUsd, DateTimeOffset.Now) is { } snapshot
                ? new(snapshot) : new(null, "服务未返回有效额度");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return new(null, "查询超时"); }
        catch (OperationCanceledException) { throw; }
        catch (HttpRequestException) { return new(null, "无法连接服务"); }
        // Never show arbitrary response bodies, credentials, or CLI diagnostics.
        catch (Exception) { return new(null, profile.AuthKind == "ChatGPT" ? "检查登录或 CLI 版本" : "额度查询失败"); }
        finally { slots.Release(); }
    }

    public void Dispose() => http.Dispose();
}
