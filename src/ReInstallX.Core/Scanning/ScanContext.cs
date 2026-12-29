using System.Text;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Scanning;

public sealed class ScanOptions
{
    /// <summary>Extra folders to search for portable applications.</summary>
    public List<string> PortableFolders { get; set; } = [];
    /// <summary>Extra folders to search for projects and virtual environments.</summary>
    public List<string> ProjectFolders { get; set; } = [];
    public bool MeasureSizes { get; set; } = true;
    public bool ScanSecondaryDrives { get; set; } = true;
}

public sealed record ScanProgress(string Stage, int Step, int Total, int ItemsFound);

public sealed class ScanContext(Platform platform, ScanOptions options)
{
    public Platform Platform { get; } = platform;
    public ScanOptions Options { get; } = options;
    public KnownPaths Paths => Platform.Paths;
    public IRegistry Registry => Platform.Registry;
    public List<AppItem> Items { get; } = [];
    public List<EnvVar> Environment { get; } = [];
    public List<string> Warnings { get; } = [];

    public string? Env(string name) => Environment.FirstOrDefault(e => e.Name.Equals(name, StringComparison.OrdinalIgnoreCase))?.Value is { } v ? Paths.Expand(v) : null;

    /// <summary>Folders on PATH, machine first, in Windows' lookup order.</summary>
    public IEnumerable<string> PathFolders => Environment
        .Where(e => e.Name.Equals("Path", StringComparison.OrdinalIgnoreCase)).OrderByDescending(e => e.Scope)
        .SelectMany(e => e.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        .Select(p => Paths.Expand(System.Environment.ExpandEnvironmentVariables(p.Trim('"'))));

    /// <summary>First folder on PATH containing the file.</summary>
    public string? OnPath(params string[] files) => PathFolders
        .SelectMany(f => files.Select(n => SafeCombine(f, n))).FirstOrDefault(p => p is not null && File.Exists(p));

    private static string? SafeCombine(string a, string b)
    {
        try { return Path.Combine(a, b); } catch (ArgumentException) { return null; }
    }

    public async Task<ProcessResult?> TryRunAsync(string command, string[] args, CancellationToken ct, int seconds = 60, Encoding? encoding = null)
    {
        var file = File.Exists(command) ? command : Platform.Processes.Which(command);
        if (file is null) return null;
        try
        {
            return await Platform.Processes.RunAsync(new ProcessRequest { File = file, Args = args, Timeout = TimeSpan.FromSeconds(seconds), Encoding = encoding }, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Warnings.Add($"{Path.GetFileName(command)}: {e.Message}");
            return null;
        }
    }

    public async Task<string?> PowerShellAsync(string script, CancellationToken ct, int seconds = 90)
    {
        var encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes("$ProgressPreference='SilentlyContinue';[Console]::OutputEncoding=[Text.Encoding]::UTF8;" + script));
        var r = await TryRunAsync("powershell.exe", ["-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand", encoded], ct, seconds, Encoding.UTF8);
        return r is { Ok: true } ? r.Output : null;
    }

    public static IEnumerable<string> Dirs(string? path)
    {
        if (string.IsNullOrEmpty(path)) return [];
        try { return Directory.Exists(path) ? Directory.GetDirectories(path) : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    public static string? ReadText(string path)
    {
        try { return File.Exists(path) ? File.ReadAllText(path) : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    public static DateOnly? CreatedOn(string path)
    {
        try { return DateOnly.FromDateTime(Directory.GetCreationTime(path)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException) { return null; }
    }
}

public interface IScanner
{
    string Name { get; }
    Task ScanAsync(ScanContext ctx, CancellationToken ct);
}
