using System;
using System.IO;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;

namespace CodexMulti;

public static class Secrets
{
    public static string Protect(string value) => string.IsNullOrEmpty(value) ? "" : Convert.ToBase64String(
        ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser));
    public static string Unprotect(string value) => string.IsNullOrEmpty(value) ? "" : Encoding.UTF8.GetString(
        ProtectedData.Unprotect(Convert.FromBase64String(value), null, DataProtectionScope.CurrentUser));
    public static string Mask(string value) => value.Length == 0 ? "未配置 Key" : value.Length < 10 ? "••••••••" : "••••••••" + value[^4..];
    public static string Redact(string text, params string[] extra)
    {
        foreach (var value in extra.Where(s => !string.IsNullOrEmpty(s)).OrderByDescending(s => s.Length)) text = text.Replace(value, "[已隐藏]");
        text = Regex.Replace(text, @"sk-[A-Za-z0-9_\-]+", "[已隐藏]");
        return Regex.Replace(text, @"(?i)(bearer\s+)[^\s""']+", "$1[已隐藏]");
    }
}

public sealed class Store
{
    public static string PhysicalLocal => Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    public static string PhysicalRoaming => Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public static string UserRoot => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public string Root { get; }
    public string RegistryPath => Path.Combine(Root, "instances.json");
    public string Shared => Path.Combine(Root, "shared");
    public Registry Data { get; private set; } = new();
    public Store(string? root = null)
    {
        var candidate=root ?? Path.Combine(PhysicalLocal,"CodexMulti");
        Root=Directory.Exists(candidate) && (File.GetAttributes(candidate)&FileAttributes.ReparsePoint)!=0 ? new DirectoryInfo(candidate).ResolveLinkTarget(true)!.FullName : candidate;
    }
    public void Load(bool initialize = true)
    {
        Directory.CreateDirectory(Root);
        Restrict(Root);
        if (File.Exists(RegistryPath))
        {
            using var input=new FileStream(RegistryPath,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            Data = JsonSerializer.Deserialize<Registry>(input) ?? throw new InvalidDataException("实例列表为空，原文件已保留。");
            if (Data.SchemaVersion != 1) throw new InvalidDataException("实例列表来自更新版本，请使用对应的管理器。");
        }
        else if (initialize) Initialize();
    }
    private void Initialize()
    {
        var personal = Create("个人", "ChatGPT"); personal.Id = "personal";
        personal.Home = Path.Combine(UserRoot, ".codex-personal");
        personal.UserData = Path.Combine(PhysicalRoaming, "Codex-Personal");
        personal.LocalData = Path.Combine(PhysicalLocal, "CodexDual", "PersonalLocalAppData");
        personal.Color = "#48C9B0";
        Config.ReadExisting(personal);
        var company = Create("公司 · 原有记录", "ApiKey"); company.Id = "company";
        SetDirectories(company); company.PendingMigration = Directory.Exists(Path.Combine(UserRoot, ".codex"));
        Config.ReadExisting(company, Path.Combine(UserRoot, ".codex"));
        Data.Profiles.AddRange(new[] { personal, company });
        Directory.CreateDirectory(Path.Combine(Shared, "skills"));
        var sourceHome = Path.Combine(UserRoot, ".codex");
        var agents = Path.Combine(sourceHome, "AGENTS.md");
        if (File.Exists(agents)) AtomicWrite(Path.Combine(Shared, "AGENTS.md"), File.ReadAllText(agents));
        var skillRoot = Path.Combine(sourceHome, "skills");
        if (Directory.Exists(skillRoot)) foreach (var dir in Directory.GetDirectories(skillRoot).Where(d => !Path.GetFileName(d).StartsWith('.')))
            CopyTree(dir, Path.Combine(Shared, "skills", Path.GetFileName(dir)));
        AdoptPersonalRecord(personal);
        personal.AppliedFingerprint = Config.Fingerprint(personal);
        Save();
    }
    public Profile Create(string name, string kind)
    {
        var p = new Profile { Name = name, AuthKind = kind }; SetDirectories(p); return p;
    }
    public void SetDirectories(Profile p)
    {
        var dir = Path.Combine(Root, "profiles", p.Id);
        p.Home = Path.Combine(dir, "codex"); p.UserData = Path.Combine(dir, "user-data"); p.LocalData = Path.Combine(dir, "local");
    }
    private static void AdoptPersonalRecord(Profile p)
    {
        var f = Path.Combine(PhysicalLocal, "CodexDual", "personal-instance.json");
        if (!File.Exists(f)) return;
        try
        {
            using var j = JsonDocument.Parse(File.ReadAllText(f)); var r = j.RootElement;
            p.Process = new ProcessRecord { Pid = r.GetProperty("pid").GetInt32(), StartTicks = r.GetProperty("process_start_ticks").GetInt64(), GuiPath = r.GetProperty("gui_path").GetString()! };
        }
        catch { /* Optional legacy PID metadata; process discovery also checks the user-data path. */ }
    }
    public void Save() => AtomicWrite(RegistryPath, JsonSerializer.Serialize(Data, new JsonSerializerOptions { WriteIndented = true }));
    public Profile Get(string id) => Data.Profiles.FirstOrDefault(p => p.Id == id && !p.Archived) ?? throw new InvalidOperationException("找不到此实例。");
    public void Log(Profile p, string text)
    {
        var safe = Secrets.Redact(text, Secrets.Unprotect(p.ProtectedKey));
        p.LastError = safe; Directory.CreateDirectory(Path.Combine(Root, "logs"));
        File.AppendAllText(Path.Combine(Root, "logs", p.Id + ".log"), DateTimeOffset.Now.ToString("o") + " " + safe + Environment.NewLine);
        Save();
    }
    public void Sync(Profile p)
    {
        if (p.PendingMigration) throw new InvalidOperationException("请先迁移旧公司数据。");
        Directory.CreateDirectory(p.Home);
        var a = Path.Combine(Shared, "AGENTS.md"); if (File.Exists(a)) AtomicWrite(Path.Combine(p.Home, "AGENTS.md"), File.ReadAllText(a));
        var skills = Path.Combine(Shared, "skills");
        if (Directory.Exists(skills)) foreach (var d in Directory.GetDirectories(skills)) CopyTree(d, Path.Combine(p.Home, "skills", Path.GetFileName(d)));
    }
    public static void AtomicWrite(string file, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!); var temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, text, new UTF8Encoding(false));
            for(var attempt=0;;attempt++)
            {
                try { File.Move(temp,file,true); break; }
                catch(IOException) when(attempt<5) { Thread.Sleep(80); }
                catch(UnauthorizedAccessException) when(attempt<5) { Thread.Sleep(80); }
            }
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public static void Restrict(string dir)
    {
        var sid = WindowsIdentity.GetCurrent().User!; var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var principal in new[] { sid, new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null) })
            acl.AddAccessRule(new FileSystemAccessRule(principal, FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        new DirectoryInfo(dir).SetAccessControl(acl);
    }
    public static void CopyTree(string source, string target, Func<string, bool>? skip = null)
    {
        Directory.CreateDirectory(target);
        foreach (var f in Directory.GetFiles(source)) if (skip?.Invoke(f) != true) CopyFile(f, Path.Combine(target, Path.GetFileName(f)));
        foreach (var d in Directory.GetDirectories(source)) if (skip?.Invoke(d) != true && (File.GetAttributes(d) & FileAttributes.ReparsePoint) == 0)
            CopyTree(d, Path.Combine(target, Path.GetFileName(d)), skip);
    }
    static void CopyFile(string source, string target)
    {
        try { File.Copy(source, target, true); }
        catch (IOException) when ((File.GetAttributes(source) & FileAttributes.Encrypted) != 0)
        {
            // File.Copy preserves EFS and fails when the destination volume cannot encrypt the new file.
            using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var output = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None);
            input.CopyTo(output);
        }
    }
}
