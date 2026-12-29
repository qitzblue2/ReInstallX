using System.Text;
using System.Text.RegularExpressions;

namespace ReInstallX.Core.Backup;

/// <summary>Recognises common installer technologies, whose silent switches are documented.</summary>
public static partial class InstallerInspector
{
    public static string Detect(string file)
    {
        if (file.EndsWith(".msi", StringComparison.OrdinalIgnoreCase)) return "msi";
        if (Path.GetExtension(file).ToLowerInvariant() is ".msix" or ".msixbundle" or ".appx" or ".appxbundle") return "msix";
        using var s = File.OpenRead(file);
        var buf = new byte[1 << 20];
        var carry = "";
        // Signatures sit in the program part at the start; the payload behind it is not searched.
        for (int total = 0, n; total < 16 << 20 && (n = s.Read(buf)) > 0; total += n)
        {
            var t = carry + Encoding.Latin1.GetString(buf, 0, n);
            if (t.Contains("Inno Setup") || t.Contains("JR.Inno.Setup")) return "inno";
            if (t.Contains("Nullsoft.NSIS") || t.Contains("NullsoftInst")) return "nullsoft";
            if (t.Contains(".wixburn")) return "burn";
            carry = t[^Math.Min(64, t.Length)..];
        }
        return "exe";
    }

    /// <summary>Null when no silent switch is known; the installer is then shown to the user.</summary>
    public static string? SilentArguments(string type) => type switch
    {
        "msi" or "wix" => "/qn /norestart", "inno" => "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SP-", "nullsoft" => "/S", "burn" => "/quiet /norestart", _ => null
    };

    /// <summary>Reads the few fields needed from the manifest that 'winget download' saves beside an installer.</summary>
    public static Dictionary<string, string> ReadWingetManifest(string yaml)
    {
        var r = new Dictionary<string, string>();
        foreach (Match m in Field().Matches(yaml)) r.TryAdd(m.Groups[1].Value, m.Groups[2].Value.Trim().Trim('\'', '"'));
        return r;
    }

    [GeneratedRegex(@"^[\s-]*(InstallerType|NestedInstallerType|Silent|InstallerUrl|InstallerSha256|PackageVersion|PackageIdentifier|Scope):\s*(.+?)\s*$", RegexOptions.Multiline)] private static partial Regex Field();
}
