using System.IO.Enumeration;

namespace TestProject.FileBrowser;

/// <summary>
/// A parsed search box query. Whitespace separates terms and every term must match the name:
/// <list type="bullet">
///   <item><c>report</c> name contains "report" (case-insensitive)</item>
///   <item><c>*.cs</c>, <c>img_??.png</c> wildcard match on the whole name (a name that simply contains the
///   term, "?" and all, matches too, so typing part of "done?.txt" finds it)</item>
///   <item><c>"annual report"</c> quotes keep spaces in a term and match it literally: <c>"more?"</c> has no wildcard</item>
///   <item><c>ext:pdf</c> or <c>ext:pdf,docx</c> file extension</item>
///   <item><c>type:file</c> / <c>type:folder</c> limit the kind of entry</item>
/// </list>
/// Matching works on <see cref="ReadOnlySpan{T}"/> so non-matching entries cost no allocation.
/// </summary>
public sealed class SearchQuery {
    private readonly string[] _contains;
    private readonly string[] _wildcards;
    private readonly string[] _extensions; // with the leading dot
    private readonly bool? _directoriesOnly;

    public string Text { get; }

    private SearchQuery(string text, string[] contains, string[] wildcards, string[] extensions, bool? directoriesOnly) {
        Text = text;
        _contains = contains;
        _wildcards = wildcards;
        _extensions = extensions;
        _directoriesOnly = directoriesOnly;
    }

    public static SearchQuery Parse(string? text) {
        text = text?.Trim() ?? "";
        var contains = new List<string>();
        var wildcards = new List<string>();
        var extensions = new List<string>();
        bool? directoriesOnly = null;

        foreach (var (term, quoted) in Tokenize(text)) {
            if (quoted) {
                contains.Add(term);
            } else if (TryOption(term, "ext:", out var ext)) {
                extensions.AddRange(ext.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Select(e => e.StartsWith('.') ? e : "." + e));
            } else if (TryOption(term, "type:", out var type)) {
                directoriesOnly = type.ToLowerInvariant() switch {
                    "folder" or "folders" or "dir" or "directory" => true,
                    "file" or "files" => false,
                    _ => throw FileBrowserException.BadRequest($"Unknown type '{type}'. Use type:file or type:folder."),
                };
            } else if (term.AsSpan().IndexOfAny('*', '?') >= 0) {
                wildcards.Add(term);
            } else {
                contains.Add(term);
            }
        }

        if (contains.Count + wildcards.Count + extensions.Count == 0 && directoriesOnly is null) {
            throw FileBrowserException.BadRequest("Search text is required.");
        }
        return new SearchQuery(text, [.. contains], [.. wildcards], [.. extensions], directoriesOnly);
    }

    public bool IsMatch(ReadOnlySpan<char> name, bool isDirectory) {
        if (_directoriesOnly is { } dirsOnly && dirsOnly != isDirectory) {
            return false;
        }
        if (_extensions.Length > 0) {
            if (isDirectory) {
                return false;
            }
            var ext = Path.GetExtension(name);
            var any = false;
            foreach (var wanted in _extensions) {
                if (ext.Equals(wanted, StringComparison.OrdinalIgnoreCase)) {
                    any = true;
                    break;
                }
            }
            if (!any) {
                return false;
            }
        }
        foreach (var term in _contains) {
            if (!name.Contains(term, StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
        }
        foreach (var pattern in _wildcards) {
            if (!FileSystemName.MatchesSimpleExpression(pattern, name, ignoreCase: true)
                && !name.Contains(pattern, StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
        }
        return true;
    }

    private static bool TryOption(string term, string prefix, out string value) {
        if (term.Length > prefix.Length && term.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) {
            value = term[prefix.Length..];
            return true;
        }
        value = "";
        return false;
    }

    /// <summary>Splits on whitespace, keeping "quoted phrases" together (and marked as quoted).</summary>
    internal static IEnumerable<(string Term, bool Quoted)> Tokenize(string text) {
        var i = 0;
        while (i < text.Length) {
            while (i < text.Length && char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length) yield break;

            if (text[i] == '"') {
                var close = text.IndexOf('"', i + 1);
                var end = close < 0 ? text.Length : close;
                var phrase = text[(i + 1)..end];
                if (phrase.Length > 0) yield return (phrase, true);
                i = end + 1;
            } else {
                var start = i;
                while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
                yield return (text[start..i], false);
            }
        }
    }
}
