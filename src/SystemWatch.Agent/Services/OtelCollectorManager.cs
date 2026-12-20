using System.Diagnostics;
using System.Runtime.InteropServices;
using SystemWatch.Shared.Models;

namespace SystemWatch.Agent.Services;

public static class OtelCollectorManager
{
    public static OtelCollectorInfo GetStatus()
    {
        var info = new OtelCollectorInfo();

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            info = GetWindowsOtelStatus();
        }
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            info = GetLinuxOtelStatus();
        }

        return info;
    }

    private static readonly string[] WindowsServiceNames =
        { "otelcol-contrib", "otelcol", "OpenTelemetry Collector", "opentelemetry-collector" };

    private static OtelCollectorInfo GetWindowsOtelStatus()
    {
        var info = new OtelCollectorInfo();

        foreach (var serviceName in WindowsServiceNames)
        {
            var serviceOutput = RunCommand("sc", $"query \"{serviceName}\"");
            if (serviceOutput.Contains("SERVICE_NAME"))
            {
                info.IsInstalled = true;
                info.ServiceStatus = serviceOutput.Contains("RUNNING") ? "Running" :
                                     serviceOutput.Contains("STOPPED") ? "Stopped" : "Unknown";
                break;
            }
        }

        if (info.IsInstalled)
        {
            var exePaths = new[]
            {
                @"C:\Program Files\OpenTelemetry Collector\otelcol-contrib.exe",
                @"C:\Program Files\OpenTelemetry Collector\otelcol.exe",
                @"C:\ProgramData\otelcol\otelcol-contrib.exe",
                @"C:\ProgramData\otelcol\otelcol.exe"
            };

            foreach (var exe in exePaths)
            {
                if (!File.Exists(exe)) continue;
                try
                {
                    var fi = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe);
                    if (!string.IsNullOrEmpty(fi.ProductVersion))
                    {
                        info.Version = fi.ProductVersion;
                        break;
                    }
                }
                catch { }

                var versionOutput = RunCommand(exe, "--version");
                if (!string.IsNullOrWhiteSpace(versionOutput))
                {
                    info.Version = ParseVersion(versionOutput);
                    break;
                }
            }

            if (string.IsNullOrEmpty(info.Version))
            {
                var versionOutput = RunCommand("otelcol-contrib", "--version");
                if (string.IsNullOrWhiteSpace(versionOutput))
                    versionOutput = RunCommand("otelcol", "--version");
                if (!string.IsNullOrWhiteSpace(versionOutput))
                    info.Version = ParseVersion(versionOutput);
            }

            if (string.IsNullOrEmpty(info.Version))
            {
                var msiOutput = RunCommand("powershell", "-NoProfile -Command \"(Get-ItemProperty 'HKLM:\\SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Uninstall\\*' | Where-Object { $_.DisplayName -like '*OpenTelemetry*' -or $_.DisplayName -like '*otelcol*' } | Select-Object -First 1).DisplayVersion\"");
                if (!string.IsNullOrWhiteSpace(msiOutput) && msiOutput.Trim().Any(char.IsDigit))
                    info.Version = msiOutput.Trim();
            }
        }

        var configPaths = new[]
        {
            @"C:\Program Files\OpenTelemetry Collector\config.yaml",
            @"C:\ProgramData\otelcol\config.yaml",
            @"C:\ProgramData\OpenTelemetry Collector\config.yaml",
            @"C:\otelcol\config.yaml"
        };
        foreach (var path in configPaths)
        {
            if (File.Exists(path))
            {
                info.ConfigPath = path;
                try { info.ConfigContent = File.ReadAllText(path); } catch { }
                break;
            }
        }

        return info;
    }

    private static OtelCollectorInfo GetLinuxOtelStatus()
    {
        var info = new OtelCollectorInfo();

        var serviceOutput = RunCommand("systemctl", "status otelcol");
        if (!serviceOutput.Contains("could not be found") && !serviceOutput.Contains("not-found"))
        {
            info.IsInstalled = true;
            info.ServiceStatus = serviceOutput.Contains("active (running)") ? "Running" :
                                 serviceOutput.Contains("inactive") ? "Stopped" : "Unknown";
        }

        if (!info.IsInstalled)
        {
            serviceOutput = RunCommand("systemctl", "status otelcol-contrib");
            if (!serviceOutput.Contains("could not be found") && !serviceOutput.Contains("not-found"))
            {
                info.IsInstalled = true;
                info.ServiceStatus = serviceOutput.Contains("active (running)") ? "Running" :
                                     serviceOutput.Contains("inactive") ? "Stopped" : "Unknown";
            }
        }

        if (info.IsInstalled)
        {
            var versionOutput = RunCommand("otelcol", "--version");
            if (string.IsNullOrWhiteSpace(versionOutput))
                versionOutput = RunCommand("otelcol-contrib", "--version");
            info.Version = ParseVersion(versionOutput);
        }

        var linuxConfigPaths = new[]
        {
            "/etc/otelcol/config.yaml",
            "/etc/otelcol-contrib/config.yaml",
            "/etc/otel-collector/config.yaml"
        };
        foreach (var path in linuxConfigPaths)
        {
            if (File.Exists(path))
            {
                info.ConfigPath = path;
                try { info.ConfigContent = File.ReadAllText(path); } catch { }
                break;
            }
        }

        return info;
    }

    private static string ParseVersion(string output)
    {
        foreach (var line in output.Split('\n'))
        {
            if (line.Contains("version") || line.Contains("Version"))
            {
                var parts = line.Split(' ');
                foreach (var part in parts)
                {
                    if (part.Any(char.IsDigit) && part.Contains('.'))
                        return part.Trim();
                }
            }
        }
        return output.Trim().Split('\n').FirstOrDefault()?.Trim() ?? "";
    }

    private static string RunCommand(string command, string arguments)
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
            if (process == null) return "";
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(5000);
            return output;
        }
        catch
        {
            return "";
        }
    }
}
