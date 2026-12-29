using System.IO.Enumeration;
using ReInstallX.Core.Model;

namespace ReInstallX.Core.Util;

public sealed record WalkedFile(string FullPath, string Relative, long Size, DateTime ModifiedUtc);
public sealed record SkippedFile(string Path, string Reason);

/// <summary>Enumerates the files of a data root. Read-only; never follows links and never triggers cloud downloads.</summary>
public static class FileWalker
{
    private const FileAttributes RecallOnOpen = (FileAttributes)0x40000, RecallOnData = (FileAttributes)0x400000;

    public static IEnumerable<WalkedFile> Walk(string root, IReadOnlyList<string> include, IReadOnlyList<string> exclude, Action<SkippedFile>? skipped = null, CancellationToken ct = default)
    {
        if (File.Exists(root))
        {
            var f = new FileInfo(root);
            if (Check(f, skipped)) yield return new WalkedFile(f.FullName, "", f.Length, f.LastWriteTimeUtc);
            yield break;
        }
        if (!Directory.Exists(root)) yield break;
        var stack = new Stack<(DirectoryInfo Dir, string Rel)>();
        stack.Push((new DirectoryInfo(root), ""));
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var (dir, rel) = stack.Pop();
            FileSystemInfo[] entries;
            try { entries = dir.GetFileSystemInfos(); }
            catch (Exception e) when (e is UnauthorizedAccessException or IOException)
            {
                skipped?.Invoke(new(dir.FullName, "Folder could not be read: " + e.Message));
                continue;
            }
            foreach (var e in entries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase))
            {
                var r = rel.Length == 0 ? e.Name : rel + "/" + e.Name;
                if (Glob.Any(r, exclude)) continue;
                if (e is DirectoryInfo d)
                {
                    if (include.Count > 0 && !include.Any(p => Glob.CouldMatchBelow(r, p))) continue;
                    if (IsLink(d)) { skipped?.Invoke(new(d.FullName, "Folder link (junction or symbolic link) not followed")); continue; }
                    stack.Push((d, r));
                }
                else if (e is FileInfo f && (include.Count == 0 || Glob.Any(r, include)) && Check(f, skipped))
                    yield return new WalkedFile(f.FullName, r, f.Length, f.LastWriteTimeUtc);
            }
        }
    }

    /// <summary>Reading a link target opens the file, so ask only when Windows marks the entry as special.</summary>
    private static bool IsLink(FileSystemInfo e) => (e.Attributes & FileAttributes.ReparsePoint) != 0 && e.LinkTarget is not null;

    private static bool Check(FileInfo f, Action<SkippedFile>? skipped)
    {
        if ((f.Attributes & (RecallOnOpen | RecallOnData | FileAttributes.Offline)) != 0)
        {
            skipped?.Invoke(new(f.FullName, "Online-only cloud file; it stays in your cloud storage"));
            return false;
        }
        if (IsLink(f)) { skipped?.Invoke(new(f.FullName, "Symbolic link not followed")); return false; }
        return true;
    }

    public static (long Bytes, int Files) Measure(string root, IReadOnlyList<string> include, IReadOnlyList<string> exclude, CancellationToken ct = default)
    {
        long b = 0; var n = 0;
        foreach (var f in Walk(root, include, exclude, null, ct)) { b += f.Size; n++; }
        return (b, n);
    }

    /// <summary>Total size of a folder from the directory listing alone, without opening a file. Null when it takes too long.</summary>
    public static long? QuickSize(string folder, CancellationToken limit)
    {
        var sizes = new FileSystemEnumerable<long>(folder, (ref FileSystemEntry e) => e.IsDirectory ? 0 : e.Length,
            new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint, BufferSize = 64 * 1024 });
        long total = 0; var n = 0;
        try
        {
            foreach (var s in sizes)
            {
                total += s;
                if (++n % 256 == 0 && limit.IsCancellationRequested) return null;
            }
            return total;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}

public static class Exclusions
{
    /// <summary>Always excluded, whatever the user selected.</summary>
    public static readonly string[] System =
        ["pagefile.sys", "hiberfil.sys", "swapfile.sys", "Thumbs.db", "ehthumbs.db", "desktop.ini", "$RECYCLE.BIN", "System Volume Information", "NTUSER.DAT*", "UsrClass.dat*"];

    /// <summary>Caches, temporary files and logs. Applied to application data, not to personal folders.</summary>
    public static readonly string[] ApplicationJunk =
    [
        "Cache", "Caches", "Cache_Data", "Code Cache", "GPUCache", "DawnCache", "DawnGraphiteCache", "DawnWebGPUCache", "GrShaderCache",
        "GraphiteDawnCache", "ShaderCache", "CacheStorage", "ScriptCache", "blob_storage", "CachedData", "CachedExtensionVSIXs", "CachedExtensions",
        "CachedProfilesData", "Crashpad", "Crash Reports", "CrashDumps", "crashes", "minidumps", "Temp", "tmp", "logs", "cache2", "startupCache",
        "thumbnails", "__pycache__", "*.tmp", "*.dmp", "*.log", "lockfile", "LOCK", "SingletonLock", "parent.lock", "INetCache", "TempState", "htmlcache"
    ];

    public static IReadOnlyList<string> For(DataKind kind, bool includeCaches, IEnumerable<string> user)
    {
        var l = new List<string>(System);
        if (!includeCaches && kind is not (DataKind.UserData or DataKind.ProgramFiles or DataKind.Cache)) l.AddRange(ApplicationJunk);
        l.AddRange(user);
        return l;
    }
}
