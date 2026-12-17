using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace CodexMulti;

internal static class QuotaTests
{
    private static readonly DateTimeOffset Now = new(new DateTime(2026, 5, 6, 12, 0, 0, DateTimeKind.Local));
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new Exception(message);
    }

    private static JsonObject Json(string value) => JsonNode.Parse(value)!.AsObject();

    public static Task Wallet()
    {
        var input = Json("""
        {"balance":8.17,"unit":"USD","usage":{"today":{"actual_cost":5.5}},
        "daily_usage":[{"date":"2026-05-03","actual_cost":120},{"date":"2026-05-04","cost":25,"actual_cost":15.5},
        {"date":"2026-05-06","actual_cost":5.5}]}
        """);
        var data = QuotaParser.Api(input, 100, Now)!;
        var display = new QuotaDisplay(data, Now);
        Check(data.Week == 21 && data.Today == 5.5m && data.Limits.First().Percent == 79, "Week boundary or duplicate today");
        Check(display.Level == 2 && display.Short == "$8.17" && display.Hint.Contains("估算"), "Wallet should constrain usage");
        Check(data.Limits[0].Reset == new DateTimeOffset(Now.LocalDateTime.Date.AddDays(5)), "Incorrect reset");
        var monday = Now.AddDays(5);
        input["usage"]!["today"]!["actual_cost"] = 0;
        Check(QuotaParser.Api(input, 100, monday)!.Week == 0, "Carried prior week over");
        Check(QuotaParser.Api(input, null, Now)!.Limits.Count == 1, "Invented weekly cap");
        input["balance"] = 120;
        display = new(QuotaParser.Api(input, 25, Now)!, Now);
        Check(display.Short == "≈$4.00" && display.Level == 1, "Estimated week should constrain wallet");
        Check(QuotaParser.Api(Json("""{"balance":0}"""), 20, Now)!.Limits.Count == 1, "Missing series interpreted as zero spend");
        Check(QuotaParser.ParseLimit("") == null && QuotaParser.ParseLimit("25.25") == 25.25m, "Optional limit");
        foreach (var text in new[] { "0", "-1", "3.456", "wrong", "1,2" })
        {
            try { QuotaParser.ParseLimit(text); throw new Exception("Accepted malformed weekly limit"); }
            catch (InvalidOperationException) { }
        }
        return Task.CompletedTask;
    }

    public static Task Limits()
    {
        var personal = Json("""
        {"rateLimitsByLimitId":{"codex":{"primary":{"usedPercent":22,"windowDurationMins":300},
        "secondary":{"usedPercent":93,"windowDurationMins":10080}}}}
        """);
        var snapshot = QuotaParser.Personal(personal, Now)!;
        var display = new QuotaDisplay(snapshot, Now);
        Check(display.Short == "余 7%" && display.Compact[0].Amount == "78%" && display.Level == 2, "Personal windows");
        Check(new QuotaDisplay(snapshot, Now, "网络异常").Level == 0 && new QuotaDisplay(snapshot, Now.AddMinutes(10)).Short == "待刷新",
            "Stale results should not trigger alerts");
        var usage = QuotaParser.Api(Json("""
        {"subscription":{"weekly_limit_usd":200,"weekly_usage_usd":140},
        "quota":{"limit":10,"used":9},"balance":51,"rate_limits":[{"window":"5h","limit":40,"remaining":13}]}
        """), 444, Now)!;
        var api = new QuotaDisplay(usage, Now);
        Check(usage.Week == 140 && usage.Limits[0].Percent == 30 && !usage.Limits[0].Estimated, "Native cap must win");
        Check(api.Level == 1 && api.Short == "$1.00" && api.Hint.Contains("5 小时"), "Key cap and rate window");
        var rolling = QuotaParser.Api(Json("""
        {"rate_limits":[{"window":"7d","limit":100,"remaining":3,"reset_at":"2026-05-06T23:30:00Z"}],
        "daily_usage":[{"date":"2026-05-06","actual_cost":5}]}
        """), 40, Now)!;
        Check(rolling.Limits is [{ Estimated: false, Reset: not null, Remaining: 3 }], "Native rolling quota lost");
        Check(new QuotaDisplay(rolling, Now.AddDays(1)).Stale, "Expired window shown as current");
        Check(QuotaParser.Api(Json("""{"isValid":false,"balance":99}"""), null, Now) == null, "Invalid key treated as funded");
        var p = new Profile { WeeklyLimitUsd = 37, QueryApiQuota = true, Quota = api };
        var json = JsonSerializer.Serialize(p);
        Check(!json.Contains("51.00") && JsonSerializer.Deserialize<Profile>(json)!.WeeklyLimitUsd == 37, "Quota persisted or settings lost");
        return Task.CompletedTask;
    }

    private sealed class Handler : HttpMessageHandler
    {
        public readonly List<string> Calls = [];
        public HttpStatusCode Status = HttpStatusCode.OK;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls.Add($"{request.Method} {request.RequestUri} {request.Headers.Authorization}");
            return Task.FromResult(new HttpResponseMessage(Status)
            {
                Content = new StringContent("""{"balance":40,"detail":"private-value"}"""),
                Headers = { Location = new Uri("https://other.invalid/") }
            });
        }
    }

    public static async Task Network()
    {
        var handler = new Handler();
        using var client = new QuotaClient(handler);
        var a = new Profile { BaseUrl = "https://a.invalid/path/v1/", ProtectedKey = Secrets.Protect("fixture-a") };
        var b = new Profile { BaseUrl = "http://b.invalid", ProtectedKey = Secrets.Protect("fixture-b"), QueryApiQuota = true };
        Check((await client.Read(a, null, default)).Data == null && handler.Calls.Count == 0, "Opt out ignored");
        a.QueryApiQuota = true;
        Check((await client.Read(a, null, default)).Data != null, "Valid balance not parsed");
        handler.Status = HttpStatusCode.Redirect;
        var failure = await client.Read(b, null, default);
        Check(handler.Calls.SequenceEqual(["GET https://a.invalid/path/v1/usage Bearer fixture-a",
            "GET http://b.invalid/v1/usage Bearer fixture-b"]), "Credential isolation or redirects");
        Check(failure.Data == null && failure.Error!.Contains("302") && !failure.Error.Contains("private-value"), "Leaked response");
        handler.Status = HttpStatusCode.NotFound;
        Check((await client.Read(a, null, default)).Error!.Contains("不支持"), "Unsupported API");
        a.BaseUrl = "https://a.invalid/path/?secret=oops";
        Check((await client.Read(a, null, default)).Data == null && handler.Calls.Count == 3, "Credential in URL");
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        try { await client.Read(b, null, stopped.Token); throw new Exception("Ignored cancellation"); }
        catch (OperationCanceledException) { }
    }
}
