using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace ReInstallX.Core.Util;

/// <summary>
/// Case-insensitive globs over '/'-separated relative paths. A pattern without a slash matches any path segment
/// (so "Cache" excludes every Cache folder); with a slash, even a leading one, it is anchored at the root. "**" crosses folders.
/// </summary>
public static class Glob
{
    private static readonly ConcurrentDictionary<string, Regex> Compiled = new();

    public static bool IsMatch(string relativePath, string pattern) =>
        Compiled.GetOrAdd(pattern, Compile).IsMatch(relativePath.Replace('\\', '/'));

    public static bool Any(string relativePath, IEnumerable<string> patterns)
    {
        foreach (var p in patterns)
            if (IsMatch(relativePath, p)) return true;
        return false;
    }

    /// <summary>False when no file below the folder can match, so the folder does not have to be searched.</summary>
    public static bool CouldMatchBelow(string relativeDir, string pattern)
    {
        var p = pattern.Replace('\\', '/').TrimEnd('/');
        if (!p.Contains('/') || IsMatch(relativeDir, pattern)) return true;
        var want = p.TrimStart('/').Split('/');
        var have = relativeDir.Replace('\\', '/').Split('/');
        for (var i = 0; i < have.Length; i++)
        {
            if (i >= want.Length) return false;
            if (want[i] == "**") return true;
            if (!IsMatch(have[i], "/" + want[i])) return false;
        }
        return want.Length > have.Length;
    }

    private static Regex Compile(string pattern)
    {
        var p = pattern.Replace('\\', '/').TrimEnd('/');
        var anchored = p.Contains('/');
        p = p.TrimStart('/');
        var sb = new StringBuilder(anchored ? "^" : "(^|/)");
        for (var i = 0; i < p.Length; i++)
        {
            if (p[i] == '*' && i + 1 < p.Length && p[i + 1] == '*')
            {
                i++;
                if (i + 1 < p.Length && p[i + 1] == '/') { i++; sb.Append("(.*/)?"); }
                else sb.Append(".*");
            }
            else if (p[i] == '*') sb.Append("[^/]*");
            else if (p[i] == '?') sb.Append("[^/]");
            else sb.Append(Regex.Escape(p[i].ToString()));
        }
        sb.Append("($|/)");
        return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }
}
