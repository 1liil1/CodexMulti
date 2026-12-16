using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace CodexMulti;

public static class Integration
{
    public static string InstalledExe => Path.Combine(new Store().Root, "app", "CodexMulti.exe");
    public static void Open(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
    public static void RegisterProtocol()
    {
        var executable = InstalledExe;
        if (!File.Exists(executable)) return;
        using var protocol = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\codex");
        protocol!.SetValue("", "URL:Codex conversation");
        protocol.SetValue("URL Protocol", "");
        using var command = protocol.CreateSubKey(@"shell\open\command");
        command!.SetValue("", $"\"{executable}\" --view-thread \"%1\"");
    }
    public static void Shortcut(Profile? p = null, string? name = null)
    {
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        name ??= p == null ? "Codex 多开管理器" : "Codex - " + p.Name;
        name = string.Concat(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        WriteShortcut(Path.Combine(desktop, name + ".lnk"), p == null ? "" : "--launch " + p.Id);
    }
    private static void WriteShortcut(string path, string arguments)
    {
        var type = Type.GetTypeFromProgID("WScript.Shell")!; dynamic shell = Activator.CreateInstance(type)!;
        try { dynamic link = shell.CreateShortcut(path); try { link.TargetPath = InstalledExe; link.Arguments = arguments; link.WorkingDirectory = Path.GetDirectoryName(InstalledExe); var icon = Path.Combine(Store.PhysicalLocal, "CodexDual/codex.ico"); link.IconLocation = File.Exists(icon) ? icon : InstalledExe; link.Description = "Codex 多开管理器"; link.Save(); } finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(link); } }
        finally { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(shell); }
    }
    public static void SwitchLegacyShortcuts(Store store)
    {
        if (store.Data.LegacyShortcutsSwitched) return;
        var backup = store.Data.MigrationBackup ?? throw new InvalidOperationException("迁移备份未就绪。");
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var pairs = new[] { ("Codex - 个人.lnk", "personal"), ("Codex - 公司.lnk", "company") };
        var scripts = new[] { "Start-CodexPersonal.ps1", "Start-CodexCompany.ps1", "Export-CodexConversation.ps1" };
        var old = Path.Combine(Store.PhysicalLocal, "CodexDual");
        foreach(var pair in pairs) { var f=Path.Combine(desktop,pair.Item1); var b=Path.Combine(backup,pair.Item1); if(File.Exists(f)&&!File.Exists(b)) File.Copy(f,b); }
        foreach(var name in scripts) { var f=Path.Combine(old,name); var b=Path.Combine(backup,name); if(File.Exists(f)&&!File.Exists(b)) File.Copy(f,b); }
        try
        {
            foreach (var pair in pairs) WriteShortcut(Path.Combine(desktop,pair.Item1), "--launch " + pair.Item2);
            foreach (var script in scripts)
            {
                var args = script.Contains("Personal") ? "--launch personal" : script.Contains("Company") ? "--launch company" : "--export";
                Store.AtomicWrite(Path.Combine(old,script), "#requires -Version 5.1\n$ErrorActionPreference = 'Stop'\nStart-Process -FilePath '" + InstalledExe.Replace("'", "''") + "' -ArgumentList '" + args + "' -WindowStyle Hidden\n");
            }
            store.Data.LegacyShortcutsSwitched = true; store.Save();
        }
        catch
        {
            foreach(var pair in pairs) {var f=Path.Combine(backup,pair.Item1);if(File.Exists(f))File.Copy(f,Path.Combine(desktop,pair.Item1),true);}
            foreach(var name in scripts) {var f=Path.Combine(backup,name);if(File.Exists(f))File.Copy(f,Path.Combine(old,name),true);}
            store.Data.LegacyShortcutsSwitched=false; throw;
        }
    }
    public static void Export(string? id = null)
    {
        var file = Path.Combine(AppContext.BaseDirectory, "tools/Export-CodexConversation.ps1");
        if (!File.Exists(file)) throw new FileNotFoundException("导出工具未安装完整。", file);
        var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell/v1.0/powershell.exe")) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-WindowStyle", "Hidden", "-File", file }) info.ArgumentList.Add(arg);
        if (id != null) { info.ArgumentList.Add("-ProfileName"); info.ArgumentList.Add(id); }
        Process.Start(info);
    }
    public static void Rollback()
    {
        var store = new Store(); store.Load(false); var company = store.Get("company");
        using var process = Launcher.Live(company); if (process != null) throw new InvalidOperationException("请先完全退出新公司实例，再回滚。");
        var backup = store.Data.MigrationBackup ?? throw new InvalidOperationException("没有已完成的迁移可回滚。");
        var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory); var old = Path.Combine(Store.PhysicalLocal, "CodexDual");
        foreach (var f in Directory.GetFiles(backup, "*.lnk")) File.Copy(f, Path.Combine(desktop, Path.GetFileName(f)), true);
        foreach (var f in Directory.GetFiles(backup, "*.ps1")) File.Copy(f, Path.Combine(old, Path.GetFileName(f)), true);
        store.Data.LegacyShortcutsSwitched = false; store.Save();
        System.Windows.MessageBox.Show("旧快捷方式和启动脚本已恢复。新实例及迁移数据已保留。", "回滚完成");
    }
}
