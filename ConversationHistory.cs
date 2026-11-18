using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace CodexMulti;

internal sealed record ConversationLocation(string Name, string Home);

internal sealed record ConversationMatch(string Instance, string Title, string SessionPath)
{
    public string Label => $"{Instance} · {Title}";
}

internal static class ConversationHistory
{
    public static IEnumerable<ConversationLocation> Locations(Store store) =>
        store.Data.Profiles.Where(profile => !profile.Archived).Select(profile =>
            new ConversationLocation(profile.Name,
                profile.PendingMigration ? Path.Combine(Store.UserRoot, ".codex") : profile.Home));

    public static bool TryParseLink(string input, out Guid id)
    {
        var link = input.Trim();
        var markdownSeparator = link.LastIndexOf("](", StringComparison.Ordinal);
        if (link.StartsWith('[') && link.EndsWith(')') && markdownSeparator >= 0)
            link = link[(markdownSeparator + 2)..^1].Trim();

        id = default;
        return Uri.TryCreate(link, UriKind.Absolute, out var uri)
            && uri.Scheme.Equals("codex", StringComparison.OrdinalIgnoreCase)
            && uri.Authority.Equals("threads", StringComparison.OrdinalIgnoreCase)
            && uri.UserInfo.Length == 0
            && Guid.TryParseExact(uri.AbsolutePath.TrimEnd('/').TrimStart('/'), "D", out id);
    }

    public static ConversationMatch[] Find(IEnumerable<ConversationLocation> locations, Guid id)
    {
        var matches = new List<ConversationMatch>();
        var pattern = $"rollout-*-{id:D}.jsonl";
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var location in locations)
        {
            if (!Directory.Exists(location.Home)) continue;
            var session = new[] { "sessions", "archived_sessions" }
                .Select(folder => Path.Combine(location.Home, folder))
                .Where(Directory.Exists)
                .SelectMany(folder => Directory.EnumerateFiles(folder, pattern, options))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (session != null)
                matches.Add(new ConversationMatch(location.Name, ReadTitle(location.Home, id), session));
        }
        return matches.ToArray();
    }

    private static StreamReader OpenHistory(string path) =>
        new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    private static string ReadTitle(string home, Guid id)
    {
        var title = "未命名对话";
        try
        {
            using var reader = OpenHistory(Path.Combine(home, "session_index.jsonl"));
            while (reader.ReadLine() is { } line)
            {
                if (!line.Contains(id.ToString("D"), StringComparison.OrdinalIgnoreCase)) continue;
                using var json = ParseLine(line);
                if (json == null) continue;
                var entry = json.RootElement;
                if (Guid.TryParse(Text(entry, "id"), out var entryId) && entryId == id &&
                    Text(entry, "thread_name") is { Length: > 0 } candidate)
                    title = candidate;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return title;
    }

    public static string ReadTranscript(ConversationMatch match)
    {
        using var reader = OpenHistory(match.SessionPath);
        var transcript = new StringBuilder();
        while (reader.ReadLine() is { } line)
        {
            using var json = ParseLine(line);
            if (json == null) continue;
            var entry = json.RootElement;
            if (Text(entry, "type") != "response_item" ||
                !entry.TryGetProperty("payload", out var payload) || Text(payload, "type") != "message")
                continue;

            var header = Text(payload, "role") switch
            {
                "user" => "用户",
                "assistant" when Text(payload, "phase") == "commentary" => "Codex（进度）",
                "assistant" => "Codex",
                _ => null
            };
            if (header == null || !payload.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.Array)
                continue;

            var body = string.Join(Environment.NewLine, content.EnumerateArray()
                .Where(part => Text(part, "type") is "input_text" or "output_text")
                .Select(part => Text(part, "text"))).Trim();
            if (body.Length == 0 || (header == "用户" && body.StartsWith("<environment_context>", StringComparison.Ordinal) &&
                body.EndsWith("</environment_context>", StringComparison.Ordinal)))
                continue;

            if (transcript.Length > 0) transcript.AppendLine().AppendLine();
            transcript.AppendLine(header).Append(body);
        }
        return transcript.ToString();
    }

    private static JsonDocument? ParseLine(string line)
    {
        try { return JsonDocument.Parse(line); }
        catch (JsonException) { return null; }
    }

    private static string? Text(JsonElement element, string field) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
