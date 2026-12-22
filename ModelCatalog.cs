using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace CodexMulti;

internal sealed record ModelPreview(string Source, List<string> Choices, string? Catalog, DateTimeOffset Retrieved)
{
    // The editor may have changed or closed while the provider was responding.
    public void Apply(Profile profile)
    {
        if (Source != ModelCatalog.SourceIdentity(profile))
            throw new InvalidOperationException("服务配置已变化，请重新展开模型列表。");
        var revision = "";
        if (Catalog != null)
        {
            ModelCatalog.Persist(profile, Catalog);
            revision = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Catalog)));
        }
        profile.AvailableModels = Choices;
        profile.ModelsSource = Source;
        profile.ModelCatalogRevision = revision;
        profile.ModelsRefreshedAt = Retrieved;
    }
}

public sealed class ModelCatalog : IDisposable
{
    private readonly Store store;
    private readonly HttpClient http;
    private Dictionary<string,JsonObject>? templates;
    public ModelCatalog(Store store, HttpMessageHandler? handler = null)
    {
        this.store=store;
        http=new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false })
        { Timeout=TimeSpan.FromSeconds(20), MaxResponseContentBufferSize=16*1024*1024 };
    }
    public static string CatalogPath(Profile p) => Path.Combine(p.Home,"codex-multi-models.json");
    internal static bool SameService(string stored, string entered) =>
        Uri.TryCreate(stored, UriKind.Absolute, out var a) && Uri.TryCreate(entered, UriKind.Absolute, out var b) &&
        a.GetLeftPart(UriPartial.Authority) == b.GetLeftPart(UriPartial.Authority);
    public static string SourceIdentity(Profile p) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        p.AuthKind+"\n"+Path.GetFullPath(p.Home)+"\n"+p.BaseUrl.TrimEnd('/')+"\n"+(p.AuthKind=="ApiKey" ? Secrets.Unprotect(p.ProtectedKey) : ""))));
    public static bool IsCurrent(Profile p) => p.ModelsSource.Length>0 && p.ModelsSource==SourceIdentity(p);
    public static bool HasCatalog(Profile p) => p.AuthKind=="ApiKey" && IsCurrent(p) && p.ModelCatalogRevision.Length>0 && File.Exists(CatalogPath(p));
    public static IReadOnlyList<string> Choices(Profile p) => IsCurrent(p) ? p.AvailableModels : Array.Empty<string>();
    public async Task<int> Refresh(Profile p)
    {
        var result = await Preview(p);
        result.Apply(p);
        return result.Choices.Count;
    }

    internal async Task<ModelPreview> Preview(Profile p, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if(p.PendingMigration) throw new InvalidOperationException("请先迁移此实例，再刷新模型。");
        var identity=SourceIdentity(p);
        List<string> choices;
        string? text = null;
        if(p.AuthKind=="ChatGPT")
        {
            var auth=Path.Combine(p.Home,"auth.json");
            if(!File.Exists(auth)) throw new InvalidOperationException("请先在此实例完成 ChatGPT 登录，再刷新模型。");
            var response=await NativeModels.List(p,FindCli(p, store), token: token);
            choices=response.Where(m=>!m.Hidden).Select(m=>m.Id).Distinct(StringComparer.Ordinal).ToList();
            if(choices.Count==0) throw new InvalidOperationException("官方模型列表为空，原模型列表已保留。");
        }
        else
        {
            var key=Secrets.Unprotect(p.ProtectedKey);
            if(string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("此实例尚未配置 API Key。");
            var remote=await Fetch(p.BaseUrl,key,token);
            token.ThrowIfCancellationRequested();
            var metadata = GetTemplates();
            // A first-time user may not have started the desktop client yet. Model IDs are
            // still usable even if we cannot generate a full native catalog on this machine.
            if (!metadata.Values.Any(m => m["visibility"]?.GetValue<string>() == "list") &&
                Candidates(remote).Any(item => item.Entry is not JsonObject obj || obj["model_messages"] is not JsonObject))
            {
                choices = Candidates(remote).Select(item => item.Id).ToList();
                return new(identity, choices, null, DateTimeOffset.Now);
            }
            var catalog=Build(remote,metadata);
            var models=(JsonArray)catalog["models"]!;
            choices=models.OfType<JsonObject>().Where(m=>m["visibility"]?.GetValue<string>()!="hide")
                .OrderBy(m=>m["priority"]?.GetValue<int>() ?? 1000).Select(m=>m["slug"]!.GetValue<string>()).ToList();
            if(choices.Count==0) throw new InvalidOperationException("服务未返回可用于 Codex 的模型，原列表已保留。");
            text=catalog.ToJsonString();
        }
        token.ThrowIfCancellationRequested();
        return new(identity, choices, text, DateTimeOffset.Now);
    }
    internal async Task<JsonArray> Fetch(string baseUrl,string key,CancellationToken token=default)
    {
        if(!Uri.TryCreate(baseUrl.TrimEnd('/')+"/",UriKind.Absolute,out var address) || address.Scheme is not ("http" or "https") ||
            address.UserInfo.Length>0 || address.Query.Length>0 || address.Fragment.Length>0)
            throw new InvalidOperationException("服务地址无效，请先编辑此实例的 Base URL。");
        var candidates=new List<Uri>{new(address,"models")};
        if(!address.AbsolutePath.TrimEnd('/').EndsWith("/v1",StringComparison.OrdinalIgnoreCase)) candidates.Add(new(address,"v1/models"));
        foreach (var url in candidates)
        {
            using var request=new HttpRequestMessage(HttpMethod.Get,url);
            request.Headers.Authorization=new AuthenticationHeaderValue("Bearer",key);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var response=await http.SendAsync(request,token);
            if(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed) continue;
            if(!response.IsSuccessStatusCode) throw new InvalidOperationException($"模型刷新失败：服务返回 HTTP {(int)response.StatusCode}。原列表已保留。");
            try
            {
                var node=JsonNode.Parse(await response.Content.ReadAsStringAsync(token));
                var models=node as JsonArray ?? (node as JsonObject)?["data"] as JsonArray ?? (node as JsonObject)?["models"] as JsonArray;
                if (models == null && url != candidates[^1]) continue;
                if(models==null || models.Count==0) throw new InvalidOperationException("模型列表为空或格式不受支持，原列表已保留。");
                return models;
            }
            // Some gateways return the HTML dashboard with HTTP 200 for an unknown /models route.
            catch(JsonException) when (url != candidates[^1]) { continue; }
            catch(JsonException) {throw new InvalidOperationException("服务返回的模型列表不是有效 JSON，原列表已保留。");}
        }
        throw new InvalidOperationException("此服务未提供 /models 或 /v1/models 接口，原列表已保留。");
    }
    private static IEnumerable<(string Id, JsonNode Entry)> Candidates(JsonArray remote)
    {
        var seen=new HashSet<string>(StringComparer.Ordinal);
        foreach(var entry in remote.Take(1000))
        {
            var obj = entry as JsonObject;
            var name = obj == null ? entry : obj["id"] ?? obj["slug"];
            if (name is not JsonValue scalar || !scalar.TryGetValue<string>(out var id) ||
                string.IsNullOrWhiteSpace(id) || id.Length > 200 || id.Any(char.IsControl) || !seen.Add(id)) continue;
            var type = obj?["type"]?.ToString() ?? "";
            if(id.StartsWith("gpt-image-",StringComparison.OrdinalIgnoreCase) || type.Contains("image",StringComparison.OrdinalIgnoreCase) || type.Contains("embedding",StringComparison.OrdinalIgnoreCase)) continue;
            yield return (id, entry!);
        }
    }
    internal static JsonObject Build(JsonArray remote,Dictionary<string,JsonObject> metadata)
    {
        var result = new JsonArray();
        foreach (var (id, entry) in Candidates(remote))
        {
            JsonObject model;
            if(entry is JsonObject supplied && supplied["model_messages"] is JsonObject) model=(JsonObject)supplied.DeepClone();
            else if(metadata.TryGetValue(id,out var exact)) model=(JsonObject)exact.DeepClone();
            else
            {
                // Unknown IDs get conservative capabilities; no version-specific model names are hardcoded.
                var fallback=metadata.Values.FirstOrDefault(m=>m["visibility"]?.GetValue<string>()=="list")
                    ?? throw new InvalidOperationException("未找到 Codex 模型元数据，请先启动一个实例或更新 Codex。");
                model=(JsonObject)fallback.DeepClone();
                model["display_name"]=entry is JsonObject e ? e["display_name"]?.DeepClone() ?? JsonValue.Create(id) : JsonValue.Create(id);
                model["description"]="由当前服务提供的自定义模型";model["priority"]=100+result.Count;
                model["visibility"]="list";model["default_reasoning_level"]="none";
                model["supported_reasoning_levels"]=new JsonArray(new JsonObject{["effort"]="none",["description"]="使用服务默认推理设置"});
                model["input_modalities"]=new JsonArray("text");model["context_window"]=null;model["max_context_window"]=null;
                model["supports_search_tool"]=false;model["supports_image_detail_original"]=false;model["supports_experimental_context"]=false;
                model["use_responses_lite"]=false;model["supports_reasoning_effort_updates"]=false;
                model["service_tiers"]=new JsonArray();model["additional_speed_tiers"]=new JsonArray();model["upgrade"]=null;
                model["availability_nux"]=null;model.Remove("available_in_plans");model.Remove("available_access_programs");model.Remove("comp_hash");
                model.Remove("minimal_client_version");model.Remove("auto_review_model_override");
            }
            model["slug"]=id;model["supported_in_api"]=true;
            result.Add(model);
        }
        return new JsonObject{["models"]=result};
    }
    private Dictionary<string,JsonObject> GetTemplates()
    {
        if(templates!=null) return templates;
        templates=new(StringComparer.Ordinal);
        foreach(var p in store.Data.Profiles.Where(p=>!p.Archived))
        {
            try {AddTemplates(templates,ReadBundled(FindCli(p, store)));break;}catch(FileNotFoundException){}catch(InvalidDataException){}
        }
        var files=store.Data.Profiles.Where(p=>!p.Archived).SelectMany(p=>new[]{CatalogPath(p),Path.Combine(p.Home,"models_cache.json")})
            .Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(File.GetLastWriteTimeUtc);
        foreach(var file in files)
        {try {AddTemplates(templates,JsonNode.Parse(File.ReadAllText(file)) as JsonObject);}catch(JsonException){}catch(IOException){}}
        return templates;
    }
    private static void AddTemplates(Dictionary<string,JsonObject> target,JsonObject? catalog)
    {
        if(catalog?["models"] is not JsonArray models) return;
        foreach(var m in models.OfType<JsonObject>())
            if(m["slug"] is JsonValue id && id.TryGetValue<string>(out var slug) && m["model_messages"] is JsonObject) target[slug]=m;
    }
    internal static string FindCli(Profile p, Store store)
    {
        foreach(var root in new[]{p.LocalData}.Concat(store.Data.Profiles.Where(x=>!x.Archived).Select(x=>x.LocalData)).Append(Store.PhysicalLocal).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var bin=Path.Combine(root,"OpenAI/Codex/bin");
            if(!Directory.Exists(bin)) continue;
            var exe=Directory.GetDirectories(bin).Select(d=>Path.Combine(d,"codex.exe")).Where(File.Exists).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if(exe!=null) return exe;
        }
        var standalone = Path.Combine(Store.PhysicalLocal, "Programs/OpenAI/Codex/bin/codex.exe");
        if (File.Exists(standalone)) return standalone;
        throw new FileNotFoundException("尚未找到 Codex CLI，请先启动一次桌面实例。");
    }
    internal static JsonObject ReadBundled(string executable)
    {
        using var stream=File.OpenRead(executable);var marker=Encoding.ASCII.GetBytes("\"models\": [");
        var buffer=new byte[65536];long offset=0;var tail=Array.Empty<byte>();
        while(true)
        {
            var read=stream.Read(buffer);if(read==0) break;
            var block=new byte[tail.Length+read];tail.CopyTo(block,0);Buffer.BlockCopy(buffer,0,block,tail.Length,read);
            var index=block.AsSpan().IndexOf(marker);
            if(index>=0)
            {
                var brace=block.AsSpan(0,index).LastIndexOf((byte)'{');
                if(brace<0) throw new InvalidDataException("无法定位 Codex 内置模型目录。");
                stream.Position=offset-tail.Length+brace;
                var json=new byte[(int)Math.Min(16*1024*1024,stream.Length-stream.Position)];var length=stream.ReadAtLeast(json,json.Length,throwOnEndOfStream:false);
                var reader=new Utf8JsonReader(json.AsSpan(0,length));
                try {return JsonNode.Parse(ref reader) as JsonObject ?? throw new InvalidDataException("Codex 内置模型目录格式不受支持。");}
                catch(JsonException){throw new InvalidDataException("Codex 内置模型目录无法解析。");}
            }
            offset+=read;tail=block[^Math.Min(100,block.Length)..];
        }
        throw new InvalidDataException("此 Codex 版本未暴露可读取的内置模型目录。");
    }
    internal static void Persist(Profile p,string json)
    {
        Directory.CreateDirectory(p.Home);Store.Restrict(p.Home);
        var file=CatalogPath(p);var config=Path.Combine(p.Home,"config.toml");
        var oldCatalog=File.Exists(file)?File.ReadAllText(file):null;var oldConfig=File.Exists(config)?File.ReadAllText(config):null;
        var updated=Config.SetValue(oldConfig ?? "","model_catalog_json",file);_=Config.Parse(updated);
        try {Store.AtomicWrite(file,json);Store.AtomicWrite(config,updated);}
        catch {if(oldCatalog!=null)Store.AtomicWrite(file,oldCatalog);else if(File.Exists(file))File.Delete(file);if(oldConfig!=null)Store.AtomicWrite(config,oldConfig);else if(File.Exists(config))File.Delete(config);throw;}
    }
    public void Dispose()=>http.Dispose();
}

internal sealed record NativeModel(string Id,bool Hidden);
internal static class NativeModels
{
    public static Task<List<NativeModel>> List(Profile p,string executable,string? catalogOverride=null,CancellationToken token=default)
        => Query(p, executable, async rpc =>
        {
            var result=new List<NativeModel>();string? cursor=null;var id=2;
            do
            {
                var response=await rpc(id++,"model/list",new JsonObject{["includeHidden"]=true,["limit"]=100,["cursor"]=cursor});
                if(response["data"] is JsonArray data)foreach(var m in data.OfType<JsonObject>())result.Add(new(m["model"]?.GetValue<string>() ?? m["id"]!.GetValue<string>(),m["hidden"]?.GetValue<bool>() ?? false));
                cursor=response["nextCursor"]?.GetValue<string>();
            }while(cursor!=null && id<30);
            return result;
        }, catalogOverride, token);

    public static Task<JsonObject> RateLimits(Profile p, string executable, CancellationToken token)
        => Query(p, executable, rpc => rpc(2, "account/rateLimits/read", new JsonObject()), null, token);

    private delegate Task<JsonObject> Request(int id, string method, JsonObject parameters);
    private static async Task<T> Query<T>(Profile p, string executable,
        Func<Request,Task<T>> query, string? catalogOverride, CancellationToken token = default)
    {
        var info=Launcher.BuildStartInfo(p,executable);info.ArgumentList.Clear();
        foreach(var arg in new[]{"app-server","--listen","stdio://"})info.ArgumentList.Add(arg);
        if(catalogOverride!=null){info.ArgumentList.Add("-c");info.ArgumentList.Add("model_catalog_json="+JsonSerializer.Serialize(catalogOverride));}
        info.CreateNoWindow=true;info.RedirectStandardInput=true;info.RedirectStandardOutput=true;info.RedirectStandardError=true;
        info.StandardInputEncoding=new UTF8Encoding(false);info.StandardOutputEncoding=new UTF8Encoding(false);info.StandardErrorEncoding=new UTF8Encoding(false);
        using var process=Process.Start(info) ?? throw new InvalidOperationException("无法启动模型查询进程。");
        var stderr=process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(40));
        async Task<JsonObject> Rpc(int id,string method,JsonObject parameters)
        {
            await process.StandardInput.WriteLineAsync(new JsonObject{["id"]=id,["method"]=method,["params"]=parameters}.ToJsonString());await process.StandardInput.FlushAsync();
            while(true)
            {
                var line=await process.StandardOutput.ReadLineAsync(timeout.Token) ?? throw new InvalidOperationException("模型查询进程提前退出。");
                JsonObject? response;try{response=JsonNode.Parse(line) as JsonObject;}catch(JsonException){continue;}
                if(response?["id"]?.ToString()!=id.ToString())continue;
                if(response["error"]!=null)throw new InvalidOperationException("Codex 拒绝模型查询，请检查此实例登录状态。");
                return response["result"] as JsonObject ?? throw new InvalidOperationException("Codex 模型查询结果为空。");
            }
        }
        try
        {
            await Rpc(1,"initialize",new JsonObject{["clientInfo"]=new JsonObject{["name"]="codex_multi_models",["version"]="1.1.0"}});
            await process.StandardInput.WriteLineAsync("{\"method\":\"initialized\"}");await process.StandardInput.FlushAsync();
            return await query(Rpc);
        }
        catch(OperationCanceledException) when(!token.IsCancellationRequested){throw new InvalidOperationException("模型查询超时，原列表已保留。");}
        finally
        {
            try{process.StandardInput.Close();if(!process.WaitForExit(1500))process.Kill(true);}catch(InvalidOperationException){}
            try{await stderr.WaitAsync(TimeSpan.FromSeconds(3));}catch(TimeoutException){}
        }
    }
}
