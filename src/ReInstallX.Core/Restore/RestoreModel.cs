using System.Text.Json.Serialization;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Model;

namespace ReInstallX.Core.Restore;

public enum RestorePhase
{
    Prerequisites = 1, Runtimes, DevelopmentEnvironments, Dependencies, Applications, Configurations, Data, Environment, Preferences
}

public enum StepState { Waiting, Running, Done, AlreadyPresent, NeedsAction, Skipped, Failed }

public enum StepKind { Install, Files, Registry, Packages, Variables, Path }

/// <summary>One visible unit of work. The UI shows its state and offers Retry and Skip.</summary>
public sealed class RestoreStep
{
    public string Id { get; set; } = "";
    public string ItemId { get; set; } = "";
    public string ItemName { get; set; } = "";
    public string Title { get; set; } = "";
    public RestorePhase Phase { get; set; }
    public StepKind Kind { get; set; }
    /// <summary>Data set id or index of the package list, depending on the kind.</summary>
    public string? Target { get; set; }
    public StepState State { get; set; }
    public string Message { get; set; } = "";
    [JsonIgnore] public bool Finished => State is not (StepState.Waiting or StepState.Running);
}

public enum ExistingFiles { ReplaceKeepingCopy, KeepNewer, KeepExisting }

public sealed class RestoreSelection
{
    public string ItemId { get; set; } = "";
    public bool Install { get; set; } = true;
    public bool Packages { get; set; } = true;
    public bool Settings { get; set; } = true;
    public List<string> DataSets { get; set; } = [];
    /// <summary>When set, only these tokenised paths are restored (file-level restoration).</summary>
    public HashSet<string>? OnlyFiles { get; set; }

    public static RestoreSelection Default(ManifestItem i) => new()
    {
        ItemId = i.App.Id, Install = i.Reinstall && i.App.Method != InstallMethod.Driver, DataSets = i.Files.Select(f => f.DataSet).Distinct().ToList()
    };
}

public sealed class RestoreOptions
{
    public ExistingFiles Existing { get; set; } = ExistingFiles.ReplaceKeepingCopy;
    public bool PreferSavedInstallers { get; set; }
    public bool RestoreEnvironment { get; set; } = true;
    /// <summary>Folder for portable applications when their original drive or folder is not available.</summary>
    public string? PortableTarget { get; set; }
    /// <summary>Folder for recovery state, safety copies and reports on this PC.</summary>
    public string StateFolder { get; set; } = "";
}

/// <summary>Questions the engine must not answer on its own.</summary>
public interface IRestoreInteraction
{
    Task<bool> InstallOtherVersionAsync(string application, string wanted, string available);
    Task<bool> RunUnsignedInstallerAsync(string application, string file);
    Task<bool> InstallPackageManagerAsync(string name, string source);
}

public sealed class RestoreState
{
    public string SnapshotId { get; set; } = "";
    public DateTime StartedUtc { get; set; }
    public List<RestoreStep> Steps { get; set; } = [];
    /// <summary>Folders that moved, old tokenised path to new real path.</summary>
    public Dictionary<string, string> Moved { get; set; } = [];
}

public enum CheckLevel { Ok, Warning, Blocking }
public sealed record CompatibilityCheck(string Name, CheckLevel Level, string Message);
