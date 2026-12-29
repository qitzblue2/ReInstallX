namespace ReInstallX.Core.Util;

/// <summary>
/// Converts between real paths and portable ones (%APPDATA%\Code). Backups store only portable paths, so they
/// restore correctly for a different user name, or when Documents has moved to OneDrive or another drive.
/// </summary>
public sealed class KnownPaths
{
    private readonly Dictionary<string, string> _tokens = new(StringComparer.OrdinalIgnoreCase);

    public KnownPaths(IEnumerable<KeyValuePair<string, string>> tokens)
    {
        foreach (var (k, v) in tokens)
            if (!string.IsNullOrWhiteSpace(v)) _tokens[k] = v.TrimEnd('\\', '/');
    }

    public string? this[string token] => _tokens.GetValueOrDefault(token);
    public string AppData => _tokens["APPDATA"];
    public string LocalAppData => _tokens["LOCALAPPDATA"];
    public string ProgramData => _tokens["PROGRAMDATA"];
    public string UserProfile => _tokens["USERPROFILE"];
    public string ProgramFiles => _tokens["PROGRAMFILES"];
    public string ProgramFilesX86 => _tokens.GetValueOrDefault("PROGRAMFILES(X86)", ProgramFiles);
    public string Windows => _tokens["WINDIR"];
    private readonly string? _systemDrive;
    public string SystemDrive { get => _systemDrive ?? Path.GetPathRoot(Windows)!; init => _systemDrive = value; }

    public string Tokenize(string path)
    {
        var p = path.Trim().TrimEnd('\\', '/');
        var best = _tokens.Where(t => IsUnder(p, t.Value)).OrderByDescending(t => t.Value.Length).ThenBy(t => t.Key).FirstOrDefault();
        var result = best.Key is null ? p : "%" + best.Key.ToUpperInvariant() + "%" + p[best.Value.Length..];
        return result.Replace('/', '\\');
    }

    public string Expand(string path)
    {
        if (path.StartsWith('%') && path.IndexOf('%', 1) is > 0 and var end && _tokens.TryGetValue(path[1..end], out var root))
            path = root + path[(end + 1)..];
        return Path.DirectorySeparatorChar == '/' ? path.Replace('\\', '/') : path;
    }

    /// <summary>Rewrites every known folder inside free text such as an environment variable value.</summary>
    public string TokenizeText(string value) => string.Join(';', value.Split(';').Select(v => v.Length > 2 ? Tokenize(v) : v));
    public string ExpandText(string value) => string.Join(';', value.Split(';').Select(Expand));

    public static bool IsUnder(string path, string root) =>
        path.StartsWith(root, StringComparison.OrdinalIgnoreCase) &&
        (path.Length == root.Length || path[root.Length] is '\\' or '/' || root.EndsWith('\\') || root.EndsWith('/'));

    public static bool Same(string? a, string? b) =>
        a is not null && b is not null &&
        string.Equals(a.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\'), b.Trim().Trim('"').Replace('/', '\\').TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
}
