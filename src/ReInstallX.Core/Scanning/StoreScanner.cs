using System.Text.Json;
using ReInstallX.Core.Model;

namespace ReInstallX.Core.Scanning;

/// <summary>Microsoft Store, MSIX and AppX packages of the current user.</summary>
public sealed class StoreScanner : IScanner
{
    public string Name => "Microsoft Store apps";

    private const string Script = """
        $names=@{}; try { Get-StartApps | ForEach-Object { if ($_.AppID -like '*!*') { $names[$_.AppID.Split('!')[0]]=$_.Name } } } catch {}
        $r = Get-AppxPackage | Where-Object { -not $_.IsFramework -and -not $_.IsResourcePackage -and $_.SignatureKind -ne 'System' -and -not $_.NonRemovable } | ForEach-Object {
          [pscustomobject]@{ Name=$_.Name; Family=$_.PackageFamilyName; Version="$($_.Version)"; Publisher=$_.Publisher; Location=$_.InstallLocation; Kind="$($_.SignatureKind)"; Display=$names[$_.PackageFamilyName] } }
        ConvertTo-Json -InputObject @($r) -Compress
        """;

    public async Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        var json = await ctx.PowerShellAsync(Script, ct);
        if (json is null) { ctx.Warnings.Add("Microsoft Store apps could not be listed."); return; }
        ctx.Items.AddRange(Parse(json));
    }

    public static IEnumerable<AppItem> Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) yield break;
        using var doc = JsonDocument.Parse(json);
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            string? S(string n) => e.TryGetProperty(n, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            // Packages without a Start menu entry are components (codecs, extensions), not apps the user would recognise.
            var display = S("Display");
            if (S("Family") is not { } family) continue;
            yield return new AppItem
            {
                Name = display ?? S("Name")!,
                Publisher = S("Publisher")?.Split(',').FirstOrDefault(p => p.TrimStart().StartsWith("CN=") || p.TrimStart().StartsWith("O="))?.Split('=')[1].Trim('"') is { } pub && !Guid.TryParse(pub, out _) ? pub : null,
                Version = S("Version"),
                InstallLocation = S("Location"),
                Method = InstallMethod.Msix,
                Category = display is null ? ItemCategory.WindowsComponents : ItemCategory.Applications,
                Sources = [S("Kind") == "Store" ? "Microsoft Store" : "MSIX package"],
                Details = { ["PackageFamilyName"] = family, ["PackageName"] = S("Name")! }
            };
        }
    }
}
