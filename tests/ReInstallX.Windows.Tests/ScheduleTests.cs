using System.Xml.Linq;
using ReInstallX.Core.Storage;

namespace ReInstallX.Windows.Tests;

public class ScheduleTests
{
    [Theory]
    [InlineData(true, "ScheduleByWeek")] [InlineData(false, "ScheduleByDay")]
    public void The_task_runs_as_the_user_without_elevation(bool weekly, string kind)
    {
        var x = XDocument.Parse(BackupSchedule.Xml(new() { Enabled = true, Weekly = weekly, Time = "18:30" }, @"C:\A & B\ReInstallX.exe", "S-1-5-21-1", new(2026, 3, 4)));
        string V(string n) => x.Descendants().Single(e => e.Name.LocalName == n).Value;
        Assert.Contains(x.Descendants(), e => e.Name.LocalName == kind);
        Assert.Equal(("2026-03-04T18:30:00", @"C:\A & B\ReInstallX.exe", "--scheduled-backup", "LeastPrivilege"), (V("StartBoundary"), V("Command"), V("Arguments"), V("RunLevel")));
    }

    /// <summary>Uses the real Task Scheduler, so only on the build machine: it would replace a developer's own schedule.</summary>
    [Fact]
    public async Task Windows_accepts_and_removes_the_task()
    {
        if (Environment.GetEnvironmentVariable("RIX_E2E") != "1") return;
        var run = WindowsPlatform.Create().Processes;
        var exe = Path.Combine(Environment.SystemDirectory, "whoami.exe");
        try
        {
            await BackupSchedule.ApplyAsync(new() { Enabled = true, Day = DayOfWeek.Wednesday, Time = "03:10" }, exe, run);
            Assert.True(await BackupSchedule.ExistsAsync(run));
        }
        finally { await BackupSchedule.ApplyAsync(new() { Enabled = false }, exe, run); }
        Assert.False(await BackupSchedule.ExistsAsync(run));
    }
}
