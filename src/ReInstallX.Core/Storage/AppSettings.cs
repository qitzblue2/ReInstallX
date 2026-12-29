using ReInstallX.Core.Backup;

namespace ReInstallX.Core.Storage;

public sealed class AppSettings
{
    public List<string> PortableFolders { get; set; } = [];
    public List<string> ProjectFolders { get; set; } = [];
    public bool ScanSecondaryDrives { get; set; } = true;
    public List<string> Exclusions { get; set; } = [];
    public int KeepVersions { get; set; } = 5;
    public bool IncludeCaches { get; set; }
    public ScheduleSettings Schedule { get; set; } = new();
}

public sealed class ScheduleSettings
{
    public bool Enabled { get; set; }
    public bool Weekly { get; set; } = true;
    public DayOfWeek Day { get; set; } = DayOfWeek.Sunday;
    public string Time { get; set; } = "12:00";
    /// <summary>Volume serial number, so the right drive is found even when its letter changes.</summary>
    public string? DriveSerial { get; set; }
    public string Destination { get; set; } = "";
    /// <summary>Protected with the user's Windows account; unreadable for anyone else.</summary>
    public string? ProtectedPassword { get; set; }
    public string? LastResult { get; set; }
}

/// <summary>What the user ticked, kept between sessions and used by scheduled backups.</summary>
public sealed class SavedSelection
{
    public List<ItemSelection> Items { get; set; } = [];
    public List<string> Known { get; set; } = [];
    public List<string> ExcludedVariables { get; set; } = [];
}
