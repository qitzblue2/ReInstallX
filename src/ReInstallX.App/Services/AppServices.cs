using System.IO;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Handlers;
using ReInstallX.Core.Model;
using ReInstallX.Core.Scanning;
using ReInstallX.Core.Storage;
using ReInstallX.Windows;

namespace ReInstallX.App.Services;

/// <summary>Shared state of the running application.</summary>
public sealed class AppServices
{
    public Platform Platform { get; } = WindowsPlatform.Create();
    public string DataFolder { get; }
    public string HandlerFolder => Path.Combine(DataFolder, "Handlers");
    public string RestoreFolder => Path.Combine(DataFolder, "Restore");
    public HandlerCatalog Handlers { get; }
    public LocalDatabase Database { get; }
    public AppSettings Settings { get; }
    public ScanResult? Scan { get; private set; }
    public SavedSelection Selection { get; private set; }

    /// <summary>Folder of the running program. A backup beside it means we were started from the USB drive.</summary>
    public string ProgramFolder => Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
    /// <summary>The program can be copied to a backup drive only when it is the published single file.</summary>
    public string? LauncherPath => string.IsNullOrEmpty(BundledLocation()) ? Environment.ProcessPath : null;

    public event Action? ScanChanged;
    public event Action? DrivesChanged;
    public event Action? HistoryChanged;

    public AppServices(string? dataFolder = null)
    {
        DataFolder = dataFolder ?? Path.Combine(Platform.Paths.LocalAppData, "ReInstallX");
        Directory.CreateDirectory(HandlerFolder);
        Database = new(Path.Combine(DataFolder, "reinstallx.db"));
        Handlers = HandlerCatalog.Load(HandlerFolder);
        Settings = Database.Get<AppSettings>("settings") ?? new();
        Selection = Database.Get<SavedSelection>("selection") ?? new();
        Scan = Database.LastScan();
    }

#pragma warning disable IL3000 // an empty location is exactly what is being tested for
    private static string BundledLocation() => typeof(AppServices).Assembly.Location;
#pragma warning restore IL3000

    public ScanOptions ScanOptions => new() { PortableFolders = Settings.PortableFolders, ProjectFolders = Settings.ProjectFolders, ScanSecondaryDrives = Settings.ScanSecondaryDrives };

    public async Task<ScanResult> RunScanAsync(IProgress<ScanProgress> progress, CancellationToken ct)
    {
        var r = await new PcScanner(Platform, Handlers).ScanAsync(ScanOptions, progress, ct);
        r.Warnings.AddRange(Handlers.Errors.Select(e => "Your own handler could not be loaded: " + e));
        await Task.Run(() => Database.SaveScan(r), ct);
        SetScan(r);
        return r;
    }

    public void SetScan(ScanResult r) { Scan = r; ScanChanged?.Invoke(); }
    /// <summary>Takes removed applications off the list, without a complete new scan.</summary>
    public void Forget(IReadOnlySet<string> ids)
    {
        if (Scan is null || ids.Count == 0) return;
        Scan.Items.RemoveAll(i => ids.Contains(i.Id));
        Database.SaveScan(Scan);
        SetScan(Scan);
    }
    public void SaveSettings() => Database.Set("settings", Settings);
    public void SaveSelection(SavedSelection s) { Selection = s; Database.Set("selection", s); }
    public void NotifyDrives() => DrivesChanged?.Invoke();

    public BackupOptions BackupOptions(string destination, string? password, bool credentials) => new()
    {
        Destination = destination, Password = string.IsNullOrEmpty(password) ? null : password, IncludeCredentials = credentials, IncludeCaches = Settings.IncludeCaches, Exclusions = Settings.Exclusions,
        KeepVersions = Settings.KeepVersions, LauncherPath = LauncherPath, ExcludedVariables = Selection.ExcludedVariables,
        MaxFileBytes = Platform.Drives.List().FirstOrDefault(d => destination.StartsWith(d.Root, StringComparison.OrdinalIgnoreCase))?.Format is "FAT32" or "FAT" ? uint.MaxValue - 1L : long.MaxValue
    };

    public void RecordBackup(BackupResult r)
    {
        var drive = Platform.Drives.List().FirstOrDefault(d => r.Folder.StartsWith(d.Root, StringComparison.OrdinalIgnoreCase));
        Database.AddBackup(new() { BackupId = r.Manifest.BackupId, SnapshotId = r.Summary.Id, Folder = r.Folder, DriveSerial = drive?.Serial, DriveName = drive is null ? r.Folder : $"{(drive.Label.Length > 0 ? drive.Label : drive.Kind)} ({drive.Root.TrimEnd('\\')})", CreatedUtc = r.Summary.CreatedUtc, Encrypted = BackupStore.ReadInfo(r.Folder)?.Encryption is not null, Summary = r.Summary });
        HistoryChanged?.Invoke();
    }

    public void NotifyHistory() => HistoryChanged?.Invoke();

    /// <summary>Backups next to the program, on every connected drive, and in folders used before.</summary>
    public List<FoundBackup> FindBackups()
    {
        var places = new List<string> { ProgramFolder };
        places.AddRange(Platform.Drives.List().Select(d => d.Root));
        places.AddRange(Database.Backups().Select(b => b.Folder));
        return BackupStore.Find(places);
    }

    public bool StartedFromBackup => BackupStore.ReadInfo(ProgramFolder) is { Snapshots.Count: > 0 };
}
