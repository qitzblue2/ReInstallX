using System.Text.RegularExpressions;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Scanning.Development;

public sealed partial class JavaScanner : IScanner
{
    public string Name => "Java";

    public Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        var homes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir)) return;
            var d = dir.Trim('"').TrimEnd('\\', '/');
            if (File.Exists(Path.Combine(d, "bin", "java.exe"))) homes.TryAdd(d.Replace('/', '\\'), d);
        }

        var javaHome = ctx.Env("JAVA_HOME");
        Add(javaHome);
        foreach (var v in ctx.Environment.Where(e => e.Name.StartsWith("JAVA_HOME", StringComparison.OrdinalIgnoreCase) || e.Name.StartsWith("JDK", StringComparison.OrdinalIgnoreCase)).ToList()) Add(ctx.Env(v.Name));
        var onPath = ctx.OnPath("java.exe");
        if (onPath is not null && Path.GetDirectoryName(Path.GetDirectoryName(onPath)) is { } ph) Add(ph);

        foreach (var pf in new[] { ctx.Paths.ProgramFiles, ctx.Paths.ProgramFilesX86 }.Distinct())
            foreach (var vendor in new[] { "Java", "Eclipse Adoptium", "Eclipse Foundation", "AdoptOpenJDK", "Microsoft", "Amazon Corretto", "Zulu", "BellSoft", "Semeru", "GraalVM", "OpenJDK", "RedHat" })
                foreach (var d in ScanContext.Dirs(Path.Combine(pf, vendor))) Add(d);
        foreach (var d in ScanContext.Dirs(Path.Combine(ctx.Paths.UserProfile, ".jdks"))) Add(d);
        foreach (var d in ScanContext.Dirs(Path.Combine(ctx.Paths.UserProfile, ".gradle", "jdks"))) { Add(d); foreach (var s in ScanContext.Dirs(d)) Add(s); }

        foreach (var view in new[] { RegView.Reg64, RegView.Reg32 })
            foreach (var kind in new[] { "JDK", "Java Development Kit", "JRE", "Java Runtime Environment" })
            {
                var key = new RegPath(RegHive.LocalMachine, @"SOFTWARE\JavaSoft\" + kind, view);
                foreach (var v in ctx.Registry.SubKeys(key)) Add(ctx.Registry.GetString(key.Sub(v), "JavaHome"));
            }

        foreach (var home in homes.Values) ctx.Items.Add(Describe(home, ctx.Paths, javaHome, onPath));
        AddBuildTool(ctx, "maven", "Apache Maven", ["MAVEN_HOME", "M2_HOME"], "mvn.cmd", MavenVersion);
        AddBuildTool(ctx, "gradle", "Gradle", ["GRADLE_HOME"], "gradle.bat", GradleVersion);
        return Task.CompletedTask;
    }

    public static AppItem Describe(string home, KnownPaths paths, string? javaHome, string? onPath)
    {
        // Every JDK since 8 ships a "release" file, so nothing has to be executed.
        var release = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in (ScanContext.ReadText(Path.Combine(home, "release")) ?? "").Split('\n'))
            if (line.Split('=', 2) is [var k, var v]) release[k.Trim()] = v.Trim().Trim('"');
        var version = release.GetValueOrDefault("JAVA_VERSION") ?? VersionInName().Match(Path.GetFileName(home)).Value;
        var implementor = release.GetValueOrDefault("IMPLEMENTOR") ?? "";
        var folder = home.Replace('/', '\\');
        var vendor = release.ContainsKey("GRAALVM_VERSION") || folder.Contains("graalvm", StringComparison.OrdinalIgnoreCase) ? "GraalVM"
            : implementor.Contains("Adoptium") || folder.Contains("Adoptium", StringComparison.OrdinalIgnoreCase) || folder.Contains("temurin", StringComparison.OrdinalIgnoreCase) ? "Eclipse Temurin"
            : implementor.Contains("Microsoft") ? "Microsoft OpenJDK"
            : implementor.Contains("Amazon") || folder.Contains("corretto", StringComparison.OrdinalIgnoreCase) ? "Amazon Corretto"
            : implementor.Contains("Azul") || folder.Contains("zulu", StringComparison.OrdinalIgnoreCase) ? "Azul Zulu"
            : implementor.Contains("Oracle") && folder.Contains(@"\Java\", StringComparison.OrdinalIgnoreCase) ? "Oracle"
            : implementor.Contains("BellSoft") ? "BellSoft Liberica" : "OpenJDK";
        var major = Major(version);
        var jdk = File.Exists(Path.Combine(home, "bin", "javac.exe"));
        var isDefault = KnownPaths.Same(javaHome, home) || (javaHome is null && onPath is not null && KnownPaths.IsUnder(onPath, home));
        var id = (vendor, jdk) switch
        {
            ("Eclipse Temurin", true) => $"EclipseAdoptium.Temurin.{major}.JDK",
            ("Eclipse Temurin", false) => $"EclipseAdoptium.Temurin.{major}.JRE",
            ("Microsoft OpenJDK", true) => $"Microsoft.OpenJDK.{major}",
            ("Amazon Corretto", true) => $"Amazon.Corretto.{major}.JDK",
            ("Azul Zulu", true) => $"Azul.Zulu.{major}.JDK",
            ("Oracle", true) when int.TryParse(major, out var m) && m >= 17 => $"Oracle.JDK.{major}",
            _ => null
        };
        var item = new AppItem
        {
            Id = Text.Slug($"java-{vendor}-{version}-{(jdk ? "jdk" : "jre")}"),
            Name = $"{vendor} {(jdk ? "JDK" : "JRE")} {major}", Publisher = implementor.Length > 0 ? implementor : vendor, Version = version,
            Category = ItemCategory.ProgrammingLanguages, InstallLocation = home, ExecutablePath = Path.Combine(home, "bin", "java.exe"),
            HandlerId = "java", Sources = ["Java detection"], InstallDate = ScanContext.CreatedOn(home),
            Runtime = new() { Family = "java", Vendor = vendor, Version = version, Major = major, Home = paths.Tokenize(home), IsDefault = isDefault },
            Details = { ["Compiler (javac)"] = jdk ? "Available" : "Not included", ["Architecture"] = release.GetValueOrDefault("OS_ARCH", "") }
        };
        if (KnownPaths.IsUnder(home, Path.Combine(paths.UserProfile, ".jdks"))) item.Notes.Add("Installed by an IDE. It will be reinstalled as a normal system-wide Java.");
        if (id is not null) item.Packages.Add(new("winget", id, null, "winget"));
        if (isDefault) item.Details["Default Java"] = "Yes";
        return item;
    }

    private static void AddBuildTool(ScanContext ctx, string id, string name, string[] homeVars, string script, Func<string, string?> version)
    {
        var homes = homeVars.Select(ctx.Env).OfType<string>()
            .Concat(ctx.PathFolders.Where(p => File.Exists(Path.Combine(p, script))).Select(p => Path.GetDirectoryName(p.TrimEnd('\\', '/'))).OfType<string>())
            .Where(h => File.Exists(Path.Combine(h, "bin", script))).DistinctBy(h => h.Replace('/', '\\').ToLowerInvariant()).ToList();
        var user = ctx.Paths.UserProfile;
        var data = new List<DataSet>();
        if (id == "maven" && Directory.Exists(Path.Combine(user, ".m2")))
        {
            data.Add(new() { Id = "config", Label = "Maven settings (settings.xml, toolchains.xml)", Kind = DataKind.Settings, Roots = [new() { Path = @"%USERPROFILE%\.m2", Include = ["/settings.xml", "/toolchains.xml", "/settings-security.xml"] }], Note = "If settings.xml contains a password it is only saved when credentials are enabled." });
            var repo = LocalRepository().Match(ScanContext.ReadText(Path.Combine(user, ".m2", "settings.xml")) ?? "") is { Success: true } m && !m.Groups[1].Value.Contains("${") ? m.Groups[1].Value.Trim() : Path.Combine(user, ".m2", "repository");
            if (Directory.Exists(repo)) data.Add(new() { Id = "repository", Label = "Maven local repository", Kind = DataKind.Cache, SelectedByDefault = false, Roots = [new() { Path = ctx.Paths.Tokenize(repo) }], Note = "Maven downloads this again when needed. Select it if you have locally installed artifacts." });
        }
        if (id == "gradle")
        {
            var gh = ctx.Env("GRADLE_USER_HOME") ?? Path.Combine(user, ".gradle");
            if (Directory.Exists(gh))
            {
                data.Add(new() { Id = "config", Label = "Gradle configuration", Kind = DataKind.Settings, Roots = [new() { Path = ctx.Paths.Tokenize(gh), Include = ["/gradle.properties", "/init.gradle", "/init.gradle.kts", "/init.d/**"] }], Note = "gradle.properties is only saved with credentials enabled if it contains a password or token." });
                data.Add(new() { Id = "caches", Label = "Gradle caches", Kind = DataKind.Cache, SelectedByDefault = false, Roots = [new() { Path = ctx.Paths.Tokenize(gh), Include = ["/caches/**", "/wrapper/**"] }], Note = "Gradle downloads these again when needed." });
            }
        }
        if (homes.Count == 0 && data.Count == 0) return;
        if (homes.Count == 0)
        {
            ctx.Items.Add(new AppItem { Id = id, Name = $"{name} configuration", Category = ItemCategory.DevelopmentTools, HandlerId = id, Sources = ["Java detection"], Data = data, Compatibility = Compatibility.DataOnly, Method = InstallMethod.Unknown });
            return;
        }
        foreach (var h in homes)
        {
            var v = version(h) ?? "";
            var item = new AppItem
            {
                Id = homes.Count > 1 ? Text.Slug(id + "-" + v) : id, Name = $"{name} {v}".Trim(), Version = v, Category = ItemCategory.DevelopmentTools, InstallLocation = h,
                ExecutablePath = Path.Combine(h, "bin", script), Method = InstallMethod.Archive, HandlerId = id, Sources = ["Java detection"], InstallDate = ScanContext.CreatedOn(h),
                Runtime = new() { Family = id, Version = v, Major = v, Home = ctx.Paths.Tokenize(h) }, Dependencies = ["java"],
                Notes = [$"{name} is a self-contained folder and is copied as it is."]
            };
            item.Data.Add(new() { Id = "program-folder", Label = $"{name} program folder", Kind = DataKind.ProgramFiles, Roots = [new() { Path = ctx.Paths.Tokenize(h) }] });
            if (h == homes[0]) item.Data.AddRange(data);
            ctx.Items.Add(item);
        }
    }

    private static string? MavenVersion(string home) => Directory.Exists(Path.Combine(home, "lib"))
        ? Directory.EnumerateFiles(Path.Combine(home, "lib"), "maven-core-*.jar").Select(f => Path.GetFileNameWithoutExtension(f)["maven-core-".Length..]).FirstOrDefault() : null;
    private static string? GradleVersion(string home) => Directory.Exists(Path.Combine(home, "lib"))
        ? Directory.EnumerateFiles(Path.Combine(home, "lib"), "gradle-core-*.jar").Select(f => GradleJar().Match(Path.GetFileName(f))).Where(m => m.Success).Select(m => m.Groups[1].Value).FirstOrDefault()
          ?? VersionInName().Match(Path.GetFileName(home)).Value : null;

    public static string Major(string version)
    {
        var p = version.Split('.', '_', '+', '-');
        return p[0] == "1" && p.Length > 1 ? p[1] : p[0];
    }

    [GeneratedRegex(@"\d+(\.\d+)*(_\d+)?")] private static partial Regex VersionInName();
    [GeneratedRegex(@"<localRepository>([^<]+)</localRepository>")] private static partial Regex LocalRepository();
    [GeneratedRegex(@"^gradle-core-(\d[\d.]*)\.jar$")] private static partial Regex GradleJar();
}
