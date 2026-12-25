using System.Diagnostics;
using System.Runtime.InteropServices;
using SystemWatch.Shared.Models;

namespace SystemWatch.Agent.Services;

public static class ThirdPartyUpdateScanner
{
    public static bool IsWingetAvailable()
    {
        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows)) return false;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "winget", Arguments = "--version",
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            proc.WaitForExit(5000);
            return proc.ExitCode == 0;
        }
        catch { return false; }
    }

    public static List<ThirdPartyUpdateInfo> GetAvailableUpdates()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return GetWingetUpdates();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return GetLinuxUpdates();
        return new List<ThirdPartyUpdateInfo>();
    }

    private static List<ThirdPartyUpdateInfo> GetWingetUpdates()
    {
        var updates = new List<ThirdPartyUpdateInfo>();
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "winget",
                Arguments = "upgrade --accept-source-agreements",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8
            };
            using var process = Process.Start(psi);
            if (process == null) return updates;

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(60000);

            var lines = output.Split('\n');
            int headerIndex = -1;
            int nameEnd = -1, idEnd = -1, versionEnd = -1, availableEnd = -1;

            for (int i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (line.Contains("Name") && line.Contains("Id") && line.Contains("Version") && line.Contains("Available"))
                {
                    headerIndex = i;
                    nameEnd = line.IndexOf("Id");
                    idEnd = line.IndexOf("Version");
                    versionEnd = line.IndexOf("Available");
                    availableEnd = line.IndexOf("Source");
                    if (availableEnd < 0) availableEnd = line.Length;
                    continue;
                }

                if (headerIndex < 0 || i <= headerIndex + 1) continue;
                if (line.Length < versionEnd || line.StartsWith('-') || string.IsNullOrWhiteSpace(line)) continue;
                if (line.Contains("upgrades available")) break;

                try
                {
                    var name = line[..Math.Min(nameEnd, line.Length)].Trim();
                    var id = line[nameEnd..Math.Min(idEnd, line.Length)].Trim();
                    var current = line[idEnd..Math.Min(versionEnd, line.Length)].Trim();
                    var available = line[versionEnd..Math.Min(availableEnd, line.Length)].Trim();
                    var source = availableEnd < line.Length ? line[availableEnd..].Trim() : "winget";

                    if (!string.IsNullOrEmpty(name) && !string.IsNullOrEmpty(available))
                    {
                        updates.Add(new ThirdPartyUpdateInfo
                        {
                            AppName = name,
                            AppId = id,
                            CurrentVersion = current,
                            AvailableVersion = available,
                            Source = source
                        });
                    }
                }
                catch { }
            }
        }
        catch { }
        return updates;
    }

    private static List<ThirdPartyUpdateInfo> GetLinuxUpdates()
    {
        var updates = new List<ThirdPartyUpdateInfo>();
        try
        {
            string cmd, args;
            if (File.Exists("/usr/bin/apt"))
            {
                cmd = "apt";
                args = "list --upgradable";
            }
            else if (File.Exists("/usr/bin/dnf"))
            {
                cmd = "dnf";
                args = "check-update --quiet";
            }
            else return updates;

            var psi = new ProcessStartInfo
            {
                FileName = cmd,
                Arguments = args,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using var process = Process.Start(psi);
            if (process == null) return updates;

            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(60000);

            foreach (var line in output.Split('\n'))
            {
                if (string.IsNullOrWhiteSpace(line) || line.Contains("Listing")) continue;
                var parts = line.Split(new[] { '/', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2)
                {
                    updates.Add(new ThirdPartyUpdateInfo
                    {
                        AppName = parts[0],
                        AppId = parts[0],
                        CurrentVersion = "",
                        AvailableVersion = parts.Length > 1 ? parts[1] : "",
                        Source = cmd
                    });
                }
            }
        }
        catch { }
        return updates;
    }
}
