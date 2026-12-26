using System.Diagnostics;
using SystemWatch.Shared.Models;

namespace SystemWatch.Agent.Services;

public static class DockerScanner
{
    public static bool IsDockerInstalled()
    {
        try
        {
            var output = RunCommand("docker", "--version");
            return !string.IsNullOrWhiteSpace(output) && output.Contains("Docker");
        }
        catch { return false; }
    }

    public static string GetDockerVersion()
    {
        try
        {
            var output = RunCommand("docker", "--version");
            return output.Trim();
        }
        catch { return ""; }
    }

    public static List<DockerImageModel> GetImages()
    {
        var images = new List<DockerImageModel>();
        try
        {
            var output = RunCommand("docker", "images --format \"{{.Repository}}\\t{{.Tag}}\\t{{.ID}}\\t{{.Digest}}\\t{{.CreatedAt}}\\t{{.Size}}\" --no-trunc");
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t');
                if (parts.Length < 6) continue;
                if (parts[0] == "<none>") continue;

                images.Add(new DockerImageModel
                {
                    Repository = parts[0].Trim(),
                    Tag = parts[1].Trim(),
                    ImageId = parts[2].Trim().Length > 19 ? parts[2].Trim()[7..19] : parts[2].Trim(),
                    LocalDigest = parts[3].Trim(),
                    Created = parts[4].Trim(),
                    Size = parts[5].Trim()
                });
            }
        }
        catch { }
        return images;
    }

    public static List<DockerContainerModel> GetContainers()
    {
        var containers = new List<DockerContainerModel>();
        try
        {
            var output = RunCommand("docker", "ps -a --format \"{{.ID}}\\t{{.Names}}\\t{{.Image}}\\t{{.Status}}\\t{{.Ports}}\\t{{.CreatedAt}}\"");
            foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var parts = line.Split('\t');
                if (parts.Length < 6) continue;

                containers.Add(new DockerContainerModel
                {
                    ContainerId = parts[0].Trim(),
                    Name = parts[1].Trim(),
                    Image = parts[2].Trim(),
                    Status = parts[3].Trim(),
                    Ports = parts[4].Trim(),
                    Created = parts[5].Trim()
                });
            }
        }
        catch { }
        return containers;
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
            process.StandardError.ReadToEnd();
            if (!process.WaitForExit(30000))
            {
                try { process.Kill(); } catch { }
            }
            return output;
        }
        catch { return ""; }
    }
}
