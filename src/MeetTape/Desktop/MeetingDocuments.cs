using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace OriApps.MeetTape.Desktop;

// Keep only documents the library needs: preview text up to its display limit, and one result
// per searched file. A new search never stores the full transcript in memory between searches.
internal sealed class MeetingDocuments
{
    private readonly ConcurrentDictionary<string, (DateTime Time, long Length, string Query, string? Match)> matches = new();
    private readonly ConcurrentDictionary<string, (DateTime Time, long Length, string Text)> previews = new();

    internal string Preview(string directory)
    {
        string path = Path.Combine(directory, "summary.md");
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) { previews.TryRemove(path, out _); return "Summary required"; }
            var stamp = (file.LastWriteTimeUtc, file.Length);
            if (previews.TryGetValue(path, out var saved) && stamp == (saved.Time, saved.Length)) return saved.Text;
            using var reader = Open(path);
            var block = new char[8192];
            string text = PlainPreview(new string(block, 0, reader.ReadBlock(block)));
            if (text.Length == 0) text = "Summary is empty";
            previews[path] = (stamp.Item1, stamp.Item2, text);
            return text;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "Summary unavailable"; }
    }

    internal string? Find(string directory, string fileName, string query, CancellationToken token)
    {
        string path = Path.Combine(directory, fileName);
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) { matches.TryRemove(path, out _); return null; }
            var stamp = (file.LastWriteTimeUtc, file.Length);
            if (matches.TryGetValue(path, out var saved) && stamp == (saved.Time, saved.Length) && saved.Query == query)
                return saved.Match;
            using var reader = Open(path);
            var block = new char[8192];
            string tail = "";
            string? match = null;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                int length = reader.ReadBlock(block);
                if (length == 0) break;
                string text = tail + new string(block, 0, length);
                int index = text.IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (index >= 0)
                {
                    int start = Math.Max(0, index - 55);
                    int end = Math.Min(text.Length, index + Math.Min(query.Length, 120) + 70);
                    match = (start > 0 ? "…" : "") + Regex.Replace(text[start..end], @"\s+", " ").Trim()
                        + (end < text.Length || length == block.Length ? "…" : "");
                    break;
                }
                tail = text[Math.Max(0, text.Length - Math.Max(0, query.Length - 1))..];
            }
            token.ThrowIfCancellationRequested();
            matches[path] = (stamp.Item1, stamp.Item2, query, match);
            return match;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static StreamReader Open(string path) => new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

    internal static string PlainPreview(string markdown)
    {
        var lines = markdown.Replace("\r", "").Split('\n');
        var result = new System.Text.StringBuilder();
        bool fenced = false;
        foreach (string original in lines)
        {
            string line = original.Trim();
            if (line.StartsWith("```", StringComparison.Ordinal) || line.StartsWith("~~~", StringComparison.Ordinal))
            { fenced = !fenced; continue; }
            if (fenced || line.StartsWith('#') || line.Length == 0 || Regex.IsMatch(line, @"^[-*_=` ]{3,}$")) continue;
            line = Regex.Replace(line, @"^\s*(?:>\s*)*(?:(?:[-+*]|\d+[.)])\s+)?(?:\[[ xX]\]\s+)?", "");
            line = Regex.Replace(line, @"!?\[([^\]]*)\]\([^)]*\)", "$1");
            line = Regex.Replace(line, @"</?[a-zA-Z][^>]*>", "");
            line = Regex.Replace(line, @"(\*\*\*|___|\*\*|__|~~|`+)(.+?)\1", "$2");
            line = Regex.Replace(line, @"(?<![\p{L}\p{N}])([*_])([^*_]+?)\1(?![\p{L}\p{N}])", "$2");
            line = Regex.Replace(line, @"\s+", " ").Trim();
            if (line.Length == 0) continue;
            if (result.Length > 0) result.Append(' ');
            result.Append(line);
            if (result.Length >= 550) break;
        }
        string preview = result.ToString();
        int cutoff = preview.Length > 550 && char.IsHighSurrogate(preview[549]) ? 549 : 550;
        return preview.Length > 550 ? preview[..cutoff].TrimEnd() + "…" : preview;
    }
}
