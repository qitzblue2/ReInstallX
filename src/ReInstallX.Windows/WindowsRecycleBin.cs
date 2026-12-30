using System.Runtime.InteropServices;
using ReInstallX.Core.Abstractions;

namespace ReInstallX.Windows;

public sealed class WindowsRecycleBin : IRecycleBin
{
    public (long Bytes, long Count) Measure()
    {
        var i = new Info { Size = Marshal.SizeOf<Info>() };
        return SHQueryRecycleBin(null, ref i) == 0 ? (i.Bytes, i.Count) : (0, 0);
    }

    public void Empty()
    {
        const int noConfirmation = 1, noProgress = 2, noSound = 4;
        var hr = SHEmptyRecycleBin(0, null, noConfirmation | noProgress | noSound);
        if (hr != 0 && Measure().Count > 0) throw new IOException($"Windows could not empty the Recycle Bin (0x{hr:X8}).");
    }

    public bool Recycle(string file)
    {
        const uint delete = 3;
        const ushort silent = 4, noConfirmation = 0x10, allowUndo = 0x40, noErrorWindow = 0x400, warnIfPermanent = 0x4000;
        var op = new Operation { Function = delete, From = Path.GetFullPath(file) + "\0", Flags = silent | noConfirmation | allowUndo | noErrorWindow | warnIfPermanent };
        return SHFileOperation(ref op) == 0 && !op.Aborted && !File.Exists(file);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Info { public int Size; public long Bytes, Count; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Operation
    {
        public nint Window; public uint Function;
        [MarshalAs(UnmanagedType.LPWStr)] public string From;
        [MarshalAs(UnmanagedType.LPWStr)] public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)] public bool Aborted;
        public nint Mappings;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Title;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHQueryRecycleBin(string? root, ref Info info);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHEmptyRecycleBin(nint window, string? root, int flags);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern int SHFileOperation(ref Operation op);
}
