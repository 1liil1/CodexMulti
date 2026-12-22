using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace CodexMulti;

internal sealed record DesktopRelease(Version Version, string Name, Uri Download, long Bytes, byte[] Hash);

internal static class CodexDesktopUpdate
{
    internal const string Family = "OpenAI.Codex_2p2nqsd0c76g0";
    private const string Mirror = "https://github.com/Wangnov/codex-app-mirror/releases";
    private static readonly HttpClient Http = new(new HttpClientHandler { UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 2 * 1024 * 1024
    };

    internal static async Task<DesktopRelease> Latest(CancellationToken token)
    {
        using var response = await Http.GetAsync(Mirror + "/latest/download/release-manifest.json", token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
        return Parse(json.RootElement, RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64");
    }

    internal static DesktopRelease Parse(JsonElement root, string arch)
    {
        var app = root.GetProperty("codexVersion").GetString() ?? "";
        var data = root.GetProperty("sources").GetProperty("windows").GetProperty("architectures").GetProperty(arch);
        var catalog = data.GetProperty("catalog");
        var version = Version.Parse(data.GetProperty("version").GetString()!);
        string moniker = $"OpenAI.Codex_{version}_{arch}__2p2nqsd0c76g0";
        string name = moniker + ".Msix";
        long bytes = catalog.GetProperty("contentLength").GetInt64();
        byte[] hash = Convert.FromBase64String(catalog.GetProperty("hash").GetString()!);
        if (!Regex.IsMatch(app, @"\A\d+\.\d+\.\d+\z") || version.Revision < 0 ||
            !data.GetProperty("downloadable").GetBoolean() || catalog.GetProperty("packageFullName").GetString() != moniker ||
            catalog.GetProperty("packageFamilyName").GetString() != Family || catalog.GetProperty("hashAlgorithm").GetString() != "SHA256" ||
            bytes is < 1 or > 2147483648L || hash.Length != 32 ||
            !Convert.ToHexString(hash).Equals(root.GetProperty("derived").GetProperty("latestChecksums").GetProperty(name).GetString(), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("发布清单中的 Codex 安装包信息不一致。");
        return new(version, name, new Uri($"{Mirror}/download/codex-app-{app}/{name}"), bytes, hash);
    }

    internal static async Task<string> Download(string storeRoot, DesktopRelease release, IProgress<double> progress, CancellationToken token)
    {
        var dir = Directory.CreateDirectory(Path.Combine(storeRoot, "desktop-updates")).FullName;
        var package = Path.Combine(dir, release.Name);
        if (File.Exists(package) && await Valid(package, release, token)) return package;
        var temp = package + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using var response = await Http.GetAsync(release.Download, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 131072, true))
            using (var input = await response.Content.ReadAsStreamAsync(token))
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                var buffer = new byte[131072];
                long received = 0;
                var throttle = Stopwatch.StartNew();
                int read;
                while (true)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(90));
                    read = await input.ReadAsync(buffer, idle.Token);
                    if (read == 0) break;
                    received += read;
                    if (received > release.Bytes) throw new InvalidDataException("下载内容超出清单大小。");
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    if (throttle.ElapsedMilliseconds >= 200)
                    {
                        progress.Report(100d * received / release.Bytes);
                        throttle.Restart();
                    }
                }
            }
            if (!await Valid(temp, release, token)) throw new InvalidDataException("下载包的大小或 SHA-256 校验失败。");
            File.Move(temp, package, true);
            progress.Report(100);
            return package;
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static async Task<bool> Valid(string file, DesktopRelease release, CancellationToken token)
    {
        if (new FileInfo(file).Length != release.Bytes) return false;
        using var input = File.OpenRead(file);
        return (await SHA256.HashDataAsync(input, token)).SequenceEqual(release.Hash);
    }

    internal static Version PackageVersion(string gui)
    {
        var folder = Path.GetDirectoryName(Path.GetDirectoryName(gui))!;
        var manifest = Path.Combine(folder, "AppxManifest.xml");
        if (File.Exists(manifest))
            return Version.Parse(XDocument.Load(manifest).Descendants()
                .First(e => e.Name.LocalName == "Identity").Attribute("Version")!.Value);
        var parts = Path.GetFileName(folder).Split('_');
        if (parts.Length == 5 && parts[0] == "OpenAI.Codex" && parts[4] == "2p2nqsd0c76g0" &&
            Version.TryParse(parts[1], out var old)) return old;
        throw new IOException("无法读取已安装 Codex 的版本信息。");
    }

    internal static async Task Deploy(string package, DesktopRelease release)
    {
        if (!await Valid(package, release, CancellationToken.None))
            throw new InvalidDataException("安装包已变化，请重新检查并下载。");
        // Windows checks the MSIX signature again during deployment. Let live sessions finish.
        const string script = """
            $ErrorActionPreference='Stop'
            [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
            $file=$env:CODEXMULTI_UPDATE_FILE
            $current=Get-AppxPackage -Name OpenAI.Codex | Where-Object PackageFamilyName -eq 'OpenAI.Codex_2p2nqsd0c76g0' | Sort-Object Version -Descending | Select-Object -First 1
            if(!$current){throw 'Installed OpenAI.Codex package not found.'}
            if([version]$current.Version -ge [version]$env:CODEXMULTI_UPDATE_VERSION){exit 0}
            if((Get-AuthenticodeSignature -LiteralPath $file).Status -ne 'Valid'){throw 'MSIX signature verification failed.'}
            Add-Type -AssemblyName System.IO.Compression.FileSystem
            $zip=[IO.Compression.ZipFile]::OpenRead($file)
            try {
                $manifest=[xml]::new()
                $manifest.XmlResolver=$null
                $stream=$zip.GetEntry('AppxManifest.xml').Open()
                try {$manifest.Load($stream)} finally {$stream.Dispose()}
                $id=$manifest.Package.Identity
                if($id.Name -cne $current.Name -or $id.Publisher -cne $current.Publisher -or $id.Version -ne $env:CODEXMULTI_UPDATE_VERSION -or $id.ProcessorArchitecture -ne [string]$current.Architecture){throw 'Unexpected MSIX identity.'}
            } finally {$zip.Dispose()}
            Add-AppxPackage -Path $file -DeferRegistrationWhenPackagesAreInUse -ErrorAction Stop
            """;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8 };
        start.Environment["CODEXMULTI_UPDATE_FILE"] = package;
        start.Environment["CODEXMULTI_UPDATE_VERSION"] = release.Version.ToString();
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new IOException("无法启动 Windows 包部署服务。");
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        var message = (await error).Trim();
        if (process.ExitCode != 0)
        {
            if (message.Contains("0x80070005", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("0x80073D28", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("administrator", StringComparison.OrdinalIgnoreCase) || message.Contains("管理员"))
                throw new UnauthorizedAccessException("Windows 要求以管理员权限安装此 MSIX。");
            throw new IOException($"Windows 部署失败（{process.ExitCode}）。{message[..Math.Min(message.Length, 550)]}");
        }
    }
}
