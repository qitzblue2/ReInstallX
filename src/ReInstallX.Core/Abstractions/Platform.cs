using ReInstallX.Core.Model;

namespace ReInstallX.Core.Abstractions;

public enum RegHive { LocalMachine, CurrentUser }
public enum RegView { Reg64, Reg32 }
public enum RegKind { String, ExpandString, DWord, QWord, Binary, MultiString }

public sealed record RegPath(RegHive Hive, string Path, RegView View = RegView.Reg64)
{
    public RegPath Sub(string name) => this with { Path = Path + "\\" + name };
    public override string ToString() => (Hive == RegHive.LocalMachine ? "HKLM\\" : "HKCU\\") + Path + (View == RegView.Reg32 ? " (32-bit)" : "");

    public static RegPath Parse(string text)
    {
        var i = text.IndexOf('\\');
        return text[..i].ToUpperInvariant() switch
        {
            "HKCU" => new(RegHive.CurrentUser, text[(i + 1)..]),
            "HKLM" => new(RegHive.LocalMachine, text[(i + 1)..]),
            _ => throw new FormatException("Unsupported registry hive: " + text)
        };
    }
}

/// <summary>Data is text: numbers in decimal, binary in base64, multi-strings joined with NUL.</summary>
public sealed record RegValue(RegKind Kind, string Data)
{
    public static implicit operator RegValue(string s) => new(RegKind.String, s);
    public static implicit operator RegValue(int i) => new(RegKind.DWord, i.ToString());
}

public interface IRegistry
{
    IReadOnlyList<string> SubKeys(RegPath key);
    IReadOnlyDictionary<string, RegValue> Values(RegPath key);
    void SetValue(RegPath key, string name, RegValue value);
}

public static class RegistryExtensions
{
    public static string? GetString(this IReadOnlyDictionary<string, RegValue> v, string name) =>
        v.TryGetValue(name, out var r) && !string.IsNullOrWhiteSpace(r.Data) ? r.Data.Trim() : null;

    public static string? GetString(this IRegistry reg, RegPath key, string name) => reg.Values(key).GetString(name);
}

public sealed record ProcessResult(int ExitCode, string Output, string Error)
{
    public bool Ok => ExitCode == 0;
}

public sealed class ProcessRequest
{
    public required string File { get; init; }
    public IReadOnlyList<string> Args { get; init; } = [];
    /// <summary>Verbatim argument string for installers that parse their own command line.</summary>
    public string? RawArgs { get; init; }
    public TimeSpan Timeout { get; init; } = TimeSpan.FromMinutes(2);
    public string? WorkingDirectory { get; init; }
    public System.Text.Encoding? Encoding { get; init; }
    public Action<string>? OnOutput { get; init; }
    public IReadOnlyDictionary<string, string>? Environment { get; init; }
    /// <summary>Start through the shell so Windows can show its own administrator prompt.</summary>
    public bool UseShell { get; init; }
}

public interface IProcessRunner
{
    /// <summary>Full path of a command, using the current registry PATH (so freshly installed tools are found).</summary>
    string? Which(string command);
    Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken ct = default);
}

public interface IEnvironmentStore
{
    IReadOnlyList<EnvVar> Read(EnvScope scope);
    /// <summary>Writes user variables. Machine variables go through <see cref="IElevatedOperations"/>.</summary>
    void SetUser(string name, string value, bool expandable);
    void NotifyChanged();
}

public interface ISystemInfo
{
    SystemSnapshot Capture();
    bool IsAdministrator { get; }
    IReadOnlySet<string> HardwareIds();
    IReadOnlySet<string> RunningProcesses();
}

public enum SignatureState { Valid, Unsigned, Invalid }
public sealed record SignatureInfo(SignatureState State, string? Signer);

public interface ISignatureVerifier
{
    SignatureInfo Verify(string file);
}

public sealed record DriveDetails(string Root, string Label, string Kind, string Format, long TotalBytes, long FreeBytes, bool Removable)
{
    public string? Serial { get; init; }
}

public interface IDriveProvider
{
    IReadOnlyList<DriveDetails> List();
}

/// <summary>The complete list of things that may run with administrator rights. All are typed and re-validated by the helper.</summary>
public sealed class ElevatedRequest
{
    public List<EnvVar> SetMachineVariables { get; set; } = [];
    public List<string> EnableFeatures { get; set; } = [];
    public List<string> AddDriverInfs { get; set; } = [];
    public List<DriverExport> ExportDrivers { get; set; } = [];
    public List<PackageRef> ChocolateyPackages { get; set; } = [];
    public List<FileCopy> CopyFiles { get; set; } = [];
    public sealed record DriverExport(string Inf, string TargetDirectory);
    public sealed record FileCopy(string Source, string Destination, string Sha256);
}

public sealed class ElevatedResult
{
    public bool Declined { get; set; }
    public List<string> Succeeded { get; set; } = [];
    public Dictionary<string, string> Failed { get; set; } = [];
    public bool RebootRequired { get; set; }
}

public interface IElevatedOperations
{
    Task<ElevatedResult> RunAsync(ElevatedRequest request, CancellationToken ct = default);
}

public interface IRecycleBin
{
    (long Bytes, long Count) Measure();
    void Empty();
    /// <summary>False when the file could not be moved there. It is then still in its place.</summary>
    bool Recycle(string file);
}

/// <summary>Everything the engines need from the operating system.</summary>
public sealed class Platform
{
    public required IRegistry Registry { get; init; }
    public required IProcessRunner Processes { get; init; }
    public required IEnvironmentStore Environment { get; init; }
    public required ISystemInfo System { get; init; }
    public required ISignatureVerifier Signatures { get; init; }
    public required IDriveProvider Drives { get; init; }
    public required IElevatedOperations Elevated { get; init; }
    public required IRecycleBin RecycleBin { get; init; }
    public required Util.KnownPaths Paths { get; init; }
}
