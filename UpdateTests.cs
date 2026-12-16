using System;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace CodexMulti;

internal static class UpdateTests
{
    private sealed class Replies(Func<Uri, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.Headers.Authorization != null) throw new Exception("Credentials leaked to the release endpoint");
            return Task.FromResult(respond(request.RequestUri!));
        }
    }

    public static async Task Run(string root)
    {
        static void Assert(bool value, string reason)
        {
            if (!value) throw new Exception(reason);
        }
        var digest = new string('a', 64);
        var expected = new ManagerRelease(new Version(1, 10, 0), "Test", digest, 12);
        string Metadata(string url) => JsonSerializer.Serialize(new
        {
            tag_name = expected.Tag, body = "Test", draft = false, prerelease = false,
            assets = new[] { new { name = expected.Asset, browser_download_url = url, state = "uploaded", size = 12, digest = "sha256:" + digest } }
        });
        Assert(ReleaseClient.ParseRelease(Metadata(expected.Download)) == expected && expected.Version > new Version(1, 9, 9),
            "Wrong release or version ordering");
        try
        {
            ReleaseClient.ParseRelease(Metadata("https://example.invalid/other.zip"));
            throw new Exception("Unexpected host accepted");
        }
        catch (InvalidDataException) { }

        using var fallback = new ReleaseClient(new Replies(uri =>
        {
            if (uri.Host == "api.github.com") return new HttpResponseMessage(HttpStatusCode.Forbidden);
            if (uri.AbsolutePath.EndsWith("/latest"))
                return new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri(ReleaseClient.Releases + "/tag/" + expected.Tag) } };
            if (uri.AbsolutePath.Contains("expanded_assets"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(
                    $"<li>value=\"sha256:{new string('b', 64)}\"</li><li><a href=\"{new Uri(expected.Download).AbsolutePath}\"></a><clipboard-copy value=\"sha256:{digest}\"></clipboard-copy></li>") };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<meta property=\"og:description\" content=\"Test\">") };
        }));
        Assert(await fallback.Check(CancellationToken.None) == expected with { Size = null }, "Rate limit fallback failed");

        static byte[] Archive(string name)
        {
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
            {
                var entry = zip.CreateEntry(name);
                using var writer = new StreamWriter(entry.Open());
                writer.Write("fixture");
            }
            return memory.ToArray();
        }
        var testRoot = Directory.CreateDirectory(Path.Combine(root, "升级 1")).FullName;
        var bytes = Archive("app/../outside.txt");
        using var client = new ReleaseClient(new Replies(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }));
        try
        {
            await client.Prepare(expected with { Size = bytes.Length }, testRoot, new Progress<UpdateProgress>(), CancellationToken.None);
            throw new Exception("Corrupted download accepted");
        }
        catch (InvalidDataException ex) { Assert(ex.Message.Contains("校验失败"), "Checksum not checked"); }
        Assert(!Directory.Exists(Path.Combine(testRoot, "app")), "Extraction started before checksum check");
        var next = Directory.CreateDirectory(Path.Combine(root, "升级 2")).FullName;
        try
        {
            await client.Prepare(expected with { Size = bytes.Length, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)) },
                next, new Progress<UpdateProgress>(), CancellationToken.None);
            throw new Exception("Unsafe archive accepted");
        }
        catch (InvalidDataException ex) { Assert(ex.Message.Contains("无效路径"), "Unsafe path not rejected"); }
        Assert(!File.Exists(Path.Combine(next, "outside.txt")), "Archive escaped staging folder");
    }
}
