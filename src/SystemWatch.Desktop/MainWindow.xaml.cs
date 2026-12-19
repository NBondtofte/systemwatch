using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using SystemWatch.Core.Database;
using SystemWatch.Core.Services;
using SystemWatch.Shared.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace SystemWatch.Desktop;

public partial class MainWindow : Window
{
    private readonly SystemWatchDb _db;
    private readonly DispatcherTimer _refreshTimer;
    private readonly HttpClient _http;
    private List<MachineInfo> _machines = new();
    private MachineInfo? _selectedMachine;
    private WebApplication? _grpcServer;
    private string? _latestAgentDownloadUrl;
    private string _updateDir = "";

    public MainWindow()
    {
        InitializeComponent();

        var dbPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SystemWatch", "systemwatch.db");
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dbPath)!);
        _db = new SystemWatchDb(dbPath);

        _updateDir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SystemWatch", "updates");
        System.IO.Directory.CreateDirectory(_updateDir);

        _http = new HttpClient();
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("SystemWatch/1.0");

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _refreshTimer.Tick += (_, _) => RefreshMachines();

        Loaded += MainWindow_Loaded;
    }

    // ── Startup ──

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await StartGrpcServer();
        RefreshMachines();
        _refreshTimer.Start();
        _ = LoadOtelVersions();
        _ = CheckLatestAgentRelease();
    }

    private async Task StartGrpcServer()
    {
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.ListenAnyIP(5000, lo =>
                {
                    lo.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2;
                });
                options.ListenAnyIP(5001, lo =>
                {
                    lo.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1;
                });
            });
            builder.Services.AddGrpc();
            builder.Services.AddSingleton(_db);

            _grpcServer = builder.Build();
            _grpcServer.MapGrpcService<AgentHubService>();

            _grpcServer.MapGet("/agent-update/{filename}", (string filename) =>
            {
                var filePath = System.IO.Path.Combine(_updateDir, filename);
                if (!System.IO.File.Exists(filePath))
                    return Results.NotFound();
                return Results.File(filePath, "application/octet-stream", filename);
            });

            _ = Task.Run(() => _grpcServer.RunAsync());
            await Task.Delay(500);

            ServerStatusText.Text = "Online :5000";
            ServerDot.Fill = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#22c55e"));
            StatusText.Text = "gRPC server started on port 5000";
        }
        catch (Exception ex)
        {
            ServerStatusText.Text = "Error";
            ServerDot.Fill = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#ef4444"));
            StatusText.Text = $"Server error: {ex.Message}";
        }
    }

    // ── Navigation ──

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (DashboardPage == null) return;

        if (sender == NavDashboard)
        {
            DashboardPage.Visibility = Visibility.Visible;
            MachineDetailPage.Visibility = Visibility.Collapsed;
            PageTitle.Text = "Dashboard";
            PageSubtitle.Text = " — System Overview";
        }
        else
        {
            DashboardPage.Visibility = Visibility.Collapsed;
            MachineDetailPage.Visibility = Visibility.Visible;

            if (sender == NavMachines)
            {
                PageTitle.Text = "Machines";
                PageSubtitle.Text = _selectedMachine != null ? $" — {_selectedMachine.Hostname}" : "";
                DetailTabs.SelectedIndex = 0;
            }
            else if (sender == NavUpdates)
            {
                PageTitle.Text = "OS Updates";
                PageSubtitle.Text = _selectedMachine != null ? $" — {_selectedMachine.Hostname}" : "";
                DetailTabs.SelectedIndex = 1;
            }
            else if (sender == NavSoftware)
            {
                PageTitle.Text = "Software Inventory";
                PageSubtitle.Text = _selectedMachine != null ? $" — {_selectedMachine.Hostname}" : "";
                DetailTabs.SelectedIndex = 0;
            }
            else if (sender == NavOtel)
            {
                PageTitle.Text = "OTel Collector";
                PageSubtitle.Text = _selectedMachine != null ? $" — {_selectedMachine.Hostname}" : "";
                DetailTabs.SelectedIndex = 2;
            }
        }
    }

    // ── Refresh ──

    private void RefreshMachines()
    {
        _machines = _db.GetAllMachines();
        var selectedId = _selectedMachine?.AgentId;
        MachineList.ItemsSource = null;
        MachineList.ItemsSource = _machines;

        if (selectedId != null)
        {
            var reselect = _machines.FirstOrDefault(m => m.AgentId == selectedId);
            if (reselect != null)
            {
                MachineList.SelectedItem = reselect;
                LoadMachineDetails(reselect);
            }
        }

        UpdateDashboardStats();
        StatusText.Text = $"{_machines.Count} devices — {_machines.Count(m => m.Status == MachineStatus.Online)} online";
    }

    private void UpdateDashboardStats()
    {
        var total = _machines.Count;
        var online = _machines.Count(m => m.Status == MachineStatus.Online);
        var offline = total - online;

        StatTotalMachines.Text = total.ToString();
        StatOnline.Text = online.ToString();
        StatOffline.Text = offline.ToString();

        var totalUpdates = 0;
        var totalSoftware = 0;
        foreach (var m in _machines)
        {
            totalUpdates += _db.GetOsUpdates(m.AgentId).Count;
            totalSoftware += _db.GetSoftware(m.AgentId).Count;
        }
        StatPendingUpdates.Text = totalUpdates.ToString();
        StatSoftwareCount.Text = totalSoftware.ToString();

        DashboardMachineGrid.ItemsSource = _machines;
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshMachines();

    // ── Machine selection ──

    private void MachineList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MachineList.SelectedItem is MachineInfo machine)
        {
            _selectedMachine = machine;
            LoadMachineDetails(machine);

            if (NavDashboard.IsChecked == true)
            {
                NavMachines.IsChecked = true;
            }
            else
            {
                PageSubtitle.Text = $" — {machine.Hostname}";
            }
        }
    }

    private void LoadMachineDetails(MachineInfo machine)
    {
        OverviewPanel.Children.Clear();
        OverviewPanel.Orientation = Orientation.Horizontal;
        AddInfoChip("Hostname", machine.Hostname);
        AddInfoChip("OS", $"{machine.OsType} {machine.OsVersion}");
        AddInfoChip("IP", machine.IpAddress);
        AddInfoChip("Agent", machine.AgentVersion);
        AddInfoChip("Status", machine.Status.ToString());
        AddInfoChip("Last Seen", machine.LastSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));

        var software = _db.GetSoftware(machine.AgentId);
        machine.InstalledSoftware = software;
        SoftwareGrid.ItemsSource = software;
        SoftwareCount.Text = $"{software.Count} packages";
        SoftwareSearch.Text = "";

        var updates = _db.GetOsUpdates(machine.AgentId);
        machine.AvailableUpdates = updates;
        UpdatesGrid.ItemsSource = updates;
        UpdateSelectionCount.Text = $"{updates.Count} available";

        var otel = _db.GetOtelCollector(machine.AgentId);
        machine.OtelCollector = otel;
        if (otel != null)
        {
            OtelInstalled.Text = otel.IsInstalled ? "Yes" : "No";
            OtelInstalled.Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(otel.IsInstalled ? "#22c55e" : "#ef4444"));
            OtelVersion.Text = string.IsNullOrEmpty(otel.Version) ? "—" : otel.Version;
            OtelStatus.Text = string.IsNullOrEmpty(otel.ServiceStatus) ? "—" : otel.ServiceStatus;
            OtelStatus.Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(
                    otel.ServiceStatus == "Running" ? "#22c55e" : "#f59e0b"));
            OtelConfigPath.Text = string.IsNullOrEmpty(otel.ConfigPath) ? "—" : otel.ConfigPath;
            OtelConfigEditor.Text = otel.ConfigContent;
        }
        else
        {
            OtelInstalled.Text = "No data";
            OtelVersion.Text = "—";
            OtelStatus.Text = "—";
            OtelConfigPath.Text = "—";
            OtelConfigEditor.Text = "";
        }
    }

    private void AddInfoChip(string label, string value)
    {
        var border = new Border
        {
            Background = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#12141c")),
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(0, 0, 8, 0)
        };
        var sp = new StackPanel { Orientation = Orientation.Horizontal };
        sp.Children.Add(new TextBlock
        {
            Text = label + ": ",
            FontSize = 11,
            Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#6b7080"))
        });
        sp.Children.Add(new TextBlock
        {
            Text = value,
            FontSize = 11,
            FontWeight = FontWeights.Medium,
            Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#c8ccd6"))
        });
        border.Child = sp;
        OverviewPanel.Children.Add(border);
    }

    // ── Software search ──

    private void SoftwareSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var search = SoftwareSearch.Text;
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(search) ? Visibility.Visible : Visibility.Collapsed;

        if (_selectedMachine == null) return;

        if (string.IsNullOrWhiteSpace(search))
        {
            SoftwareGrid.ItemsSource = _selectedMachine.InstalledSoftware;
            SoftwareCount.Text = $"{_selectedMachine.InstalledSoftware.Count} packages";
        }
        else
        {
            var filtered = _selectedMachine.InstalledSoftware
                .Where(s => s.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                         || s.Publisher.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();
            SoftwareGrid.ItemsSource = filtered;
            SoftwareCount.Text = $"{filtered.Count} of {_selectedMachine.InstalledSoftware.Count}";
        }
    }

    // ── OTel versions ──

    private async Task LoadOtelVersions()
    {
        OtelVersionCombo.Items.Clear();
        OtelVersionCombo.Items.Add("Loading...");
        OtelVersionCombo.SelectedIndex = 0;

        try
        {
            var json = await _http.GetStringAsync(
                "https://api.github.com/repos/open-telemetry/opentelemetry-collector-releases/releases?per_page=20");
            var releases = JsonSerializer.Deserialize<JsonElement>(json);

            OtelVersionCombo.Items.Clear();
            var count = 0;
            foreach (var release in releases.EnumerateArray())
            {
                if (count >= 3) break;
                var tag = release.GetProperty("tag_name").GetString() ?? "";
                if (!tag.StartsWith("v") || tag.Contains("/")) continue;
                OtelVersionCombo.Items.Add(tag.TrimStart('v'));
                count++;
            }
            if (OtelVersionCombo.Items.Count > 0)
                OtelVersionCombo.SelectedIndex = 0;
        }
        catch
        {
            OtelVersionCombo.Items.Clear();
            OtelVersionCombo.Items.Add("latest");
            OtelVersionCombo.SelectedIndex = 0;
        }
    }

    // ── Agent release from GitHub ──

    private async Task CheckLatestAgentRelease()
    {
        try
        {
            var json = await _http.GetStringAsync(
                "https://api.github.com/repos/NBondtofte/systemwatch/releases/latest");
            var release = JsonSerializer.Deserialize<JsonElement>(json);
            var tag = release.GetProperty("tag_name").GetString() ?? "unknown";
            LatestAgentVersion.Text = $"Latest: {tag}";

            foreach (var asset in release.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (name.Contains("win-x64") && name.EndsWith(".zip"))
                {
                    _latestAgentDownloadUrl = asset.GetProperty("browser_download_url").GetString();
                    break;
                }
            }
            AgentUpdateStatus.Text = _latestAgentDownloadUrl != null ? "Agent release available" : "";
        }
        catch
        {
            LatestAgentVersion.Text = "No releases yet";
        }
    }

    private async void DownloadLatestAgent_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_latestAgentDownloadUrl))
        {
            MessageBox.Show("No agent release available on GitHub yet.\n\nPush a tag (e.g. v1.0.0) to trigger a release build.",
                "No Release", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            StatusText.Text = "Downloading latest agent release...";
            AgentUpdateStatus.Text = "Downloading...";

            var fileName = "SystemWatchAgent-win-x64.zip";
            var destPath = System.IO.Path.Combine(_updateDir, fileName);

            using var response = await _http.GetAsync(_latestAgentDownloadUrl);
            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync();
            await System.IO.File.WriteAllBytesAsync(destPath, bytes);

            StatusText.Text = $"Agent downloaded: {fileName} ({bytes.Length / 1024 / 1024} MB)";
            AgentUpdateStatus.Text = "Ready to deploy";

            MessageBox.Show($"Agent package downloaded and ready to deploy.\n\nSelect a machine and use 'Deploy Agent' to push the update.",
                "Download Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Download failed: {ex.Message}";
            AgentUpdateStatus.Text = "Download failed";
        }
    }

    // ── Deploy agent to machine ──

    private void UpdateAgent_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_selectedMachine == null)
            {
                MessageBox.Show("Select a machine first.", "Deploy Agent", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var agentZip = System.IO.Path.Combine(_updateDir, "SystemWatchAgent-win-x64.zip");
            if (!System.IO.File.Exists(agentZip))
            {
                var result = MessageBox.Show(
                    "No agent package found. Would you like to select a ZIP file manually?",
                    "Deploy Agent", MessageBoxButton.YesNo, MessageBoxImage.Question);

                if (result != MessageBoxResult.Yes) return;

                var dialog = new Microsoft.Win32.OpenFileDialog
                {
                    Title = "Select agent update package (ZIP)",
                    Filter = "ZIP files (*.zip)|*.zip"
                };
                if (dialog.ShowDialog() != true) return;

                var fileName = $"agent-update-{DateTime.UtcNow:yyyyMMddHHmmss}.zip";
                System.IO.File.Copy(dialog.FileName, System.IO.Path.Combine(_updateDir, fileName), true);
                agentZip = System.IO.Path.Combine(_updateDir, fileName);
            }

            var confirm = MessageBox.Show(
                $"Deploy agent update to {_selectedMachine.Hostname}?\n\nThe agent will download the update from this machine and restart.",
                "Confirm Deploy", MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (confirm == MessageBoxResult.Yes)
            {
                var localIp = GetLocalIp();
                var zipName = System.IO.Path.GetFileName(agentZip);
                var downloadUrl = $"http://{localIp}:5001/agent-update/{zipName}";

                _db.AddCommand(new PendingCommand
                {
                    AgentId = _selectedMachine.AgentId,
                    CommandType = "update_agent",
                    Payload = JsonSerializer.Serialize(new { download_url = downloadUrl })
                });
                StatusText.Text = $"Agent deploy queued for {_selectedMachine.Hostname}";
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Error: {ex.Message}", "Deploy Agent Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ── OS Updates ──

    private void InstallSelectedUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;

        var selectedUpdates = _selectedMachine.AvailableUpdates.Where(u => u.IsSelected).ToList();
        if (selectedUpdates.Count == 0)
        {
            MessageBox.Show("No updates selected.", "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var titles = string.Join("\n", selectedUpdates.Select(u => $"  - {u.Title}"));
        var result = MessageBox.Show(
            $"Install {selectedUpdates.Count} update(s) on {_selectedMachine.Hostname}?\n\n{titles}\n\nThis may require a reboot.",
            "Confirm Update", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            _db.AddCommand(new PendingCommand
            {
                AgentId = _selectedMachine.AgentId,
                CommandType = "install_selected_updates",
                Payload = JsonSerializer.Serialize(new { update_ids = selectedUpdates.Select(u => u.UpdateId).ToList() })
            });
            StatusText.Text = $"{selectedUpdates.Count} update(s) queued for {_selectedMachine.Hostname}";
        }
    }

    private void InstallUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;

        var result = MessageBox.Show(
            $"Install all available OS updates on {_selectedMachine.Hostname}?\n\nThis may require a reboot.",
            "Confirm Update", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            _db.AddCommand(new PendingCommand
            {
                AgentId = _selectedMachine.AgentId,
                CommandType = "install_os_updates",
                Payload = ""
            });
            StatusText.Text = $"Update command queued for {_selectedMachine.Hostname}";
        }
    }

    // ── OTel actions ──

    private void InstallOtel_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;
        var version = OtelVersionCombo.SelectedItem?.ToString() ?? "latest";

        if (MessageBox.Show($"Install OTel Collector v{version} on {_selectedMachine.Hostname}?",
                "Confirm", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
        {
            _db.AddCommand(new PendingCommand
            {
                AgentId = _selectedMachine.AgentId,
                CommandType = "install_otel_collector",
                Payload = JsonSerializer.Serialize(new { version })
            });
            StatusText.Text = $"OTel v{version} install queued for {_selectedMachine.Hostname}";
        }
    }

    private void UpdateOtel_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;
        var version = OtelVersionCombo.SelectedItem?.ToString() ?? "latest";

        if (MessageBox.Show($"Update OTel Collector to v{version} on {_selectedMachine.Hostname}?",
                "Confirm", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
        {
            _db.AddCommand(new PendingCommand
            {
                AgentId = _selectedMachine.AgentId,
                CommandType = "update_otel_collector",
                Payload = JsonSerializer.Serialize(new { version })
            });
            StatusText.Text = $"OTel v{version} update queued for {_selectedMachine.Hostname}";
        }
    }

    private void SaveOtelConfig_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine?.OtelCollector == null) return;
        var configPath = _selectedMachine.OtelCollector.ConfigPath;
        if (string.IsNullOrEmpty(configPath))
        {
            MessageBox.Show("No config path known.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (MessageBox.Show($"Save config and restart on {_selectedMachine.Hostname}?",
                "Confirm", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
        {
            _db.AddCommand(new PendingCommand
            {
                AgentId = _selectedMachine.AgentId,
                CommandType = "update_otel_config",
                Payload = JsonSerializer.Serialize(new { config_path = configPath, config_content = OtelConfigEditor.Text })
            });
            _db.AddCommand(new PendingCommand { AgentId = _selectedMachine.AgentId, CommandType = "restart_otel" });
            StatusText.Text = $"Config + restart queued for {_selectedMachine.Hostname}";
        }
    }

    private void StartOtel_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;
        _db.AddCommand(new PendingCommand { AgentId = _selectedMachine.AgentId, CommandType = "start_otel" });
        StatusText.Text = $"OTel start queued for {_selectedMachine.Hostname}";
    }

    private void StopOtel_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;
        if (MessageBox.Show($"Stop OTel service on {_selectedMachine.Hostname}?", "Confirm", MessageBoxButton.YesNo) == MessageBoxResult.Yes)
        {
            _db.AddCommand(new PendingCommand { AgentId = _selectedMachine.AgentId, CommandType = "stop_otel" });
            StatusText.Text = $"OTel stop queued for {_selectedMachine.Hostname}";
        }
    }

    private void RestartOtel_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;
        _db.AddCommand(new PendingCommand { AgentId = _selectedMachine.AgentId, CommandType = "restart_otel" });
        StatusText.Text = $"OTel restart queued for {_selectedMachine.Hostname}";
    }

    // ── Helpers ──

    private static string GetLocalIp()
    {
        try
        {
            var host = System.Net.Dns.GetHostEntry(System.Net.Dns.GetHostName());
            foreach (var ip in host.AddressList)
                if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    return ip.ToString();
        }
        catch { }
        return "localhost";
    }

    protected override void OnClosed(EventArgs e)
    {
        _refreshTimer.Stop();
        _http.Dispose();
        _grpcServer?.StopAsync().Wait(2000);
        base.OnClosed(e);
    }
}
