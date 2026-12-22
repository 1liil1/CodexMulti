using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace CodexMulti;

internal sealed record DesktopPlugin(string Name, string Label, string Version);

internal static class DesktopPlugins
{
    private static readonly Dictionary<string,string> Labels = new()
    {
        ["browser"]="内置浏览器", ["chrome"]="Chrome 控制", ["computer-use"]="电脑操控",
        ["unified-computer-use"]="统一电脑操控", ["codex-app-tools"]="桌面工具"
    };

    private static string? ManifestVersion(string folder, string name)
    {
        var path = Path.Combine(folder, ".codex-plugin", "plugin.json");
        if (!File.Exists(path)) return null;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(path));
            var root = json.RootElement;
            return root.TryGetProperty("name", out var id) && id.GetString() == name &&
                root.TryGetProperty("version", out var version) ? version.GetString() : null;
        }
        catch (JsonException) { return null; }
        catch (FileNotFoundException) { return null; }
    }

    internal static List<DesktopPlugin> Bundled(string gui)
    {
        var folder = Path.Combine(Path.GetDirectoryName(gui)!, "resources/plugins/openai-bundled/plugins");
        var plugins = new List<DesktopPlugin>();
        if (!Directory.Exists(folder)) return plugins;
        foreach (var dir in Directory.EnumerateDirectories(folder).Order())
        {
            var name = Path.GetFileName(dir);
            var v = ManifestVersion(dir, name);
            if (v != null) plugins.Add(new(name, Labels.GetValueOrDefault(name, name), v));
        }
        return plugins;
    }

    internal static string? Cached(Profile profile, DesktopPlugin plugin)
    {
        var dir = Path.Combine(profile.Home, "plugins/cache/openai-bundled", plugin.Name);
        if (!Directory.Exists(dir)) return null;
        // Ignore unpublished temporary folders; require directory and manifest versions to agree.
        var versions = Directory.EnumerateDirectories(dir)
            .Where(d => Version.TryParse(Path.GetFileName(d), out _))
            .Where(d => Path.GetFileName(d) == ManifestVersion(d, plugin.Name)).Select(Path.GetFileName);
        return versions.OrderByDescending(v => Version.Parse(v!)).FirstOrDefault();
    }

    internal static void PrepareStart(ProcessStartInfo start, Profile profile, string gui)
    {
        // The registered desktop app reconciles its own plugins and native helpers on startup.
        // Leave feature selection and native host registration to that app.
        var resources = Path.Combine(Path.GetDirectoryName(gui)!, "resources");
        start.Environment.Remove("CODEX_ELECTRON_BUNDLED_PLUGINS_FORCE_RELOAD");
        start.Environment.Remove("CODEX_ELECTRON_BUNDLED_PLUGINS_RESOURCES_PATH");
        start.Environment["CODEX_ELECTRON_BUNDLED_PLUGINS_RESOURCES_PATH"] = resources;
        var refresh = Outdated(profile, Bundled(gui)).Select(plugin => plugin.Name).ToArray();
        if (refresh.Length > 0)
            start.Environment["CODEX_ELECTRON_BUNDLED_PLUGINS_FORCE_RELOAD"] = string.Join(",", refresh);
    }

    private static IEnumerable<DesktopPlugin> Outdated(Profile p, IEnumerable<DesktopPlugin> plugins)
    {
        foreach (var plugin in plugins)
        {
            string? cached = Cached(p, plugin);
            if (Version.TryParse(cached, out var old) && Version.TryParse(plugin.Version, out var target) &&
                old < target) yield return plugin;
        }
    }

    internal static int Stage(Profile profile, string gui)
    {
        var bundle = Path.Combine(Path.GetDirectoryName(gui)!, "resources/plugins/openai-bundled/plugins");
        var count = 0;
        foreach (var plugin in Outdated(profile, Bundled(gui)))
        {
            // Publish alongside the previous version. Open sessions retain their original files.
            var parent = Path.Combine(profile.Home, "plugins/cache/openai-bundled", plugin.Name);
            var target = Path.Combine(parent, plugin.Version);
            var temporary = Path.Combine(parent, ".codexmulti-" + Guid.NewGuid().ToString("N"));
            try
            {
                CopyPlugin(new DirectoryInfo(Path.Combine(bundle, plugin.Name)), temporary);
                if (ManifestVersion(temporary, plugin.Name) != plugin.Version)
                    throw new InvalidDataException("插件清单校验失败 " + plugin.Name);
                try { Directory.Move(temporary, target); }
                catch (IOException) when (ManifestVersion(target, plugin.Name) == plugin.Version) { }
                count++;
            }
            finally { if (Directory.Exists(temporary)) Directory.Delete(temporary, true); }
        }
        return count;
    }

    private static void CopyPlugin(DirectoryInfo source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("插件包含目录链接，交由客户端启动时同步。");
            var destination = Path.Combine(target, entry.Name);
            if (entry is DirectoryInfo dir) CopyPlugin(dir, destination);
            else
            {
                using var input = File.OpenRead(entry.FullName);
                using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
            }
        }
    }
}
