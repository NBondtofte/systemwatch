namespace SystemWatch.Shared.Models;

public class MachineInfo
{
    public string AgentId { get; set; } = string.Empty;
    public string Hostname { get; set; } = string.Empty;
    public string OsType { get; set; } = string.Empty;
    public string OsVersion { get; set; } = string.Empty;
    public string IpAddress { get; set; } = string.Empty;
    public string AgentVersion { get; set; } = string.Empty;
    public bool RebootPending { get; set; }
    public DateTime LastSeen { get; set; }
    public MachineStatus Status { get; set; } = MachineStatus.Unknown;
    public string LastSeenFormatted => LastSeen == DateTime.MinValue ? "—" : LastSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public List<SoftwareInfo> InstalledSoftware { get; set; } = new();
    public List<UpdateInfo> AvailableUpdates { get; set; } = new();
    public List<ThirdPartyUpdateInfo> ThirdPartyUpdates { get; set; } = new();
    public bool WingetAvailable { get; set; }
    public int? CredentialId { get; set; }
    public string CredentialName { get; set; } = string.Empty;
    public OtelCollectorInfo? OtelCollector { get; set; }
    public bool DockerInstalled { get; set; }
    public string DockerVersion { get; set; } = string.Empty;

    public int InstalledCount => InstalledSoftware.Count;
    public int MissingCount => AvailableUpdates.Count;
    public double HealthPercent => InstalledCount + MissingCount > 0
        ? Math.Round((double)InstalledCount / (InstalledCount + MissingCount) * 100, 1)
        : 100;
    public string HealthDisplay => $"{HealthPercent:0}%";
    public string AgentStateDisplay => RebootPending ? "Reboot Pending"
        : Status == MachineStatus.Online ? "Active"
        : Status == MachineStatus.Offline ? "Offline"
        : Status.ToString();
    public string AgentStateColor => RebootPending ? "#f59e0b"
        : Status == MachineStatus.Online ? "#22c55e" : "#ef4444";
    public string OsDisplay => string.IsNullOrEmpty(OsVersion) ? OsType : $"{OsType} {OsVersion}";
    public string LastCheckIn
    {
        get
        {
            if (LastSeen == DateTime.MinValue) return "—";
            var diff = DateTime.UtcNow - LastSeen;
            if (diff.TotalMinutes < 1) return "Just now";
            if (diff.TotalMinutes < 60) return $"{(int)diff.TotalMinutes} min ago";
            if (diff.TotalHours < 24) return $"{(int)diff.TotalHours}h ago";
            return $"{(int)diff.TotalDays}d ago";
        }
    }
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
    public string InstallState { get; set; } = "Missing";
    public bool IsSelected { get; set; }
    public string PatchStatusDisplay => InstallState == "PendingReboot"
        ? "\u21bb  Pending Reboot"
        : "\u2718  Patch missing";
}

public class ThirdPartyUpdateInfo
{
    public string AppName { get; set; } = string.Empty;
    public string AppId { get; set; } = string.Empty;
    public string CurrentVersion { get; set; } = string.Empty;
    public string AvailableVersion { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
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
    public string TargetHostname { get; set; } = string.Empty;
    public string StatusDisplay => Status switch
    {
        CommandStatus.Pending => "Pending",
        CommandStatus.Running => "Running",
        CommandStatus.Completed => "Completed",
        CommandStatus.Failed => "Failed",
        _ => "Unknown"
    };
    public string CommandDisplay => CommandType switch
    {
        "update_agent" => "Deploy Agent",
        "install_os_updates" => "Install All OS Updates",
        "install_selected_updates" => "Install Selected Updates",
        "install_otel_collector" => "Install OTel Collector",
        "update_otel_collector" => "Update OTel Collector",
        "start_otel" => "Start OTel Service",
        "stop_otel" => "Stop OTel Service",
        "restart_otel" => "Restart OTel Service",
        "update_otel_config" => "Update OTel Config",
        "restart_machine" => "Restart Machine",
        "shutdown_machine" => "Shutdown Machine",
        "run_powershell" => "Remote Script",
        "update_third_party" => "Update 3rd Party App",
        "docker_pull" => "Docker Pull",
        "docker_load" => "Docker Load Image",
        "docker_restart_container" => "Docker Restart Container",
        _ => CommandType
    };
    public string TimeDisplay => CreatedAt.ToLocalTime().ToString("HH:mm:ss");
    public string ResultDisplay => Status == CommandStatus.Failed
            ? (!string.IsNullOrEmpty(Error) ? Error : !string.IsNullOrEmpty(Output) ? Output : "Unknown error")
        : Status == CommandStatus.Completed ? (Output ?? "OK")
        : Status == CommandStatus.Pending ? "Waiting for agent..."
        : Status == CommandStatus.Running ? (ProgressPct >= 0 ? $"{ProgressPct}% — {ProgressText}" : (!string.IsNullOrEmpty(Output) ? ProgressText : "In progress..."))
        : "";
    public int ProgressPct
    {
        get
        {
            if (Status != CommandStatus.Running || string.IsNullOrEmpty(Output))
                return -1;
            var match = System.Text.RegularExpressions.Regex.Match(Output, @"\[(\d+)%\]");
            if (match.Success && int.TryParse(match.Groups[1].Value, out var pct))
                return pct;
            if (Output.Contains("Restarting"))
                return -1;
            return -1;
        }
    }
    public string ProgressText
    {
        get
        {
            if (string.IsNullOrEmpty(Output)) return "In progress...";
            var text = Output;
            var match = System.Text.RegularExpressions.Regex.Match(text, @"\[\d+%\]\s*(.*)");
            if (match.Success)
                return match.Groups[1].Value.Split('\r', '\n')[0].Trim();
            return text.Split('\r', '\n')[0].Trim();
        }
    }
    public bool IsIndeterminate => ProgressPct < 0 && Status == CommandStatus.Running;
    public bool HasProgress => ProgressPct >= 0 && Status == CommandStatus.Running;
    public string StatusIcon => Status switch
    {
        CommandStatus.Completed => "\u2714",
        CommandStatus.Failed => "\u2718",
        CommandStatus.Pending => "\u25CB",
        CommandStatus.Running => "\u25D4",
        _ => "\u25CB"
    };
    public string StatusColorHex => Status switch
    {
        CommandStatus.Completed => "#22c55e",
        CommandStatus.Failed => "#ef4444",
        CommandStatus.Pending => "#f59e0b",
        CommandStatus.Running => "#3b82f6",
        _ => "#6b7080"
    };
    public string StatusBadgeBgHex => Status switch
    {
        CommandStatus.Completed => "#0f2a1a",
        CommandStatus.Failed => "#2a0f0f",
        CommandStatus.Pending => "#2a1f0f",
        CommandStatus.Running => "#0f1a2a",
        _ => "#1a1d27"
    };
}

public class PatchSummaryItem
{
    public string Title { get; set; } = string.Empty;
    public string KbArticle { get; set; } = string.Empty;
    public string Severity { get; set; } = string.Empty;
    public string Platform { get; set; } = string.Empty;
    public string Vendor { get; set; } = string.Empty;
    public int UnpatchedCount { get; set; }
    public string AffectedMachines { get; set; } = string.Empty;
    public bool IsSelected { get; set; }
    public string SeverityColorHex => Severity switch
    {
        "Critical" => "#ef4444",
        "Important" => "#f59e0b",
        "Moderate" => "#3b82f6",
        "Low" => "#22c55e",
        _ => "#8b92a5"
    };
    public string SeverityBgHex => Severity switch
    {
        "Critical" => "#2a0f0f",
        "Important" => "#2a1f0f",
        "Moderate" => "#0f1a2a",
        "Low" => "#0f2a1a",
        _ => "#1a1d27"
    };
}

public enum CommandStatus
{
    Pending,
    Running,
    Completed,
    Failed
}

public class DockerImageModel
{
    public string Repository { get; set; } = string.Empty;
    public string Tag { get; set; } = string.Empty;
    public string ImageId { get; set; } = string.Empty;
    public string LocalDigest { get; set; } = string.Empty;
    public string RemoteDigest { get; set; } = string.Empty;
    public string Created { get; set; } = string.Empty;
    public string Size { get; set; } = string.Empty;
    public bool UpdateAvailable => !string.IsNullOrEmpty(RemoteDigest) && RemoteDigest != LocalDigest;

    private string? _updateStatus;
    public string UpdateStatus
    {
        get => _updateStatus ?? (string.IsNullOrEmpty(RemoteDigest) ? "Unknown"
            : UpdateAvailable ? "Update Available" : "Up to date");
        set => _updateStatus = value;
    }

    private string? _updateStatusColor;
    public string UpdateStatusColor
    {
        get => _updateStatusColor ?? (UpdateAvailable ? "#f59e0b" : "#22c55e");
        set => _updateStatusColor = value;
    }
    public string FullName => string.IsNullOrEmpty(Tag) || Tag == "<none>" ? Repository : $"{Repository}:{Tag}";
    public bool IsSelected { get; set; }
}

public class DockerContainerModel
{
    public string ContainerId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Image { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Ports { get; set; } = string.Empty;
    public string Created { get; set; } = string.Empty;
    public bool IsRunning => Status.StartsWith("Up", StringComparison.OrdinalIgnoreCase);
    public string StatusColor => IsRunning ? "#22c55e" : "#ef4444";
}

public class DockerInfoModel
{
    public bool DockerInstalled { get; set; }
    public string DockerVersion { get; set; } = string.Empty;
    public List<DockerImageModel> Images { get; set; } = new();
    public List<DockerContainerModel> Containers { get; set; } = new();
}

public class StoredCredential
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string Password { get; set; } = string.Empty;
    public string SshKeyPath { get; set; } = string.Empty;
    public string AuthMethod => string.IsNullOrEmpty(SshKeyPath) ? "Password" : "SSH Key";
    public string Type { get; set; } = "Windows";
    public string TypeDisplay => Type == "Windows" ? "WinRM" : "SSH";
    public override string ToString() => $"{Name} ({Username})";
}
