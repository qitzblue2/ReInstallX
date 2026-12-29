using Microsoft.Win32;
using ReInstallX.Core.Abstractions;

namespace ReInstallX.Windows;

public sealed class WindowsRegistry : IRegistry
{
    private static RegistryKey? Open(RegPath p, bool write = false)
    {
        using var root = RegistryKey.OpenBaseKey(p.Hive == RegHive.LocalMachine ? RegistryHive.LocalMachine : RegistryHive.CurrentUser, p.View == RegView.Reg32 ? RegistryView.Registry32 : RegistryView.Registry64);
        try { return write ? root.CreateSubKey(p.Path, true) : root.OpenSubKey(p.Path); }
        catch (Exception e) when (!write && e is System.Security.SecurityException or UnauthorizedAccessException) { return null; }
    }

    public IReadOnlyList<string> SubKeys(RegPath key)
    {
        using var k = Open(key);
        return k?.GetSubKeyNames() ?? [];
    }

    public IReadOnlyDictionary<string, RegValue> Values(RegPath key)
    {
        var r = new Dictionary<string, RegValue>(StringComparer.OrdinalIgnoreCase);
        using var k = Open(key);
        if (k is null) return r;
        foreach (var n in k.GetValueNames())
        {
            var v = k.GetValue(n, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            RegValue? value = (k.GetValueKind(n), v) switch
            {
                (RegistryValueKind.String, string s) => new(RegKind.String, s),
                (RegistryValueKind.ExpandString, string s) => new(RegKind.ExpandString, s),
                (RegistryValueKind.DWord, int i) => new(RegKind.DWord, i.ToString()),
                (RegistryValueKind.QWord, long l) => new(RegKind.QWord, l.ToString()),
                (RegistryValueKind.Binary, byte[] b) => new(RegKind.Binary, Convert.ToBase64String(b)),
                (RegistryValueKind.MultiString, string[] m) => new(RegKind.MultiString, string.Join('\0', m)),
                _ => null
            };
            if (value is not null) r[n] = value;
        }
        return r;
    }

    public void SetValue(RegPath key, string name, RegValue value)
    {
        using var k = Open(key, true) ?? throw new IOException("Registry key could not be opened: " + key);
        switch (value.Kind)
        {
            case RegKind.String: k.SetValue(name, value.Data, RegistryValueKind.String); break;
            case RegKind.ExpandString: k.SetValue(name, value.Data, RegistryValueKind.ExpandString); break;
            case RegKind.DWord: k.SetValue(name, int.Parse(value.Data), RegistryValueKind.DWord); break;
            case RegKind.QWord: k.SetValue(name, long.Parse(value.Data), RegistryValueKind.QWord); break;
            case RegKind.Binary: k.SetValue(name, Convert.FromBase64String(value.Data), RegistryValueKind.Binary); break;
            case RegKind.MultiString: k.SetValue(name, value.Data.Length == 0 ? [] : value.Data.Split('\0'), RegistryValueKind.MultiString); break;
        }
    }
}
