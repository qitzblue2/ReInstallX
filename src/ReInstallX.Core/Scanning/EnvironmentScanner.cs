using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Scanning;

public sealed class EnvironmentScanner : IScanner
{
    public string Name => "Environment variables";

    /// <summary>Variables Windows or the hardware creates. Recorded for reference, never restored.</summary>
    private static readonly HashSet<string> Defaults = new(StringComparer.OrdinalIgnoreCase)
    {
        "ComSpec", "DriverData", "NUMBER_OF_PROCESSORS", "OS", "PATHEXT", "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "PROCESSOR_LEVEL",
        "PROCESSOR_REVISION", "PSModulePath", "TEMP", "TMP", "USERNAME", "windir", "SystemRoot", "SystemDrive", "OneDrive", "OneDriveConsumer",
        "OneDriveCommercial", "ZES_ENABLE_SYSMAN", "POWERSHELL_DISTRIBUTION_CHANNEL", "Path"
    };

    private static readonly string[] Dev =
    [
        "JAVA*", "JDK*", "JRE*", "MAVEN*", "M2*", "MVN*", "GRADLE*", "GRAALVM*", "PYTHON*", "PIP_*", "CONDA*", "VIRTUAL_ENV*", "WORKON_HOME", "NODE*", "NPM*",
        "NVM*", "PNPM*", "YARN*", "BUN*", "DOTNET*", "NUGET*", "ANDROID*", "GO*", "CARGO*", "RUST*", "PHP*", "RUBY*", "GEM_*", "FLUTTER*", "PUB_*", "DOCKER*",
        "CMAKE*", "MINGW*", "MSYS*", "VCPKG*", "GIT_*", "VS*COMNTOOLS", "ChocolateyInstall", "SCOOP*", "JUPYTER*", "UE_*", "UNITY*", "CC", "CXX", "INCLUDE", "LIB"
    ];

    public Task ScanAsync(ScanContext ctx, CancellationToken ct)
    {
        foreach (var scope in new[] { EnvScope.User, EnvScope.Machine })
            foreach (var v in ctx.Platform.Environment.Read(scope))
                ctx.Environment.Add(v with
                {
                    WindowsDefault = Defaults.Contains(v.Name),
                    Development = !v.Name.Equals("Path", StringComparison.OrdinalIgnoreCase) && Glob.Any(v.Name, Dev),
                    Sensitive = SecretDetector.IsSensitiveVariable(v.Name, v.Value)
                });
        return Task.CompletedTask;
    }

    public static List<PathEntry> PathEntries(ScanContext ctx)
    {
        var result = new List<PathEntry>();
        foreach (var v in ctx.Environment.Where(e => e.Name.Equals("Path", StringComparison.OrdinalIgnoreCase)))
        {
            var order = 0;
            foreach (var p in v.Value.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var expanded = ctx.Paths.Expand(System.Environment.ExpandEnvironmentVariables(p.Trim('"')));
                result.Add(new PathEntry(p, v.Scope, order++)
                {
                    WindowsDefault = IsWindowsPath(p, ctx.Paths),
                    Exists = Directory.Exists(expanded)
                });
            }
        }
        return result;
    }

    public static bool IsWindowsPath(string entry, KnownPaths paths)
    {
        var p = entry.Trim('"').Replace("%SystemRoot%", paths.Windows, StringComparison.OrdinalIgnoreCase).Replace("%windir%", paths.Windows, StringComparison.OrdinalIgnoreCase);
        return KnownPaths.IsUnder(p, paths.Windows) || p.TrimEnd('\\').EndsWith(@"\Microsoft\WindowsApps", StringComparison.OrdinalIgnoreCase);
    }
}
