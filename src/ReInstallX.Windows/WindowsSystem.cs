using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Model;

namespace ReInstallX.Windows;

public sealed class WindowsSystemInfo(IRegistry registry) : ISystemInfo
{
    public bool IsAdministrator { get; } = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    public SystemSnapshot Capture()
    {
        var v = registry.Values(new(RegHive.LocalMachine, @"SOFTWARE\Microsoft\Windows NT\CurrentVersion"));
        var bios = registry.Values(new(RegHive.LocalMachine, @"HARDWARE\DESCRIPTION\System\BIOS"));
        var build = Environment.OSVersion.Version.Build;
        var name = v.GetString("ProductName") ?? "Windows";
        // Windows 11 still reports "Windows 10" in this value.
        if (build >= 22000) name = name.Replace("Windows 10", "Windows 11");
        return new SystemSnapshot
        {
            MachineName = Environment.MachineName, WindowsName = name, WindowsVersion = v.GetString("DisplayVersion") ?? "", Build = build,
            Architecture = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(), HardwareModel = $"{bios.GetString("SystemManufacturer")} {bios.GetString("SystemProductName")}".Trim()
        };
    }

    public IReadOnlySet<string> HardwareIds()
    {
        var r = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var root = new RegPath(RegHive.LocalMachine, @"SYSTEM\CurrentControlSet\Enum");
        foreach (var bus in registry.SubKeys(root))
            foreach (var dev in registry.SubKeys(root.Sub(bus)))
                foreach (var inst in registry.SubKeys(root.Sub(bus).Sub(dev)))
                    if (registry.Values(root.Sub(bus).Sub(dev).Sub(inst)).TryGetValue("HardwareID", out var h)) r.UnionWith(h.Data.Split('\0', StringSplitOptions.RemoveEmptyEntries));
        return r;
    }

    public IReadOnlySet<string> RunningProcesses()
    {
        var r = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses()) using (p) r.Add(p.ProcessName);
        return r;
    }
}

public sealed class WindowsEnvironmentStore(IRegistry registry) : IEnvironmentStore
{
    public const string MachineKey = @"SYSTEM\CurrentControlSet\Control\Session Manager\Environment";
    public static RegPath Key(EnvScope s) => s == EnvScope.User ? new(RegHive.CurrentUser, "Environment") : new(RegHive.LocalMachine, MachineKey);

    public IReadOnlyList<EnvVar> Read(EnvScope scope) =>
        registry.Values(Key(scope)).Where(v => v.Value.Kind is RegKind.String or RegKind.ExpandString && v.Key.Length > 0).Select(v => new EnvVar(v.Key, v.Value.Data, scope, v.Value.Kind == RegKind.ExpandString)).ToList();

    public void SetUser(string name, string value, bool expandable) => registry.SetValue(Key(EnvScope.User), name, new(expandable ? RegKind.ExpandString : RegKind.String, value));

    public void NotifyChanged() => SendMessageTimeout(0xffff, 0x1A, 0, "Environment", 2, 2000, out _);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessageTimeout(nint hwnd, uint msg, nint w, string l, uint flags, uint timeout, out nint result);
}

public sealed partial class WindowsDrives : IDriveProvider
{
    public IReadOnlyList<DriveDetails> List()
    {
        var r = new List<DriveDetails>();
        foreach (var d in DriveInfo.GetDrives())
        {
            try
            {
                if (!d.IsReady || d.DriveType is DriveType.CDRom or DriveType.Ram or DriveType.Unknown or DriveType.NoRootDirectory) continue;
                var usb = d.DriveType == DriveType.Removable || d.DriveType == DriveType.Fixed && IsUsb(d.Name[0]);
                r.Add(new(d.RootDirectory.FullName, d.VolumeLabel, d.DriveType switch { DriveType.Removable => "USB drive", DriveType.Network => "Network", _ => usb ? "External drive" : "Internal" }, d.DriveFormat, d.TotalSize, d.AvailableFreeSpace, usb) { Serial = Serial(d.Name) });
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return r;
    }

    private static string? Serial(string root) => GetVolumeInformation(root, 0, 0, out var s, out _, out _, 0, 0) ? s.ToString("X8") : null;

    private static unsafe bool IsUsb(char letter)
    {
        using var h = CreateFile($@"\\.\{letter}:", 0, 3, 0, 3, 0, 0);
        if (h.IsInvalid) return false;
        var query = stackalloc int[3];
        var result = stackalloc byte[1024];
        return DeviceIoControl(h, 0x2D1400 /* IOCTL_STORAGE_QUERY_PROPERTY */, (nint)query, 12, (nint)result, 1024, out var n, 0) && n >= 32 && *(int*)(result + 28) == 7 /* BusTypeUsb */;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [LibraryImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeviceIoControl(SafeFileHandle h, uint code, nint input, int inputSize, nint output, int outputSize, out int returned, nint overlapped);
    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetVolumeInformation(string root, nint name, int nameSize, out uint serial, out uint maxLen, out uint flags, nint fs, int fsSize);
}

/// <summary>Checks Authenticode signatures with WinVerifyTrust, the same check Windows itself uses.</summary>
public sealed unsafe partial class AuthenticodeVerifier : ISignatureVerifier
{
    public SignatureInfo Verify(string file)
    {
        fixed (char* path = file)
        {
            var info = new FileInfoStruct { Size = (uint)sizeof(FileInfoStruct), Path = path };
            var data = new TrustData { Size = (uint)sizeof(TrustData), UiChoice = 2, UnionChoice = 1, File = &info, StateAction = 0, ProviderFlags = 0x1000 /* cache-only URL retrieval */ };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");
            var r = (uint)WinVerifyTrust(-1, &action, &data);
            string? signer = null;
            try
            {
#pragma warning disable SYSLIB0057 // the replacement loader does not read signers from signed files
                using var cert = new System.Security.Cryptography.X509Certificates.X509Certificate2(System.Security.Cryptography.X509Certificates.X509Certificate.CreateFromSignedFile(file));
#pragma warning restore SYSLIB0057
                signer = cert.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false);
            }
            catch (System.Security.Cryptography.CryptographicException) { }
            return new(r == 0 ? SignatureState.Valid : r is 0x800B0100 or 0x800B0003 or 0x800B0001 ? SignatureState.Unsigned : SignatureState.Invalid, signer);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct FileInfoStruct { public uint Size; public char* Path; public nint Handle; public Guid* Subject; }
    [StructLayout(LayoutKind.Sequential)]
    private struct TrustData { public uint Size; public nint Policy, Sip; public uint UiChoice, Revocation, UnionChoice; public FileInfoStruct* File; public uint StateAction; public nint State; public char* Url; public uint ProviderFlags, UiContext; public nint SignatureSettings; }
    [LibraryImport("wintrust.dll")] private static partial int WinVerifyTrust(nint hwnd, Guid* action, TrustData* data);
}

/// <summary>Protects the saved password of a scheduled backup with the user's Windows account (DPAPI).</summary>
public static class WindowsSecret
{
    public static string Protect(string s) => Convert.ToBase64String(System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(s), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
    public static string Unprotect(string s) => System.Text.Encoding.UTF8.GetString(System.Security.Cryptography.ProtectedData.Unprotect(Convert.FromBase64String(s), null, System.Security.Cryptography.DataProtectionScope.CurrentUser));
}
