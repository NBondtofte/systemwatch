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
    private List<MachineInfo> _machines = new();
    private MachineInfo? _selectedMachine;
    private WebApplication? _grpcServer;

    public MainWindow()
    {
        InitializeComponent();

        var dbPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SystemWatch", "systemwatch.db");
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(dbPath)!);
        _db = new SystemWatchDb(dbPath);

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _refreshTimer.Tick += (_, _) => RefreshMachines();

        Loaded += MainWindow_Loaded;
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await StartGrpcServer();
        RefreshMachines();
        _refreshTimer.Start();
        await LoadOtelVersions();
    }

    private async Task StartGrpcServer()
    {
        try
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.ListenAnyIP(5000, listenOptions =>
                {
                    listenOptions.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http2;
                });
            });
            builder.Services.AddGrpc();
            builder.Services.AddSingleton(_db);

            _grpcServer = builder.Build();
            _grpcServer.MapGrpcService<AgentHubService>();

            var updateDir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "SystemWatch", "updates");
            System.IO.Directory.CreateDirectory(updateDir);
            _grpcServer.MapGet("/agent-update/{filename}", (string filename) =>
            {
                var filePath = System.IO.Path.Combine(updateDir, filename);
                if (!System.IO.File.Exists(filePath))
                    return Results.NotFound();
                return Results.File(filePath, "application/octet-stream", filename);
            });

            _ = Task.Run(() => _grpcServer.RunAsync());
            await Task.Delay(500);

            ServerStatusText.Text = "Listening on :5000";
            ServerStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#a6e3a1"));
            StatusText.Text = "gRPC server started on port 5000";
        }
        catch (Exception ex)
        {
            ServerStatusText.Text = "Error";
            ServerStatusText.Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#f38ba8"));
            StatusText.Text = $"Server error: {ex.Message}";
        }
    }

    private void RefreshMachines()
    {
        _machines = _db.GetAllMachines();
        var selectedId = _selectedMachine?.AgentId;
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

        StatusText.Text = $"Machines: {_machines.Count} total, {_machines.Count(m => m.Status == MachineStatus.Online)} online";
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e) => RefreshMachines();

    private void MachineList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MachineList.SelectedItem is MachineInfo machine)
        {
            _selectedMachine = machine;
            LoadMachineDetails(machine);
        }
    }

    private void LoadMachineDetails(MachineInfo machine)
    {
        // Overview
        OverviewPanel.Children.Clear();
        AddOverviewRow("Hostname", machine.Hostname);
        AddOverviewRow("Agent ID", machine.AgentId);
        AddOverviewRow("OS", $"{machine.OsType} {machine.OsVersion}");
        AddOverviewRow("IP Address", machine.IpAddress);
        AddOverviewRow("Agent Version", machine.AgentVersion);
        AddOverviewRow("Status", machine.Status.ToString());
        AddOverviewRow("Last Seen", machine.LastSeen.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"));

        // Software
        var software = _db.GetSoftware(machine.AgentId);
        machine.InstalledSoftware = software;
        SoftwareGrid.ItemsSource = software;
        SoftwareSearch.Text = "";

        // Updates
        var updates = _db.GetOsUpdates(machine.AgentId);
        machine.AvailableUpdates = updates;
        UpdatesGrid.ItemsSource = updates;

        // OTel
        var otel = _db.GetOtelCollector(machine.AgentId);
        machine.OtelCollector = otel;
        if (otel != null)
        {
            OtelInstalled.Text = otel.IsInstalled ? "Yes" : "No";
            OtelVersion.Text = otel.Version;
            OtelStatus.Text = otel.ServiceStatus;
            OtelConfigPath.Text = otel.ConfigPath;
            OtelConfigEditor.Text = otel.ConfigContent;
        }
        else
        {
            OtelInstalled.Text = "No data";
            OtelVersion.Text = "-";
            OtelStatus.Text = "-";
            OtelConfigPath.Text = "-";
            OtelConfigEditor.Text = "";
        }
    }

    private void AddOverviewRow(string label, string value)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
        sp.Children.Add(new TextBlock
        {
            Text = label + ":",
            Width = 120,
            FontWeight = FontWeights.SemiBold,
            Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#89b4fa"))
        });
        sp.Children.Add(new TextBlock
        {
            Text = value,
            Foreground = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#cdd6f4"))
        });
        OverviewPanel.Children.Add(sp);
    }

    private void SoftwareSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var search = SoftwareSearch.Text;
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(search) ? Visibility.Visible : Visibility.Collapsed;

        if (_selectedMachine == null) return;

        if (string.IsNullOrWhiteSpace(search))
        {
            SoftwareGrid.ItemsSource = _selectedMachine.InstalledSoftware;
        }
        else
        {
            SoftwareGrid.ItemsSource = _selectedMachine.InstalledSoftware
                .Where(s => s.Name.Contains(search, StringComparison.OrdinalIgnoreCase)
                         || s.Publisher.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    private async Task LoadOtelVersions()
    {
        OtelVersionCombo.Items.Clear();
        OtelVersionCombo.Items.Add("Loading...");
        OtelVersionCombo.SelectedIndex = 0;

        try
        {
            using var http = new HttpClient();
            http.DefaultRequestHeaders.UserAgent.ParseAdd("SystemWatch/1.0");
            var json = await http.GetStringAsync(
                "https://api.github.com/repos/open-telemetry/opentelemetry-collector-releases/releases?per_page=20");
            var releases = JsonSerializer.Deserialize<JsonElement>(json);

            OtelVersionCombo.Items.Clear();
            var count = 0;
            foreach (var release in releases.EnumerateArray())
            {
                if (count >= 3) break;
                var tag = release.GetProperty("tag_name").GetString() ?? "";
                if (!tag.StartsWith("v")) continue;
                if (tag.Contains("/")) continue;
                var version = tag.TrimStart('v');
                OtelVersionCombo.Items.Add(version);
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

    private void InstallOtel_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;

        var version = OtelVersionCombo.SelectedItem?.ToString() ?? "latest";
        var result = MessageBox.Show(
            $"Install OTel Collector v{version} on {_selectedMachine.Hostname}?",
            "Confirm Install", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            _db.AddCommand(new PendingCommand
            {
                AgentId = _selectedMachine.AgentId,
                CommandType = "install_otel_collector",
                Payload = JsonSerializer.Serialize(new { version })
            });
            StatusText.Text = $"OTel Collector v{version} install queued for {_selectedMachine.Hostname}";
        }
    }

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
            $"Install {selectedUpdates.Count} selected update(s) on {_selectedMachine.Hostname}?\n\n{titles}\n\nThis may require a reboot.",
            "Confirm Update", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            var updateIds = selectedUpdates.Select(u => u.UpdateId).ToList();
            _db.AddCommand(new PendingCommand
            {
                AgentId = _selectedMachine.AgentId,
                CommandType = "install_selected_updates",
                Payload = JsonSerializer.Serialize(new { update_ids = updateIds })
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

    private void UpdateOtel_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;

        var version = OtelVersionCombo.SelectedItem?.ToString() ?? "latest";
        var result = MessageBox.Show(
            $"Update OTel Collector to v{version} on {_selectedMachine.Hostname}?",
            "Confirm Update", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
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
            MessageBox.Show("No config path known for this machine.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var result = MessageBox.Show(
            $"Save OTel config and restart service on {_selectedMachine.Hostname}?",
            "Confirm Config Change", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            _db.AddCommand(new PendingCommand
            {
                AgentId = _selectedMachine.AgentId,
                CommandType = "update_otel_config",
                Payload = JsonSerializer.Serialize(new
                {
                    config_path = configPath,
                    config_content = OtelConfigEditor.Text
                })
            });
            _db.AddCommand(new PendingCommand
            {
                AgentId = _selectedMachine.AgentId,
                CommandType = "restart_otel"
            });
            StatusText.Text = $"Config update + restart queued for {_selectedMachine.Hostname}";
        }
    }

    private void StartOtel_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;

        _db.AddCommand(new PendingCommand
        {
            AgentId = _selectedMachine.AgentId,
            CommandType = "start_otel"
        });
        StatusText.Text = $"OTel start command queued for {_selectedMachine.Hostname}";
    }

    private void StopOtel_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;

        var result = MessageBox.Show(
            $"Stop OTel Collector service on {_selectedMachine.Hostname}?",
            "Confirm Stop", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            _db.AddCommand(new PendingCommand
            {
                AgentId = _selectedMachine.AgentId,
                CommandType = "stop_otel"
            });
            StatusText.Text = $"OTel stop command queued for {_selectedMachine.Hostname}";
        }
    }

    private void RestartOtel_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;

        _db.AddCommand(new PendingCommand
        {
            AgentId = _selectedMachine.AgentId,
            CommandType = "restart_otel"
        });
        StatusText.Text = $"OTel restart command queued for {_selectedMachine.Hostname}";
    }

    private void UpdateAgent_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (_selectedMachine == null)
            {
                MessageBox.Show("Select a machine first.", "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select agent update package (ZIP)",
                Filter = "ZIP files (*.zip)|*.zip|All files (*.*)|*.*"
            };

            if (dialog.ShowDialog() != true) return;

            var result = MessageBox.Show(
                $"Update agent on {_selectedMachine.Hostname} with:\n{System.IO.Path.GetFileName(dialog.FileName)}?\n\nThe file will be served from this machine for the agent to download.",
                "Confirm Agent Update", MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (result == MessageBoxResult.Yes)
            {
                var updateDir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "SystemWatch", "updates");
                System.IO.Directory.CreateDirectory(updateDir);
                var fileName = $"agent-update-{DateTime.UtcNow:yyyyMMddHHmmss}.zip";
                var destPath = System.IO.Path.Combine(updateDir, fileName);
                System.IO.File.Copy(dialog.FileName, destPath, true);

                var localIp = GetLocalIp();
                var downloadUrl = $"http://{localIp}:5000/agent-update/{fileName}";

                _db.AddCommand(new PendingCommand
                {
                    AgentId = _selectedMachine.AgentId,
                    CommandType = "update_agent",
                    Payload = JsonSerializer.Serialize(new { download_url = downloadUrl })
                });
                StatusText.Text = $"Agent update queued for {_selectedMachine.Hostname}";
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Error: {ex.Message}", "Update Agent Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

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
        _grpcServer?.StopAsync().Wait(2000);
        base.OnClosed(e);
    }
}
