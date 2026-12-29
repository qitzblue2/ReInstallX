using System.Text.RegularExpressions;

namespace ReInstallX.Core.Util;

/// <summary>
/// Recognises files that hold passwords, cookies, tokens or keys. Such files are left out of every data set unless
/// the user explicitly opts in to credentials, which in turn requires an encrypted backup.
/// </summary>
public static partial class SecretDetector
{
    private static readonly string[] Names =
    [
        "Login Data*", "Cookies", "Cookies-journal", "Web Data*", "Local State", "logins.json", "logins-backup.json", "key3.db", "key4.db",
        "cookies.sqlite*", "signons.sqlite", "sessionstore*", ".git-credentials", ".netrc", "_netrc", ".pypirc", "id_rsa", "id_dsa", "id_ecdsa",
        "id_ed25519", "*.pfx", "*.p12", "*.ppk", "*.kdbx", "credentials", "credentials.toml", "credentials.json", "accounts.json",
        "settings-security.xml", "auth.json", "token.json", "tokens.json", "access_tokens.db", "msal_token_cache*",
        "loginusers.vdf", "ssfn*", "Local Storage", "Session Storage", "IndexedDB", "wallet.dat"
    ];

    /// <summary>Text files where credentials are commonly embedded. The content is checked, not just the name.</summary>
    private static readonly (string Pattern, Func<Regex> Content)[] ContentRules =
    [
        (".npmrc", Npm), ("npmrc", Npm), (".yarnrc*", Npm), ("settings.xml", Maven), ("gradle.properties", Props), ("init.gradle*", Props),
        ("pip.ini", UrlCred), ("pip.conf", UrlCred), (".condarc", UrlCred), (".gitconfig", UrlCred), ("NuGet.Config", NuGet),
        ("config.json", Docker), ("hosts.yml", Gh), ("jupyter_*_config.*", Props), ("service.json", ObsKey), ("*.pem", PrivateKey), ("*.key", PrivateKey)
    ];

    /// <summary>Chromium stores encrypted with a key that never leaves the PC. Copying them is a risk without any benefit.</summary>
    private static readonly string[] PcBound = ["Login Data*", "Cookies", "Cookies-journal", "Web Data*", "Local State"];
    public static bool IsBoundToThisPc(string relative) => Glob.Any(relative, PcBound);

    public static bool IsSensitive(string fullPath, string relative)
    {
        var name = Path.GetFileName(fullPath);
        if (Glob.Any(relative.Length == 0 ? name : relative, Names)) return true;
        foreach (var (pattern, content) in ContentRules)
        {
            if (!Glob.IsMatch(name, pattern)) continue;
            try
            {
                if (new FileInfo(fullPath).Length < 1 << 20 && content().IsMatch(File.ReadAllText(fullPath))) return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return true; }
        }
        return false;
    }

    public static bool IsSensitiveVariable(string name, string value) =>
        VarName().IsMatch(name) || UrlCred().IsMatch(value) || value.Contains("AccountKey=", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"_authToken|_password|_auth\s*=|npmAuthToken", RegexOptions.IgnoreCase)] private static partial Regex Npm();
    [GeneratedRegex(@"<(password|passphrase|privateKey)>\s*(?!\$\{)[^<\s]", RegexOptions.IgnoreCase)] private static partial Regex Maven();
    [GeneratedRegex(@"(password|passwd|token|secret|apikey|api_key)[^\r\n=:]*\s*[=:]\s*\S", RegexOptions.IgnoreCase)] private static partial Regex Props();
    [GeneratedRegex(@"://[^/\s:@]+:[^/\s@]+@")] private static partial Regex UrlCred();
    [GeneratedRegex(@"packageSourceCredentials|ClearTextPassword|<apikeys>", RegexOptions.IgnoreCase)] private static partial Regex NuGet();
    [GeneratedRegex(@"""(auth|identitytoken|password|token)""\s*:\s*""[^""]", RegexOptions.IgnoreCase)] private static partial Regex Docker();
    [GeneratedRegex(@"oauth_token", RegexOptions.IgnoreCase)] private static partial Regex Gh();
    [GeneratedRegex(@"""(key|bearer_token|password)""\s*:\s*""[^""]")] private static partial Regex ObsKey();
    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY")] private static partial Regex PrivateKey();
    [GeneratedRegex(@"(TOKEN|SECRET|PASSWORD|PASSWD|PWD$|API_?KEY|ACCESS_?KEY|PRIVATE_?KEY|CREDENTIAL|CONNECTION_?STRING)", RegexOptions.IgnoreCase)] private static partial Regex VarName();
}
