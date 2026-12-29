using System.Text.Json.Serialization;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Backup;

public sealed class BackedUpFile
{
    /// <summary>Tokenised original path.</summary>
    [JsonPropertyName("path")] public string Path { get; set; } = "";
    [JsonPropertyName("set")] public string DataSet { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("modified")] public DateTime Modified { get; set; }
    [JsonPropertyName("sha256")] public string Sha256 { get; set; } = "";
    /// <summary>Archive path relative to the backup folder. May belong to an earlier version (incremental backup).</summary>
    [JsonPropertyName("archive")] public string Archive { get; set; } = "";
    [JsonPropertyName("entry")] public string Entry { get; set; } = "";
}

/// <summary>A stand-alone file in the backup: installer, driver package file or WSL export.</summary>
public sealed class Artifact
{
    public string Kind { get; set; } = "";
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public string Sha256 { get; set; } = "";
    public bool Encrypted { get; set; }
    public Dictionary<string, string> Info { get; set; } = [];
}

public sealed class RegistryBackup
{
    public string Key { get; set; } = "";
    public Dictionary<string, RegValue> Values { get; set; } = [];
}

public sealed class ManifestItem
{
    public AppItem App { get; set; } = new();
    /// <summary>The user wants the program itself back, not only its data.</summary>
    public bool Reinstall { get; set; }
    public List<BackedUpFile> Files { get; set; } = [];
    public List<Artifact> Artifacts { get; set; } = [];
    public List<RegistryBackup> Registry { get; set; } = [];

    [JsonIgnore] public long DataBytes => Files.Sum(f => f.Size) + Artifacts.Sum(a => a.Size);
    /// <summary>True when nothing but data was saved, so the UI never calls the application restorable.</summary>
    [JsonIgnore] public bool DataOnly => !Reinstall || App.Compatibility is Compatibility.DataOnly or Compatibility.ManualRestore or Compatibility.Unsupported;
}

public sealed class BackupManifest
{
    public const int CurrentFormat = 1;
    public int FormatVersion { get; set; } = CurrentFormat;
    public string BackupId { get; set; } = "";
    public string SnapshotId { get; set; } = "";
    public string? ParentSnapshotId { get; set; }
    public DateTime CreatedUtc { get; set; }
    public string AppVersion { get; set; } = "";
    public SystemSnapshot System { get; set; } = new();
    public List<ManifestItem> Items { get; set; } = [];
    public List<EnvVar> Environment { get; set; } = [];
    public List<PathEntry> PathEntries { get; set; } = [];
    public List<SkippedFile> Skipped { get; set; } = [];

    [JsonIgnore] public IEnumerable<BackedUpFile> AllFiles => Items.SelectMany(i => i.Files);
}

public sealed class SnapshotSummary
{
    public string Id { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public int Applications { get; set; }
    public int DevelopmentEnvironments { get; set; }
    public int Configurations { get; set; }
    public int Files { get; set; }
    public long TotalBytes { get; set; }
    /// <summary>Bytes this version actually added to the drive.</summary>
    public long AddedBytes { get; set; }
    public int Skipped { get; set; }
    public string ManifestSha256 { get; set; } = "";
}

/// <summary>backup_info.json: a summary that can be read without the password.</summary>
public sealed class BackupInfo
{
    public string Product { get; set; } = "ReInstallX";
    public int FormatVersion { get; set; } = BackupManifest.CurrentFormat;
    public string BackupId { get; set; } = "";
    public string MachineName { get; set; } = "";
    public string WindowsName { get; set; } = "";
    public string WindowsVersion { get; set; } = "";
    public EncryptionInfo? Encryption { get; set; }
    public List<SnapshotSummary> Snapshots { get; set; } = [];

    [JsonIgnore] public SnapshotSummary? Latest => Snapshots.MaxBy(s => s.CreatedUtc);
}
