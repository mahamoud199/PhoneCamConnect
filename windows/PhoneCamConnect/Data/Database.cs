using System.IO;
using Microsoft.Data.Sqlite;

namespace PhoneCamConnect.Data;

public record SavedDevice(string DeviceId, string Name, string LastIp, string LastSeenUtc, bool HasToken);
public record ConnectionEntry(long Id, string DeviceId, string Transport, string Result, string StartedUtc, string? EndedUtc);
public record VideoProfileRow(int Id, string Name, int Width, int Height, int Fps, int BitrateKbps);

public class Database
{
    private const string EmbeddedSchemaSql = """
        CREATE TABLE IF NOT EXISTS Devices (
          DeviceId TEXT PRIMARY KEY, Name TEXT NOT NULL, LastIp TEXT, LastSeenUtc TEXT);
        CREATE TABLE IF NOT EXISTS ConnectionHistory (
          Id INTEGER PRIMARY KEY AUTOINCREMENT, DeviceId TEXT, Transport TEXT,
          Result TEXT, StartedUtc TEXT, EndedUtc TEXT);
        CREATE TABLE IF NOT EXISTS UserSettings (Key TEXT PRIMARY KEY, Value TEXT);
        CREATE TABLE IF NOT EXISTS VideoProfiles (
          Id INTEGER PRIMARY KEY AUTOINCREMENT, Name TEXT, Width INTEGER, Height INTEGER,
          Fps INTEGER, BitrateKbps INTEGER);
        INSERT OR IGNORE INTO VideoProfiles(Id,Name,Width,Height,Fps,BitrateKbps) VALUES
          (1,'Low',640,480,15,800),(2,'Standard',1280,720,30,4000),
          (3,'High',1920,1080,30,8000),(4,'Smooth',1280,720,60,6000);
        CREATE TABLE IF NOT EXISTS PairingTokens (
          DeviceId TEXT PRIMARY KEY, Token TEXT NOT NULL, CreatedUtc TEXT);
        """;

    private readonly string _path;

    public Database(string? customDbPath = null)
    {
        _path = customDbPath ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PhoneCamConnect", "phonecam.db");
    }

    public string DatabasePath => _path;

    private SqliteConnection Open()
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var c = new SqliteConnection($"Data Source={_path}");
        c.Open();
        return c;
    }

    public void Initialize()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        var schemaPath = Path.Combine(AppContext.BaseDirectory, "schema.sql");
        cmd.CommandText = File.Exists(schemaPath) ? File.ReadAllText(schemaPath) : EmbeddedSchemaSql;
        cmd.ExecuteNonQuery();
    }

    public string? GetPairingToken(string deviceId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Token FROM PairingTokens WHERE DeviceId=$id";
        cmd.Parameters.AddWithValue("$id", deviceId);
        return cmd.ExecuteScalar() as string;
    }

    public void SavePairingToken(string deviceId, string token)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO PairingTokens(DeviceId,Token,CreatedUtc) VALUES($id,$t,$now)
            ON CONFLICT(DeviceId) DO UPDATE SET Token=$t, CreatedUtc=$now
            """;
        cmd.Parameters.AddWithValue("$id", deviceId);
        cmd.Parameters.AddWithValue("$t", token);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    public void DeletePairingToken(string deviceId)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM PairingTokens WHERE DeviceId=$id";
        cmd.Parameters.AddWithValue("$id", deviceId);
        cmd.ExecuteNonQuery();
    }

    public long LogConnection(string deviceId, string transport, string result)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO ConnectionHistory(DeviceId,Transport,Result,StartedUtc)
            VALUES($id,$tr,$r,$now);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$id", deviceId);
        cmd.Parameters.AddWithValue("$tr", transport);
        cmd.Parameters.AddWithValue("$r", result);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
        return Convert.ToInt64(cmd.ExecuteScalar());
    }

    public void UpdateConnectionResult(long id, string result, bool ended = false)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        if (ended)
        {
            cmd.CommandText = "UPDATE ConnectionHistory SET Result=$r, EndedUtc=$now WHERE Id=$id";
            cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
        }
        else
        {
            cmd.CommandText = "UPDATE ConnectionHistory SET Result=$r WHERE Id=$id";
        }
        cmd.Parameters.AddWithValue("$r", result);
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public List<ConnectionEntry> GetConnectionHistory(int limit = 40)
    {
        var list = new List<ConnectionEntry>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT Id, DeviceId, Transport, Result, StartedUtc, EndedUtc
            FROM ConnectionHistory ORDER BY Id DESC LIMIT $lim
            """;
        cmd.Parameters.AddWithValue("$lim", limit);
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new ConnectionEntry(
                r.GetInt64(0),
                r.IsDBNull(1) ? "" : r.GetString(1),
                r.IsDBNull(2) ? "" : r.GetString(2),
                r.IsDBNull(3) ? "" : r.GetString(3),
                r.IsDBNull(4) ? "" : r.GetString(4),
                r.IsDBNull(5) ? null : r.GetString(5)));
        }
        return list;
    }

    public void ClearConnectionHistory()
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM ConnectionHistory";
        cmd.ExecuteNonQuery();
    }

    public void UpsertDevice(string deviceId, string name, string ip)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Devices(DeviceId,Name,LastIp,LastSeenUtc) VALUES($id,$n,$ip,$now)
            ON CONFLICT(DeviceId) DO UPDATE SET Name=$n, LastIp=$ip, LastSeenUtc=$now
            """;
        cmd.Parameters.AddWithValue("$id", deviceId);
        cmd.Parameters.AddWithValue("$n", name);
        cmd.Parameters.AddWithValue("$ip", ip);
        cmd.Parameters.AddWithValue("$now", DateTime.UtcNow.ToString("o"));
        cmd.ExecuteNonQuery();
    }

    public List<SavedDevice> GetDevices()
    {
        var list = new List<SavedDevice>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            SELECT d.DeviceId, d.Name, d.LastIp, d.LastSeenUtc,
                   CASE WHEN p.Token IS NOT NULL THEN 1 ELSE 0 END AS HasToken
            FROM Devices d
            LEFT JOIN PairingTokens p ON p.DeviceId = d.DeviceId
            ORDER BY d.LastSeenUtc DESC
            """;
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new SavedDevice(
                r.GetString(0),
                r.GetString(1),
                r.IsDBNull(2) ? "" : r.GetString(2),
                r.IsDBNull(3) ? "" : r.GetString(3),
                r.GetInt32(4) == 1));
        }
        return list;
    }

    public void DeleteDevice(string deviceId)
    {
        using var c = Open();
        using var tx = c.BeginTransaction();
        using (var cmd1 = c.CreateCommand())
        {
            cmd1.Transaction = tx;
            cmd1.CommandText = "DELETE FROM PairingTokens WHERE DeviceId=$id";
            cmd1.Parameters.AddWithValue("$id", deviceId);
            cmd1.ExecuteNonQuery();
        }
        using (var cmd2 = c.CreateCommand())
        {
            cmd2.Transaction = tx;
            cmd2.CommandText = "DELETE FROM Devices WHERE DeviceId=$id";
            cmd2.Parameters.AddWithValue("$id", deviceId);
            cmd2.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public string? GetSetting(string key, string? defaultValue = null)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Value FROM UserSettings WHERE Key=$k";
        cmd.Parameters.AddWithValue("$k", key);
        return cmd.ExecuteScalar() as string ?? defaultValue;
    }

    public void SetSetting(string key, string value)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO UserSettings(Key,Value) VALUES($k,$v)
            ON CONFLICT(Key) DO UPDATE SET Value=$v
            """;
        cmd.Parameters.AddWithValue("$k", key);
        cmd.Parameters.AddWithValue("$v", value);
        cmd.ExecuteNonQuery();
    }

    public List<VideoProfileRow> GetVideoProfiles()
    {
        var list = new List<VideoProfileRow>();
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT Id, Name, Width, Height, Fps, BitrateKbps FROM VideoProfiles ORDER BY Id";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            list.Add(new VideoProfileRow(
                r.GetInt32(0), r.GetString(1), r.GetInt32(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5)));
        }
        return list;
    }

    public int SaveVideoProfile(string name, int width, int height, int fps, int bitrateKbps)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = """
            INSERT INTO VideoProfiles(Name, Width, Height, Fps, BitrateKbps)
            VALUES($n, $w, $h, $fps, $kbps);
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$n", name.Trim());
        cmd.Parameters.AddWithValue("$w", Math.Clamp(width, 320, 1920) & ~1);
        cmd.Parameters.AddWithValue("$h", Math.Clamp(height, 240, 1080) & ~1);
        cmd.Parameters.AddWithValue("$fps", fps is 15 or 24 or 30 or 60 ? fps : 30);
        cmd.Parameters.AddWithValue("$kbps", Math.Clamp(bitrateKbps, 200, 30000));
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    public void DeleteVideoProfile(int id)
    {
        using var c = Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "DELETE FROM VideoProfiles WHERE Id=$id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }
}
