namespace SystemWatch.Shared.Models;

public class MachineInfo
{
    public string AgentId { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string OsType { get; set; } = string.Empty;
    public string OsVersion { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string AgentVersion { get; set; } = string.Empty;
    public DateTime LastSeen { get; set; }
    public MachineStatus Status { get; set; } = MachineStatus.Unknown;
    public string LastSeenFormatted => LastSeen == DateTime.MinValue ? "—" : LastSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public List<SoftwareInfo> InstalledSoftware { get; set; } = new();
    public List<UpdateInfo> AvailableUpdates { get; set; } = new();
    public OtelCollectorInfo? OtelCollector { get; set; }
}

public enum MachineStatus
{
    Unknown,
    Online,
    Offline,
    Updating
}

public class SoftwareInfo
{
    public string Name { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Publisher { get; set; } = string.Empty;
    public string InstallDate { get; set; } = string.Empty;
}

public class UpdateInfo
{
    public string UpdateId { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;
    public string KbArticle { get; set; } = string.Empty;
    public bool IsSelected { get; set; }
}

public class OtelCollectorInfo
{
    public bool IsInstalled { get; set; }
    public string Version { get; set; } = string.Empty;
    public string ConfigPath { get; set; } = string.Empty;
    public string ConfigContent { get; set; } = string.Empty;
    public string ServiceStatus { get; set; } = string.Empty;
}

public class PendingCommand
{
    public string CommandId { get; set; } = Guid.NewGuid().ToString();
    public string AgentId { get; set; } = string.Empty;
    public string CommandType { get; set; } = string.Empty;
    public string Payload { get; set; } = string.Empty;
    public CommandStatus Status { get; set; } = CommandStatus.Pending;
    public string? Output { get; set; }
    public string? Error { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public enum CommandStatus
{
    Pending,
    Running,
    Completed,
    Failed
}
