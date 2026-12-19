using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace SystemWatch.Agent.Services;

public static class CommandExecutor
{
    public static (bool success, string output, string error) Execute(string commandType, string payload)
    {
        return commandType switch
        {
            "install_os_updates" => InstallOsUpdates(),
            "install_selected_updates" => InstallSelectedUpdates(payload),
            "install_otel_collector" => UpdateOtelCollector(payload),
            "update_otel_collector" => UpdateOtelCollector(payload),
            "update_otel_config" => UpdateOtelConfig(payload),
            "start_otel" => StartOtelService(),
            "stop_otel" => StopOtelService(),
            "restart_otel" => RestartOtelService(),
            "update_agent" => UpdateAgent(payload),
            "run_command" => RunCustomCommand(payload),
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
$Downloader = $Session.CreateUpdateDownloader()
$Downloader.Updates = $Results.Updates
$Downloader.Download()
$Installer = New-Object -ComObject Microsoft.Update.Installer
$Installer.Updates = $Results.Updates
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

    private static (bool, string, string) InstallSelectedUpdates(string payload)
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
            var script = $@"
$Session = New-Object -ComObject Microsoft.Update.Session
$Searcher = $Session.CreateUpdateSearcher()
$Results = $Searcher.Search('IsInstalled=0')
$ToInstall = New-Object -ComObject Microsoft.Update.UpdateColl
$targetIds = @('{idsJoined}')
foreach ($update in $Results.Updates) {{
    if ($targetIds -contains $update.Identity.UpdateID) {{
        $ToInstall.Add($update) | Out-Null
    }}
}}
if ($ToInstall.Count -eq 0) {{ Write-Output 'No matching updates found'; exit 1 }}
$Downloader = $Session.CreateUpdateDownloader()
$Downloader.Updates = $ToInstall
$Downloader.Download()
$Installer = New-Object -ComObject Microsoft.Update.Installer
$Installer.Updates = $ToInstall
$InstallResult = $Installer.Install()
Write-Output ""Installed $($ToInstall.Count) updates. Result: $($InstallResult.ResultCode)""";
            return RunShell("powershell", $"-NoProfile -Command \"{script.Replace("\"", "\\\"")}\"");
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

        if (string.IsNullOrEmpty(downloadUrl))
            return (false, "", "download_url required");

        var currentExe = Environment.ProcessPath ?? "";
        var currentDir = Path.GetDirectoryName(currentExe) ?? ".";
        var updatePath = Path.Combine(currentDir, "SystemWatch.Agent.update");

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var script = $@"
$url = '{downloadUrl}'
$updateZip = '{Path.Combine(currentDir, "agent-update.zip")}'
$extractDir = '{Path.Combine(currentDir, "agent-update")}'
Invoke-WebRequest -Uri $url -OutFile $updateZip
if (Test-Path $extractDir) {{ Remove-Item $extractDir -Recurse -Force }}
Expand-Archive $updateZip -DestinationPath $extractDir
Stop-Service SystemWatchAgent -ErrorAction SilentlyContinue
Start-Sleep -Seconds 2
Copy-Item ""$extractDir\*"" -Destination '{currentDir}' -Recurse -Force
Start-Service SystemWatchAgent -ErrorAction SilentlyContinue
Remove-Item $updateZip -Force
Remove-Item $extractDir -Recurse -Force
Write-Output 'Agent updated successfully'";
            return RunShell("powershell", $"-NoProfile -Command \"{script.Replace("\"", "\\\"")}\"");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var script = $"wget -O /tmp/agent-update.tar.gz '{downloadUrl}' && " +
                         $"systemctl stop systemwatch-agent; " +
                         $"tar -xzf /tmp/agent-update.tar.gz -C '{currentDir}' && " +
                         $"systemctl start systemwatch-agent && " +
                         $"rm -f /tmp/agent-update.tar.gz && echo 'Agent updated successfully'";
            return RunShell("bash", $"-c \"{script}\"");
        }

        return (false, "", "Unsupported OS");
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
            process.WaitForExit(300000); // 5 min timeout

            return (process.ExitCode == 0, output, error);
        }
        catch (Exception ex)
        {
            return (false, "", ex.Message);
        }
    }
}
