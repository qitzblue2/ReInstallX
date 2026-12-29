using System.Security.Cryptography;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Backup;

public sealed record VerifyProgress(int Done, int Total, string Current);
public sealed record VerifyProblem(string ItemId, string Path, string Message);

public static class BackupVerifier
{
    /// <summary>Reads every saved file back and compares its SHA-256 hash with the manifest.</summary>
    public static List<VerifyProblem> Verify(BackupStore store, BackupManifest manifest, IProgress<VerifyProgress>? progress = null, CancellationToken ct = default)
    {
        var problems = new List<VerifyProblem>();
        var files = manifest.Items.SelectMany(i => i.Files.Select(f => (i.App.Id, File: f))).OrderBy(f => f.File.Archive).ToList();
        var artifacts = manifest.Items.SelectMany(i => i.Artifacts.Select(a => (i.App.Id, Artifact: a))).ToList();
        var checkedEntries = new Dictionary<string, string?>();
        var total = files.Count + artifacts.Count;
        for (var n = 0; n < files.Count; n++)
        {
            ct.ThrowIfCancellationRequested();
            var (id, f) = files[n];
            var key = f.Archive + "|" + f.Entry;
            if (!checkedEntries.TryGetValue(key, out var error))
            {
                try { store.Extract(f, Stream.Null); } catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { error = e.Message; }
                checkedEntries[key] = error;
            }
            if (error is not null) problems.Add(new(id, f.Path, error));
            if (n % 25 == 0) progress?.Report(new(n, total, f.Path));
        }
        foreach (var (id, a) in artifacts)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new(files.Count, total, a.Path));
            try { CheckArtifact(store, a); } catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException) { problems.Add(new(id, a.Path, e.Message)); }
        }
        progress?.Report(new(total, total, ""));
        return problems;
    }

    public static void CheckArtifact(BackupStore store, Artifact a)
    {
        using var s = File.OpenRead(store.Full(a.Path));
        if (!Convert.ToHexString(SHA256.HashData(s)).Equals(a.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The file was changed or damaged (its checksum does not match).");
    }
}

public sealed class BackupComparison
{
    public List<AppItem> NewApplications { get; } = [];
    public List<AppItem> RemovedApplications { get; } = [];
    public List<(AppItem Then, AppItem Now)> UpdatedApplications { get; } = [];
    public List<ChangedData> ChangedConfigurations { get; } = [];
    public List<ChangedData> ChangedData { get; } = [];
}

public sealed record ChangedData(string Application, string Label, int Added, int Changed, int Removed);

/// <summary>Compares the current PC with a backup.</summary>
public static class BackupComparer
{
    public static BackupComparison Compare(ScanResult now, BackupManifest then, KnownPaths paths, CancellationToken ct = default)
    {
        var r = new BackupComparison();
        var current = now.Items.ToDictionary(i => i.Id, StringComparer.OrdinalIgnoreCase);
        var matched = new HashSet<AppItem>();
        foreach (var old in then.Items)
        {
            var match = current.GetValueOrDefault(old.App.Id) ?? now.Items.FirstOrDefault(i => Text.NormalizeName(i.Name) == Text.NormalizeName(old.App.Name) && i.Category == old.App.Category);
            if (match is null) { r.RemovedApplications.Add(old.App); continue; }
            matched.Add(match);
            if (old.App.Version is not null && match.Version is not null && Text.CompareVersions(old.App.Version, match.Version) != 0) r.UpdatedApplications.Add((old.App, match));
            foreach (var g in old.Files.GroupBy(f => f.DataSet))
            {
                ct.ThrowIfCancellationRequested();
                var set = old.App.Data.FirstOrDefault(d => d.Id == g.Key);
                var live = new Dictionary<string, WalkedFile>(StringComparer.OrdinalIgnoreCase);
                if (match.Data.FirstOrDefault(d => d.Id == g.Key) is { } d)
                    foreach (var root in d.Roots)
                        foreach (var f in FileWalker.Walk(paths.Expand(root.Path), root.Include, [.. Exclusions.For(d.Kind, false, []), .. root.Exclude], null, ct))
                            // Files the backup leaves out on purpose are not "new".
                            if (match.Category == ItemCategory.UserData || d.Kind == DataKind.Credentials || !SecretDetector.IsSensitive(f.FullPath, f.Relative)) live[paths.Tokenize(f.FullPath)] = f;
                int changed = 0, removed = 0;
                foreach (var f in g)
                    if (!live.Remove(f.Path, out var l)) removed++;
                    else if (l.Size != f.Size || Math.Abs((l.ModifiedUtc - f.Modified).TotalSeconds) >= 1) changed++;
                if (changed + removed + live.Count == 0) continue;
                (set?.Kind == DataKind.Settings ? r.ChangedConfigurations : r.ChangedData).Add(new(match.Name, set?.Label ?? g.Key, live.Count, changed, removed));
            }
        }
        r.NewApplications.AddRange(now.Items.Where(i => !matched.Contains(i) && i.Category is not (ItemCategory.UserData or ItemCategory.SystemConfigurations)));
        return r;
    }
}
