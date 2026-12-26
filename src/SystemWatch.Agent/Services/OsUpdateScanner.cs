using System.Diagnostics;
using System.Runtime.InteropServices;
using SystemWatch.Shared.Models;

namespace SystemWatch.Agent.Services;

public static class OsUpdateScanner
{
    public static (string osName, string osVersion, string kernelVersion) GetOsInfo()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            var osVersion = Environment.OSVersion.VersionString;
            return ("Windows", osVersion, "");
        }

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
        {
            var osRelease = "";
            try { osRelease = File.ReadAllText("/etc/os-release"); } catch { }
            var name = ExtractField(osRelease, "PRETTY_NAME") ?? "Linux";
            var version = ExtractField(osRelease, "PRETTY_NAME") ?? ExtractField(osRelease, "VERSION_ID") ?? "";
            var kernel = RunCommand("uname", "-r");
            return (name, version, kernel.Trim());
        }

        return ("Unknown", "", "");
    }

    public static List<UpdateInfo> GetAvailableUpdates()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return GetWindowsUpdates();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return GetLinuxUpdates();
        return new List<UpdateInfo>();
    }

    private static readonly string PendingRebootFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "SystemWatch", "pending-reboot-updates.txt");

    public static void SaveInstalledUpdateIds(IEnumerable<string> updateIds)
    {
        var dir = Path.GetDirectoryName(PendingRebootFile)!;
        Directory.CreateDirectory(dir);
        var existing = new HashSet<string>();
        if (File.Exists(PendingRebootFile))
            existing = new HashSet<string>(File.ReadAllLines(PendingRebootFile).Where(l => !string.IsNullOrWhiteSpace(l)));
        foreach (var id in updateIds) existing.Add(id);
        File.WriteAllLines(PendingRebootFile, existing);
    }

    public static void ClearPendingRebootFile()
    {
        if (File.Exists(PendingRebootFile))
            File.Delete(PendingRebootFile);
    }

    private static HashSet<string> GetPendingRebootUpdateIds()
    {
        if (!File.Exists(PendingRebootFile)) return new HashSet<string>();
        return new HashSet<string>(File.ReadAllLines(PendingRebootFile).Where(l => !string.IsNullOrWhiteSpace(l)));
    }

    private static List<UpdateInfo> GetWindowsUpdates()
    {
        var updates = new List<UpdateInfo>();
        var pendingRebootIds = GetPendingRebootUpdateIds();
        try
        {
            var script = @"
$Session = New-Object -ComObject Microsoft.Update.Session
$Searcher = $Session.CreateUpdateSearcher()
$Results = $Searcher.Search('IsInstalled=0')
foreach ($Update in $Results.Updates) {
    $severity = if ($Update.MsrcSeverity) { $Update.MsrcSeverity } else { 'Unspecified' }
    $kb = ''
    foreach ($article in $Update.KBArticleIDs) { $kb = $article; break }
    Write-Output ""$($Update.Identity.UpdateID)`t$($Update.Title)`t$severity`t$kb""
}";
            var output = RunCommand("powershell", $"-NoProfile -Command \"{script.Replace("\"", "\\\"")}\"");
            foreach (var line in output.Split('\n'))
            {
                var parts = line.Split('\t');
                if (parts.Length >= 2)
                {
                    var updateId = parts[0];
                    updates.Add(new UpdateInfo
                    {
                        UpdateId = updateId,
                        Title = parts[1],
                        Severity = parts.Length > 2 ? parts[2] : "Unspecified",
                        KbArticle = parts.Length > 3 ? parts[3].Trim() : "",
                        InstallState = pendingRebootIds.Contains(updateId) ? "PendingReboot" : "Missing"
                    });
                }
            }
        }
        catch { }
        return updates;
    }

    private static List<UpdateInfo> GetLinuxUpdates()
    {
        var updates = new List<UpdateInfo>();

        // Try apt (Debian/Ubuntu)
        try
        {
            RunCommand("apt", "update");
            var output = RunCommand("apt", "list --upgradable");
            foreach (var line in output.Split('\n'))
            {
                if (line.Contains("Listing...") || string.IsNullOrWhiteSpace(line)) continue;
                var parts = line.Split('/');
                if (parts.Length >= 1)
                {
                    var versionPart = line.Contains("[upgradable from:") ? line.Split(' ')[1] : "";
                    updates.Add(new UpdateInfo
                    {
                        UpdateId = parts[0],
                        Title = parts[0] + " " + versionPart,
                        Severity = "Unspecified"
                    });
                }
            }
        }
        catch { }

        // Try yum/dnf (RHEL/CentOS/Fedora)
        if (updates.Count == 0)
        {
            try
            {
                var cmd = File.Exists("/usr/bin/dnf") ? "dnf" : "yum";
                var output = RunCommand(cmd, "check-update");
                foreach (var line in output.Split('\n'))
                {
                    var parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && !line.StartsWith("Last") && !line.StartsWith("Loaded"))
                    {
                        updates.Add(new UpdateInfo
                        {
                            UpdateId = parts[0],
                            Title = $"{parts[0]} {parts[1]}",
                            Severity = "Unspecified"
                        });
                    }
                }
            }
            catch { }
        }

        return updates;
    }

    private static string? ExtractField(string content, string field)
    {
        foreach (var line in content.Split('\n'))
        {
            if (line.StartsWith(field + "="))
                return line[(field.Length + 1)..].Trim('"');
        }
        return null;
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
