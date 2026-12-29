using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Handlers;
using ReInstallX.Core.Model;
using ReInstallX.Core.Scanning;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Backup;

public sealed record BackupProgress(string Phase, string Current, long BytesDone, long BytesTotal, int FilesDone, int FilesTotal);

public sealed class BackupResult
{
    public string Folder { get; set; } = "";
    public BackupManifest Manifest { get; set; } = new();
    public SnapshotSummary Summary { get; set; } = new();
    public int ReusedFiles { get; set; }
    public bool ResumedInterrupted { get; set; }
    public List<string> Warnings { get; set; } = [];
}

/// <summary>The destination stopped accepting data. Finished parts are kept and the next backup continues from them.</summary>
public sealed class DestinationLostException(string message, Exception inner) : IOException(message, inner);

/// <summary>
/// Creates a new backup version. Source files are only ever opened for reading. Archives are written under a temporary
/// name; a version exists only once its manifest has been written.
/// </summary>
public sealed class BackupEngine(Platform platform, HandlerCatalog handlers)
{
    private sealed class SourceException(Exception e) : Exception(e.Message, e);
    private sealed class Recovery { public List<BackedUpFile> Files { get; set; } = []; }

    public async Task<BackupResult> RunAsync(ScanResult scan, IReadOnlyList<ItemSelection> selection, BackupOptions options, IProgress<BackupProgress>? progress = null, CancellationToken ct = default)
    {
        if (options.IncludeCredentials && string.IsNullOrEmpty(options.Password)) throw new InvalidOperationException("Credentials can only be saved in a password-protected backup.");
        if (!Directory.Exists(options.Destination)) throw new DirectoryNotFoundException("The backup destination is not available: " + options.Destination);
        if (platform.Paths["WINDIR"] is { } win && KnownPaths.IsUnder(Path.GetFullPath(options.Destination), win)) throw new InvalidOperationException("Choose a destination outside the Windows folder.");

        var folder = BackupStore.ChooseFolder(options.Destination, scan.System.MachineName, !string.IsNullOrEmpty(options.Password));
        Directory.CreateDirectory(folder);
        using var running = Lock(folder);
        using var store = BackupStore.ReadInfo(folder) is null ? BackupStore.Create(folder, scan.System, options.Password, options.KdfIterations) : BackupStore.Open(folder, options.Password);
        var result = new BackupResult { Folder = folder };
        var log = new StringBuilder();
        void Log(string s) => log.AppendLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {s}");
        var started = DateTime.UtcNow;
        // The random part keeps archive names unique even when an interrupted run is restarted within a second.
        var id = $"{started:yyyyMMdd-HHmmss}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
        var recoveryDir = Path.Combine(folder, "Recovery");

        progress?.Report(new("Preparing", "Making the list of files", 0, 0, 0, 0));
        var plan = await Task.Run(() => BackupPlanner.Plan(scan, selection, options, platform.Paths, ct), ct);
        foreach (var f in Directory.EnumerateFiles(folder, "*" + BackupStore.Partial, SearchOption.AllDirectories).ToList()) File.Delete(f);

        // Everything already on the drive: the previous version plus finished parts of an interrupted run.
        var known = new Dictionary<string, BackedUpFile>(StringComparer.OrdinalIgnoreCase);
        var byHash = new Dictionary<string, BackedUpFile>(StringComparer.OrdinalIgnoreCase);
        var sizes = new HashSet<long>();
        var present = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        void Remember(BackedUpFile f)
        {
            if (!present.TryGetValue(f.Archive, out var ok)) present[f.Archive] = ok = File.Exists(store.Full(f.Archive));
            if (!ok) return;
            known[f.Path] = f; byHash.TryAdd(f.Sha256, f); sizes.Add(f.Size);
        }
        BackupManifest? previous = null;
        if (store.Info.Latest is not null)
        {
            try { previous = store.ReadManifest(); foreach (var f in previous.AllFiles) Remember(f); }
            catch (Exception e) when (e is InvalidDataException or IOException or JsonException) { result.Warnings.Add("The previous version could not be read, so this backup is a full one. " + e.Message); }
        }
        if (Directory.Exists(recoveryDir))
            foreach (var f in Directory.EnumerateFiles(recoveryDir).Order())
            {
                try { foreach (var x in JsonSerializer.Deserialize<Recovery>(store.ReadSealed(f), Text.Json)!.Files) Remember(x); result.ResumedInterrupted = true; }
                catch (Exception e) when (e is InvalidDataException or IOException or JsonException) { Log("Recovery record ignored: " + e.Message); }
            }
        if (result.ResumedInterrupted) Log("Continuing an interrupted backup.");

        var manifest = new BackupManifest
        {
            BackupId = store.Info.BackupId, SnapshotId = id, ParentSnapshotId = previous?.SnapshotId, CreatedUtc = started, System = scan.System,
            AppVersion = typeof(BackupEngine).Assembly.GetName().Version?.ToString(3) ?? "", Skipped = plan.Skipped
        };
        long done = 0, added = 0, total = plan.TotalBytes; var filesDone = 0; var part = 0;
        void Report(string phase, string current) => progress?.Report(new(phase, current, done, total, filesDone, plan.Files.Count));

        try
        {
            CheckSpace(folder, plan, known);
            if (options.LauncherPath is { } exe && File.Exists(exe)) CopyLauncher(exe, folder);

            var selected = selection.Where(s => scan.Items.Any(i => i.Id == s.ItemId)).ToList();
            var groups = plan.Files.GroupBy(f => (f.Item.Id, f.Set.Id)).ToDictionary(g => g.Key, g => g.ToList());
            foreach (var sel in selected)
            {
                ct.ThrowIfCancellationRequested();
                var app = scan.Items.First(i => i.Id == sel.ItemId);
                var item = new ManifestItem { App = Portable(app), Reinstall = sel.Reinstall };
                manifest.Items.Add(item);
                foreach (var set in app.Data.Where(d => sel.DataSets.Contains(d.Id)))
                {
                    if (!groups.TryGetValue((app.Id, set.Id), out var files)) continue;
                    Report("Copying files", $"{app.Name}: {set.Label}");
                    await Task.Run(() => Archive(app, set, files, item), ct);
                }
                foreach (var key in app.RegistrySettings) item.Registry.AddRange(ReadRegistry(key));
                await SaveArtifacts(app, sel, item);
            }
            if (options.IncludeEnvironment)
            {
                manifest.Environment = scan.Environment.Where(e => !e.WindowsDefault && !options.ExcludedVariables.Contains($"{e.Scope}:{e.Name}") && (!e.Sensitive || options.IncludeCredentials)).Select(e => e with { Value = platform.Paths.TokenizeText(e.Value) }).ToList();
                foreach (var e in scan.Environment.Where(e => e.Sensitive && !options.IncludeCredentials)) manifest.Skipped.Add(new("Environment variable " + e.Name, "Looks like a password or key; credentials are switched off"));
                manifest.PathEntries = scan.PathEntries.Where(p => !p.WindowsDefault && !options.ExcludedVariables.Contains($"{p.Scope}:Path")).Select(p => p with { Value = platform.Paths.Tokenize(p.Value) }).ToList();
            }

            Report("Finishing", "Writing the list of contents");
            if (!store.IsEncrypted) WriteReadableCopies(folder, manifest);
            result.Summary = new()
            {
                Id = id, CreatedUtc = started, Applications = manifest.Items.Count(i => !i.App.IsDevelopment && i.App.Category is not (ItemCategory.UserData or ItemCategory.SystemConfigurations or ItemCategory.WindowsComponents)),
                DevelopmentEnvironments = manifest.Items.Count(i => i.App.IsDevelopment), Configurations = manifest.Items.Count(i => i.App.Data.Any(d => d.Kind == DataKind.Settings && i.Files.Any(f => f.DataSet == d.Id)) || i.Registry.Count > 0),
                Files = manifest.AllFiles.Count(), TotalBytes = manifest.Items.Sum(i => i.DataBytes), AddedBytes = added, Skipped = manifest.Skipped.Count
            };
            store.SaveSnapshot(manifest, result.Summary);
            result.Manifest = manifest;
            if (Directory.Exists(recoveryDir)) Directory.Delete(recoveryDir, true);
            Log($"Finished: {manifest.Items.Count} items, {result.Summary.Files} files, {Text.Size(result.Summary.TotalBytes)}, {Text.Size(added)} new.");
            if (options.KeepVersions > 0)
                while (store.Info.Snapshots.Count > options.KeepVersions)
                {
                    var oldest = store.Info.Snapshots.MinBy(s => s.CreatedUtc)!;
                    try { store.DeleteSnapshot(oldest.Id); Log("Removed old version " + oldest.Id); }
                    catch (Exception e) when (e is IOException or InvalidDataException or JsonException) { result.Warnings.Add("An old version could not be removed: " + e.Message); break; }
                }
            Report("Done", "");
            return result;
        }
        catch (Exception e) when (e is IOException and not DestinationLostException)
        {
            Log("Stopped: " + e.Message);
            throw new DestinationLostException($"The backup stopped because the destination could not be written ({e.Message}). What was already copied is kept. Start the backup again to continue.", e);
        }
        catch (OperationCanceledException) { Log("Cancelled by the user."); throw; }
        finally
        {
            foreach (var s in manifest.Skipped) Log($"Skipped: {s.Path} - {s.Reason}");
            foreach (var w in result.Warnings) Log("Warning: " + w);
            try { store.WriteSealed(Path.Combine(folder, "Logs", $"backup-{id}.log" + (store.IsEncrypted ? ".enc" : "")), Encoding.UTF8.GetBytes(log.ToString())); } catch (IOException) { }
        }

        void Archive(AppItem app, DataSet set, List<PlannedFile> files, ManifestItem item)
        {
            FileStream? raw = null; ZipArchive? zip = null; string? relative = null;
            var pending = new List<BackedUpFile>();
            void Close()
            {
                if (zip is null) return;
                var path = store.Full(relative!);
                zip.Dispose(); zip = null; raw = null;
                added += new FileInfo(path + BackupStore.Partial).Length;
                File.Move(path + BackupStore.Partial, path, false);
                present[relative!] = true;
                foreach (var p in pending) Remember(p);
                // The recovery record is what lets an interrupted backup continue here.
                store.WriteSealed(Path.Combine(recoveryDir, $"{id}-{part:D5}.json"), JsonSerializer.SerializeToUtf8Bytes(new Recovery { Files = pending }, Text.Json));
                pending = [];
            }
            try
            {
                foreach (var f in files)
                {
                    ct.ThrowIfCancellationRequested();
                    BackedUpFile? entry = null;
                    try
                    {
                        if (known.TryGetValue(f.Token, out var old) && old.Size == f.Size && Math.Abs((old.Modified - f.Modified).TotalSeconds) < 1) { entry = Reuse(old, f); result.ReusedFiles++; }
                        else if (f.Size > 0 && sizes.Contains(f.Size) && byHash.TryGetValue(HashSource(f.FullPath), out var same)) { entry = Reuse(same, f); result.ReusedFiles++; }
                        else
                        {
                            if (raw is not null && raw.Position >= options.ArchivePartBytes) Close();
                            if (zip is null)
                            {
                                part++;
                                relative = $"{FolderFor(app)}/{Text.Slug(app.Id)}.{Text.Slug(set.Id)}.{id}-{part}.zip";
                                var path = store.Full(relative) + BackupStore.Partial;
                                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                                raw = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 17);
                                zip = new ZipArchive(store.Key is null ? raw : new SealingStream(raw, store.Key), ZipArchiveMode.Create, false, Encoding.UTF8);
                            }
                            entry = Add(zip, relative!, f);
                            pending.Add(entry);
                        }
                    }
                    catch (SourceException e) { manifest.Skipped.Add(new(f.FullPath, "Could not be read: " + e.Message)); }
                    if (entry is not null) { entry.DataSet = set.Id; item.Files.Add(entry); }
                    done += f.Size; filesDone++;
                    if (filesDone % 20 == 0 || f.Size > 1 << 20) Report("Copying files", $"{app.Name}: {set.Label}");
                }
                Close();
            }
            catch { try { zip?.Dispose(); raw?.Dispose(); } catch (IOException) { } throw; }
        }

        BackedUpFile Add(ZipArchive zip, string archive, PlannedFile f)
        {
            FileStream src;
            try { src = OpenSource(f.FullPath); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SourceException(e); }
            using (src)
            {
                var name = f.Token.Replace("%", "").Replace('\\', '/').Replace(":", "");
                var e = zip.CreateEntry(name, Compressed(f.FullPath) ? CompressionLevel.NoCompression : CompressionLevel.Fastest);
                e.LastWriteTime = f.Modified.Year is >= 1980 and < 2107 ? new DateTimeOffset(f.Modified, TimeSpan.Zero) : new DateTimeOffset(1980, 1, 1, 0, 0, 0, TimeSpan.Zero);
                using var dst = e.Open();
                using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buf = new byte[1 << 17];
                long size = 0;
                while (true)
                {
                    int n;
                    try { n = src.Read(buf); } catch (IOException x) { throw new SourceException(x); }
                    if (n == 0) break;
                    ct.ThrowIfCancellationRequested();
                    h.AppendData(buf, 0, n);
                    dst.Write(buf, 0, n);
                    size += n;
                }
                return new() { Path = f.Token, Size = size, Modified = f.Modified, Sha256 = Convert.ToHexString(h.GetHashAndReset()), Archive = archive, Entry = name };
            }
        }

        async Task SaveArtifacts(AppItem app, ItemSelection sel, ManifestItem item)
        {
            if (app.Details.GetValueOrDefault("Inf") is { } inf && sel.Reinstall)
            {
                Report("Saving drivers", app.Name);
                var rel = $"Installers/Drivers/{Text.Slug(app.Id)}";
                if (previous?.Items.FirstOrDefault(i => i.App.Id == app.Id && i.App.Version == app.Version)?.Artifacts is { Count: > 0 } old && old.All(a => File.Exists(store.Full(a.Path)))) { item.Artifacts.AddRange(old); return; }
                var r = await platform.Elevated.RunAsync(new() { ExportDrivers = [new(inf, store.Full(rel))] }, ct);
                if (r.Succeeded.Count == 0) { manifest.Skipped.Add(new("Driver: " + app.Name, r.Declined ? "Administrator permission was declined" : string.Join(" ", r.Failed.Values))); return; }
                foreach (var f in Directory.EnumerateFiles(store.Full(rel), "*", SearchOption.AllDirectories)) AddArtifact(f, "driver", []);
            }
            else if (app.Details.GetValueOrDefault("Distribution") is { } distro && app.HandlerId == "wsl" && sel.Reinstall) await ExportWsl(app, distro);
            else if (sel.SaveInstaller && sel.Reinstall) await SaveInstaller();

            void AddArtifact(string file, string kind, Dictionary<string, string> info, bool encrypted = false)
            {
                using var s = File.OpenRead(file);
                item.Artifacts.Add(new() { Kind = kind, Path = Path.GetRelativePath(folder, file).Replace('\\', '/'), Size = s.Length, Sha256 = Convert.ToHexString(SHA256.HashData(s)), Encrypted = encrypted, Info = info });
                added += s.Length;
            }

            async Task SaveInstaller()
            {
                if (previous?.Items.FirstOrDefault(i => i.App.Id == app.Id && i.App.Version == app.Version)?.Artifacts.Where(a => a.Kind == "installer").ToList() is { Count: > 0 } old && old.All(a => File.Exists(store.Full(a.Path)))) { item.Artifacts.AddRange(old); return; }
                Report("Saving installers", app.Name);
                var dir = store.Full($"Installers/{(app.Category == ItemCategory.WindowsComponents ? "Runtimes" : app.IsDevelopment ? "Development" : "Applications")}/{Text.Slug(app.Id)}-{id}");
                var info = new Dictionary<string, string>();
                string? file = null;
                if (app.InstallerPath is { } local && File.Exists(local))
                {
                    Directory.CreateDirectory(dir);
                    file = Path.Combine(dir, Path.GetFileName(local));
                    File.Copy(local, file, true);
                    info["Source"] = "Found on this PC";
                }
                else if (app.Package("winget") is { } pkg && platform.Processes.Which("winget") is { } winget)
                {
                    // winget downloads from the publisher's address and checks the hash published in the package source.
                    var args = new List<string> { "download", "--id", pkg.Id, "--exact", "--source", "winget", "-d", dir, "--skip-dependencies", "--accept-package-agreements", "--accept-source-agreements", "--disable-interactivity" };
                    if (app.Version is { Length: > 0 } v && WingetScanner.PackageId().IsMatch(v)) args.AddRange(["--version", v]);
                    var r = await Restore.Winget.RunAsync(platform.Processes, new() { File = winget, Args = args, Timeout = TimeSpan.FromMinutes(20) }, ct);
                    if (!r.Ok && args.Contains("--version") && handlers.Find(app)?.IgnoreVersion == true) r = await Restore.Winget.RunAsync(platform.Processes, new() { File = winget, Args = args.Take(args.Count - 2).ToList(), Timeout = TimeSpan.FromMinutes(20) }, ct);
                    if (r.Ok && Directory.Exists(dir))
                    {
                        file = Directory.EnumerateFiles(dir).FirstOrDefault(f => !f.EndsWith(".yaml", StringComparison.OrdinalIgnoreCase));
                        if (Directory.EnumerateFiles(dir, "*.yaml").FirstOrDefault() is { } y) info = InstallerInspector.ReadWingetManifest(File.ReadAllText(y));
                        info["Source"] = "winget";
                    }
                }
                if (file is null) { result.Warnings.Add($"{app.Name}: no installer could be saved, so restoring it needs an internet connection."); return; }
                var sig = platform.Signatures.Verify(file);
                if (sig.State == SignatureState.Invalid)
                {
                    Directory.Delete(dir, true);
                    result.Warnings.Add($"{app.Name}: the installer was not saved because its digital signature is not valid.");
                    return;
                }
                info["Signature"] = sig.State == SignatureState.Valid ? "Signed by " + sig.Signer : "Not signed";
                info["Type"] = info.GetValueOrDefault("InstallerType") is { } t && t != "exe" ? t : InstallerInspector.Detect(file);
                if (info.GetValueOrDefault("Silent") is null && (InstallerInspector.SilentArguments(info["Type"]) ?? handlers.Find(app)?.SilentArgs) is { } silent) info["Silent"] = silent;
                info["Version"] = app.Version ?? "";
                AddArtifact(file, "installer", info);
            }

            async Task ExportWsl(AppItem a, string distro)
            {
                if (platform.Processes.Which("wsl") is not { } wsl) { manifest.Skipped.Add(new(a.Name, "wsl.exe was not found")); return; }
                if (a.SizeBytes > options.MaxFileBytes) { manifest.Skipped.Add(new(a.Name, "Too large for this drive's file system (FAT32 allows 4 GB per file)")); return; }
                Report("Exporting Linux system", a.Name);
                var final = store.Full($"Development/Other/{Text.Slug(a.Id)}.{id}.tar" + (store.IsEncrypted ? ".enc" : ""));
                Directory.CreateDirectory(Path.GetDirectoryName(final)!);
                // With encryption, the plain export stays on this PC and never touches the backup drive.
                var tar = store.IsEncrypted ? Path.Combine(Path.GetTempPath(), $"reinstallx-{Guid.NewGuid():N}.tar") : final + BackupStore.Partial;
                try
                {
                    var r = await platform.Processes.RunAsync(new() { File = wsl, Args = ["--export", distro, tar], Timeout = TimeSpan.FromHours(3), Encoding = Encoding.Unicode }, ct);
                    if (!r.Ok || !File.Exists(tar)) { manifest.Skipped.Add(new(a.Name, "WSL could not export this system: " + (r.Error + r.Output).Trim())); return; }
                    if (store.IsEncrypted) { using var src = File.OpenRead(tar); using var dst = store.OpenWrite(final + BackupStore.Partial); await src.CopyToAsync(dst, ct); }
                    File.Move(final + BackupStore.Partial, final, true);
                }
                finally { if (store.IsEncrypted) File.Delete(tar); }
                AddArtifact(final, "wsl", new() { ["Distribution"] = distro }, store.IsEncrypted);
            }
        }
    }

    private static BackedUpFile Reuse(BackedUpFile old, PlannedFile f) => new() { Path = f.Token, Size = old.Size, Modified = f.Modified, Sha256 = old.Sha256, Archive = old.Archive, Entry = old.Entry };
    private static FileStream OpenSource(string p) => new(p, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 17, FileOptions.SequentialScan);

    private static string HashSource(string p)
    {
        try { using var s = OpenSource(p); return Convert.ToHexString(SHA256.HashData(s)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new SourceException(e); }
    }

    private static bool Compressed(string p) => Path.GetExtension(p).ToLowerInvariant() is ".zip" or ".7z" or ".rar" or ".gz" or ".xz" or ".jpg" or ".jpeg" or ".png" or ".webp" or ".mp3" or ".mp4" or ".mkv" or ".mov" or ".avi" or ".m4a" or ".flac" or ".jar" or ".docx" or ".xlsx" or ".pptx" or ".vsix" or ".whl" or ".nupkg" or ".msi" or ".heic";

    private static FileStream Lock(string folder)
    {
        try { return new FileStream(Path.Combine(folder, ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose); }
        catch (IOException e) when (Directory.Exists(folder) && File.Exists(Path.Combine(folder, ".lock"))) { throw new InvalidOperationException("Another backup to this folder is already running.", e); }
    }

    private static void CheckSpace(string folder, BackupPlan plan, Dictionary<string, BackedUpFile> known)
    {
        var need = plan.Files.Where(f => !(known.TryGetValue(f.Token, out var k) && k.Size == f.Size && Math.Abs((k.Modified - f.Modified).TotalSeconds) < 1)).Sum(f => f.Size);
        long free;
        try { free = new DriveInfo(Path.GetFullPath(folder)).AvailableFreeSpace; } catch (Exception e) when (e is ArgumentException or IOException) { return; } // network paths have no drive information
        // Compression usually saves space, but it cannot be relied on.
        if (free < need * 0.6 + (50 << 20)) throw new InvalidOperationException($"There is not enough space. The selection needs up to {Text.Size(need)}, but only {Text.Size(free)} is free.");
    }

    private static void CopyLauncher(string exe, string folder)
    {
        var target = Path.Combine(folder, "ReInstallX.exe");
        if (KnownPaths.Same(Path.GetFullPath(exe), target)) return;
        if (File.Exists(target) && new FileInfo(target).Length == new FileInfo(exe).Length && File.GetLastWriteTimeUtc(target) >= File.GetLastWriteTimeUtc(exe).AddSeconds(-2)) return;
        File.Copy(exe, target + BackupStore.Partial, true);
        File.Move(target + BackupStore.Partial, target, true);
    }

    public static string FolderFor(AppItem a)
    {
        var f = a.HandlerId switch { "google-chrome" or "microsoft-edge" or "brave" or "mozilla-firefox" => "Browser", "discord" => "Discord", "vscode" => "VSCode", _ => null };
        if (f is not null) return "ApplicationData/" + f;
        if (a.IsDevelopment) return "Development/" + (a.HandlerId switch { "java" or "maven" or "gradle" => "Java", "python" => "Python", "nodejs" or "nvm-windows" or "bun" or "pnpm" => "NodeJS", "dotnet" or "visual-studio" => "DotNet", "git" => "Git", _ => "Other" });
        return a.Category switch { ItemCategory.UserData => "UserData", ItemCategory.SystemConfigurations => "Configurations", _ => "ApplicationData/Other" };
    }

    /// <summary>A copy of the item with its paths made independent of this PC's user name.</summary>
    private AppItem Portable(AppItem a)
    {
        var c = JsonSerializer.Deserialize<AppItem>(JsonSerializer.Serialize(a, Text.Json), Text.Json)!;
        c.InstallLocation = a.InstallLocation is null ? null : platform.Paths.Tokenize(a.InstallLocation);
        c.ExecutablePath = a.ExecutablePath is null ? null : platform.Paths.Tokenize(a.ExecutablePath);
        return c;
    }

    private IEnumerable<RegistryBackup> ReadRegistry(string spec)
    {
        var parts = spec.Split('|');
        var pending = new Stack<RegPath>([RegPath.Parse(parts[0])]);
        while (pending.Count > 0)
        {
            var key = pending.Pop();
            var values = platform.Registry.Values(key).Where(v => parts.Length == 1 || v.Key.Equals(parts[1], StringComparison.OrdinalIgnoreCase)).ToDictionary(v => v.Key, v => v.Value.Kind is RegKind.String or RegKind.ExpandString ? v.Value with { Data = platform.Paths.TokenizeText(v.Value.Data) } : v.Value);
            if (values.Count > 0) yield return new() { Key = key.ToString(), Values = values };
            if (parts.Length == 1) foreach (var s in platform.Registry.SubKeys(key)) pending.Push(key.Sub(s));
        }
    }

    /// <summary>Plain copies of lists people may want to read or use without ReInstallX. Not written for encrypted backups.</summary>
    private static void WriteReadableCopies(string folder, BackupManifest m)
    {
        void W(string rel, string text) => BackupStore.WriteAtomic(Path.Combine(folder, rel.Replace('/', Path.DirectorySeparatorChar)), new UTF8Encoding(false).GetBytes(text));
        string J(object o) => JsonSerializer.Serialize(o, Text.Json);
        W("Environment/user_environment.json", J(m.Environment.Where(e => e.Scope == EnvScope.User)));
        W("Environment/system_environment.json", J(m.Environment.Where(e => e.Scope == EnvScope.Machine)));
        W("Environment/path_entries.json", J(m.PathEntries));
        var packages = m.Items.Where(i => i.Reinstall).SelectMany(i => i.App.Packages.Select(p => (Item: i, Package: p))).ToList();
        var winget = packages.Where(p => p.Package.Manager is "winget" or "msstore").GroupBy(p => p.Package.Manager).Select(g => new Dictionary<string, object>
        {
            ["Packages"] = g.Select(p => p.Package.Version is null ? new Dictionary<string, string> { ["PackageIdentifier"] = p.Package.Id } : new() { ["PackageIdentifier"] = p.Package.Id, ["Version"] = p.Package.Version }).ToList(),
            ["SourceDetails"] = g.Key == "winget"
                ? new Dictionary<string, string> { ["Argument"] = "https://cdn.winget.microsoft.com/cache", ["Identifier"] = "Microsoft.Winget.Source_8wekyb3d8bbwe", ["Name"] = "winget", ["Type"] = "Microsoft.PreIndexed.Package" }
                : new Dictionary<string, string> { ["Argument"] = "https://storeedgefd.dsx.mp.microsoft.com/v9.0", ["Identifier"] = "StoreEdgeFD", ["Name"] = "msstore", ["Type"] = "Microsoft.Rest" }
        }).ToList();
        if (winget.Count > 0) W("PackageManifests/winget.json", JsonSerializer.Serialize(new Dictionary<string, object> { ["$schema"] = "https://aka.ms/winget-packages.schema.2.0.json", ["CreationDate"] = m.CreatedUtc.ToString("O"), ["Sources"] = winget, ["WinGetVersion"] = "1.9.0" }, new JsonSerializerOptions { WriteIndented = true }));
        if (packages.Where(p => p.Package.Manager == "chocolatey").ToList() is { Count: > 0 } choco)
            W("PackageManifests/chocolatey-packages.config", new System.Xml.Linq.XElement("packages", choco.Select(p => new System.Xml.Linq.XElement("package", new System.Xml.Linq.XAttribute("id", p.Package.Id), new System.Xml.Linq.XAttribute("version", p.Package.Version ?? "")))).ToString());
        if (packages.Where(p => p.Package.Manager == "scoop").ToList() is { Count: > 0 } scoop)
            W("PackageManifests/scoop.json", J(new { apps = scoop.Select(p => new { p.Package.Id, p.Package.Version, p.Package.Source }) }));
        foreach (var i in m.Items)
        {
            foreach (var l in i.App.PackageLists)
                W($"{(i.App.IsDevelopment ? FolderFor(i.App) : "PackageManifests")}/{Text.Slug(l.Kind + "-" + l.Label)}{(l.Kind is "pip" or "python-venv" ? ".requirements.txt" : l.Text is not null ? ".yml" : ".txt")}",
                    l.Text ?? string.Join('\n', l.Items.Select(p => l.Kind is "pip" or "python-venv" ? $"{p.Name}=={p.Version}" : p.Version is null ? p.Name : $"{p.Name}@{p.Version}")) + "\n");
            if (i.Registry.Count > 0) W($"RegistryExports/{Text.Slug(i.App.Id)}.json", J(i.Registry));
        }
    }
}
