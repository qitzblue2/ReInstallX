using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ReInstallX.Core.Util;

public static partial class Text
{
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s.ToLowerInvariant().Normalize(NormalizationForm.FormKC))
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '.' or '+') sb.Append(c);
            else if (char.IsLetterOrDigit(c)) sb.Append(((int)c).ToString("x"));
            else if (sb.Length > 0 && sb[^1] != '-') sb.Append('-');
        }
        var r = sb.ToString().Trim('-', '.');
        return r.Length == 0 ? "item" : r.Length > 60 ? r[..60].Trim('-', '.') : r;
    }

    /// <summary>Reduces a display name to letters and digits without version, architecture or edition noise.</summary>
    public static string NormalizeName(string name)
    {
        var s = name.ToLowerInvariant();
        s = Parens().Replace(s, " ");
        s = Arch().Replace(s, " ");
        s = VersionText().Replace(s, " ");
        s = new string(s.Where(c => char.IsLetterOrDigit(c) || c is '+' or '#').ToArray());
        return s.Length == 0 ? new string(name.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray()) : s;
    }

    public static string NormalizePublisher(string? p) => p is null ? "" : new string(
        Company().Replace(p.ToLowerInvariant(), " ").Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Compares dotted versions numerically; missing parts count as zero.</summary>
    public static int CompareVersions(string? a, string? b)
    {
        static long[] Parts(string? v) => Digits().Matches(v ?? "").Select(m => long.TryParse(m.Value, out var n) ? n : 0).ToArray();
        var (x, y) = (Parts(a), Parts(b));
        for (var i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            var c = (i < x.Length ? x[i] : 0).CompareTo(i < y.Length ? y[i] : 0);
            if (c != 0) return c;
        }
        return 0;
    }

    public static string Size(long bytes)
    {
        string[] u = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes; var i = 0;
        while (v >= 1024 && i < u.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.#} {u[i]}";
    }

    [GeneratedRegex(@"\([^)]*\)|\[[^\]]*\]")] private static partial Regex Parens();
    [GeneratedRegex(@"\b(x64|x86|x86_64|amd64|arm64|64[- ]?bit|32[- ]?bit|win64|win32)\b")] private static partial Regex Arch();
    [GeneratedRegex(@"(?<![\w#+])(v|version )?\d+(\.\d+)+([\w.-]*)|\bversion \d+\b")] private static partial Regex VersionText();
    [GeneratedRegex(@"\b(inc|llc|ltd|limited|gmbh|corp|corporation|co|company|ab|bv|srl|sas|foundation|software|technologies|the|and contributors|contributors|team)\b\.?")] private static partial Regex Company();
    [GeneratedRegex(@"\d+")] private static partial Regex Digits();
}
