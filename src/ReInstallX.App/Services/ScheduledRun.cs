using System.IO;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Scanning;
using ReInstallX.Windows;

namespace ReInstallX.App.Services;

/// <summary>The scheduled backup: no window, result recorded for the dashboard.</summary>
internal static class ScheduledRun
{
    public static async Task<int> RunAsync(AppServices s)
    {
        var plan = s.Settings.Schedule;
        string result; var code = 1;
        try
        {
            var drive = s.Platform.Drives.List().FirstOrDefault(d => d.Serial is not null && d.Serial == plan.DriveSerial);
            var destination = drive is null ? plan.DriveSerial is null ? plan.Destination : null : Path.Combine(drive.Root, plan.Destination.Length > 3 && plan.Destination[1] == ':' ? plan.Destination[3..] : "");
            if (destination is null || !Directory.Exists(destination)) result = "The backup drive was not connected.";
            else if (s.Selection.Items.Count == 0) result = "Nothing is selected for backup.";
            else
            {
                var scan = await s.RunScanAsync(new Progress<ScanProgress>(), default);
                var o = s.BackupOptions(destination, plan.ProtectedPassword is null ? null : WindowsSecret.Unprotect(plan.ProtectedPassword), false);
                var r = await new BackupEngine(s.Platform, s.Handlers).RunAsync(scan, s.Selection.Items, o);
                s.RecordBackup(r);
                result = $"Completed. {r.Summary.Files} files, {Core.Util.Text.Size(r.Summary.AddedBytes)} new.";
                code = 0;
            }
        }
        catch (Exception e) { result = "Failed: " + e.Message; }
        plan.LastResult = $"{DateTime.Now:g}: {result}";
        s.SaveSettings();
        return code;
    }
}
