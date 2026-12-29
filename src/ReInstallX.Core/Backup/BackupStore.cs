using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Backup;

public sealed record FoundBackup(string Folder, BackupInfo Info);

/// <summary>One ReInstallX_Backup folder: reads and writes its manifests and archives.</summary>
public sealed class BackupStore : IDisposable
{
    public const string FolderName = "ReInstallX_Backup", InfoFile = "backup_info.json", ManifestFile = "manifest.json", Partial = ".partial";
    public string Folder { get; }
    public BackupInfo Info { get; private set; }
    public BackupKey? Key { get; private set; }
    public bool IsEncrypted => Info.Encryption is not null;
    private readonly Dictionary<string, ZipArchive> _open = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _lock = new();

    private BackupStore(string folder, BackupInfo info) { Folder = folder; Info = info; }

    public static BackupStore Create(string folder, SystemSnapshot system, string? password, int iterations = 600_000)
    {
        Directory.CreateDirectory(folder);
        var info = new BackupInfo { BackupId = Guid.NewGuid().ToString("N"), MachineName = system.MachineName, WindowsName = system.WindowsName, WindowsVersion = system.WindowsVersion };
        var store = new BackupStore(folder, info);
        if (!string.IsNullOrEmpty(password)) (store.Key, info.Encryption) = BackupKey.Create(password, iterations);
        store.SaveInfo();
        return store;
    }

    public static BackupStore Open(string folder, string? password = null)
    {
        var store = new BackupStore(folder, ReadInfo(folder) ?? throw new InvalidDataException("This folder does not contain a ReInstallX backup, or its backup_info.json is damaged."));
        if (store.Info.FormatVersion > BackupManifest.CurrentFormat) throw new InvalidDataException("This backup was made with a newer version of ReInstallX. Please update the program.");
        if (store.IsEncrypted && password is not null) store.Unlock(password);
        return store;
    }

    public void Unlock(string password) => Key = BackupKey.Unlock(password, Info.Encryption!);

    public static BackupInfo? ReadInfo(string folder)
    {
        foreach (var f in new[] { InfoFile, InfoFile + ".old" })
        {
            try
            {
                var p = Path.Combine(folder, f);
                if (File.Exists(p) && JsonSerializer.Deserialize<BackupInfo>(File.ReadAllText(p), Text.Json) is { Product: "ReInstallX" } i) return i;
            }
            catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    /// <summary>Finds backups on a drive, in a folder, or next to the running program (when started from the USB drive).</summary>
    public static List<FoundBackup> Find(IEnumerable<string> places)
    {
        var r = new List<FoundBackup>();
        foreach (var place in places.Where(p => !string.IsNullOrEmpty(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                var folders = new List<string> { place };
                if (Directory.Exists(place)) folders.AddRange(Directory.EnumerateDirectories(place, FolderName + "*"));
                foreach (var f in folders)
                    if (ReadInfo(f) is { } i && i.Snapshots.Count > 0 && r.All(x => x.Info.BackupId != i.BackupId)) r.Add(new(f, i));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return r.OrderByDescending(b => b.Info.Latest!.CreatedUtc).ToList();
    }

    /// <summary>Reuses this PC's backup folder when the encryption choice matches; otherwise starts a new one beside it.</summary>
    public static string ChooseFolder(string destination, string machine, bool encrypted)
    {
        for (var n = 1; ; n++)
        {
            var f = Path.Combine(destination, n == 1 ? FolderName : $"{FolderName}_{n}");
            if (!Directory.Exists(f)) return f;
            var i = ReadInfo(f);
            if (i is null && !Directory.EnumerateFileSystemEntries(f).Any()) return f;
            if (i is not null && i.MachineName == machine && encrypted == (i.Encryption is not null)) return f;
        }
    }

    public string Full(string relative)
    {
        var p = Path.GetFullPath(Path.Combine(Folder, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!KnownPaths.IsUnder(p, Path.GetFullPath(Folder))) throw new InvalidDataException("The backup refers to a file outside its own folder.");
        return p;
    }

    private string ManifestName => IsEncrypted ? ManifestFile + ".enc" : ManifestFile;
    private string VersionPath(string id) => Path.Combine(Folder, "Versions", id, ManifestName);

    public BackupManifest ReadManifest(string? snapshot = null)
    {
        var s = snapshot is null ? Info.Latest : Info.Snapshots.FirstOrDefault(x => x.Id == snapshot);
        if (s is null) throw new InvalidDataException("The backup does not contain a finished version.");
        Exception? last = null;
        foreach (var f in new[] { VersionPath(s.Id), Path.Combine(Folder, ManifestName) })
        {
            try
            {
                if (!File.Exists(f)) continue;
                var bytes = ReadSealed(f);
                if (!Convert.ToHexString(SHA256.HashData(bytes)).Equals(s.ManifestSha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The backup's list of contents is damaged.");
                return JsonSerializer.Deserialize<BackupManifest>(bytes, Text.Json)!;
            }
            catch (Exception e) when (e is InvalidDataException or IOException or JsonException) { last = e; }
        }
        throw last ?? new FileNotFoundException("The backup's manifest is missing.");
    }

    public void SaveSnapshot(BackupManifest m, SnapshotSummary summary)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(m, Text.Json);
        summary.ManifestSha256 = Convert.ToHexString(SHA256.HashData(bytes));
        WriteSealed(VersionPath(m.SnapshotId), bytes);
        WriteSealed(Path.Combine(Folder, ManifestName), bytes);
        Info.Snapshots.RemoveAll(s => s.Id == summary.Id);
        Info.Snapshots.Add(summary);
        Info.WindowsName = m.System.WindowsName;
        Info.WindowsVersion = m.System.WindowsVersion;
        SaveInfo();
    }

    private void SaveInfo()
    {
        var path = Path.Combine(Folder, InfoFile);
        if (File.Exists(path)) File.Copy(path, path + ".old", true);
        WriteAtomic(path, JsonSerializer.SerializeToUtf8Bytes(Info, Text.Json));
    }

    /// <summary>Writes to a temporary name, flushes to the device, then renames. A pulled cable leaves the old file intact.</summary>
    public static void WriteAtomic(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + Partial;
        using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write)) { fs.Write(data); fs.Flush(true); }
        File.Move(temp, path, true);
    }

    public void WriteSealed(string path, byte[] data)
    {
        if (Key is null) { if (IsEncrypted) throw new InvalidOperationException("The backup is locked."); WriteAtomic(path, data); return; }
        var ms = new MemoryStream();
        using (var s = new SealingStream(ms, Key)) s.Write(data);
        WriteAtomic(path, ms.ToArray());
    }

    public byte[] ReadSealed(string path)
    {
        if (!IsEncrypted) return File.ReadAllBytes(path);
        using var s = OpenRead(path, true);
        var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    public Stream OpenRead(string path, bool encrypted)
    {
        Stream s = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
        if (!encrypted) return s;
        try { return new UnsealingStream(s, Key ?? throw new InvalidOperationException("The backup is locked. Enter its password first.")); }
        catch { s.Dispose(); throw; }
    }

    public Stream OpenWrite(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
        return Key is null ? fs : new SealingStream(fs, Key);
    }

    /// <summary>Copies one file out of its archive while checking its hash. Throws if the content is damaged.</summary>
    public void Extract(BackedUpFile f, Stream target)
    {
        lock (_lock)
        {
            if (!_open.TryGetValue(f.Archive, out var zip))
            {
                if (_open.Count >= 8) CloseArchives();
                _open[f.Archive] = zip = new ZipArchive(OpenRead(Full(f.Archive), IsEncrypted), ZipArchiveMode.Read);
            }
            var entry = zip.GetEntry(f.Entry) ?? throw new InvalidDataException("The file is missing from its archive.");
            using var s = entry.Open();
            using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buf = new byte[1 << 17];
            for (int n; (n = s.Read(buf)) > 0;) { h.AppendData(buf, 0, n); target.Write(buf, 0, n); }
            if (!Convert.ToHexString(h.GetHashAndReset()).Equals(f.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The saved copy is damaged (its checksum does not match).");
        }
    }

    /// <summary>Removes one version and every archive that no remaining version uses.</summary>
    public void DeleteSnapshot(string id)
    {
        if (Info.Snapshots.Count(s => s.Id != id) == 0) throw new InvalidOperationException("The only version of a backup cannot be removed here. Delete the backup folder instead.");
        // Read every remaining manifest first; if one is unreadable nothing is deleted.
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in Info.Snapshots.Where(s => s.Id != id))
        {
            var m = ReadManifest(s.Id);
            used.UnionWith(m.AllFiles.Select(f => f.Archive));
            used.UnionWith(m.Items.SelectMany(i => i.Artifacts).Select(a => a.Path));
        }
        BackupManifest? gone = null;
        try { gone = ReadManifest(id); } catch (Exception e) when (e is InvalidDataException or IOException or JsonException) { }
        CloseArchives();
        Info.Snapshots.RemoveAll(s => s.Id == id);
        SaveInfo();
        if (gone is not null)
            foreach (var p in gone.AllFiles.Select(f => f.Archive).Concat(gone.Items.SelectMany(i => i.Artifacts).Select(a => a.Path)).Distinct().Where(p => !used.Contains(p))) File.Delete(Full(p));
        var dir = Path.Combine(Folder, "Versions", id);
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
        File.Copy(VersionPath(Info.Latest!.Id), Path.Combine(Folder, ManifestName), true);
    }

    public void CloseArchives() { foreach (var z in _open.Values) z.Dispose(); _open.Clear(); }
    public void Dispose() { lock (_lock) CloseArchives(); }
}
