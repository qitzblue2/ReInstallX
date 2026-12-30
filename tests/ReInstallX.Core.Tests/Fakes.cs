using System.Text;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Tests;

public sealed class FakeRegistry : IRegistry
{
    public Dictionary<RegPath, Dictionary<string, RegValue>> Data { get; } = [];
    public void Add(RegPath key, params (string, RegValue)[] values)
    {
        if (!Data.TryGetValue(key, out var d)) Data[key] = d = new(StringComparer.OrdinalIgnoreCase);
        foreach (var (n, v) in values) d[n] = v;
    }
    public IReadOnlyList<string> SubKeys(RegPath key) => Data.Keys.Where(k => k.Hive == key.Hive && k.View == key.View && k.Path.StartsWith(key.Path + "\\", StringComparison.OrdinalIgnoreCase))
        .Select(k => k.Path[(key.Path.Length + 1)..].Split('\\')[0]).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    public IReadOnlyDictionary<string, RegValue> Values(RegPath key) => Data.GetValueOrDefault(key) ?? [];
    public void SetValue(RegPath key, string name, RegValue value) => Add(key, (name, value));
}

public sealed class FakeProcesses : IProcessRunner
{
    public Dictionary<string, string> Commands { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Log { get; } = [];
    public Func<string, IReadOnlyList<string>, ProcessResult> Handler { get; set; } = (_, _) => new(0, "", "");
    public string? Which(string command) => Commands.GetValueOrDefault(command);
    public Task<ProcessResult> RunAsync(ProcessRequest r, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var name = Path.GetFileNameWithoutExtension(r.File.Replace('\\', '/'));
        lock (Log) Log.Add((name + " " + (r.RawArgs ?? string.Join(' ', r.Args))).Trim());
        return Task.FromResult(Handler(name, r.Args));
    }
}

public sealed class FakeEnvironment : IEnvironmentStore
{
    public List<EnvVar> Vars { get; } = [];
    public IReadOnlyList<EnvVar> Read(EnvScope scope) => Vars.Where(v => v.Scope == scope).ToList();
    public void SetUser(string name, string value, bool expandable) => Set(new(name, value, EnvScope.User, expandable));
    public void Set(EnvVar v) { Vars.RemoveAll(x => x.Scope == v.Scope && x.Name.Equals(v.Name, StringComparison.OrdinalIgnoreCase)); Vars.Add(v); }
    public void NotifyChanged() { }
}

public sealed class FakeSystem : ISystemInfo
{
    public SystemSnapshot Snapshot { get; set; } = new() { MachineName = "OLD-PC", WindowsName = "Windows 11 Pro", WindowsVersion = "25H2", Build = 26200, Architecture = "x64" };
    public HashSet<string> Hardware { get; } = [];
    public HashSet<string> Running { get; } = new(StringComparer.OrdinalIgnoreCase);
    public SystemSnapshot Capture() => Snapshot;
    public bool IsAdministrator { get; set; }
    public IReadOnlySet<string> HardwareIds() => Hardware;
    public IReadOnlySet<string> RunningProcesses() => Running;
}

public sealed class FakeSignatures : ISignatureVerifier
{
    public SignatureState State { get; set; } = SignatureState.Valid;
    public SignatureInfo Verify(string file) => new(State, "Test Publisher");
}

public sealed class FakeDrives : IDriveProvider
{
    public List<DriveDetails> Drives { get; } = [];
    public IReadOnlyList<DriveDetails> List() => Drives;
}

public sealed class FakeElevated(TestPc pc) : IElevatedOperations
{
    public List<ElevatedRequest> Requests { get; } = [];
    public bool Decline { get; set; }
    public Task<ElevatedResult> RunAsync(ElevatedRequest r, CancellationToken ct = default)
    {
        Requests.Add(r);
        var result = new ElevatedResult { Declined = Decline };
        if (Decline) return Task.FromResult(result);
        foreach (var v in r.SetMachineVariables) { pc.Env.Set(v); result.Succeeded.Add("env:" + v.Name); }
        foreach (var f in r.EnableFeatures) result.Succeeded.Add("feature:" + f);
        foreach (var f in r.AddDriverInfs) result.Succeeded.Add("driver-add:" + f);
        foreach (var f in r.ChocolateyPackages) result.Succeeded.Add("chocolatey:" + f.Id);
        foreach (var f in r.ExportDrivers) { Directory.CreateDirectory(f.TargetDirectory); File.WriteAllText(Path.Combine(f.TargetDirectory, "x.inf"), "inf"); result.Succeeded.Add("driver-export:" + f.Inf); }
        foreach (var f in r.CopyFiles) { Directory.CreateDirectory(Path.GetDirectoryName(f.Destination)!); File.Copy(f.Source, f.Destination, true); result.Succeeded.Add("copy:" + f.Destination); }
        return Task.FromResult(result);
    }
}

public sealed class FakeRecycleBin : IRecycleBin
{
    public List<string> Files { get; } = [];
    public bool Refuse { get; set; }
    public (long, long) Measure() => (Files.Count * 10, Files.Count);
    public void Empty() => Files.Clear();
    public bool Recycle(string file) { if (Refuse) return false; File.Delete(file); Files.Add(file); return true; }
}

/// <summary>A pretend Windows PC in a temporary folder.</summary>
public sealed class TestPc : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "rix-" + Guid.NewGuid().ToString("N")[..10]);
    public FakeRegistry Registry { get; } = new();
    public FakeProcesses Processes { get; } = new();
    public FakeEnvironment Env { get; } = new();
    public FakeSystem System { get; } = new();
    public FakeSignatures Signatures { get; } = new();
    public FakeDrives Drives { get; } = new();
    public FakeElevated Elevated { get; }
    public FakeRecycleBin Bin { get; } = new();
    public KnownPaths Paths { get; }
    public Platform Platform { get; }

    public TestPc(string user = "alice")
    {
        string P(params string[] p) { var d = Path.Combine([Root, .. p]); Directory.CreateDirectory(d); return d; }
        var home = P("Users", user);
        Paths = new(new Dictionary<string, string>
        {
            ["USERPROFILE"] = home, ["APPDATA"] = P("Users", user, "AppData", "Roaming"), ["LOCALAPPDATA"] = P("Users", user, "AppData", "Local"), ["PROGRAMDATA"] = P("ProgramData"),
            ["PROGRAMFILES"] = P("Program Files"), ["PROGRAMFILES(X86)"] = P("Program Files (x86)"), ["WINDIR"] = P("Windows"), ["DOCUMENTS"] = P("Users", user, "Documents"), ["DOWNLOADS"] = P("Users", user, "Downloads")
        }) { SystemDrive = Root };
        Elevated = new(this);
        Platform = new() { Registry = Registry, Processes = Processes, Environment = Env, System = System, Signatures = Signatures, Drives = Drives, RecycleBin = Bin, Elevated = Elevated, Paths = Paths };
    }

    public string Path_(string token) => Paths.Expand(token);
    public string Write(string token, string content = "x")
    {
        var p = Paths.Expand(token);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, content, new UTF8Encoding(false));
        return p;
    }
    public string Read(string token) => File.ReadAllText(Paths.Expand(token));
    public bool Exists(string token) => File.Exists(Paths.Expand(token));
    public void Dispose() { try { Directory.Delete(Root, true); } catch (IOException) { } }
}
