using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Restore;

public sealed class EnvironmentPlan
{
    public List<EnvVar> Set { get; } = [];
    public List<string> Unchanged { get; } = [];
    public List<(string Name, string Reason)> NotRestored { get; } = [];
}

/// <summary>
/// Works out which variables and PATH entries to write. Existing PATH entries are never removed or reordered, only
/// added to, and variables that point at a runtime follow it to its new folder.
/// </summary>
public sealed class EnvironmentPlanner(KnownPaths paths, IReadOnlyDictionary<string, string> moved, Func<string, bool> folderExists)
{
    /// <summary>Expands a saved value for this PC and replaces folders that are in a new place.</summary>
    public string Translate(string value) => string.Join(';', value.Split(';').Select(part =>
    {
        foreach (var (from, to) in moved.OrderByDescending(m => m.Key.Length))
            if (KnownPaths.IsUnder(part, from)) return to + paths.Expand(part[from.Length..]);
        return paths.Expand(part);
    }));

    public EnvironmentPlan Variables(BackupManifest m, IReadOnlyList<EnvVar> current)
    {
        var plan = new EnvironmentPlan();
        var programs = m.Items.SelectMany(i => new[] { i.App.InstallLocation, i.App.Runtime?.Home }).OfType<string>().Where(p => p.Length > 3).ToList();
        foreach (var v in m.Environment)
        {
            if (EnvironmentPolicy.Protected.Contains(v.Name) || v.Name.Equals("Path", StringComparison.OrdinalIgnoreCase)) continue;
            var value = Translate(v.Value);
            var single = !v.Value.Contains(';') && (v.Value.StartsWith('%') || v.Value.Length > 2 && v.Value[1] == ':');
            // A pointer to a program that is not installed would only cause confusing errors later.
            if (single && !folderExists(value) && !File.Exists(value) && (programs.Any(p => KnownPaths.IsUnder(v.Value, p)) || v.Value.StartsWith("%PROGRAMFILES", StringComparison.OrdinalIgnoreCase)))
            {
                plan.NotRestored.Add((v.Name, $"points to {value}, which does not exist on this PC"));
                continue;
            }
            if (current.FirstOrDefault(c => c.Scope == v.Scope && c.Name.Equals(v.Name, StringComparison.OrdinalIgnoreCase)) is { } now && now.Value == value) plan.Unchanged.Add(v.Name);
            else plan.Set.Add(v with { Value = value });
        }
        return plan;
    }

    public EnvironmentPlan Path(BackupManifest m, IReadOnlyList<EnvVar> current)
    {
        var plan = new EnvironmentPlan();
        string Key(string entry) => paths.Expand(System.Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'))).Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
        var present = current.Where(c => c.Name.Equals("Path", StringComparison.OrdinalIgnoreCase)).SelectMany(c => c.Value.Split(';', StringSplitOptions.RemoveEmptyEntries)).Select(Key).ToHashSet();
        foreach (var scope in new[] { EnvScope.Machine, EnvScope.User })
        {
            var add = new List<string>();
            foreach (var e in m.PathEntries.Where(p => p.Scope == scope).OrderBy(p => p.Order))
            {
                var value = Translate(e.Value).Trim().Trim('"');
                if (value.Length == 0 || value.Contains(';')) continue;
                if (!present.Add(Key(value))) { plan.Unchanged.Add(value); continue; }
                if (!folderExists(System.Environment.ExpandEnvironmentVariables(value))) { plan.NotRestored.Add((value, "the folder does not exist on this PC")); continue; }
                add.Add(value);
            }
            if (add.Count == 0) continue;
            var existing = current.FirstOrDefault(c => c.Scope == scope && c.Name.Equals("Path", StringComparison.OrdinalIgnoreCase));
            plan.Set.Add(new EnvVar("Path", string.Join(';', new[] { existing?.Value.TrimEnd(';') }.Where(s => !string.IsNullOrEmpty(s)).Concat(add)!), scope, true));
        }
        return plan;
    }
}
