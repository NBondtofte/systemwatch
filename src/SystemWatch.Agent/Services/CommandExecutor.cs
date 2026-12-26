using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SystemWatch.Agent.Services;

public static class CommandExecutor
{
    public static (bool success, string output, string error) Execute(string commandType, string payload, Action<string>? onProgress = null)
    {
        return commandType switch
        {
            "install_os_updates" => InstallOsUpdates(),
            "install_selected_updates" => InstallSelectedUpdates(payload, onProgress),
            "install_otel_collector" => UpdateOtelCollector(payload),
            "update_otel_collector" => UpdateOtelCollector(payload),
            "update_otel_config" => UpdateOtelConfig(payload),
            "start_otel" => StartOtelService(),
            "stop_otel" => StopOtelService(),
            "restart_otel" => RestartOtelService(),
            "update_agent" => UpdateAgent(payload),
            "scan" => (true, "Scan triggered", ""),
            "run_command" => RunCustomCommand(payload),
            "restart_machine" => RestartMachine(),
            "shutdown_machine" => ShutdownMachine(),
            "run_powershell" => RunPowerShell(payload),
            "update_third_party" => UpdateThirdPartyApp(payload),
            "docker_pull" => DockerPull(payload),
            "docker_load" => DockerLoad(payload),
            "docker_restart_container" => DockerRestartContainer(payload),
            _ => (false, "", $"Unknown command type: {commandType}")
        };
    }

    private static (bool, string, string) InstallOsUpdates()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var script = @"
$Session = New-Object -ComObject Microsoft.Update.Session
$Searcher = $Session.CreateUpdateSearcher()
$Results = $Searcher.Search('IsInstalled=0')
foreach ($update in $Results.Updates) { if (-not $update.EulaAccepted) { $update.AcceptEula() } }
$Downloader = $Session.CreateUpdateDownloader()
$Downloader.Updates = $Results.Updates
$Downloader.Download()
$Installer = New-Object -ComObject Microsoft.Update.Installer
$Installer.Updates = $Results.Updates
$Installer.IsForced = $true
$Installer.ForceQuiet = $true
$InstallResult = $Installer.Install()
Write-Output ""Installed $($Results.Updates.Count) updates. Result: $($InstallResult.ResultCode)""";
            return RunShell("powershell", $"-NoProfile -Command \"{script.Replace("\"", "\\\"")}\"");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            if (File.Exists("/usr/bin/apt"))
                return RunShell("bash", "-c \"apt update && apt upgrade -y 2>&1\"");
            if (File.Exists("/usr/bin/dnf"))
                return RunShell("bash", "-c \"dnf upgrade -y 2>&1\"");
            if (File.Exists("/usr/bin/yum"))
                return RunShell("bash", "-c \"yum update -y 2>&1\"");
        }

        return (false, "", "Unsupported OS");
    }

    private static (bool, string, string) InstallSelectedUpdates(string payload, Action<string>? onProgress = null)
    {
        var options = JsonSerializer.Deserialize<JsonElement>(payload);
        if (!options.TryGetProperty("update_ids", out var idsElement))
            return (false, "", "update_ids required");

        var updateIds = new List<string>();
        foreach (var id in idsElement.EnumerateArray())
            updateIds.Add(id.GetString() ?? "");

        if (updateIds.Count == 0)
            return (false, "", "No update IDs provided");

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var idsJoined = string.Join("','", updateIds.Select(id => id.Replace("'", "''")));
            var scriptPath = Path.Combine(Path.GetTempPath(), "sw_install_updates.ps1");
            var logPath = Path.Combine(Path.GetTempPath(), "sw_install_updates.log");

            var scriptContent = $@"
$ErrorActionPreference = 'Stop'
$log = '{logPath.Replace("'", "''")}'
function Log($msg) {{ Set-Content -Path $log -Value $msg }}
try {{
    Log '[10%] Searching for updates...'
    $Session = New-Object -ComObject Microsoft.Update.Session
    $Searcher = $Session.CreateUpdateSearcher()
    $Results = $Searcher.Search('IsInstalled=0')
    $ToInstall = New-Object -ComObject Microsoft.Update.UpdateColl
    $targetIds = @('{idsJoined}')
    foreach ($update in $Results.Updates) {{
        if ($targetIds -contains $update.Identity.UpdateID) {{
            if (-not $update.EulaAccepted) {{ $update.AcceptEula() }}
            $ToInstall.Add($update) | Out-Null
        }}
    }}
    if ($ToInstall.Count -eq 0) {{ Log 'No matching updates found'; exit 1 }}
    $total = $ToInstall.Count
    Log ""[20%] Downloading $total update(s)...""
    $Downloader = $Session.CreateUpdateDownloader()
    $Downloader.Updates = $ToInstall
    $dlResult = $Downloader.Download()
    Log ""[50%] Download complete. Installing $total update(s)...""
    # Install one by one for per-update progress
    $allResults = @()
    $anyFailed = $false
    $rebootNeeded = $false
    for ($i = 0; $i -lt $total; $i++) {{
        $pct = 50 + [math]::Floor(($i / $total) * 45)
        $name = $ToInstall.Item($i).Title
        if ($name.Length -gt 60) {{ $name = $name.Substring(0, 57) + '...' }}
        Log ""[$pct%] Installing ($($i+1)/$total): $name""
        $single = New-Object -ComObject Microsoft.Update.UpdateColl
        $single.Add($ToInstall.Item($i)) | Out-Null
        $Installer = New-Object -ComObject Microsoft.Update.Installer
        $Installer.Updates = $single
        $Installer.IsForced = $true
        $Installer.ForceQuiet = $true
        $singleResult = $Installer.Install()
        $ur = $singleResult.GetUpdateResult(0)
        $urc = $ur.ResultCode
        $urcText = switch($urc) {{ 2 {{'Succeeded'}} 3 {{'Succeeded with errors'}} 4 {{'Failed'}} 5 {{'Aborted'}} default {{""Unknown ($urc)""}} }}
        $allResults += ""  $($ToInstall.Item($i).Title): $urcText (HResult: 0x$($ur.HResult.ToString('X8')))""
        if ($urc -eq 4 -or $urc -eq 5) {{ $anyFailed = $true }}
        if ($singleResult.RebootRequired) {{ $rebootNeeded = $true }}
    }}
    $finalStatus = if ($anyFailed) {{ 'Failed' }} else {{ 'Succeeded' }}
    $resultLines = ""Installed $total update(s). Result: $finalStatus`r`n"" + ($allResults -join ""`r`n"")
    if ($rebootNeeded) {{ $resultLines += ""`r`n*** REBOOT REQUIRED to complete installation ***"" }}
    $rebootPending = $false
    if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Component Based Servicing\RebootPending') {{ $rebootPending = $true }}
    if (Test-Path 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\WindowsUpdate\Auto Update\RebootRequired') {{ $rebootPending = $true }}
    if ($rebootPending -and -not $rebootNeeded) {{ $resultLines += ""`r`nNote: System has a pending reboot from a previous operation"" }}
    Log ""[100%] $resultLines""
    if ($anyFailed) {{ exit 1 }}
}} catch {{
    Log ""ERROR: $($_.Exception.Message) | Type: $($_.Exception.GetType().FullName)""
    exit 1
}}
";
            File.WriteAllText(scriptPath, scriptContent);
            if (File.Exists(logPath)) File.Delete(logPath);

            // Try scheduled task as SYSTEM first (works when agent runs as service)
            // Fall back to direct PowerShell if not running elevated
            var taskName = "SystemWatchInstallUpdates";
            var startTime = DateTime.Now.AddMinutes(1).ToString("HH:mm");
            var createTask = RunShell("schtasks", $"/Create /TN \"{taskName}\" /TR \"powershell -NoProfile -ExecutionPolicy Bypass -File \\\"{scriptPath}\\\"\" /SC ONCE /ST {startTime} /RU SYSTEM /F");

            if (createTask.success)
            {
                var runTask = RunShell("schtasks", $"/Run /TN \"{taskName}\"");
                if (!runTask.success)
                {
                    RunShell("schtasks", $"/Delete /TN \"{taskName}\" /F");
                    // Fall through to direct execution
                }
                else
                {
                    string lastProgress = "";
                    for (int wait = 0; wait < 720; wait++)
                    {
                        System.Threading.Thread.Sleep(5000);
                        if (File.Exists(logPath) && new FileInfo(logPath).Length > 0)
                        {
                            var logContent = File.ReadAllText(logPath).Trim();
                            if (logContent != lastProgress && onProgress != null)
                            {
                                lastProgress = logContent;
                                onProgress(logContent);
                            }
                            if (logContent.Contains("Result:") || logContent.Contains("ERROR:") || logContent.Contains("[100%]"))
                                break;
                        }
                        else if (onProgress != null && wait % 6 == 0)
                        {
                            onProgress($"[5%] Waiting for install task to start... ({wait * 5}s)");
                        }
                    }

                    RunShell("schtasks", $"/Delete /TN \"{taskName}\" /F");

                    var result = File.Exists(logPath) ? File.ReadAllText(logPath).Trim() : "No output from install task";
                    try { File.Delete(scriptPath); File.Delete(logPath); } catch { }

                    if (result.Contains("Result: Succeeded") || result.Contains("REBOOT REQUIRED"))
                        OsUpdateScanner.SaveInstalledUpdateIds(updateIds);

                    var failed = result.Contains("Result: Failed") || result.Contains("ERROR:");
                    return (!failed, result, failed ? result : "");
                }
            }

            // Fallback: run PowerShell directly (works when running elevated or as admin user)
            var directResult = RunShell("powershell", $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"");
            var logOutput = File.Exists(logPath) ? File.ReadAllText(logPath).Trim() : "";
            var output = !string.IsNullOrEmpty(logOutput) ? logOutput : directResult.output;
            try { File.Delete(scriptPath); File.Delete(logPath); } catch { }

            if (output.Contains("Result: Succeeded") || output.Contains("REBOOT REQUIRED"))
                OsUpdateScanner.SaveInstalledUpdateIds(updateIds);

            var directFailed = output.Contains("Result: Failed") || output.Contains("ERROR:") || !directResult.success;
            return (!directFailed, output, directFailed ? output : "");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var packages = string.Join(" ", updateIds);
            if (File.Exists("/usr/bin/apt"))
                return RunShell("bash", $"-c \"apt install -y {packages} 2>&1\"");
            if (File.Exists("/usr/bin/dnf"))
                return RunShell("bash", $"-c \"dnf install -y {packages} 2>&1\"");
            if (File.Exists("/usr/bin/yum"))
                return RunShell("bash", $"-c \"yum install -y {packages} 2>&1\"");
        }

        return (false, "", "Unsupported OS");
    }

    private static (bool, string, string) UpdateOtelCollector(string payload)
    {
        var options = JsonSerializer.Deserialize<JsonElement>(payload);
        var targetVersion = options.TryGetProperty("version", out var v) ? v.GetString() ?? "latest" : "latest";

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var script = $@"
$version = '{targetVersion}'
$url = if ($version -eq 'latest') {{
    'https://github.com/open-telemetry/opentelemetry-collector-releases/releases/latest/download/otelcol-contrib_windows_amd64.msi'
}} else {{
    ""https://github.com/open-telemetry/opentelemetry-collector-releases/releases/download/v$version/otelcol-contrib_$($version)_windows_amd64.msi""
}}
$msiPath = ""$env:TEMP\otelcol.msi""
Invoke-WebRequest -Uri $url -OutFile $msiPath
Start-Process msiexec -ArgumentList ""/i $msiPath /quiet /norestart"" -Wait
Remove-Item $msiPath
Write-Output ""OTel Collector updated""";
            return RunShell("powershell", $"-NoProfile -Command \"{script.Replace("\"", "\\\"")}\"");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var versionArg = targetVersion == "latest" ? "" : $"--version {targetVersion}";
            if (File.Exists("/usr/bin/apt"))
                return RunShell("bash", $"-c \"apt install -y otelcol-contrib {versionArg} 2>&1 || (wget -O /tmp/otelcol.deb 'https://github.com/open-telemetry/opentelemetry-collector-releases/releases/latest/download/otelcol-contrib_linux_amd64.deb' && dpkg -i /tmp/otelcol.deb 2>&1)\"");
            return RunShell("bash", $"-c \"yum install -y otelcol-contrib {versionArg} 2>&1 || (wget -O /tmp/otelcol.rpm 'https://github.com/open-telemetry/opentelemetry-collector-releases/releases/latest/download/otelcol-contrib_linux_amd64.rpm' && rpm -Uvh /tmp/otelcol.rpm 2>&1)\"");
        }

        return (false, "", "Unsupported OS");
    }

    private static (bool, string, string) UpdateOtelConfig(string payload)
    {
        var options = JsonSerializer.Deserialize<JsonElement>(payload);
        var configPath = options.TryGetProperty("config_path", out var p) ? p.GetString() : null;
        var configContent = options.TryGetProperty("config_content", out var c) ? c.GetString() : null;

        if (string.IsNullOrEmpty(configPath) || string.IsNullOrEmpty(configContent))
            return (false, "", "config_path and config_content are required");

        try
        {
            var backupPath = configPath + ".bak." + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
            if (File.Exists(configPath))
                File.Copy(configPath, backupPath);

            File.WriteAllText(configPath, configContent);
            return (true, $"Config written to {configPath}, backup at {backupPath}", "");
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }

    private static readonly string[] WindowsOtelServiceNames =
        { "otelcol-contrib", "otelcol", "OpenTelemetry Collector", "opentelemetry-collector" };

    private static readonly string[] LinuxOtelServiceNames =
        { "otelcol-contrib", "otelcol", "opentelemetry-collector" };

    private static string? FindWindowsOtelService()
    {
        foreach (var name in WindowsOtelServiceNames)
        {
            var (s, o, _) = RunShell("sc", $"query \"{name}\"");
            if (s || o.Contains("SERVICE_NAME"))
                return name;
        }
        return null;
    }

    private static (bool, string, string) StartOtelService()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var svc = FindWindowsOtelService();
            if (svc == null) return (false, "", "OTel Collector service not found");
            RunShell("sc", $"config \"{svc}\" start= demand");
            return RunShell("sc", $"start \"{svc}\"");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            foreach (var name in LinuxOtelServiceNames)
            {
                var (s, o, e) = RunShell("systemctl", $"start {name}");
                if (s) return (s, o, e);
            }
            return (false, "", "OTel Collector service not found");
        }

        return (false, "", "Unsupported OS");
    }

    private static (bool, string, string) StopOtelService()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var svc = FindWindowsOtelService();
            if (svc == null) return (false, "", "OTel Collector service not found");
            return RunShell("sc", $"stop \"{svc}\"");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            foreach (var name in LinuxOtelServiceNames)
            {
                var (s, o, e) = RunShell("systemctl", $"stop {name}");
                if (s) return (s, o, e);
            }
            return (false, "", "OTel Collector service not found");
        }

        return (false, "", "Unsupported OS");
    }

    private static (bool, string, string) RestartOtelService()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var svc = FindWindowsOtelService();
            if (svc == null) return (false, "", "OTel Collector service not found");
            RunShell("sc", $"config \"{svc}\" start= demand");
            RunShell("sc", $"stop \"{svc}\"");
            System.Threading.Thread.Sleep(2000);
            return RunShell("sc", $"start \"{svc}\"");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            foreach (var name in LinuxOtelServiceNames)
            {
                var (s, o, e) = RunShell("systemctl", $"restart {name}");
                if (s) return (s, o, e);
            }
            return (false, "", "OTel Collector service not found");
        }

        return (false, "", "Unsupported OS");
    }

    private static (bool, string, string) UpdateAgent(string payload)
    {
        var options = JsonSerializer.Deserialize<JsonElement>(payload);
        var downloadUrl = options.TryGetProperty("download_url", out var u) ? u.GetString() ?? "" : "";
        var serverUrl = options.TryGetProperty("server_url", out var su) ? su.GetString() ?? "" : "";

        if (string.IsNullOrEmpty(downloadUrl))
            return (false, "", "download_url required");

        var currentExe = Environment.ProcessPath ?? "";
        var currentDir = Path.GetDirectoryName(currentExe) ?? ".";
        var tempDir = Path.Combine(Path.GetTempPath(), "SystemWatchUpdate");

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var updateZip = Path.Combine(tempDir, "agent-update.zip");
            var extractDir = Path.Combine(tempDir, "agent-files");
            var scriptPath = Path.Combine(tempDir, "do-update.ps1");
            var logPath = Path.Combine(tempDir, "update-log.txt");

            Directory.CreateDirectory(tempDir);

            var dlResult = RunShell("powershell", $"-NoProfile -Command \"Invoke-WebRequest -Uri '{downloadUrl}' -OutFile '{updateZip}'\"");
            if (!dlResult.success && !File.Exists(updateZip))
                return (false, "", $"Download failed: {dlResult.error}");

            var configFile = Path.Combine(currentDir, "appsettings.json").Replace("\\", "\\\\");
            var configBackup = Path.Combine(tempDir, "appsettings.backup.json").Replace("\\", "\\\\");

            var serverUrlLine = !string.IsNullOrEmpty(serverUrl)
                ? $@"
# Write correct ServerUrl into config
$config = Get-Content '{configBackup}' -Raw | ConvertFrom-Json
$config.ServerUrl = '{serverUrl}'
$config | ConvertTo-Json -Depth 10 | Set-Content '{configBackup}' -Encoding UTF8
"
                : "";

            var script = $@"
Start-Sleep -Seconds 5
$logFile = '{logPath.Replace("\\", "\\\\")}'
function Log($msg) {{ Add-Content $logFile ""$(Get-Date -Format 'HH:mm:ss') $msg"" }}
try {{
    Log 'Starting agent update...'
    # Backup current config
    if (Test-Path '{configFile}') {{
        Copy-Item '{configFile}' '{configBackup}' -Force
        Log 'Config backed up'
    }}
    {serverUrlLine}
    # Stop service
    Log 'Stopping service...'
    Stop-Service 'SystemWatch Agent' -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 5
    # Extract and copy
    if (Test-Path '{extractDir.Replace("\\", "\\\\")}') {{ Remove-Item '{extractDir.Replace("\\", "\\\\")}' -Recurse -Force }}
    Expand-Archive -Path '{updateZip.Replace("\\", "\\\\")}' -DestinationPath '{extractDir.Replace("\\", "\\\\")}' -Force
    Copy-Item '{extractDir.Replace("\\", "\\\\")}\\*' '{currentDir.Replace("\\", "\\\\")}\\' -Recurse -Force
    Log 'Files copied'
    # Restore config
    if (Test-Path '{configBackup}') {{
        Copy-Item '{configBackup}' '{configFile}' -Force
        Log 'Config restored'
    }}
    # Start service
    Start-Service 'SystemWatch Agent'
    Log 'Service started. Update complete.'
}} catch {{
    Log ""ERROR: $($_.Exception.Message)""
}} finally {{
    # Always ensure service is running
    $svc = Get-Service 'SystemWatch Agent' -ErrorAction SilentlyContinue
    if ($svc -and $svc.Status -ne 'Running') {{
        Log 'Service not running after update, forcing start...'
        Start-Service 'SystemWatch Agent' -ErrorAction SilentlyContinue
        Log 'Service force-started'
    }}
}}
";
            File.WriteAllText(scriptPath, script);

            var taskName = "SystemWatchAgentUpdate";
            var startTime = DateTime.Now.AddMinutes(1).ToString("HH:mm");
            var createTask = RunShell("schtasks", $"/Create /TN \"{taskName}\" /TR \"powershell -NoProfile -ExecutionPolicy Bypass -File \\\"{scriptPath}\\\"\" /SC ONCE /ST {startTime} /RU SYSTEM /F");

            if (createTask.success)
            {
                RunShell("schtasks", $"/Run /TN \"{taskName}\"");
                return (true, $"Agent update downloaded ({new FileInfo(updateZip).Length / 1024 / 1024} MB). Scheduled task will restart service in ~10 seconds.", "");
            }

            // Fallback: start detached process
            var psi = new ProcessStartInfo
            {
                FileName = "powershell",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"",
                UseShellExecute = true,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden
            };
            Process.Start(psi);
            return (true, $"Agent update downloaded ({new FileInfo(updateZip).Length / 1024 / 1024} MB). Service will restart in ~10 seconds.", "");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var script = $@"#!/bin/bash
sleep 5
wget -O /tmp/agent-update.tar.gz '{downloadUrl}'
cp '{currentDir}/appsettings.json' /tmp/appsettings.backup.json 2>/dev/null
systemctl stop systemwatch-agent
tar -xzf /tmp/agent-update.tar.gz -C '{currentDir}'
cp /tmp/appsettings.backup.json '{currentDir}/appsettings.json' 2>/dev/null
{(string.IsNullOrEmpty(serverUrl) ? "" : $"sed -i 's|\"ServerUrl\":.*|\"ServerUrl\": \"{serverUrl}\",|' '{currentDir}/appsettings.json'")}
systemctl start systemwatch-agent
rm -f /tmp/agent-update.tar.gz /tmp/appsettings.backup.json
";
            var scriptPath = "/tmp/sw-update.sh";
            File.WriteAllText(scriptPath, script);
            RunShell("chmod", $"+x {scriptPath}");
            RunShell("bash", $"-c \"nohup {scriptPath} &\"");

            return (true, "Agent update downloaded. Service will restart in ~10 seconds.", "");
        }

        return (false, "", "Unsupported OS");
    }

    private static (bool, string, string) RestartMachine()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return RunShell("shutdown", "/r /t 30 /c \"SystemWatch: Restart requested\"");
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return RunShell("shutdown", "-r +1 \"SystemWatch: Restart requested\"");
        return (false, "", "Unsupported OS");
    }

    private static (bool, string, string) ShutdownMachine()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return RunShell("shutdown", "/s /t 30 /c \"SystemWatch: Shutdown requested\"");
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return RunShell("shutdown", "-h +1 \"SystemWatch: Shutdown requested\"");
        return (false, "", "Unsupported OS");
    }

    private static (bool, string, string) RunPowerShell(string payload)
    {
        var options = JsonSerializer.Deserialize<JsonElement>(payload);
        var script = options.TryGetProperty("script", out var s) ? s.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(script))
            return (false, "", "script is required");

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var scriptPath = Path.Combine(Path.GetTempPath(), $"sw-script-{Guid.NewGuid():N}.ps1");
            File.WriteAllText(scriptPath, script);
            var result = RunShell("powershell", $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptPath}\"");
            try { File.Delete(scriptPath); } catch { }
            return result;
        }
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return RunShell("bash", $"-c \"{script.Replace("\"", "\\\"")}\"");
        return (false, "", "Unsupported OS");
    }

    private static (bool, string, string) UpdateThirdPartyApp(string payload)
    {
        var options = JsonSerializer.Deserialize<JsonElement>(payload);
        var appId = options.TryGetProperty("app_id", out var id) ? id.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(appId))
            return (false, "", "app_id required");

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var logPath = Path.Combine(Path.GetTempPath(), "sw_winget_update.log");
            var scriptPath = Path.Combine(Path.GetTempPath(), "sw_winget_update.ps1");
            var scriptContent = $@"
$log = '{logPath.Replace("'", "''")}'
try {{
    # Find winget path - SYSTEM doesn't have it in PATH
    $wingetPath = Get-ChildItem 'C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_*_x64__8wekyb3d8bbwe\winget.exe' -ErrorAction SilentlyContinue | Select-Object -Last 1 -ExpandProperty FullName
    if (-not $wingetPath) {{ $wingetPath = (Get-Command winget -ErrorAction SilentlyContinue).Source }}
    if (-not $wingetPath) {{ Set-Content $log 'ERROR: winget not found'; exit 1 }}
    $result = & $wingetPath upgrade --id '{appId.Replace("'", "''")}' --accept-package-agreements --accept-source-agreements --silent --force 2>&1 | Out-String
    Set-Content $log $result.Trim()
    if ($LASTEXITCODE -ne 0) {{ exit 1 }}
}} catch {{
    Set-Content $log ""ERROR: $($_.Exception.Message)""
    exit 1
}}
";
            File.WriteAllText(scriptPath, scriptContent);
            if (File.Exists(logPath)) File.Delete(logPath);

            var taskName = "SystemWatchWingetUpdate";
            var startTime = DateTime.Now.AddMinutes(1).ToString("HH:mm");
            var createTask = RunShell("schtasks", $"/Create /TN \"{taskName}\" /TR \"powershell -NoProfile -ExecutionPolicy Bypass -File \\\"{scriptPath}\\\"\" /SC ONCE /ST {startTime} /RU SYSTEM /F");

            if (createTask.success)
            {
                var runTask = RunShell("schtasks", $"/Run /TN \"{taskName}\"");
                if (runTask.success)
                {
                    for (int wait = 0; wait < 120; wait++)
                    {
                        System.Threading.Thread.Sleep(5000);
                        if (File.Exists(logPath) && new FileInfo(logPath).Length > 0)
                            break;
                    }
                    RunShell("schtasks", $"/Delete /TN \"{taskName}\" /F");
                    var result = File.Exists(logPath) ? File.ReadAllText(logPath).Trim() : "No output";
                    try { File.Delete(scriptPath); File.Delete(logPath); } catch { }
                    var failed = result.Contains("ERROR:") || result.Contains("failed");
                    return (!failed, result, failed ? result : "");
                }
                RunShell("schtasks", $"/Delete /TN \"{taskName}\" /F");
            }

            try { File.Delete(scriptPath); File.Delete(logPath); } catch { }
            return (false, "", "Failed to create scheduled task. Agent must run as a Windows Service (SYSTEM) to install updates without UAC prompts.");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            if (File.Exists("/usr/bin/apt"))
                return RunShell("apt", $"install -y {appId}");
            if (File.Exists("/usr/bin/dnf"))
                return RunShell("dnf", $"install -y {appId}");
        }

        return (false, "", "Unsupported OS");
    }

    private static (bool, string, string) DockerPull(string payload)
    {
        var options = JsonSerializer.Deserialize<JsonElement>(payload);
        var image = options.TryGetProperty("image", out var img) ? img.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(image))
            return (false, "", "image required");
        return RunShell("docker", $"pull {image}");
    }

    private static (bool, string, string) DockerLoad(string payload)
    {
        var options = JsonSerializer.Deserialize<JsonElement>(payload);
        var downloadUrl = options.TryGetProperty("download_url", out var u) ? u.GetString() ?? "" : "";
        var image = options.TryGetProperty("image", out var img) ? img.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(downloadUrl))
            return (false, "", "download_url required");

        var tempFile = Path.Combine(Path.GetTempPath(), $"docker-image-{Guid.NewGuid():N}.tar");
        try
        {
            var dlResult = RunShell(RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "powershell" : "wget",
                RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                    ? $"-NoProfile -Command \"Invoke-WebRequest -Uri '{downloadUrl}' -OutFile '{tempFile}'\""
                    : $"-O {tempFile} '{downloadUrl}'");
            if (!dlResult.success && !File.Exists(tempFile))
                return (false, "", $"Download failed: {dlResult.error}");

            var loadResult = RunShell("docker", $"load -i \"{tempFile}\"");
            return loadResult;
        }
        finally
        {
            try { if (File.Exists(tempFile)) File.Delete(tempFile); } catch { }
        }
    }

    private static (bool, string, string) DockerRestartContainer(string payload)
    {
        var options = JsonSerializer.Deserialize<JsonElement>(payload);
        var container = options.TryGetProperty("container", out var c) ? c.GetString() ?? "" : "";
        if (string.IsNullOrEmpty(container))
            return (false, "", "container name/id required");
        return RunShell("docker", $"restart {container}");
    }

    private static (bool, string, string) RunCustomCommand(string payload)
    {
        var options = JsonSerializer.Deserialize<JsonElement>(payload);
        var command = options.TryGetProperty("command", out var cmd) ? cmd.GetString() ?? "" : "";
        var args = options.TryGetProperty("arguments", out var a) ? a.GetString() ?? "" : "";

        return RunShell(command, args);
    }

    private static (bool success, string output, string error) RunShell(string command, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = command,
                Arguments = arguments,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process == null) return (false, "", "Failed to start process");

            var output = process.StandardOutput.ReadToEnd();
            var error = process.StandardError.ReadToEnd();
            process.WaitForExit(3600000); // 60 min timeout

            var success = process.ExitCode == 0;
            if (!success && string.IsNullOrEmpty(error) && !string.IsNullOrEmpty(output))
                error = output;
            return (success, output, error);
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }
}
