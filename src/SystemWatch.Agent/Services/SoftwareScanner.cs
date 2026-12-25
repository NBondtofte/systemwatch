using System.Diagnostics;
using System.Runtime.InteropServices;
using SystemWatch.Shared.Models;

namespace SystemWatch.Agent.Services;

public static class SoftwareScanner
{
    public static List<SoftwareInfo> GetInstalledSoftware()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return GetWindowsSoftware();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return GetLinuxSoftware();
        return new List<SoftwareInfo>();
    }

    private static List<SoftwareInfo> GetWindowsSoftware()
    {
        var software = new List<SoftwareInfo>();
        var regPaths = new[]
        {
            @"HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
            @"HKCU\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"
        };

        foreach (var regPath in regPaths)
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "reg",
                    Arguments = $"query \"{regPath}\" /s",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using var process = Process.Start(psi);
                if (process == null) continue;
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();

                ParseRegOutput(output, software);
            }
            catch { }
        }

        return software.Where(s => !string.IsNullOrWhiteSpace(s.Name)).DistinctBy(s => s.Name + s.Version).ToList();
    }

    private static void ParseRegOutput(string output, List<SoftwareInfo> software)
    {
        var current = new SoftwareInfo();
        foreach (var line in output.Split('\n'))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed)) continue;

            if (trimmed.StartsWith("HKEY_"))
            {
                if (!string.IsNullOrWhiteSpace(current.Name))
                    software.Add(current);
                current = new SoftwareInfo();
                continue;
            }

            if (trimmed.Contains("DisplayName    REG_SZ"))
                current.Name = ExtractRegValue(trimmed);
            else if (trimmed.Contains("DisplayVersion    REG_SZ"))
                current.Version = ExtractRegValue(trimmed);
            else if (trimmed.Contains("Publisher    REG_SZ"))
                current.Publisher = ExtractRegValue(trimmed);
            else if (trimmed.Contains("InstallDate    REG_SZ"))
                current.InstallDate = ExtractRegValue(trimmed);
        }
        if (!string.IsNullOrWhiteSpace(current.Name))
            software.Add(current);
    }

    private static string ExtractRegValue(string line)
    {
        var parts = line.Split("REG_SZ", 2);
        return parts.Length > 1 ? parts[1].Trim() : "";
    }

    private static List<SoftwareInfo> GetLinuxSoftware()
    {
        var software = new List<SoftwareInfo>();

        // Try dpkg (Debian/Ubuntu)
        try
        {
            var output = RunCommand("dpkg-query", "-W -f=${Package}\\t${Version}\\t${Maintainer}\\t${Status}\\n");
            foreach (var line in output.Split('\n'))
            {
                var parts = line.Split('\t');
                if (parts.Length >= 2 && (parts.Length < 4 || parts[3].Contains("installed")))
                {
                    software.Add(new SoftwareInfo
                    {
                        Name = parts[0].Trim(),
                        Version = parts.Length > 1 ? parts[1] : "",
                        Publisher = parts.Length > 2 ? parts[2] : ""
                    });
                }
            }
        }
        catch { }

        // Try rpm (RHEL/CentOS/Fedora)
        if (software.Count == 0)
        {
            try
            {
                var output = RunCommand("rpm", "-qa --queryformat '%{NAME}\t%{VERSION}-%{RELEASE}\t%{VENDOR}\n'");
                foreach (var line in output.Split('\n'))
                {
                    var parts = line.Split('\t');
                    if (parts.Length >= 1 && !string.IsNullOrWhiteSpace(parts[0]))
                    {
                        software.Add(new SoftwareInfo
                        {
                            Name = parts[0].Trim('\''),
                            Version = parts.Length > 1 ? parts[1] : "",
                            Publisher = parts.Length > 2 ? parts[2] : ""
                        });
                    }
                }
            }
            catch { }
        }

        return software;
    }

    private static string RunCommand(string command, string arguments)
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
        process.StandardError.ReadToEnd();
        if (!process.WaitForExit(60000)) { try { process.Kill(); } catch { } }
        return output;
    }
}
