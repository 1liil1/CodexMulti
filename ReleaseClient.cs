using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace CodexMulti;

internal sealed record ManagerRelease(Version Version, string Notes, string Sha256, long? Size)
{
    public string Tag => $"v{Version}";
    public string Asset => $"CodexMulti-{Tag}-win-x64.zip";
    public string Download => $"{ReleaseClient.Releases}/download/{Tag}/{Asset}";
}

internal sealed record UpdateProgress(string Message, double Percent);

internal sealed class ReleaseClient : IDisposable
{
    internal const string Releases = "https://github.com/1liil1/CodexMulti/releases";
    private const string Latest = "https://api.github.com/repos/1liil1/CodexMulti/releases/latest";
    private const long MaxPackage = 256L * 1024 * 1024;
    internal static Version Current { get; } = new(typeof(ReleaseClient).Assembly.GetName().Version!.ToString(3));
    private readonly HttpClient http;

    public ReleaseClient(HttpMessageHandler? handler = null)
    {
        http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"CodexMulti/{Current}");
        http.MaxResponseContentBufferSize = 3 * 1024 * 1024;
        http.Timeout = TimeSpan.FromSeconds(15);
    }

    internal async Task<ManagerRelease> Check(CancellationToken token)
    {
        try
        {
            using var response = await http.GetAsync(Latest, token);
            if (response.IsSuccessStatusCode)
                return ParseRelease(await response.Content.ReadAsStringAsync(token));
        }
        catch (Exception ex) when (!token.IsCancellationRequested &&
            ex is HttpRequestException or TaskCanceledException or JsonException) { }

        // Public API quotas are shared by an entire office. Use the same repository's
        // release page and GitHub-generated digest when the JSON endpoint is unavailable.
        using var latest = await http.GetAsync(Releases + "/latest", token);
        var location = latest.Headers.Location;
        if (location == null || (int)latest.StatusCode is < 300 or >= 400)
            throw new InvalidDataException("GitHub 暂时未返回正式发行版，请稍后重试。");
        var link = new Uri(new Uri(Releases + "/latest"), location).AbsoluteUri;
        if (!link.StartsWith(Releases + "/tag/", StringComparison.Ordinal))
            throw new InvalidDataException("发行版地址与 CodexMulti 仓库不匹配。");
        var version = ParseTag(link[(Releases.Length + 5)..]);
        string html = await http.GetStringAsync($"{Releases}/expanded_assets/v{version}", token);
        var release = ParsePage(version, html);
        try
        {
            string page = await http.GetStringAsync(link, token);
            var notes = Regex.Match(page, "<meta property=\"og:description\" content=\"([^\"]+)\"",
                RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            if (notes.Success) release = release with { Notes = WebUtility.HtmlDecode(notes.Groups[1].Value).Trim() };
        }
        catch (Exception ex) when (!token.IsCancellationRequested && ex is HttpRequestException or TaskCanceledException) { }
        return release;
    }

    private static Version ParseTag(string? tag)
    {
        if (tag == null || !Regex.IsMatch(tag, @"^v\d{1,6}\.\d{1,6}\.\d{1,6}\z") ||
            !Version.TryParse(tag[1..], out var version) || tag != "v" + version)
            throw new InvalidDataException("发行版的版本号格式无效。");
        return version;
    }

    internal static ManagerRelease ParseRelease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        if (root.GetProperty("draft").GetBoolean() || root.GetProperty("prerelease").GetBoolean())
            throw new InvalidDataException("当前仅支持正式发行版。");
        var version = ParseTag(root.GetProperty("tag_name").GetString());
        var notes = root.TryGetProperty("body", out var body) ? body.GetString() ?? "" : "";
        var release = new ManagerRelease(version, notes.Trim(), "", null);
        foreach (var asset in root.GetProperty("assets").EnumerateArray())
        {
            if (asset.GetProperty("name").GetString() != release.Asset) continue;
            if (asset.GetProperty("browser_download_url").GetString() != release.Download ||
                asset.GetProperty("state").GetString() != "uploaded") break;
            var size = asset.GetProperty("size").GetInt64();
            var digest = asset.TryGetProperty("digest", out var hash) ? hash.GetString() : null;
            if (size is > 0 and <= MaxPackage && digest != null && Regex.IsMatch(digest, @"^sha256:[0-9a-fA-F]{64}\z"))
                return release with { Sha256 = digest[7..], Size = size };
        }
        throw new InvalidDataException("发行版缺少可校验的 Windows x64 安装包。");
    }

    internal static ManagerRelease ParsePage(Version version, string html)
    {
        var release = new ManagerRelease(version, "", "", null);
        var row = html.Split("</li>", StringSplitOptions.None).FirstOrDefault(item =>
            item.Contains($"href=\"{new Uri(release.Download).AbsolutePath}\"", StringComparison.Ordinal));
        if (row != null)
        {
            var hash = Regex.Match(row, "value=\"sha256:([a-fA-F0-9]{64})\"", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
            if (hash.Success) return release with { Sha256 = hash.Groups[1].Value };
        }
        throw new InvalidDataException("GitHub 发行页缺少对应安装包或 SHA-256 校验值。");
    }

    private async Task<HttpResponseMessage> OpenDownload(ManagerRelease release, CancellationToken token)
    {
        var uri = new Uri(release.Download);
        for (int i = 0; i < 5; i++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (response.StatusCode == HttpStatusCode.OK) return response;
            using (response)
            {
                var location = response.Headers.Location;
                if (location == null || (int)response.StatusCode is < 300 or >= 400)
                    throw new InvalidDataException($"GitHub 下载失败（HTTP {(int)response.StatusCode}）。");
                uri = new Uri(uri, location);
                if (uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                    uri.Host is not ("github.com" or "release-assets.githubusercontent.com" or "objects.githubusercontent.com"))
                    throw new InvalidDataException("安装包重定向到了非 GitHub 地址。");
            }
        }
        throw new InvalidDataException("GitHub 下载重定向次数过多。");
    }

    internal async Task Prepare(ManagerRelease release, string staging, IProgress<UpdateProgress> progress, CancellationToken token)
    {
        var zip = Path.Combine(staging, "package.zip");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        using var response = await OpenDownload(release, timeout.Token);
        var expected = release.Size ?? response.Content.Headers.ContentLength;
        if (expected is <= 0 or > MaxPackage) throw new InvalidDataException("安装包大小异常。");
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = await response.Content.ReadAsStreamAsync(timeout.Token);
        await using var package = new FileStream(zip, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, true);
        var buffer = new byte[131072];
        long received = 0;
        var throttle = Stopwatch.StartNew();
        while (true)
        {
            var length = await input.ReadAsync(buffer, timeout.Token);
            if (length == 0) break;
            received += length;
            if (received > (expected ?? MaxPackage)) throw new InvalidDataException("安装包超出预期大小。");
            sha.AppendData(buffer, 0, length);
            await package.WriteAsync(buffer.AsMemory(0, length), timeout.Token);
            if (throttle.ElapsedMilliseconds < 100) continue;
            throttle.Restart();
            var total = expected.HasValue ? $" / {expected.Value / 1048576.0:0.0} MB" : " MB";
            progress.Report(new($"正在下载   {received / 1048576.0:0.0}{total}", expected.HasValue ? 85.0 * received / expected.Value : -1));
        }
        if ((expected.HasValue && received != expected.Value) ||
            !Convert.ToHexString(sha.GetHashAndReset()).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("安装包校验失败，请重新下载。");
        progress.Report(new("校验通过，正在准备新版本…", 90));
        package.Position = 0;
        Extract(package, Path.Combine(staging, "app"), release.Version, token);
    }

    internal static void Extract(Stream package, string destination, Version version, CancellationToken token)
    {
        using var archive = new ZipArchive(package, ZipArchiveMode.Read, true);
        if (archive.Entries.Count > 5000) throw new InvalidDataException("安装包文件过多。");
        var root = Path.GetFullPath(destination) + Path.DirectorySeparatorChar;
        long remaining = 1024L * 1024 * 1024;
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            var name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith("app/", StringComparison.Ordinal) || name.EndsWith('/')) continue;
            var relative = name[4..];
            if (relative.Contains(':') || relative.Split('/').Any(p => p is "" or "." or ".." || p.EndsWith(' ') || p.EndsWith('.')) ||
                ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException("安装包中含有无效路径。");
            var target = Path.GetFullPath(Path.Combine(root, relative));
            remaining -= entry.Length;
            if (remaining < 0 || !target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("安装包路径或解压大小异常。");
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, false);
        }
        foreach (var required in new[] { "CodexMulti.exe", "CodexMulti.dll", "CodexMulti.runtimeconfig.json", "hostfxr.dll", "coreclr.dll", "tools/Apply-Update.ps1" })
            if (!File.Exists(Path.Combine(root, required))) throw new InvalidDataException($"安装包缺少 {required}。");
        var file = FileVersionInfo.GetVersionInfo(Path.Combine(root, "CodexMulti.exe"));
        if (new Version(file.FileMajorPart, file.FileMinorPart, file.FileBuildPart) != version)
            throw new InvalidDataException("程序版本与发行版标签不一致。");
    }

    public void Dispose() => http.Dispose();
}
