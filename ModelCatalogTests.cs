using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace CodexMulti;

internal static class ModelCatalogTests
{
    private sealed class ReplyHandler : HttpMessageHandler
    {
        public readonly List<(string Url,string? Key)> Calls=new();
        public Func<string,HttpResponseMessage> Reply {get;set;} = _=>new(HttpStatusCode.OK);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {Calls.Add((request.RequestUri!.ToString(),request.Headers.Authorization?.Parameter));return Task.FromResult(Reply(request.RequestUri.ToString()));}
    }
    public static async Task Preview(string root)
    {
        void Check(bool ok, string message) { if (!ok) throw new Exception(message); }
        var store = new Store(Path.Combine(root, "model-preview"));
        store.Load(false);
        var draft = store.Create("", "ApiKey");
        draft.BaseUrl = "https://editor.invalid";
        draft.ProtectedKey = Secrets.Protect("preview-fixture");
        var handler = new ReplyHandler { Reply = url => new(HttpStatusCode.OK)
        {
            Content = new StringContent(url.EndsWith("/v1/models")
                ? """{"data":[{"id":"chat","model_messages":{}},{"id":"gpt-image-only"},{"id":"chat"}]}"""
                : "<html>dashboard</html>")
        } };
        using var service = new ModelCatalog(store, handler);
        var result = await service.Preview(draft);
        Check(result.Choices.SequenceEqual(["chat"]) && handler.Calls.Count == 2, "Missing first-run choices or fallback");
        Check(!Directory.Exists(draft.Home) && draft.AvailableModels.Count == 0, "Unsaved form wrote configuration");
        draft.ProtectedKey = Secrets.Protect("changed-fixture");
        try { result.Apply(draft); throw new Exception("A stale preview was accepted"); }
        catch (InvalidOperationException) { }
        Check(!Directory.Exists(draft.Home), "Changed credentials wrote a stale catalog");
        draft.ProtectedKey = Secrets.Protect("preview-fixture");
        draft.Model = "chat";
        result.Apply(draft);
        Check(ModelCatalog.HasCatalog(draft) && ModelCatalog.Choices(draft).Single() == "chat" &&
            !File.Exists(Path.Combine(draft.Home,"auth.json")), "Saving a preview failed or wrote authentication");
        Check(!ModelCatalog.SameService(draft.BaseUrl, "https://different.invalid") &&
            !ModelCatalog.SameService(draft.BaseUrl, "http://editor.invalid") &&
            !ModelCatalog.SameService(draft.BaseUrl, "https://editor.invalid:1234") &&
            ModelCatalog.SameService(draft.BaseUrl, "https://editor.invalid/v1/"), "Stored key origin mismatch");
        handler.Reply = _ => new(HttpStatusCode.OK) { Content = new StringContent("""["fresh-model"]""") };
        var initial = await service.Preview(draft);
        Check(initial.Choices.Single() == "fresh-model" && draft.AvailableModels.Single() == "chat",
            "Missing native metadata blocked first-run selection or mutated existing choices");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        try { await service.Preview(draft, cancelled.Token); throw new Exception("Ignored cancellation"); }
        catch (OperationCanceledException) { }
        Check(handler.Calls.Count == 3, "Cancelled request contacted provider");
    }
    public static async Task Run(string root)
    {
        void Assert(bool condition,string message){if(!condition)throw new Exception(message);}
        using var registryStream=new FileStream(Path.Combine(Store.PhysicalLocal,"CodexMulti/instances.json"),FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
        var registry=JsonSerializer.Deserialize<Registry>(registryStream)!;
        var native=registry.Profiles.SelectMany(p=>Directory.Exists(Path.Combine(p.LocalData,"OpenAI/Codex/bin")) ? Directory.GetDirectories(Path.Combine(p.LocalData,"OpenAI/Codex/bin")) : Array.Empty<string>())
            .Select(p=>Path.Combine(p,"codex.exe")).First(File.Exists);
        var embedded=ModelCatalog.ReadBundled(native);var template=(JsonObject)((JsonArray)embedded["models"]!).OfType<JsonObject>().First(m=>m["visibility"]?.GetValue<string>()=="list").DeepClone();
        template["slug"]="fixture-known";template["context_window"]=123456;
        var metadata=new Dictionary<string,JsonObject>{{"fixture-known",template}};
        var built=ModelCatalog.Build(JsonNode.Parse("{\"data\":[{\"id\":\"fixture-known\"},{\"id\":\"fixture-future\"},{\"id\":\"fixture-known\"},{\"id\":\"gpt-image-fixture\"}]}")!["data"]!.AsArray(),metadata);
        var models=built["models"]!.AsArray();Assert(models.Count==2,"Duplicate or image-only models were added");
        Assert(models[0]!["context_window"]!.GetValue<int>()==123456,"Exact metadata was lost");
        Assert(models[1]!["slug"]!.GetValue<string>()=="fixture-future","A future model ID was dropped");
        Assert(models[1]!["input_modalities"]!.AsArray().Count==1 && models[1]!["supports_search_tool"]!.GetValue<bool>()==false,"Unknown model capabilities were invented");
        var store=new Store(Path.Combine(root,"model-tests"));store.Load(false);var p=store.Create("refresh fixture","ApiKey");p.BaseUrl="https://example.invalid";p.Model="fixture-known";p.ProtectedKey=Secrets.Protect("fixture-secret");
        Directory.CreateDirectory(p.Home);Store.AtomicWrite(Path.Combine(p.Home,"config.toml"),"# keep this comment\nmodel='fixture-known'\n[mcp_servers.custom]\ncommand='custom-tool'\n");
        Store.AtomicWrite(Path.Combine(p.Home,"auth.json"),"{\"OPENAI_API_KEY\":\"fixture-secret\"}");var auth=File.ReadAllText(Path.Combine(p.Home,"auth.json"));
        var reply=new ReplyHandler{Reply=url=>url.EndsWith("/v1/models")?new(HttpStatusCode.OK){Content=new StringContent("{\"data\":[{\"id\":\"fixture-future\"}]}",Encoding.UTF8,"application/json")}:new(HttpStatusCode.NotFound)};
        using(var service=new ModelCatalog(store,reply)){var fetched=await service.Fetch(p.BaseUrl,"fixture-secret");Assert(fetched.Count==1 && reply.Calls.Count==2,"/v1/models fallback failed");Assert(reply.Calls.All(x=>x.Key=="fixture-secret" && x.Url.StartsWith("https://example.invalid/")),"Credentials were sent to the wrong host");}
        ModelCatalog.Persist(p,built.ToJsonString());
        var config=File.ReadAllText(Path.Combine(p.Home,"config.toml"));Assert(config.Contains("# keep this comment") && Config.Str(Config.Parse(config),"model")=="fixture-known" && config.Contains("custom-tool"),"Refresh changed unrelated settings");
        Assert(File.ReadAllText(Path.Combine(p.Home,"auth.json"))==auth,"Refresh rewrote authentication");
        p.AvailableModels=new(){"fixture-known","fixture-future"};p.ModelsSource=ModelCatalog.SourceIdentity(p);p.ModelCatalogRevision="fixture-revision";
        Assert(ModelCatalog.HasCatalog(p) && ModelCatalog.Choices(p).Contains("fixture-future"),"Refreshed choices were not bound");
        var original=config;var oldCatalog=File.ReadAllText(ModelCatalog.CatalogPath(p));
        using(var service=new ModelCatalog(store,new ReplyHandler{Reply=_=>new(HttpStatusCode.Forbidden)}))
        {try{await service.Refresh(p);throw new Exception("Forbidden response was accepted");}catch(InvalidOperationException ex){Assert(ex.Message.Contains("403"),"Missing HTTP failure reason");}}
        Assert(File.ReadAllText(Path.Combine(p.Home,"config.toml"))==original && File.ReadAllText(ModelCatalog.CatalogPath(p))==oldCatalog && p.AvailableModels.Count==2,"Failed refresh damaged the previous list");
        var nativeList=await NativeModels.List(p,native,ModelCatalog.CatalogPath(p));
        Assert(nativeList.Any(m=>m.Id=="fixture-future") && nativeList.Any(m=>m.Id=="fixture-known"),"Codex did not accept the generated catalog");
        p.BaseUrl="https://other.invalid";Assert(!ModelCatalog.IsCurrent(p) && ModelCatalog.Choices(p).Count==0,"A different service reused stale models");
        p.BaseUrl="https://example.invalid";var cloned=JsonSerializer.Deserialize<Profile>(JsonSerializer.Serialize(p))!;cloned.Id=Guid.NewGuid().ToString("N");store.SetDirectories(cloned);Assert(!ModelCatalog.HasCatalog(cloned),"A copied instance reused another instance's catalog");
    }
}
