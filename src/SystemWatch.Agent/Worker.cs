using Grpc.Net.Client;
using SystemWatch.Agent.Services;
using SystemWatch.Shared.Protos;

namespace SystemWatch.Agent;

public class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly IConfiguration _config;
    private string _agentId = string.Empty;
    private AgentHub.AgentHubClient? _client;

    public Worker(ILogger<Worker> logger, IConfiguration config)
    {
        _logger = logger;
        _config = config;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var serverUrl = _config["ServerUrl"] ?? "http://localhost:5000";
        var channel = GrpcChannel.ForAddress(serverUrl);
        _client = new AgentHub.AgentHubClient(channel);

        await Register(stoppingToken);

        var reportInterval = TimeSpan.FromMinutes(int.Parse(_config["ReportIntervalMinutes"] ?? "30"));
        var heartbeatInterval = TimeSpan.FromSeconds(int.Parse(_config["HeartbeatIntervalSeconds"] ?? "60"));
        var lastReport = DateTime.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var heartbeat = await _client.HeartbeatAsync(new HeartbeatRequest { AgentId = _agentId }, cancellationToken: stoppingToken);

                if (heartbeat.HasPendingCommands)
                    await ProcessCommands(stoppingToken);

                if (DateTime.UtcNow - lastReport > reportInterval)
                {
                    await ReportAll(stoppingToken);
                    lastReport = DateTime.UtcNow;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error during agent loop");
            }

            await Task.Delay(heartbeatInterval, stoppingToken);
        }
    }

    private async Task Register(CancellationToken ct)
    {
        var hostname = Environment.MachineName;
        var osType = OperatingSystem.IsWindows() ? "Windows" : OperatingSystem.IsLinux() ? "Linux" : "Unknown";
        var osVersion = Environment.OSVersion.VersionString;

        while (true)
        {
            try
            {
                var agentVersion = System.Reflection.Assembly.GetExecutingAssembly()
                    .GetName().Version?.ToString(3) ?? "0.0.0";

                var response = await _client!.RegisterAsync(new RegisterRequest
                {
                    Hostname = hostname,
                    OsType = osType,
                    OsVersion = osVersion,
                    AgentVersion = agentVersion,
                    IpAddress = GetLocalIp()
                }, cancellationToken: ct);

                _agentId = response.AgentId;
                _logger.LogInformation("Registered with server. AgentId: {AgentId}", _agentId);
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to register, retrying in 10s...");
                await Task.Delay(10000, ct);
            }
        }
    }

    private async Task ReportAll(CancellationToken ct)
    {
        _logger.LogInformation("Collecting and reporting system info...");

        // Software
        try
        {
            var software = SoftwareScanner.GetInstalledSoftware();
            var report = new SoftwareReport { AgentId = _agentId };
            foreach (var sw in software)
            {
                report.Software.Add(new InstalledSoftware
                {
                    Name = sw.Name,
                    Version = sw.Version,
                    Publisher = sw.Publisher,
                    InstallDate = sw.InstallDate
                });
            }
            await _client!.ReportSoftwareAsync(report, cancellationToken: ct);
            _logger.LogInformation("Reported {Count} installed software", software.Count);
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to report software"); }

        // OS updates
        try
        {
            var (osName, osVersion, kernelVersion) = OsUpdateScanner.GetOsInfo();
            var updates = OsUpdateScanner.GetAvailableUpdates();
            var osReport = new OsInfoReport
            {
                AgentId = _agentId,
                OsName = osName,
                OsVersion = osVersion,
                KernelVersion = kernelVersion
            };
            foreach (var u in updates)
            {
                osReport.AvailableUpdates.Add(new OsUpdate
                {
                    UpdateId = u.UpdateId,
                    Title = u.Title,
                    Severity = u.Severity,
                    KbArticle = u.KbArticle
                });
            }
            await _client!.ReportOsInfoAsync(osReport, cancellationToken: ct);
            _logger.LogInformation("Reported OS info, {Count} updates available", updates.Count);
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to report OS info"); }

        // OTel Collector
        try
        {
            var otel = OtelCollectorManager.GetStatus();
            await _client!.ReportOtelCollectorAsync(new OtelCollectorReport
            {
                AgentId = _agentId,
                IsInstalled = otel.IsInstalled,
                Version = otel.Version,
                ConfigPath = otel.ConfigPath,
                ConfigContent = otel.ConfigContent,
                ServiceStatus = otel.ServiceStatus
            }, cancellationToken: ct);
            _logger.LogInformation("Reported OTel collector status: Installed={Installed}", otel.IsInstalled);
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to report OTel collector"); }
    }

    private async Task ProcessCommands(CancellationToken ct)
    {
        var response = await _client!.GetPendingCommandsAsync(new CommandRequest { AgentId = _agentId }, cancellationToken: ct);

        foreach (var cmd in response.Commands)
        {
            _logger.LogInformation("Executing command {CommandId}: {Type}", cmd.CommandId, cmd.CommandType);
            var (success, output, error) = CommandExecutor.Execute(cmd.CommandType, cmd.Payload);

            if (cmd.CommandType == "scan" || cmd.CommandType.Contains("otel"))
            {
                try { await ReportAll(ct); } catch { }
            }

            await _client.ReportCommandResultAsync(new CommandResultReport
            {
                AgentId = _agentId,
                CommandId = cmd.CommandId,
                Success = success,
                Output = output,
                Error = error
            }, cancellationToken: ct);

            _logger.LogInformation("Command {CommandId} completed: Success={Success}", cmd.CommandId, success);
        }
    }

    private static string GetLocalIp()
    {
        try
        {
            var host = System.Net.Dns.GetHostEntry(System.Net.Dns.GetHostName());
            foreach (var ip in host.AddressList)
            {
                if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    return ip.ToString();
            }
        }
        catch { }
        return "unknown";
    }
}
