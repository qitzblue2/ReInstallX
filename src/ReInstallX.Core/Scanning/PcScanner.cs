using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Handlers;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Scanning;

/// <summary>Runs every scanner. A failing scanner becomes a visible warning and does not stop the others.</summary>
public sealed class PcScanner(Platform platform, HandlerCatalog handlers)
{
    public static IReadOnlyList<IScanner> DefaultScanners() =>
    [
        new EnvironmentScanner(), new RegistryScanner(), new StoreScanner(), new WingetScanner(), new ChocolateyScanner(), new ScoopScanner(), new SteamScanner(), new EpicScanner(),
        new Development.JavaScanner(), new Development.PythonScanner(), new Development.NodeScanner(), new Development.DotNetScanner(), new Development.ToolScanner(),
        new PortableScanner(), new DriverScanner(), new WindowsScanner()
    ];

    public IReadOnlyList<IScanner> Scanners { get; init; } = DefaultScanners();

    public async Task<ScanResult> ScanAsync(ScanOptions options, IProgress<ScanProgress>? progress = null, CancellationToken ct = default)
    {
        var ctx = new ScanContext(platform, options);
        var total = Scanners.Count + 2;
        for (var i = 0; i < Scanners.Count; i++)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new(Scanners[i].Name, i, total, ctx.Items.Count));
            try { await Task.Run(() => Scanners[i].ScanAsync(ctx, ct), ct); }
            catch (Exception e) when (e is not OperationCanceledException) { ctx.Warnings.Add($"{Scanners[i].Name}: {e.Message}"); }
        }
        progress?.Report(new("Matching applications with their data", total - 2, total, ctx.Items.Count));
        var result = new ScanResult { System = platform.System.Capture(), Environment = ctx.Environment, Warnings = ctx.Warnings };
        await Task.Run(() =>
        {
            var items = ItemMerger.Merge(ctx.Items);
            foreach (var i in items) handlers.Apply(i, ctx.Paths);
            items = ItemMerger.Merge(items); // handlers add package names, which can reveal that two entries are one program
            Analyzer.Analyze(ctx, items);
            DataAssociator.Associate(items, ctx.Paths);
            foreach (var i in items.Where(i => i.Compatibility is Compatibility.ManualRestore && i.Data.Count > 0 && i.Method is InstallMethod.Exe or InstallMethod.Msi && i.Category != ItemCategory.DriversAndHardware))
                { i.CompatibilityReason = ""; Analyzer.Assess(i); }
            progress?.Report(new("Measuring sizes", total - 1, total, items.Count));
            if (options.MeasureSizes) Measure(items, ctx.Paths, ct);
            items.RemoveAll(i => i.Category == ItemCategory.UserData && i.Data.Count == 0); // empty personal folders
            result.Items = items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
            result.PathEntries = EnvironmentScanner.PathEntries(ctx);
        }, ct);
        result.CompletedUtc = DateTime.UtcNow;
        progress?.Report(new("Done", total, total, result.Items.Count));
        return result;
    }

    public static TimeSpan SizeBudget { get; set; } = TimeSpan.FromSeconds(20);

    public static void Measure(IReadOnlyCollection<AppItem> items, KnownPaths paths, CancellationToken ct = default)
    {
        Parallel.ForEach(items, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct }, item =>
        {
            foreach (var d in item.Data)
            {
                d.SizeBytes = 0; d.FileCount = 0;
                foreach (var r in d.Roots)
                {
                    var (b, n) = FileWalker.Measure(paths.Expand(r.Path), r.Include, [.. Exclusions.For(d.Kind, false, []), .. r.Exclude], ct);
                    d.SizeBytes += b; d.FileCount += n;
                }
            }
            item.Data.RemoveAll(d => d.FileCount == 0);
        });
        // Programs that do not declare a size are measured on disk. That number is only information, so it must not keep
        // the user waiting: what cannot be measured in time is shown as unknown.
        using var timer = new CancellationTokenSource(SizeBudget);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct, timer.Token);
        Parallel.ForEach(items.Where(i => i.SizeBytes == 0 && i.Method != InstallMethod.BuiltIn && i.InstallLocation is { Length: > 3 }), new ParallelOptions { MaxDegreeOfParallelism = 8 }, item =>
        {
            if (!limit.IsCancellationRequested && Directory.Exists(item.InstallLocation)) item.SizeBytes = FileWalker.QuickSize(item.InstallLocation, limit.Token) ?? 0;
        });
        ct.ThrowIfCancellationRequested();
    }
}
