using System.Runtime.InteropServices;
using Grpc.Net.Client;
using Microsoft.Win32;
using SystemWatch.Agent.Services;
using SystemWatch.Shared.Protos;

namespace SystemWatch.Agent;

public class Worker : BackgroundService
{
    private readonly ILogger<Worker> _logger;
    private readonly IConfiguration _config;
    private string _agentId = string.Empty;
    private string _serverUrl = "";
    private AgentHub.AgentHubClient? _client;
    private bool _updateInProgress;

    private static readonly string OwnVersion = System.Reflection.Assembly.GetExecutingAssembly()
        .GetName().Version?.ToString(3) ?? "0.0.0";

    public Worker(ILogger<Worker> logger, IConfiguration config)
    {
        _logger = logger;
        _config = config;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _serverUrl = _config["ServerUrl"] ?? "http://localhost:5000";
        var channel = GrpcChannel.ForAddress(_serverUrl);
        _client = new AgentHub.AgentHubClient(channel);

        await Register(stoppingToken);

        if (!CheckRebootPending())
            OsUpdateScanner.ClearPendingRebootFile();

        var reportInterval = TimeSpan.FromMinutes(int.Parse(_config["ReportIntervalMinutes"] ?? "30"));
        var heartbeatInterval = TimeSpan.FromSeconds(int.Parse(_config["HeartbeatIntervalSeconds"] ?? "60"));
        var lastReport = DateTime.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var heartbeat = await _client.HeartbeatAsync(new HeartbeatRequest
                {
                    AgentId = _agentId,
                    RebootPending = CheckRebootPending()
                }, cancellationToken: stoppingToken);

                if (heartbeat.HasPendingCommands)
                    await ProcessCommands(stoppingToken);

                if (!_updateInProgress && !string.IsNullOrEmpty(heartbeat.LatestAgentVersion))
                    CheckAutoUpdate(heartbeat.LatestAgentVersion, heartbeat.AgentUpdateUrl);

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
        if (OperatingSystem.IsLinux())
        {
            try
            {
                var osRelease = File.ReadAllText("/etc/os-release");
                var prettyName = osRelease.Split('\n')
                    .FirstOrDefault(l => l.StartsWith("PRETTY_NAME="))
                    ?.Split('=', 2)[1].Trim('"');
                if (!string.IsNullOrEmpty(prettyName))
                    osVersion = prettyName;
            }
            catch { }
        }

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
                    KbArticle = u.KbArticle,
                    InstallState = u.InstallState
                });
            }
            await _client!.ReportOsInfoAsync(osReport, cancellationToken: ct);
            _logger.LogInformation("Reported OS info, {Count} updates available", updates.Count);
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to report OS info"); }

        // Third-party updates
        try
        {
            var thirdParty = ThirdPartyUpdateScanner.GetAvailableUpdates();
            var tpReport = new ThirdPartyUpdateReport { AgentId = _agentId, WingetAvailable = ThirdPartyUpdateScanner.IsWingetAvailable() };
            foreach (var tp in thirdParty)
            {
                tpReport.Updates.Add(new ThirdPartyUpdate
                {
                    AppName = tp.AppName,
                    AppId = tp.AppId,
                    CurrentVersion = tp.CurrentVersion,
                    AvailableVersion = tp.AvailableVersion,
                    Source = tp.Source
                });
            }
            await _client!.ReportThirdPartyUpdatesAsync(tpReport, cancellationToken: ct);
            _logger.LogInformation("Reported {Count} third-party updates available", thirdParty.Count);
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to report third-party updates"); }

        // Docker
        try
        {
            if (DockerScanner.IsDockerInstalled())
            {
                var dockerReport = new DockerReport
                {
                    AgentId = _agentId,
                    DockerInstalled = true,
                    DockerVersion = DockerScanner.GetDockerVersion()
                };
                foreach (var img in DockerScanner.GetImages())
                {
                    dockerReport.Images.Add(new DockerImageInfo
                    {
                        Repository = img.Repository,
                        Tag = img.Tag,
                        ImageId = img.ImageId,
                        Digest = img.LocalDigest,
                        Created = img.Created,
                        Size = img.Size
                    });
                }
                foreach (var c in DockerScanner.GetContainers())
                {
                    dockerReport.Containers.Add(new DockerContainerInfo
                    {
                        ContainerId = c.ContainerId,
                        Name = c.Name,
                        Image = c.Image,
                        Status = c.Status,
                        Ports = c.Ports,
                        Created = c.Created
                    });
                }
                await _client!.ReportDockerAsync(dockerReport, cancellationToken: ct);
                _logger.LogInformation("Reported Docker: {Images} images, {Containers} containers",
                    dockerReport.Images.Count, dockerReport.Containers.Count);
            }
            else
            {
                await _client!.ReportDockerAsync(new DockerReport
                {
                    AgentId = _agentId,
                    DockerInstalled = false
                }, cancellationToken: ct);
            }
        }
        catch (Exception ex) { _logger.LogError(ex, "Failed to report Docker info"); }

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
            var isLongRunning = cmd.CommandType.Contains("install") || cmd.CommandType == "update_agent";

            if (isLongRunning)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        _logger.LogInformation("Executing long-running command {CommandId}: {Type}", cmd.CommandId, cmd.CommandType);
                        Action<string> progressCallback = async (progress) =>
                        {
                            try
                            {
                                await _client!.ReportCommandProgressAsync(new CommandProgressReport
                                {
                                    AgentId = _agentId,
                                    CommandId = cmd.CommandId,
                                    Progress = progress
                                }, cancellationToken: ct);
                            }
                            catch { }
                        };
                        var (success, output, error) = CommandExecutor.Execute(cmd.CommandType, cmd.Payload, progressCallback);
                        try { await ReportAll(ct); } catch { }
                        await _client!.ReportCommandResultAsync(new CommandResultReport
                        {
                            AgentId = _agentId,
                            CommandId = cmd.CommandId,
                            Success = success,
                            Output = output,
                            Error = error
                        }, cancellationToken: ct);
                        _logger.LogInformation("Command {CommandId} completed: Success={Success}", cmd.CommandId, success);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Long-running command {CommandId} failed", cmd.CommandId);
                    }
                }, ct);
            }
            else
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
    }

    private static bool CheckRebootPending()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return File.Exists("/var/run/reboot-required");
        }

        try
        {
            using var cbsKey = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending");
            if (cbsKey != null) return true;
        }
        catch { }

        try
        {
            using var wuKey = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired");
            if (wuKey != null) return true;
        }
        catch { }

        try
        {
            using var smKey = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Session Manager");
            if (smKey != null)
            {
                var pfo = smKey.GetValue("PendingFileRenameOperations");
                if (pfo is string[] ops && ops.Length > 0) return true;
            }
        }
        catch { }

        return false;
    }

    private void CheckAutoUpdate(string latestVersion, string updateUrl)
    {
        try
        {
            if (string.IsNullOrEmpty(updateUrl)) return;

            var current = new Version(OwnVersion);
            var latest = new Version(latestVersion);

            if (latest <= current) return;

            _logger.LogInformation("Auto-update: newer version available ({Latest} > {Current}). Updating...",
                latestVersion, OwnVersion);
            _updateInProgress = true;

            _ = Task.Run(() =>
            {
                var (success, output, error) = CommandExecutor.Execute("update_agent",
                    System.Text.Json.JsonSerializer.Serialize(new { download_url = updateUrl, server_url = _serverUrl }));
                _logger.LogInformation("Auto-update result: Success={Success}, Output={Output}, Error={Error}",
                    success, output, error);
            });
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Auto-update check failed");
            _updateInProgress = false;
        }
    }

    private string GetLocalIp()
    {
        try
        {
            var serverUri = new Uri(_serverUrl);
            using var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Dgram, 0);
            socket.Connect(serverUri.Host, serverUri.Port);
            if (socket.LocalEndPoint is System.Net.IPEndPoint endPoint)
                return endPoint.Address.ToString();
        }
        catch { }
        try
        {
            foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                        return addr.Address.ToString();
                }
            }
        }
        catch { }
        return "unknown";
    }
}
