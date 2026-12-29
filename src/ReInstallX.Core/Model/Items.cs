namespace ReInstallX.Core.Model;

public enum ItemCategory
{
    Applications, DevelopmentTools, ProgrammingLanguages, Games, Utilities, DriversAndHardware,
    WindowsComponents, UserData, EnvironmentVariables, SystemConfigurations
}

/// <summary>What ReInstallX can honestly promise for an item.</summary>
public enum Compatibility
{
    FullyPortable, InstallerReinstall, PackageManagerReinstall, DataOnly, ManualRestore, Unsupported
}

public enum InstallMethod { Unknown, Msi, Exe, Msix, Winget, Chocolatey, Scoop, Steam, Epic, Portable, Archive, Driver, BuiltIn }

public enum DataKind { Settings, UserData, Extensions, ProgramFiles, Cache, Credentials }

/// <summary>A package identifier in a package manager: "winget", "msstore", "chocolatey", "scoop", "steam", "epic".</summary>
public sealed record PackageRef(string Manager, string Id, string? Version = null, string? Source = null);

/// <summary>A folder or file (tokenised, e.g. %APPDATA%\Code) plus include/exclude globs relative to it.</summary>
public sealed class DataRoot
{
    public string Path { get; set; } = "";
    public List<string> Include { get; set; } = [];
    public List<string> Exclude { get; set; } = [];
}

/// <summary>One selectable group of files belonging to an item.</summary>
public sealed class DataSet
{
    public string Id { get; set; } = "";
    public string Label { get; set; } = "";
    public DataKind Kind { get; set; }
    public List<DataRoot> Roots { get; set; } = [];
    public bool SelectedByDefault { get; set; } = true;
    public long SizeBytes { get; set; }
    public int FileCount { get; set; }
    /// <summary>Why ReInstallX believes this data belongs to the item, or a limitation the user should know.</summary>
    public string? Note { get; set; }
    /// <summary>False when the association is a guess; guesses are never selected by default.</summary>
    public bool Confident { get; set; } = true;
}

public sealed record PackageEntry(string Name, string? Version = null);

/// <summary>
/// A list that is rebuilt by a tool rather than copied. Kind decides which fixed command template the
/// restore engine uses; the manifest never contains command lines.
/// </summary>
public sealed class PackageList
{
    public string Kind { get; set; } = "";
    public string Label { get; set; } = "";
    /// <summary>Runtime version the list belongs to, e.g. "3.12" or "22.11.0".</summary>
    public string? Runtime { get; set; }
    /// <summary>Tokenised target folder (virtual environments) or environment name (conda).</summary>
    public string? Target { get; set; }
    public List<PackageEntry> Items { get; set; } = [];
    /// <summary>Raw definition, e.g. a conda environment.yml.</summary>
    public string? Text { get; set; }
}

/// <summary>Details of a language runtime or SDK, used to reinstall it and to remap variables that point at it.</summary>
public sealed class RuntimeInfo
{
    public string Family { get; set; } = "";
    public string? Vendor { get; set; }
    public string Version { get; set; } = "";
    public string Major { get; set; } = "";
    /// <summary>Install directory (tokenised).</summary>
    public string Home { get; set; } = "";
    public bool IsDefault { get; set; }
}

public sealed class AppItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Publisher { get; set; }
    public string? Version { get; set; }
    public ItemCategory Category { get; set; } = ItemCategory.Applications;
    public string? InstallLocation { get; set; }
    public string? ExecutablePath { get; set; }
    public DateOnly? InstallDate { get; set; }
    public long SizeBytes { get; set; }
    public InstallMethod Method { get; set; }
    public List<string> Sources { get; set; } = [];
    public List<PackageRef> Packages { get; set; } = [];
    public string? RegistryKey { get; set; }
    public string? ProductCode { get; set; }
    public string? UninstallCommand { get; set; }
    public string? InstallerPath { get; set; }
    public string? HandlerId { get; set; }
    public Compatibility Compatibility { get; set; } = Compatibility.ManualRestore;
    public string CompatibilityReason { get; set; } = "";
    public bool RequiresSpecialHandling { get; set; }
    public List<string> Notes { get; set; } = [];
    public List<DataSet> Data { get; set; } = [];
    public List<string> RegistrySettings { get; set; } = [];
    public List<PackageList> PackageLists { get; set; } = [];
    public List<string> Dependencies { get; set; } = [];
    public List<string> Services { get; set; } = [];
    public List<string> Processes { get; set; } = [];
    public RuntimeInfo? Runtime { get; set; }
    public Dictionary<string, string> Details { get; set; } = [];

    /// <summary>Scan-time only: uninstall entries with these names describe this same item.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> AbsorbNames { get; } = [];

    public PackageRef? Package(string manager) => Packages.FirstOrDefault(p => p.Manager == manager);
    public bool IsDevelopment => Category is ItemCategory.DevelopmentTools or ItemCategory.ProgrammingLanguages;
    public long DataBytes => Data.Sum(d => d.SizeBytes);
    public override string ToString() => $"{Name} {Version}";
}

public enum EnvScope { User, Machine }

public sealed record EnvVar(string Name, string Value, EnvScope Scope, bool Expandable = false)
{
    public bool Sensitive { get; init; }
    public bool WindowsDefault { get; init; }
    public bool Development { get; init; }
}

public sealed record PathEntry(string Value, EnvScope Scope, int Order)
{
    public bool WindowsDefault { get; init; }
    public bool Exists { get; init; } = true;
}

public sealed class SystemSnapshot
{
    public string MachineName { get; set; } = "";
    public string WindowsName { get; set; } = "";
    public string WindowsVersion { get; set; } = "";
    public int Build { get; set; }
    public string Architecture { get; set; } = "x64";
    public string? HardwareModel { get; set; }
}

public sealed class ScanResult
{
    public DateTime CompletedUtc { get; set; }
    public SystemSnapshot System { get; set; } = new();
    public List<AppItem> Items { get; set; } = [];
    public List<EnvVar> Environment { get; set; } = [];
    public List<PathEntry> PathEntries { get; set; } = [];
    public List<string> Warnings { get; set; } = [];
}
