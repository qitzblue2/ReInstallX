using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Backup;

public sealed class ItemSelection
{
    public string ItemId { get; set; } = "";
    public bool Reinstall { get; set; } = true;
    public bool SaveInstaller { get; set; }
    public List<string> DataSets { get; set; } = [];

    public static ItemSelection Default(AppItem i) => new() { ItemId = i.Id, Reinstall = i.Compatibility != Compatibility.Unsupported, DataSets = i.Data.Where(d => d.SelectedByDefault).Select(d => d.Id).ToList() };
}

public sealed class BackupOptions
{
    /// <summary>Drive or folder in which ReInstallX_Backup is created.</summary>
    public string Destination { get; set; } = "";
    [System.Text.Json.Serialization.JsonIgnore] public string? Password { get; set; }
    public bool IncludeCredentials { get; set; }
    public bool IncludeCaches { get; set; }
    public bool IncludeEnvironment { get; set; } = true;
    public List<string> Exclusions { get; set; } = [];
    /// <summary>Variables the user left out, as "User:NAME" or "Machine:NAME". "Path" leaves out the PATH entries.</summary>
    public List<string> ExcludedVariables { get; set; } = [];
    /// <summary>Older versions beyond this number are removed after a successful backup. Zero keeps all.</summary>
    public int KeepVersions { get; set; } = 5;
    /// <summary>ReInstallX.exe to place on the drive, so the backup can be opened on a fresh PC.</summary>
    public string? LauncherPath { get; set; }
    /// <summary>Largest file the destination can store (4 GB on FAT32).</summary>
    public long MaxFileBytes { get; set; } = long.MaxValue;
    public long ArchivePartBytes { get; set; } = 2L << 30;
    public int KdfIterations { get; set; } = 600_000;
}

public sealed record PlannedFile(AppItem Item, DataSet Set, string FullPath, string Token, long Size, DateTime Modified);

public sealed class BackupPlan
{
    public List<PlannedFile> Files { get; } = [];
    public List<SkippedFile> Skipped { get; } = [];
    public long TotalBytes => Files.Sum(f => f.Size);
}

/// <summary>Turns a selection into the exact list of files. The preview and the backup use the same code.</summary>
public static class BackupPlanner
{
    public static BackupPlan Plan(ScanResult scan, IEnumerable<ItemSelection> selection, BackupOptions options, KnownPaths paths, CancellationToken ct = default)
    {
        var plan = new BackupPlan();
        var items = scan.Items.ToDictionary(i => i.Id);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var target = string.IsNullOrEmpty(options.Destination) ? null : Path.GetFullPath(options.Destination);
        foreach (var sel in selection)
        {
            if (!items.TryGetValue(sel.ItemId, out var item)) continue;
            foreach (var set in item.Data.Where(d => sel.DataSets.Contains(d.Id)))
            {
                if (set.Kind == DataKind.Credentials && !options.IncludeCredentials) { plan.Skipped.Add(new($"{item.Name}: {set.Label}", "Credentials are switched off for this backup")); continue; }
                foreach (var root in set.Roots)
                {
                    var full = paths.Expand(root.Path);
                    var exclude = Exclusions.For(set.Kind, options.IncludeCaches, options.Exclusions).Concat(root.Exclude).ToList();
                    foreach (var f in FileWalker.Walk(full, root.Include, exclude, plan.Skipped.Add, ct))
                    {
                        // Never back up a backup into itself.
                        if (target is not null && f.FullPath.Contains(BackupStore.FolderName, StringComparison.OrdinalIgnoreCase) && KnownPaths.IsUnder(f.FullPath, target)) continue;
                        // Personal folders are the user's own choice of files, so nothing in them is second-guessed.
                        if (item.Category != ItemCategory.UserData)
                        {
                            if (SecretDetector.IsBoundToThisPc(f.Relative)) { plan.Skipped.Add(new(f.FullPath, "Encrypted by Windows for this PC only; a copy could not be read elsewhere")); continue; }
                            if (!options.IncludeCredentials && set.Kind != DataKind.Credentials && SecretDetector.IsSensitive(f.FullPath, f.Relative)) { plan.Skipped.Add(new(f.FullPath, "May contain passwords or login tokens; credentials are switched off")); continue; }
                        }
                        if (f.Size > options.MaxFileBytes) { plan.Skipped.Add(new(f.FullPath, $"Too large for this drive's file system (FAT32 allows 4 GB per file). Format the drive as exFAT or NTFS to include it.")); continue; }
                        var token = paths.Tokenize(f.FullPath);
                        if (seen.Add(token)) plan.Files.Add(new(item, set, f.FullPath, token, f.Size, f.ModifiedUtc));
                    }
                }
            }
        }
        return plan;
    }
}
