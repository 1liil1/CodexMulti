using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Runtime.InteropServices;

namespace CodexMulti;

internal static class DesktopDiscovery
{
    internal static bool IsGui(string? exe)
    {
        if (string.IsNullOrEmpty(exe) || !Path.IsPathFullyQualified(exe) || !File.Exists(exe)) return false;
        if (!Path.GetExtension(exe).Equals(".exe", StringComparison.OrdinalIgnoreCase)) return false;
        string name = Path.GetFileNameWithoutExtension(exe);
        return (name.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase) || name.Equals("Codex", StringComparison.OrdinalIgnoreCase)) &&
            File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "resources", "app.asar"));
    }

    internal static IEnumerable<string> Layouts(string root)
    {
        foreach (var sub in new[] {"app", ""})
            foreach (var exe in new[] {"ChatGPT.exe", "Codex.exe"})
                yield return Path.Combine(root, sub, exe);
    }

    private static bool IsCompatible(string? path)
    {
        if (!IsGui(path)) return false;
        try { Launcher.VerifyCompatibility(path!); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }

    // Read the direct target of a local .lnk. Shortcut arguments are never executed.
    internal static string? ShortcutTarget(string file)
    {
        object? shell = null, shortcut = null;
        try
        {
            if (!File.Exists(file)) return null;
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type == null) return null;
            shell = Activator.CreateInstance(type);
            shortcut = ((dynamic)shell!).CreateShortcut(file);
            string? path = ((dynamic)shortcut).TargetPath;
            return IsGui(path) ? path : null;
        }
        catch (Exception ex) when (ex is COMException or UnauthorizedAccessException or IOException) { return null; }
        finally
        {
            if (shortcut != null && Marshal.IsComObject(shortcut)) Marshal.FinalReleaseComObject(shortcut);
            if (shell != null && Marshal.IsComObject(shell)) Marshal.FinalReleaseComObject(shell);
        }
    }

    internal static string Find(string? selected)
    {
        if (IsGui(selected)) return selected!;
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8
        };
        info.ArgumentList.Add("-NoProfile");
        info.ArgumentList.Add("-NonInteractive");
        info.ArgumentList.Add("-Command");
        info.ArgumentList.Add("[Console]::OutputEncoding=[Text.Encoding]::UTF8; $ErrorActionPreference='Stop'; Get-AppxPackage -Name OpenAI.Codex | Sort-Object Version -Descending | Select-Object -ExpandProperty InstallLocation");
        string diagnostic = "当前 Windows 用户未注册 OpenAI.Codex";
        try
        {
            using var proc = Process.Start(info)!;
            var output = proc.StandardOutput.ReadToEndAsync();
            _ = proc.StandardError.ReadToEndAsync();
            if (!proc.WaitForExit(10000))
            {
                proc.Kill(true);
                diagnostic = "Windows 包查询超时";
            }
            else if (proc.ExitCode != 0) diagnostic = "Windows 包查询失败，错误码 " + proc.ExitCode;
            else
            {
                var roots = output.GetAwaiter().GetResult().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                var candidate = roots.Where(Path.IsPathFullyQualified).SelectMany(Layouts).FirstOrDefault(IsGui);
                if (candidate != null) return candidate;
                if (roots.Length != 0) diagnostic = "已注册 Codex，但桌面程序或 resources/app.asar 不可读";
            }
        }
        catch (System.ComponentModel.Win32Exception) { diagnostic = "无法启动 Windows 包查询"; }
        foreach (var name in new[] { "ChatGPT", "Codex" })
        {
            foreach (var proc in Process.GetProcessesByName(name))
            {
                using (proc)
                {
                    try
                    {
                        var path = proc.MainModule?.FileName;
                        if (proc.MainWindowHandle != IntPtr.Zero && IsCompatible(path)) return path!;
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                }
            }
            foreach (var hive in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
            {
                using var key = hive.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\" + name + ".exe");
                if (key?.GetValue("") is string path && IsCompatible(path.Trim('"'))) return path.Trim('"');
            }
        }
        foreach (var root in new[] { Path.Combine(Store.PhysicalLocal,"Programs"), Store.PhysicalLocal,
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) })
            foreach (var folder in new[] { "Codex", "OpenAI/Codex", "ChatGPT", "OpenAI/ChatGPT" })
            {
                var match = Layouts(Path.Combine(root, folder)).FirstOrDefault(IsCompatible);
                if (match != null) return match;
            }
        foreach (var folder in new[] { Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.CommonDesktopDirectory,
            Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
        {
            var root = Environment.GetFolderPath(folder);
            if (!Directory.Exists(root)) continue;
            foreach (var name in new[] { "Codex", "ChatGPT" })
                foreach (var sub in new[] { "", name, "OpenAI" })
                    if (ShortcutTarget(Path.Combine(root, sub, name + ".lnk")) is { } path && IsCompatible(path)) return path;
        }
        throw new InvalidOperationException(diagnostic + "。可先打开 Codex 桌面窗口再重试，或在「客户端与插件 → 选择程序」指定 ChatGPT.exe 或 Codex.exe。只有终端 CLI 时需另装桌面客户端。");
    }
}
