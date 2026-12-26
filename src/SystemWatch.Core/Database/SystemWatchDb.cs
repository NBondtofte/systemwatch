using Microsoft.Data.Sqlite;
using SystemWatch.Shared.Models;

namespace SystemWatch.Core.Database;

public class SystemWatchDb
{
    private readonly string _connectionString;

    public SystemWatchDb(string dbPath)
    {
        _connectionString = $"Data Source={dbPath}";
        Initialize();
    }

    private void Initialize()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS Machines (
                AgentId TEXT PRIMARY KEY,
                Hostname TEXT NOT NULL,
                OsType TEXT NOT NULL,
                OsVersion TEXT,
                IpAddress TEXT,
                AgentVersion TEXT,
                LastSeen TEXT NOT NULL
            );

            CREATE TABLE IF NOT EXISTS Software (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                AgentId TEXT NOT NULL,
                Name TEXT NOT NULL,
                Version TEXT,
                Publisher TEXT,
                InstallDate TEXT,
                FOREIGN KEY (AgentId) REFERENCES Machines(AgentId)
            );

            CREATE TABLE IF NOT EXISTS OsUpdates (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                AgentId TEXT NOT NULL,
                UpdateId TEXT NOT NULL,
                Title TEXT,
                Severity TEXT,
                KbArticle TEXT,
                InstallState TEXT DEFAULT 'Missing',
                FOREIGN KEY (AgentId) REFERENCES Machines(AgentId)
            );

            CREATE TABLE IF NOT EXISTS OtelCollectors (
                AgentId TEXT PRIMARY KEY,
                IsInstalled INTEGER NOT NULL DEFAULT 0,
                Version TEXT,
                ConfigPath TEXT,
                ConfigContent TEXT,
                ServiceStatus TEXT,
                FOREIGN KEY (AgentId) REFERENCES Machines(AgentId)
            );

            CREATE TABLE IF NOT EXISTS Commands (
                CommandId TEXT PRIMARY KEY,
                AgentId TEXT NOT NULL,
                CommandType TEXT NOT NULL,
                Payload TEXT,
                Status TEXT NOT NULL DEFAULT 'Pending',
                Output TEXT,
                Error TEXT,
                CreatedAt TEXT NOT NULL,
                FOREIGN KEY (AgentId) REFERENCES Machines(AgentId)
            );
            """;
        cmd.ExecuteNonQuery();

        var createTp = conn.CreateCommand();
        createTp.CommandText = """
            CREATE TABLE IF NOT EXISTS ThirdPartyUpdates (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                AgentId TEXT NOT NULL,
                AppName TEXT NOT NULL,
                AppId TEXT,
                CurrentVersion TEXT,
                AvailableVersion TEXT,
                Source TEXT,
                FOREIGN KEY (AgentId) REFERENCES Machines(AgentId)
            );
            """;
        createTp.ExecuteNonQuery();

        try
        {
            var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Machines ADD COLUMN RebootPending INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }
        catch { }

        try
        {
            var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE OsUpdates ADD COLUMN InstallState TEXT DEFAULT 'Missing'";
            alter.ExecuteNonQuery();
        }
        catch { }

        try
        {
            var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Machines ADD COLUMN WingetAvailable INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }
        catch { }

        try
        {
            var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Machines ADD COLUMN CredentialId INTEGER";
            alter.ExecuteNonQuery();
        }
        catch { }

        try
        {
            var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Credentials ADD COLUMN SshKeyPath TEXT NOT NULL DEFAULT ''";
            alter.ExecuteNonQuery();
        }
        catch { }

        var createSettings = conn.CreateCommand();
        createSettings.CommandText = """
            CREATE TABLE IF NOT EXISTS Settings (
                Key TEXT PRIMARY KEY,
                Value TEXT NOT NULL
            );
            """;
        createSettings.ExecuteNonQuery();

        var createCreds = conn.CreateCommand();
        createCreds.CommandText = """
            CREATE TABLE IF NOT EXISTS Credentials (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                Name TEXT NOT NULL,
                Username TEXT NOT NULL,
                Password TEXT NOT NULL DEFAULT '',
                SshKeyPath TEXT NOT NULL DEFAULT '',
                Type TEXT NOT NULL DEFAULT 'Windows'
            );
            """;
        createCreds.ExecuteNonQuery();

        var createDocker = conn.CreateCommand();
        createDocker.CommandText = """
            CREATE TABLE IF NOT EXISTS DockerImages (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                AgentId TEXT NOT NULL,
                Repository TEXT NOT NULL,
                Tag TEXT NOT NULL DEFAULT 'latest',
                ImageId TEXT,
                Digest TEXT,
                Created TEXT,
                Size TEXT,
                FOREIGN KEY (AgentId) REFERENCES Machines(AgentId)
            );
            CREATE TABLE IF NOT EXISTS DockerContainers (
                Id INTEGER PRIMARY KEY AUTOINCREMENT,
                AgentId TEXT NOT NULL,
                ContainerId TEXT NOT NULL,
                Name TEXT NOT NULL,
                Image TEXT NOT NULL,
                Status TEXT,
                Ports TEXT,
                Created TEXT,
                FOREIGN KEY (AgentId) REFERENCES Machines(AgentId)
            );
            """;
        createDocker.ExecuteNonQuery();

        try
        {
            var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Machines ADD COLUMN DockerInstalled INTEGER NOT NULL DEFAULT 0";
            alter.ExecuteNonQuery();
        }
        catch { }

        try
        {
            var alter = conn.CreateCommand();
            alter.CommandText = "ALTER TABLE Machines ADD COLUMN DockerVersion TEXT NOT NULL DEFAULT ''";
            alter.ExecuteNonQuery();
        }
        catch { }
    }

    public void AddCredential(StoredCredential cred)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO Credentials (Name, Username, Password, SshKeyPath, Type) VALUES ($name, $user, $pass, $key, $type)";
        cmd.Parameters.AddWithValue("$name", cred.Name);
        cmd.Parameters.AddWithValue("$user", cred.Username);
        cmd.Parameters.AddWithValue("$pass", cred.Password);
        cmd.Parameters.AddWithValue("$key", cred.SshKeyPath);
        cmd.Parameters.AddWithValue("$type", cred.Type);
        cmd.ExecuteNonQuery();
    }

    public void DeleteCredential(int id)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM Credentials WHERE Id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.ExecuteNonQuery();
    }

    public void SetMachineCredential(string agentId, int? credentialId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Machines SET CredentialId = $credId WHERE AgentId = $id";
        cmd.Parameters.AddWithValue("$id", agentId);
        cmd.Parameters.AddWithValue("$credId", credentialId.HasValue ? credentialId.Value : DBNull.Value);
        cmd.ExecuteNonQuery();
    }

    public void UpdateCredentialPassword(int id, string newPassword)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Credentials SET Password = $password WHERE Id = $id";
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$password", newPassword);
        cmd.ExecuteNonQuery();
    }

    public List<StoredCredential> GetCredentials()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Name, Username, Password, Type, SshKeyPath FROM Credentials ORDER BY Name";
        var result = new List<StoredCredential>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            result.Add(new StoredCredential
            {
                Id = reader.GetInt32(0),
                Name = reader.GetString(1),
                Username = reader.GetString(2),
                Password = reader.GetString(3),
                Type = reader.GetString(4),
                SshKeyPath = reader.FieldCount > 5 && !reader.IsDBNull(5) ? reader.GetString(5) : ""
            });
        }
        return result;
    }

    public void SetSetting(string key, string value)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT INTO Settings (Key, Value) VALUES ($key, $val) ON CONFLICT(Key) DO UPDATE SET Value = $val";
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$val", value);
        cmd.ExecuteNonQuery();
    }

    public string? GetSetting(string key)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Value FROM Settings WHERE Key = $key";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }

    public (string version, string url) GetLatestAgentUpdate()
    {
        var version = GetSetting("LatestAgentVersion") ?? "";
        var url = GetSetting("AgentUpdateUrl") ?? "";
        return (version, url);
    }

    public void SetLatestAgentUpdate(string version, string url)
    {
        SetSetting("LatestAgentVersion", version);
        SetSetting("AgentUpdateUrl", url);
    }

    public void SetLatestAgentUpdateLinux(string url)
    {
        SetSetting("AgentUpdateUrlLinux", url);
    }

    public string GetAgentUpdateUrl(string agentId)
    {
        var machine = GetAllMachines().FirstOrDefault(m => m.AgentId == agentId);
        var isLinux = machine?.OsType?.Contains("Linux", StringComparison.OrdinalIgnoreCase) == true;
        return GetSetting(isLinux ? "AgentUpdateUrlLinux" : "AgentUpdateUrl") ?? "";
    }

    public void UpsertMachine(MachineInfo machine)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Machines (AgentId, Hostname, OsType, OsVersion, IpAddress, AgentVersion, LastSeen)
            VALUES ($id, $host, $os, $ver, $ip, $aver, $seen)
            ON CONFLICT(AgentId) DO UPDATE SET
                Hostname = $host, OsType = $os, OsVersion = $ver,
                IpAddress = $ip, AgentVersion = $aver, LastSeen = $seen
            """;
        cmd.Parameters.AddWithValue("$id", machine.AgentId);
        cmd.Parameters.AddWithValue("$host", machine.Hostname);
        cmd.Parameters.AddWithValue("$os", machine.OsType);
        cmd.Parameters.AddWithValue("$ver", machine.OsVersion);
        cmd.Parameters.AddWithValue("$ip", machine.IpAddress);
        cmd.Parameters.AddWithValue("$aver", machine.AgentVersion);
        cmd.Parameters.AddWithValue("$seen", machine.LastSeen.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public void UpdateLastSeen(string agentId, bool rebootPending = false)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Machines SET LastSeen = $seen, RebootPending = $reboot WHERE AgentId = $id";
        cmd.Parameters.AddWithValue("$seen", DateTime.UtcNow.ToString("O"));
        cmd.Parameters.AddWithValue("$reboot", rebootPending ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", agentId);
        cmd.ExecuteNonQuery();

        // Complete any running restart/shutdown commands for this agent
        var completeCmd = conn.CreateCommand();
        completeCmd.CommandText = """
            UPDATE Commands SET Status = 'Completed', Output = 'Machine restarted successfully'
            WHERE AgentId = $id AND Status = 'Running' AND CommandType IN ('restart_machine', 'shutdown_machine')
            """;
        completeCmd.Parameters.AddWithValue("$id", agentId);
        completeCmd.ExecuteNonQuery();
    }

    public MachineInfo? GetMachineByHostname(string hostname)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT AgentId, Hostname, OsType, OsVersion, IpAddress, AgentVersion, LastSeen FROM Machines WHERE Hostname = $host LIMIT 1";
        cmd.Parameters.AddWithValue("$host", hostname);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new MachineInfo
        {
            AgentId = reader.GetString(0),
            Hostname = reader.GetString(1),
            OsType = reader.GetString(2),
            OsVersion = reader.IsDBNull(3) ? "" : reader.GetString(3),
            IpAddress = reader.IsDBNull(4) ? "" : reader.GetString(4),
            AgentVersion = reader.IsDBNull(5) ? "" : reader.GetString(5),
            LastSeen = DateTime.Parse(reader.GetString(6))
        };
    }

    public List<MachineInfo> GetAllMachines()
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = @"SELECT m.AgentId, m.Hostname, m.OsType, m.OsVersion, m.IpAddress, m.AgentVersion, m.LastSeen, m.RebootPending, m.WingetAvailable, m.CredentialId, c.Name, m.DockerInstalled, m.DockerVersion
            FROM Machines m LEFT JOIN Credentials c ON m.CredentialId = c.Id";

        var machines = new List<MachineInfo>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var machine = new MachineInfo
            {
                AgentId = reader.GetString(0),
                Hostname = reader.GetString(1),
                OsType = reader.GetString(2),
                OsVersion = reader.IsDBNull(3) ? "" : reader.GetString(3),
                IpAddress = reader.IsDBNull(4) ? "" : reader.GetString(4),
                AgentVersion = reader.IsDBNull(5) ? "" : reader.GetString(5),
                LastSeen = DateTime.Parse(reader.GetString(6)),
                RebootPending = !reader.IsDBNull(7) && reader.GetInt32(7) == 1,
                WingetAvailable = reader.FieldCount > 8 && !reader.IsDBNull(8) && reader.GetInt32(8) == 1,
                CredentialId = reader.FieldCount > 9 && !reader.IsDBNull(9) ? reader.GetInt32(9) : null,
                CredentialName = reader.FieldCount > 10 && !reader.IsDBNull(10) ? reader.GetString(10) : "",
                DockerInstalled = reader.FieldCount > 11 && !reader.IsDBNull(11) && reader.GetInt32(11) == 1,
                DockerVersion = reader.FieldCount > 12 && !reader.IsDBNull(12) ? reader.GetString(12) : ""
            };
            var timeSinceLastSeen = DateTime.UtcNow - machine.LastSeen;
            machine.Status = timeSinceLastSeen.TotalMinutes < 5 ? MachineStatus.Online : MachineStatus.Offline;
            machines.Add(machine);
        }
        return machines;
    }

    public void ReplaceSoftware(string agentId, List<SoftwareInfo> software)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();

        var deleteCmd = conn.CreateCommand();
        deleteCmd.CommandText = "DELETE FROM Software WHERE AgentId = $id";
        deleteCmd.Parameters.AddWithValue("$id", agentId);
        deleteCmd.ExecuteNonQuery();

        foreach (var sw in software)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Software (AgentId, Name, Version, Publisher, InstallDate)
                VALUES ($id, $name, $ver, $pub, $date)
                """;
            cmd.Parameters.AddWithValue("$id", agentId);
            cmd.Parameters.AddWithValue("$name", sw.Name);
            cmd.Parameters.AddWithValue("$ver", sw.Version);
            cmd.Parameters.AddWithValue("$pub", sw.Publisher);
            cmd.Parameters.AddWithValue("$date", sw.InstallDate);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public List<SoftwareInfo> GetSoftware(string agentId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Name, Version, Publisher, InstallDate FROM Software WHERE AgentId = $id";
        cmd.Parameters.AddWithValue("$id", agentId);

        var list = new List<SoftwareInfo>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new SoftwareInfo
            {
                Name = reader.GetString(0),
                Version = reader.IsDBNull(1) ? "" : reader.GetString(1),
                Publisher = reader.IsDBNull(2) ? "" : reader.GetString(2),
                InstallDate = reader.IsDBNull(3) ? "" : reader.GetString(3)
            });
        }
        return list;
    }

    public void ReplaceOsUpdates(string agentId, List<UpdateInfo> updates)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();

        var deleteCmd = conn.CreateCommand();
        deleteCmd.CommandText = "DELETE FROM OsUpdates WHERE AgentId = $id";
        deleteCmd.Parameters.AddWithValue("$id", agentId);
        deleteCmd.ExecuteNonQuery();

        foreach (var u in updates)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO OsUpdates (AgentId, UpdateId, Title, Severity, KbArticle, InstallState)
                VALUES ($id, $uid, $title, $sev, $kb, $state)
                """;
            cmd.Parameters.AddWithValue("$id", agentId);
            cmd.Parameters.AddWithValue("$uid", u.UpdateId);
            cmd.Parameters.AddWithValue("$title", u.Title);
            cmd.Parameters.AddWithValue("$sev", u.Severity);
            cmd.Parameters.AddWithValue("$kb", u.KbArticle);
            cmd.Parameters.AddWithValue("$state", u.InstallState);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public List<UpdateInfo> GetOsUpdates(string agentId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT UpdateId, Title, Severity, KbArticle, InstallState FROM OsUpdates WHERE AgentId = $id";
        cmd.Parameters.AddWithValue("$id", agentId);

        var list = new List<UpdateInfo>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new UpdateInfo
            {
                UpdateId = reader.GetString(0),
                Title = reader.IsDBNull(1) ? "" : reader.GetString(1),
                Severity = reader.IsDBNull(2) ? "" : reader.GetString(2),
                KbArticle = reader.IsDBNull(3) ? "" : reader.GetString(3),
                InstallState = reader.IsDBNull(4) ? "Missing" : reader.GetString(4)
            });
        }
        return list;
    }

    public void SetWingetAvailable(string agentId, bool available)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE Machines SET WingetAvailable = $val WHERE AgentId = $id";
        cmd.Parameters.AddWithValue("$val", available ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", agentId);
        cmd.ExecuteNonQuery();
    }

    public void ReplaceThirdPartyUpdates(string agentId, List<ThirdPartyUpdateInfo> updates)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();

        var deleteCmd = conn.CreateCommand();
        deleteCmd.CommandText = "DELETE FROM ThirdPartyUpdates WHERE AgentId = $id";
        deleteCmd.Parameters.AddWithValue("$id", agentId);
        deleteCmd.ExecuteNonQuery();

        foreach (var u in updates)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO ThirdPartyUpdates (AgentId, AppName, AppId, CurrentVersion, AvailableVersion, Source)
                VALUES ($id, $name, $appid, $cur, $avail, $src)
                """;
            cmd.Parameters.AddWithValue("$id", agentId);
            cmd.Parameters.AddWithValue("$name", u.AppName);
            cmd.Parameters.AddWithValue("$appid", u.AppId);
            cmd.Parameters.AddWithValue("$cur", u.CurrentVersion);
            cmd.Parameters.AddWithValue("$avail", u.AvailableVersion);
            cmd.Parameters.AddWithValue("$src", u.Source);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public List<ThirdPartyUpdateInfo> GetThirdPartyUpdates(string agentId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT AppName, AppId, CurrentVersion, AvailableVersion, Source FROM ThirdPartyUpdates WHERE AgentId = $id";
        cmd.Parameters.AddWithValue("$id", agentId);

        var list = new List<ThirdPartyUpdateInfo>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new ThirdPartyUpdateInfo
            {
                AppName = reader.GetString(0),
                AppId = reader.IsDBNull(1) ? "" : reader.GetString(1),
                CurrentVersion = reader.IsDBNull(2) ? "" : reader.GetString(2),
                AvailableVersion = reader.IsDBNull(3) ? "" : reader.GetString(3),
                Source = reader.IsDBNull(4) ? "" : reader.GetString(4)
            });
        }
        return list;
    }

    public void UpsertOtelCollector(string agentId, OtelCollectorInfo otel)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO OtelCollectors (AgentId, IsInstalled, Version, ConfigPath, ConfigContent, ServiceStatus)
            VALUES ($id, $inst, $ver, $path, $cfg, $status)
            ON CONFLICT(AgentId) DO UPDATE SET
                IsInstalled = $inst, Version = $ver, ConfigPath = $path,
                ConfigContent = $cfg, ServiceStatus = $status
            """;
        cmd.Parameters.AddWithValue("$id", agentId);
        cmd.Parameters.AddWithValue("$inst", otel.IsInstalled ? 1 : 0);
        cmd.Parameters.AddWithValue("$ver", otel.Version);
        cmd.Parameters.AddWithValue("$path", otel.ConfigPath);
        cmd.Parameters.AddWithValue("$cfg", otel.ConfigContent);
        cmd.Parameters.AddWithValue("$status", otel.ServiceStatus);
        cmd.ExecuteNonQuery();
    }

    public OtelCollectorInfo? GetOtelCollector(string agentId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT IsInstalled, Version, ConfigPath, ConfigContent, ServiceStatus FROM OtelCollectors WHERE AgentId = $id";
        cmd.Parameters.AddWithValue("$id", agentId);

        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new OtelCollectorInfo
        {
            IsInstalled = reader.GetInt32(0) == 1,
            Version = reader.IsDBNull(1) ? "" : reader.GetString(1),
            ConfigPath = reader.IsDBNull(2) ? "" : reader.GetString(2),
            ConfigContent = reader.IsDBNull(3) ? "" : reader.GetString(3),
            ServiceStatus = reader.IsDBNull(4) ? "" : reader.GetString(4)
        };
    }

    public void AddCommand(PendingCommand command)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            INSERT INTO Commands (CommandId, AgentId, CommandType, Payload, Status, CreatedAt)
            VALUES ($cid, $aid, $type, $payload, $status, $created)
            """;
        cmd.Parameters.AddWithValue("$cid", command.CommandId);
        cmd.Parameters.AddWithValue("$aid", command.AgentId);
        cmd.Parameters.AddWithValue("$type", command.CommandType);
        cmd.Parameters.AddWithValue("$payload", command.Payload);
        cmd.Parameters.AddWithValue("$status", command.Status.ToString());
        cmd.Parameters.AddWithValue("$created", command.CreatedAt.ToString("O"));
        cmd.ExecuteNonQuery();
    }

    public List<PendingCommand> GetPendingCommands(string agentId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        // Auto-expire Pending commands older than 10 min, Running commands older than 30 min
        var expireCmd = conn.CreateCommand();
        expireCmd.CommandText = """
            UPDATE Commands SET Status = 'Failed', Error = 'Expired: command timed out'
            WHERE (Status = 'Pending' AND (julianday('now') - julianday(CreatedAt)) * 1440 > 10)
               OR (Status = 'Running' AND (julianday('now') - julianday(CreatedAt)) * 1440 > 90)
            """;
        expireCmd.ExecuteNonQuery();

        var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT CommandId, CommandType, Payload FROM Commands WHERE AgentId = $id AND Status = 'Pending'";
        cmd.Parameters.AddWithValue("$id", agentId);

        var list = new List<PendingCommand>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new PendingCommand
            {
                CommandId = reader.GetString(0),
                AgentId = agentId,
                CommandType = reader.GetString(1),
                Payload = reader.IsDBNull(2) ? "" : reader.GetString(2)
            });
        }
        return list;
    }

    public void MarkCommandsRunning(List<string> commandIds)
    {
        if (commandIds.Count == 0) return;
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        foreach (var id in commandIds)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE Commands SET Status = 'Running' WHERE CommandId = $cid AND Status = 'Pending'";
            cmd.Parameters.AddWithValue("$cid", id);
            cmd.ExecuteNonQuery();
        }
    }

    public void UpdateCommandProgress(string commandId, string progress)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE Commands SET Output = $output
            WHERE CommandId = $cid AND Status = 'Running'
            """;
        cmd.Parameters.AddWithValue("$output", progress);
        cmd.Parameters.AddWithValue("$cid", commandId);
        cmd.ExecuteNonQuery();
    }

    public void UpdateCommandResult(string commandId, bool success, string? output, string? error)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        // For restart/shutdown: keep as Running until machine comes back online
        if (success)
        {
            var typeCmd = conn.CreateCommand();
            typeCmd.CommandText = "SELECT CommandType FROM Commands WHERE CommandId = $cid";
            typeCmd.Parameters.AddWithValue("$cid", commandId);
            var cmdType = typeCmd.ExecuteScalar()?.ToString() ?? "";
            if (cmdType is "restart_machine" or "shutdown_machine")
            {
                var updateCmd = conn.CreateCommand();
                updateCmd.CommandText = """
                    UPDATE Commands SET Status = 'Running', Output = $output
                    WHERE CommandId = $cid
                    """;
                updateCmd.Parameters.AddWithValue("$output", cmdType == "restart_machine"
                    ? "Restarting... waiting for machine to come back online"
                    : "Shutting down...");
                updateCmd.Parameters.AddWithValue("$cid", commandId);
                updateCmd.ExecuteNonQuery();
                return;
            }
        }

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            UPDATE Commands SET Status = $status, Output = $output, Error = $error
            WHERE CommandId = $cid
            """;
        cmd.Parameters.AddWithValue("$status", success ? "Completed" : "Failed");
        cmd.Parameters.AddWithValue("$output", (object?)output ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$error", (object?)error ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cid", commandId);
        cmd.ExecuteNonQuery();
    }

    public void DeleteMachine(string agentId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();

        foreach (var table in new[] { "Software", "OsUpdates", "ThirdPartyUpdates", "OtelCollectors", "Commands", "DockerImages", "DockerContainers" })
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = $"DELETE FROM {table} WHERE AgentId = $id";
            cmd.Parameters.AddWithValue("$id", agentId);
            cmd.ExecuteNonQuery();
        }

        var delMachine = conn.CreateCommand();
        delMachine.CommandText = "DELETE FROM Machines WHERE AgentId = $id";
        delMachine.Parameters.AddWithValue("$id", agentId);
        delMachine.ExecuteNonQuery();

        tx.Commit();
    }

    public void ReplaceDockerInfo(string agentId, bool dockerInstalled, string dockerVersion, List<DockerImageModel> images, List<DockerContainerModel> containers)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        using var tx = conn.BeginTransaction();

        var updateMachine = conn.CreateCommand();
        updateMachine.CommandText = "UPDATE Machines SET DockerInstalled = $di, DockerVersion = $dv WHERE AgentId = $id";
        updateMachine.Parameters.AddWithValue("$di", dockerInstalled ? 1 : 0);
        updateMachine.Parameters.AddWithValue("$dv", dockerVersion);
        updateMachine.Parameters.AddWithValue("$id", agentId);
        updateMachine.ExecuteNonQuery();

        var deleteImages = conn.CreateCommand();
        deleteImages.CommandText = "DELETE FROM DockerImages WHERE AgentId = $id";
        deleteImages.Parameters.AddWithValue("$id", agentId);
        deleteImages.ExecuteNonQuery();

        var deleteContainers = conn.CreateCommand();
        deleteContainers.CommandText = "DELETE FROM DockerContainers WHERE AgentId = $id";
        deleteContainers.Parameters.AddWithValue("$id", agentId);
        deleteContainers.ExecuteNonQuery();

        foreach (var img in images)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO DockerImages (AgentId, Repository, Tag, ImageId, Digest, Created, Size)
                VALUES ($id, $repo, $tag, $imgid, $digest, $created, $size)
                """;
            cmd.Parameters.AddWithValue("$id", agentId);
            cmd.Parameters.AddWithValue("$repo", img.Repository);
            cmd.Parameters.AddWithValue("$tag", img.Tag);
            cmd.Parameters.AddWithValue("$imgid", img.ImageId);
            cmd.Parameters.AddWithValue("$digest", img.LocalDigest);
            cmd.Parameters.AddWithValue("$created", img.Created);
            cmd.Parameters.AddWithValue("$size", img.Size);
            cmd.ExecuteNonQuery();
        }

        foreach (var c in containers)
        {
            var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO DockerContainers (AgentId, ContainerId, Name, Image, Status, Ports, Created)
                VALUES ($id, $cid, $name, $image, $status, $ports, $created)
                """;
            cmd.Parameters.AddWithValue("$id", agentId);
            cmd.Parameters.AddWithValue("$cid", c.ContainerId);
            cmd.Parameters.AddWithValue("$name", c.Name);
            cmd.Parameters.AddWithValue("$image", c.Image);
            cmd.Parameters.AddWithValue("$status", c.Status);
            cmd.Parameters.AddWithValue("$ports", c.Ports);
            cmd.Parameters.AddWithValue("$created", c.Created);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
    }

    public DockerInfoModel GetDockerInfo(string agentId)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();

        var info = new DockerInfoModel();

        var machineCmd = conn.CreateCommand();
        machineCmd.CommandText = "SELECT DockerInstalled, DockerVersion FROM Machines WHERE AgentId = $id";
        machineCmd.Parameters.AddWithValue("$id", agentId);
        using (var r = machineCmd.ExecuteReader())
        {
            if (r.Read())
            {
                info.DockerInstalled = r.GetInt32(0) == 1;
                info.DockerVersion = r.IsDBNull(1) ? "" : r.GetString(1);
            }
        }

        var imgCmd = conn.CreateCommand();
        imgCmd.CommandText = "SELECT Repository, Tag, ImageId, Digest, Created, Size FROM DockerImages WHERE AgentId = $id";
        imgCmd.Parameters.AddWithValue("$id", agentId);
        using (var r = imgCmd.ExecuteReader())
        {
            while (r.Read())
            {
                info.Images.Add(new DockerImageModel
                {
                    Repository = r.GetString(0),
                    Tag = r.IsDBNull(1) ? "" : r.GetString(1),
                    ImageId = r.IsDBNull(2) ? "" : r.GetString(2),
                    LocalDigest = r.IsDBNull(3) ? "" : r.GetString(3),
                    Created = r.IsDBNull(4) ? "" : r.GetString(4),
                    Size = r.IsDBNull(5) ? "" : r.GetString(5)
                });
            }
        }

        var cCmd = conn.CreateCommand();
        cCmd.CommandText = "SELECT ContainerId, Name, Image, Status, Ports, Created FROM DockerContainers WHERE AgentId = $id";
        cCmd.Parameters.AddWithValue("$id", agentId);
        using (var r = cCmd.ExecuteReader())
        {
            while (r.Read())
            {
                info.Containers.Add(new DockerContainerModel
                {
                    ContainerId = r.GetString(0),
                    Name = r.IsDBNull(1) ? "" : r.GetString(1),
                    Image = r.IsDBNull(2) ? "" : r.GetString(2),
                    Status = r.IsDBNull(3) ? "" : r.GetString(3),
                    Ports = r.IsDBNull(4) ? "" : r.GetString(4),
                    Created = r.IsDBNull(5) ? "" : r.GetString(5)
                });
            }
        }

        return info;
    }

    public List<PendingCommand> GetRecentCommands(int limit = 50)
    {
        using var conn = new SqliteConnection(_connectionString);
        conn.Open();
        var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT c.CommandId, c.AgentId, c.CommandType, c.Payload, c.Status, c.Output, c.Error, c.CreatedAt,
                   COALESCE(m.Hostname, c.AgentId) as Hostname
            FROM Commands c
            LEFT JOIN Machines m ON c.AgentId = m.AgentId
            ORDER BY c.CreatedAt DESC
            LIMIT $limit
            """;
        cmd.Parameters.AddWithValue("$limit", limit);

        var list = new List<PendingCommand>();
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new PendingCommand
            {
                CommandId = reader.GetString(0),
                AgentId = reader.GetString(1),
                CommandType = reader.GetString(2),
                Payload = reader.IsDBNull(3) ? "" : reader.GetString(3),
                Status = Enum.TryParse<CommandStatus>(reader.GetString(4), out var s) ? s : CommandStatus.Pending,
                Output = reader.IsDBNull(5) ? null : reader.GetString(5),
                Error = reader.IsDBNull(6) ? null : reader.GetString(6),
                CreatedAt = DateTime.Parse(reader.GetString(7)),
                TargetHostname = reader.GetString(8)
            });
        }
        return list;
    }
}
