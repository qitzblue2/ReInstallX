using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Cleanup;

public sealed record CleanupFile(string Path, long Size, DateTime ModifiedUtc);

/// <summary>One line on the Cleanup page.</summary>
public sealed class CleanupGroup
{
    public required string Id { get; init; }
    public required string Label { get; init; }
    public required string Description { get; init; }
    /// <summary>Only things Windows or the program creates again by itself are preselected.</summary>
    public bool Selected { get; init; }
    /// <summary>While this program runs, its files are left alone.</summary>
    public string? Process { get; init; }
    public List<CleanupFile> Files { get; init; } = [];
    public long Bytes { get; set; }
    public long Count { get; set; }
}

public sealed record CleanupResult(long Bytes, int Removed, int InUse, string? Note = null);

/// <summary>Finds and removes files that are safe to lose. Only fixed locations are looked at, and links are never followed.</summary>
public sealed class FileCleaner(Platform platform)
{
    public const string RecycleBin = "recycle-bin";
    private sealed record Rule(string Id, string Label, string Description, bool Selected, string? Process, int MinDays, (string Root, string[] Include, string[] Exclude)[] Places);

    private static readonly string[] BrowserCache = ["/*/Cache/**", "/*/Code Cache/**", "/*/GPUCache/**", "/ShaderCache/**", "/GrShaderCache/**"];
    private static readonly Rule[] Rules =
    [
        // .net holds the unpacked parts of running single-file programs, this one included.
        new("temp", "Temporary files", "Left behind by programs, older than a week.", true, null, 7, [(@"%LOCALAPPDATA%\Temp", [], ["/.net/**", "/ReInstallX*"])]),
        new("reports", "Crash dumps and error reports", "Only useful for reporting a problem to a software maker.", true, null, 0, [(@"%LOCALAPPDATA%\CrashDumps", ["*.dmp"], []), (@"%LOCALAPPDATA%\Microsoft\Windows\WER", ["/ReportArchive/**", "/ReportQueue/**"], [])]),
        new("thumbnails", "File Explorer picture previews", "Explorer creates them again when you open a folder.", true, null, 0, [(@"%LOCALAPPDATA%\Microsoft\Windows\Explorer", ["/thumbcache_*.db", "/iconcache_*.db"], [])]),
        new("recent", "File Explorer recent files list", "Clears the history of opened files. The files themselves and pinned folders stay.", false, null, 0, [(@"%APPDATA%\Microsoft\Windows\Recent", ["/*.lnk"], [])]),
        new("chrome", "Google Chrome cache", "Pages load a little slower the first time. Passwords, cookies and history stay.", true, "chrome", 0, [(@"%LOCALAPPDATA%\Google\Chrome\User Data", BrowserCache, [])]),
        new("edge", "Microsoft Edge cache", "Pages load a little slower the first time. Passwords, cookies and history stay.", true, "msedge", 0, [(@"%LOCALAPPDATA%\Microsoft\Edge\User Data", BrowserCache, [])]),
        new("brave", "Brave cache", "Pages load a little slower the first time. Passwords, cookies and history stay.", true, "brave", 0, [(@"%LOCALAPPDATA%\BraveSoftware\Brave-Browser\User Data", BrowserCache, [])]),
        new("firefox", "Firefox cache", "Pages load a little slower the first time. Passwords, cookies and history stay.", true, "firefox", 0, [(@"%LOCALAPPDATA%\Mozilla\Firefox\Profiles", ["/*/cache2/**"], [])]),
    ];

    public List<CleanupGroup> Find(DateTime nowUtc, CancellationToken ct = default)
    {
        var result = new List<CleanupGroup>();
        foreach (var r in Rules)
        {
            var limit = nowUtc.AddDays(-r.MinDays);
            var files = r.Places.SelectMany(p => FileWalker.Walk(platform.Paths.Expand(p.Root), p.Include, p.Exclude, null, ct)).Where(f => r.MinDays == 0 || f.ModifiedUtc < limit && Created(f.FullPath) < limit)
                .Select(f => new CleanupFile(f.FullPath, f.Size, f.ModifiedUtc)).ToList();
            if (files.Count > 0) result.Add(new() { Id = r.Id, Label = r.Label, Description = r.Description, Selected = r.Selected, Process = r.Process, Files = files, Bytes = files.Sum(f => f.Size), Count = files.Count });
        }
        var (bytes, count) = platform.RecycleBin.Measure();
        if (count > 0) result.Add(new() { Id = RecycleBin, Label = "Recycle Bin", Description = "Everything you deleted earlier. It cannot be brought back afterwards.", Bytes = bytes, Count = count });
        return result;
    }

    /// <summary>Files lying directly in Downloads that nobody touched for a while. For the user to look through, never preselected.</summary>
    public List<CleanupFile> OldDownloads(TimeSpan age, DateTime nowUtc)
    {
        const FileAttributes leave = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint | FileAttributes.Offline | (FileAttributes)0x440000; // the last two: online-only cloud files
        if (platform.Paths["DOWNLOADS"] is not { } folder || !Directory.Exists(folder)) return [];
        var limit = nowUtc - age;
        try
        {
            return new DirectoryInfo(folder).EnumerateFiles().Where(f => (f.Attributes & leave) == 0 && f.LastWriteTimeUtc < limit && f.CreationTimeUtc < limit)
                .Select(f => new CleanupFile(f.FullName, f.Length, f.LastWriteTimeUtc)).OrderByDescending(f => f.Size).ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
    }

    private static DateTime Created(string file) { try { return File.GetCreationTimeUtc(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return DateTime.MaxValue; } }

    public CleanupResult Clean(CleanupGroup g, CancellationToken ct = default)
    {
        if (g.Id == RecycleBin) { platform.RecycleBin.Empty(); return new(g.Bytes, (int)Math.Min(g.Count, int.MaxValue), 0); }
        if (g.Process is { } p && platform.System.RunningProcesses().Contains(p)) return new(0, 0, g.Files.Count, "The browser is open. Close it and clean again.");
        long bytes = 0; int removed = 0, kept = 0;
        foreach (var f in g.Files)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var now = new FileInfo(f.Path);
                if (!now.Exists) continue;
                if (g.Id == "temp" && now.LastWriteTimeUtc != f.ModifiedUtc) { kept++; continue; } // in use again since it was listed
                if (now.IsReadOnly) now.IsReadOnly = false;
                var size = now.Length;
                now.Delete();
                bytes += size; removed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { kept++; }
        }
        if (g.Id == "temp") foreach (var d in g.Files.Select(f => Path.GetDirectoryName(f.Path)!).Distinct().OrderByDescending(d => d.Length)) RemoveEmpty(d, platform.Paths.Expand(@"%LOCALAPPDATA%\Temp"));
        return new(bytes, removed, kept);
    }

    private static void RemoveEmpty(string dir, string root)
    {
        try { for (var d = dir; d.Length > root.Length && KnownPaths.IsUnder(d, root); d = Path.GetDirectoryName(d)!) Directory.Delete(d, false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // not empty, or in use
    }

    /// <summary>Personal files go to the Recycle Bin, so a mistake can be undone.</summary>
    public CleanupResult Recycle(IEnumerable<CleanupFile> files)
    {
        long bytes = 0; int moved = 0, kept = 0;
        foreach (var f in files)
        {
            var now = new FileInfo(f.Path);
            if (!now.Exists) continue;
            if (now.LastWriteTimeUtc != f.ModifiedUtc || !platform.RecycleBin.Recycle(f.Path)) { kept++; continue; }
            bytes += f.Size; moved++;
        }
        return new(bytes, moved, kept);
    }
}
