using Grpc.Core;
using SystemWatch.Core.Database;
using SystemWatch.Shared.Models;
using SystemWatch.Shared.Protos;

namespace SystemWatch.Core.Services;

public class AgentHubService : AgentHub.AgentHubBase
{
    private readonly SystemWatchDb _db;

    public AgentHubService(SystemWatchDb db)
    {
        _db = db;
    }

    public override Task<RegisterResponse> Register(RegisterRequest request, ServerCallContext context)
    {
        var existing = _db.GetMachineByHostname(request.Hostname);
        var agentId = existing?.AgentId ?? Guid.NewGuid().ToString();

        var machine = new MachineInfo
        {
            AgentId = agentId,
            Hostname = request.Hostname,
            OsType = request.OsType,
            OsVersion = request.OsVersion,
            IpAddress = request.IpAddress,
            AgentVersion = request.AgentVersion,
            LastSeen = DateTime.UtcNow
        };
        _db.UpsertMachine(machine);

        return Task.FromResult(new RegisterResponse { AgentId = agentId, Success = true });
    }

    public override Task<HeartbeatResponse> Heartbeat(HeartbeatRequest request, ServerCallContext context)
    {
        _db.UpdateLastSeen(request.AgentId, request.RebootPending);
        var pending = _db.GetPendingCommands(request.AgentId);

        var response = new HeartbeatResponse
        {
            Acknowledged = true,
            HasPendingCommands = pending.Count > 0
        };

        var (version, _) = _db.GetLatestAgentUpdate();
        if (!string.IsNullOrEmpty(version))
        {
            response.LatestAgentVersion = version;
            response.AgentUpdateUrl = _db.GetAgentUpdateUrl(request.AgentId);
        }

        return Task.FromResult(response);
    }

    public override Task<ReportResponse> ReportSoftware(SoftwareReport request, ServerCallContext context)
    {
        var software = request.Software.Select(s => new SoftwareInfo
        {
            Name = s.Name,
            Version = s.Version,
            Publisher = s.Publisher,
            InstallDate = s.InstallDate
        }).ToList();

        _db.ReplaceSoftware(request.AgentId, software);
        _db.UpdateLastSeen(request.AgentId);

        return Task.FromResult(new ReportResponse { Success = true, Message = $"Received {software.Count} software entries" });
    }

    public override Task<ReportResponse> ReportOsInfo(OsInfoReport request, ServerCallContext context)
    {
        var machines = _db.GetAllMachines();
        var machine = machines.FirstOrDefault(m => m.AgentId == request.AgentId);
        if (machine != null)
        {
            machine.OsVersion = request.OsVersion;
            machine.LastSeen = DateTime.UtcNow;
            _db.UpsertMachine(machine);
        }

        var updates = request.AvailableUpdates.Select(u => new UpdateInfo
        {
            UpdateId = u.UpdateId,
            Title = u.Title,
            Severity = u.Severity,
            KbArticle = u.KbArticle,
            InstallState = string.IsNullOrEmpty(u.InstallState) ? "Missing" : u.InstallState
        }).ToList();

        _db.ReplaceOsUpdates(request.AgentId, updates);

        return Task.FromResult(new ReportResponse { Success = true, Message = $"OS info updated, {updates.Count} updates available" });
    }

    public override Task<ReportResponse> ReportOtelCollector(OtelCollectorReport request, ServerCallContext context)
    {
        var otel = new OtelCollectorInfo
        {
            IsInstalled = request.IsInstalled,
            Version = request.Version,
            ConfigPath = request.ConfigPath,
            ConfigContent = request.ConfigContent,
            ServiceStatus = request.ServiceStatus
        };
        _db.UpsertOtelCollector(request.AgentId, otel);
        _db.UpdateLastSeen(request.AgentId);

        return Task.FromResult(new ReportResponse { Success = true, Message = "OTel collector info updated" });
    }

    public override Task<ReportResponse> ReportThirdPartyUpdates(ThirdPartyUpdateReport request, ServerCallContext context)
    {
        var updates = request.Updates.Select(u => new ThirdPartyUpdateInfo
        {
            AppName = u.AppName,
            AppId = u.AppId,
            CurrentVersion = u.CurrentVersion,
            AvailableVersion = u.AvailableVersion,
            Source = u.Source
        }).ToList();

        _db.ReplaceThirdPartyUpdates(request.AgentId, updates);
        _db.SetWingetAvailable(request.AgentId, request.WingetAvailable);
        _db.UpdateLastSeen(request.AgentId);

        return Task.FromResult(new ReportResponse { Success = true, Message = $"Received {updates.Count} third-party updates" });
    }

    public override Task<CommandResponse> GetPendingCommands(CommandRequest request, ServerCallContext context)
    {
        var pending = _db.GetPendingCommands(request.AgentId);
        _db.MarkCommandsRunning(pending.Select(p => p.CommandId).ToList());
        var response = new CommandResponse();
        foreach (var p in pending)
        {
            response.Commands.Add(new AgentCommand
            {
                CommandId = p.CommandId,
                CommandType = p.CommandType,
                Payload = p.Payload
            });
        }
        return Task.FromResult(response);
    }

    public override Task<ReportResponse> ReportCommandResult(CommandResultReport request, ServerCallContext context)
    {
        _db.UpdateCommandResult(request.CommandId, request.Success, request.Output, request.Error);
        _db.UpdateLastSeen(request.AgentId);

        return Task.FromResult(new ReportResponse { Success = true, Message = "Command result recorded" });
    }

    public override Task<ReportResponse> ReportCommandProgress(CommandProgressReport request, ServerCallContext context)
    {
        _db.UpdateCommandProgress(request.CommandId, request.Progress);
        _db.UpdateLastSeen(request.AgentId);

        return Task.FromResult(new ReportResponse { Success = true, Message = "Progress updated" });
    }

    public override Task<ReportResponse> ReportDocker(DockerReport request, ServerCallContext context)
    {
        var images = request.Images.Select(i => new DockerImageModel
        {
            Repository = i.Repository,
            Tag = i.Tag,
            ImageId = i.ImageId,
            LocalDigest = i.Digest,
            Created = i.Created,
            Size = i.Size
        }).ToList();

        var containers = request.Containers.Select(c => new DockerContainerModel
        {
            ContainerId = c.ContainerId,
            Name = c.Name,
            Image = c.Image,
            Status = c.Status,
            Ports = c.Ports,
            Created = c.Created
        }).ToList();

        _db.ReplaceDockerInfo(request.AgentId, request.DockerInstalled, request.DockerVersion, images, containers);
        _db.UpdateLastSeen(request.AgentId);

        return Task.FromResult(new ReportResponse { Success = true, Message = $"Docker: {images.Count} images, {containers.Count} containers" });
    }
}
