using System.Runtime.InteropServices;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Util;

namespace ReInstallX.Windows;

public static class WindowsPlatform
{
    public static Platform Create()
    {
        var registry = new WindowsRegistry();
        var processes = new WindowsProcessRunner(registry);
        var system = new WindowsSystemInfo(registry);
        var env = new WindowsEnvironmentStore(registry);
        return new Platform
        {
            Registry = registry, Processes = processes, System = system, Environment = env, Signatures = new AuthenticodeVerifier(), Drives = new WindowsDrives(), RecycleBin = new WindowsRecycleBin(),
            Elevated = new ElevatedOperations(system, processes), Paths = KnownFolders()
        };
    }

    public static KnownPaths KnownFolders()
    {
        static string F(Environment.SpecialFolder f) => Environment.GetFolderPath(f);
        return new KnownPaths(new Dictionary<string, string>
        {
            ["APPDATA"] = F(Environment.SpecialFolder.ApplicationData), ["LOCALAPPDATA"] = F(Environment.SpecialFolder.LocalApplicationData), ["PROGRAMDATA"] = F(Environment.SpecialFolder.CommonApplicationData),
            ["USERPROFILE"] = F(Environment.SpecialFolder.UserProfile), ["PROGRAMFILES"] = F(Environment.SpecialFolder.ProgramFiles), ["PROGRAMFILES(X86)"] = F(Environment.SpecialFolder.ProgramFilesX86),
            ["WINDIR"] = F(Environment.SpecialFolder.Windows), ["DOCUMENTS"] = F(Environment.SpecialFolder.MyDocuments), ["DESKTOP"] = F(Environment.SpecialFolder.DesktopDirectory),
            ["PICTURES"] = F(Environment.SpecialFolder.MyPictures), ["MUSIC"] = F(Environment.SpecialFolder.MyMusic), ["VIDEOS"] = F(Environment.SpecialFolder.MyVideos),
            ["PUBLIC"] = Environment.GetEnvironmentVariable("PUBLIC") ?? @"C:\Users\Public",
            ["DOWNLOADS"] = Known(new("374DE290-123F-4565-9164-39C4925E467B")), ["SAVEDGAMES"] = Known(new("4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4"))
        });
    }

    private static string Known(Guid id)
    {
        try
        {
            var hr = SHGetKnownFolderPath(id, 0x4000 /* don't verify */, 0, out var p);
            try { return hr == 0 ? Marshal.PtrToStringUni(p) ?? "" : ""; } finally { Marshal.FreeCoTaskMem(p); }
        }
        catch (EntryPointNotFoundException) { return ""; }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, nint token, out nint path);
}
