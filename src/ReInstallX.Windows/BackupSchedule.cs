using System.Security;
using System.Security.Principal;
using ReInstallX.Core.Abstractions;
using ReInstallX.Core.Storage;

namespace ReInstallX.Windows;

/// <summary>Registers the optional scheduled backup with Windows Task Scheduler, for the current user only.</summary>
public static class BackupSchedule
{
    public const string TaskName = "ReInstallX scheduled backup", Switch = "--scheduled-backup";

    public static string Xml(ScheduleSettings s, string exe, string user, DateTime today) => $"""
        <?xml version="1.0" encoding="UTF-16"?>
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo><Description>Backs up the applications and data selected in ReInstallX.</Description></RegistrationInfo>
          <Triggers><CalendarTrigger>
            <StartBoundary>{today:yyyy-MM-dd}T{TimeOnly.Parse(s.Time, System.Globalization.CultureInfo.InvariantCulture):HH:mm:ss}</StartBoundary><Enabled>true</Enabled>
            {(s.Weekly ? $"<ScheduleByWeek><DaysOfWeek><{s.Day} /></DaysOfWeek><WeeksInterval>1</WeeksInterval></ScheduleByWeek>" : "<ScheduleByDay><DaysInterval>1</DaysInterval></ScheduleByDay>")}
          </CalendarTrigger></Triggers>
          <Principals><Principal id="Author"><UserId>{SecurityElement.Escape(user)}</UserId><LogonType>InteractiveToken</LogonType><RunLevel>LeastPrivilege</RunLevel></Principal></Principals>
          <Settings><MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy><DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries><StartWhenAvailable>true</StartWhenAvailable><ExecutionTimeLimit>PT12H</ExecutionTimeLimit></Settings>
          <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(exe)}</Command><Arguments>{Switch}</Arguments></Exec></Actions>
        </Task>
        """;

    public static async Task ApplyAsync(ScheduleSettings s, string exe, IProcessRunner run)
    {
        var schtasks = Path.Combine(Environment.SystemDirectory, "schtasks.exe");
        if (!s.Enabled) { await run.RunAsync(new() { File = schtasks, Args = ["/Delete", "/TN", TaskName, "/F"] }); return; }
        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, Xml(s, exe, WindowsIdentity.GetCurrent().User!.Value, DateTime.Today), System.Text.Encoding.Unicode);
            var r = await run.RunAsync(new() { File = schtasks, Args = ["/Create", "/TN", TaskName, "/XML", file, "/F"] });
            if (!r.Ok) throw new IOException("Windows did not accept the schedule: " + (r.Error + r.Output).Trim());
        }
        finally { File.Delete(file); }
    }

    public static async Task<bool> ExistsAsync(IProcessRunner run) => (await run.RunAsync(new() { File = Path.Combine(Environment.SystemDirectory, "schtasks.exe"), Args = ["/Query", "/TN", TaskName] })).Ok;
}
