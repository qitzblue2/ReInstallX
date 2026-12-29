using System.Text.Json;
using Microsoft.Data.Sqlite;
using ReInstallX.Core.Backup;
using ReInstallX.Core.Model;
using ReInstallX.Core.Util;

namespace ReInstallX.Core.Storage;

public sealed class BackupHistoryEntry
{
    public string BackupId { get; set; } = "";
    public string SnapshotId { get; set; } = "";
    public string Folder { get; set; } = "";
    public string? DriveSerial { get; set; }
    public string DriveName { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public bool Encrypted { get; set; }
    public SnapshotSummary Summary { get; set; } = new();
}

/// <summary>This PC's own data: the last scan, settings and the list of backups that were made. Not part of a backup.</summary>
public sealed class LocalDatabase
{
    private readonly string _connection;

    public LocalDatabase(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        _connection = new SqliteConnectionStringBuilder { DataSource = file }.ToString();
        try { Create(); }
        catch (SqliteException e) when (e.SqliteErrorCode is 11 or 26) // damaged, or not a database
        {
            // Nothing here is irreplaceable; keep the damaged file for reference and start again.
            SqliteConnection.ClearAllPools();
            File.Move(file, file + ".damaged", true);
            Create();
        }
    }

    private void Create() => Run("""
        PRAGMA journal_mode=WAL;
        CREATE TABLE IF NOT EXISTS setting(key TEXT PRIMARY KEY, json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS scan(id INTEGER PRIMARY KEY, completed TEXT NOT NULL, json TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS backup(snapshot TEXT PRIMARY KEY, created TEXT NOT NULL, json TEXT NOT NULL);
        """);

    public T? Get<T>(string key) => Query("SELECT json FROM setting WHERE key=$a", key).Select(j => JsonSerializer.Deserialize<T>(j, Text.Json)).FirstOrDefault();
    public void Set<T>(string key, T value) => Run("INSERT INTO setting VALUES($a,$b) ON CONFLICT(key) DO UPDATE SET json=$b", key, JsonSerializer.Serialize(value, Text.Json));

    public void SaveScan(ScanResult r)
    {
        // Values of variables that look like secrets are not kept on disk.
        var copy = new ScanResult { CompletedUtc = r.CompletedUtc, System = r.System, Items = r.Items, PathEntries = r.PathEntries, Warnings = r.Warnings, Environment = r.Environment.Select(e => e.Sensitive ? e with { Value = "" } : e).ToList() };
        Run("INSERT INTO scan(completed,json) VALUES($a,$b)", r.CompletedUtc.ToString("O"), JsonSerializer.Serialize(copy, Text.Json));
        Run("DELETE FROM scan WHERE id NOT IN (SELECT id FROM scan ORDER BY id DESC LIMIT 3)");
    }

    public ScanResult? LastScan()
    {
        try { return Query("SELECT json FROM scan ORDER BY id DESC LIMIT 1").Select(j => JsonSerializer.Deserialize<ScanResult>(j, Text.Json)).FirstOrDefault(); }
        catch (JsonException) { return null; }
    }

    public void AddBackup(BackupHistoryEntry e) => Run("INSERT OR REPLACE INTO backup VALUES($c,$a,$b)", e.CreatedUtc.ToString("O"), JsonSerializer.Serialize(e, Text.Json), e.SnapshotId);
    public void RemoveBackup(string snapshot) => Run("DELETE FROM backup WHERE snapshot=$a", snapshot);
    public List<BackupHistoryEntry> Backups() => Query("SELECT json FROM backup ORDER BY created DESC").Select(j => JsonSerializer.Deserialize<BackupHistoryEntry>(j, Text.Json)!).ToList();

    private void Run(string sql, params string[] args)
    {
        using var c = new SqliteConnection(_connection);
        c.Open();
        using var cmd = Command(c, sql, args);
        cmd.ExecuteNonQuery();
    }

    private List<string> Query(string sql, params string[] args)
    {
        using var c = new SqliteConnection(_connection);
        c.Open();
        using var cmd = Command(c, sql, args);
        using var r = cmd.ExecuteReader();
        var l = new List<string>();
        while (r.Read()) l.Add(r.GetString(0));
        return l;
    }

    private static SqliteCommand Command(SqliteConnection c, string sql, string[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        for (var i = 0; i < args.Length; i++) cmd.Parameters.AddWithValue("$" + (char)('a' + i), args[i]);
        return cmd;
    }
}
