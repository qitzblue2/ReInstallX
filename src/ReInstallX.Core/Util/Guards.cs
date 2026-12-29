namespace ReInstallX.Core.Util;

public static class EnvironmentPolicy
{
    /// <summary>Variables Windows itself owns. PATH is merged separately and never replaced.</summary>
    public static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "ComSpec", "DriverData", "NUMBER_OF_PROCESSORS", "OS", "PATHEXT", "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "PROCESSOR_LEVEL", "PROCESSOR_REVISION",
        "PSModulePath", "TEMP", "TMP", "USERNAME", "windir", "SystemRoot", "SystemDrive"
    };
}

/// <summary>Restored files may never land inside Windows itself, whatever a manifest says.</summary>
public static class RestoreGuard
{
    public static void EnsureAllowed(string path, KnownPaths paths)
    {
        var full = Path.GetFullPath(path);
        if (path.Replace('\\', '/').Split('/').Contains("..")) throw new InvalidOperationException("The backup contains an invalid path: " + path);
        if (!Path.IsPathFullyQualified(path)) throw new InvalidOperationException("The backup contains a relative path: " + path);
        string?[] blocked =
        [
            paths["WINDIR"], paths["PROGRAMDATA"] is { } pd ? Path.Combine(pd, "Microsoft", "Windows") : null,
            // Start-up folders would let a tampered backup run programs at sign-in.
            paths["APPDATA"] is { } ad ? Path.Combine(ad, "Microsoft", "Windows", "Start Menu", "Programs", "Startup") : null
        ];
        if (blocked.Any(b => b is not null && KnownPaths.IsUnder(full, b))) throw new InvalidOperationException("Files are never restored into a protected Windows folder: " + path);
    }
}
