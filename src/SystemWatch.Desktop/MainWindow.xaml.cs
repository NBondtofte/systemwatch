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
using System.Formats.Tar;

namespace SystemWatch.Desktop;

public partial class MainWindow : Window
{
    private readonly SystemWatchDb _db;
    private readonly DispatcherTimer _refreshTimer;
    private int _releaseCheckCounter;
    private readonly HttpClient _http;
    private List<MachineInfo> _machines = new();
    private List<PatchSummaryItem> _allPatchSummary = new();
    private MachineInfo? _selectedMachine;
    private WebApplication? _grpcServer;
    private string? _latestAgentDownloadUrl;
    private string? _latestAgentDownloadUrlLinux;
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

        InitSettings();
        CleanExpiredCache();

        _http = new HttpClient(new HttpClientHandler { UseDefaultCredentials = true });
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("SystemWatch/1.0");
        _http.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };

        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _refreshTimer.Tick += async (_, _) =>
        {
            RefreshMachines();
            _releaseCheckCounter++;
            if (_releaseCheckCounter >= 20) // Check GitHub every ~5 min
            {
                _releaseCheckCounter = 0;
                await CheckLatestAgentRelease();
            }
        };

        Loaded += MainWindow_Loaded;
    }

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

            ServerStatusText.Text = "Manager Online";
            ServerDot.Fill = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#22c55e"));
            StatusText.Text = "Server started — listening for agents";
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

        DashboardPage.Visibility = Visibility.Collapsed;
        MachineViewPage.Visibility = Visibility.Collapsed;
        DeploymentsPage.Visibility = Visibility.Collapsed;
        SettingsPage.Visibility = Visibility.Collapsed;
        CredentialsPage.Visibility = Visibility.Collapsed;

        if (sender == NavDashboard)
        {
            DashboardPage.Visibility = Visibility.Visible;
            PageTitle.Text = "Dashboard";
        }
        else if (sender == NavMachines)
        {
            MachineViewPage.Visibility = Visibility.Visible;
            PageTitle.Text = "Machine View";
        }
        else if (sender == NavDeployments)
        {
            DeploymentsPage.Visibility = Visibility.Visible;
            PageTitle.Text = "Deployments";
            RefreshDeployments();
        }
        else if (sender == NavActivity)
        {
            DashboardPage.Visibility = Visibility.Visible;
            PageTitle.Text = "Activity Log";
        }
        else if (sender == NavCredentials)
        {
            CredentialsPage.Visibility = Visibility.Visible;
            PageTitle.Text = "Credentials";
            LoadCredentials();
        }
        else if (sender == NavSettings)
        {
            SettingsPage.Visibility = Visibility.Visible;
            PageTitle.Text = "Settings";
            LoadSettings();
        }
    }

    private void RefreshDeployments()
    {
        var commands = _db.GetRecentCommands(100);
        DeploymentsGrid.ItemsSource = commands;
        DeployTotal.Text = commands.Count.ToString();
        DeployCompleted.Text = commands.Count(c => c.Status == CommandStatus.Completed).ToString();
        DeployPending.Text = commands.Count(c => c.Status == CommandStatus.Pending || c.Status == CommandStatus.Running).ToString();
        DeployFailed.Text = commands.Count(c => c.Status == CommandStatus.Failed).ToString();
    }

    // ── Refresh ──

    private void RefreshMachines()
    {
        var oldMachines = _machines;
        _machines = _db.GetAllMachines();

        foreach (var m in _machines)
        {
            m.InstalledSoftware = _db.GetSoftware(m.AgentId);
            m.AvailableUpdates = _db.GetOsUpdates(m.AgentId);
            m.ThirdPartyUpdates = _db.GetThirdPartyUpdates(m.AgentId);
            m.OtelCollector = _db.GetOtelCollector(m.AgentId);

            // Preserve checkbox selections from previous refresh
            var old = oldMachines.FirstOrDefault(o => o.AgentId == m.AgentId);
            if (old != null)
            {
                foreach (var u in m.AvailableUpdates)
                {
                    var prev = old.AvailableUpdates.FirstOrDefault(p => p.Title == u.Title);
                    if (prev != null) u.IsSelected = prev.IsSelected;
                }
                foreach (var u in m.ThirdPartyUpdates)
                {
                    var prev = old.ThirdPartyUpdates.FirstOrDefault(p => p.AppName == u.AppName);
                    if (prev != null) u.IsSelected = prev.IsSelected;
                }
            }
        }

        var selectedId = _selectedMachine?.AgentId;

        MachineGrid.ItemsSource = null;
        MachineGrid.ItemsSource = _machines;

        if (selectedId != null)
        {
            var reselect = _machines.FirstOrDefault(m => m.AgentId == selectedId);
            if (reselect != null)
            {
                _selectedMachine = reselect;
                MachineGrid.SelectedItem = reselect;
                LoadMachineDetails(reselect);
            }
        }

        UpdateDashboardStats();
        RefreshActivityLog();
        StatusText.Text = $"{_machines.Count} devices — {_machines.Count(m => m.Status == MachineStatus.Online)} online";
    }

    private void RefreshActivityLog()
    {
        var commands = _db.GetRecentCommands(50)
            .Where(c => c.CommandType != "scan").ToList();
        ActivityGrid.ItemsSource = commands;
        var pending = commands.Count(c => c.Status == CommandStatus.Pending);
        var running = commands.Count(c => c.Status == CommandStatus.Running);
        if (pending + running > 0)
            ActivityCount.Text = $"({pending + running} active)";
        else
            ActivityCount.Text = commands.Count > 0 ? $"({commands.Count} entries)" : "";
    }

    private void ClearActivity_Click(object sender, RoutedEventArgs e)
    {
        ActivityGrid.ItemsSource = null;
        ActivityCount.Text = "";
    }

    private void UpdateDashboardStats()
    {
        var total = _machines.Count;
        var online = _machines.Count(m => m.Status == MachineStatus.Online);
        var offline = total - online;
        var totalMissing = _machines.Sum(m => m.MissingCount);
        var totalInstalled = _machines.Sum(m => m.InstalledCount);
        var totalSoftware = _machines.Sum(m => m.InstalledSoftware.Count);
        var patchedDevices = _machines.Count(m => m.MissingCount == 0);

        StatTotalMachines.Text = total.ToString();
        StatOnline.Text = online.ToString();
        StatOffline.Text = offline.ToString();
        StatPendingUpdates.Text = totalMissing.ToString();
        // Patch summary table
        var patchMap = new Dictionary<string, PatchSummaryItem>();
        foreach (var m in _machines)
        {
            foreach (var u in m.AvailableUpdates)
            {
                var key = u.UpdateId;
                if (!patchMap.ContainsKey(key))
                {
                    var vendor = "Microsoft";
                    if (u.Title.Contains("Adobe", StringComparison.OrdinalIgnoreCase)) vendor = "Adobe";
                    else if (u.Title.Contains("Java", StringComparison.OrdinalIgnoreCase) || u.Title.Contains("Oracle", StringComparison.OrdinalIgnoreCase)) vendor = "Oracle";
                    else if (u.Title.Contains("Chrome", StringComparison.OrdinalIgnoreCase) || u.Title.Contains("Google", StringComparison.OrdinalIgnoreCase)) vendor = "Google";
                    else if (u.Title.Contains("Firefox", StringComparison.OrdinalIgnoreCase) || u.Title.Contains("Mozilla", StringComparison.OrdinalIgnoreCase)) vendor = "Mozilla";

                    patchMap[key] = new PatchSummaryItem
                    {
                        Title = u.Title, KbArticle = u.KbArticle, Severity = u.Severity,
                        Platform = m.OsType, Vendor = vendor,
                        UnpatchedCount = 0, AffectedMachines = ""
                    };
                }
                patchMap[key].UnpatchedCount++;
                patchMap[key].AffectedMachines += (patchMap[key].AffectedMachines.Length > 0 ? ", " : "") + m.Hostname;
            }
        }
        var oldPatchSummary = _allPatchSummary;
        _allPatchSummary = patchMap.Values
            .OrderByDescending(p => p.Severity == "Critical").ThenByDescending(p => p.Severity == "Important")
            .ThenByDescending(p => p.UnpatchedCount).ToList();
        if (oldPatchSummary != null)
        {
            foreach (var p in _allPatchSummary)
            {
                var prev = oldPatchSummary.FirstOrDefault(o => o.Title == p.Title);
                if (prev != null) p.IsSelected = prev.IsSelected;
            }
        }
        DashPatchGrid.ItemsSource = _allPatchSummary;
        DashPatchCount.Text = $"Showing {_allPatchSummary.Count} patches across {total} devices";

        // Compliance donut — percentage of patches installed across all machines
        var compPct = (totalInstalled + totalMissing) > 0
            ? (int)Math.Round(totalInstalled * 100.0 / (totalInstalled + totalMissing))
            : 100;
        CompliancePct.Text = $"{compPct}%";
        CompliancePatched.Text = $"{totalInstalled} Installed";
        ComplianceUnpatched.Text = $"{totalMissing} Missing";
        DrawDonut(ComplianceChart, compPct / 100.0,
            "#22c55e", "#f59e0b");

        // Patch donut
        var patchTotal = totalInstalled + totalMissing;
        PatchTotal.Text = patchTotal.ToString();
        PatchInstalled.Text = $"{totalInstalled} Installed";
        PatchMissing.Text = $"{totalMissing} Missing";
        var installedPct = patchTotal > 0 ? (double)totalInstalled / patchTotal : 1.0;
        DrawDonut(PatchChart, installedPct,
            "#22c55e", "#ef4444");

    }

    private void DrawDonut(Canvas canvas, double fraction, string filledColor, string emptyColor)
    {
        canvas.Children.Clear();
        double size = 130, thickness = 22;
        double outerR = size / 2;
        double innerR = outerR - thickness;
        var center = new System.Windows.Point(outerR, outerR);

        var fgColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(filledColor);
        var bgColor = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(emptyColor);

        if (fraction <= 0)
        {
            canvas.Children.Add(CreateDonutSegment(center, outerR, innerR, 0, 360, bgColor));
            return;
        }
        if (fraction >= 1.0)
        {
            canvas.Children.Add(CreateDonutSegment(center, outerR, innerR, 0, 360, fgColor));
            return;
        }

        double filledAngle = fraction * 360;
        canvas.Children.Add(CreateDonutSegment(center, outerR, innerR, -90, filledAngle, fgColor));
        canvas.Children.Add(CreateDonutSegment(center, outerR, innerR, -90 + filledAngle, 360 - filledAngle, bgColor));
    }

    private static System.Windows.Shapes.Path CreateDonutSegment(
        System.Windows.Point center, double outerR, double innerR, double startAngleDeg, double sweepDeg,
        System.Windows.Media.Color color)
    {
        if (sweepDeg >= 360)
        {
            var fullGeom = new System.Windows.Media.CombinedGeometry(
                System.Windows.Media.GeometryCombineMode.Exclude,
                new System.Windows.Media.EllipseGeometry(center, outerR, outerR),
                new System.Windows.Media.EllipseGeometry(center, innerR, innerR));
            return new System.Windows.Shapes.Path
            {
                Fill = new System.Windows.Media.SolidColorBrush(color),
                Data = fullGeom
            };
        }

        double startRad = startAngleDeg * Math.PI / 180;
        double endRad = (startAngleDeg + sweepDeg) * Math.PI / 180;
        bool isLarge = sweepDeg > 180;

        var outerStart = new System.Windows.Point(center.X + outerR * Math.Cos(startRad), center.Y + outerR * Math.Sin(startRad));
        var outerEnd = new System.Windows.Point(center.X + outerR * Math.Cos(endRad), center.Y + outerR * Math.Sin(endRad));
        var innerStart = new System.Windows.Point(center.X + innerR * Math.Cos(endRad), center.Y + innerR * Math.Sin(endRad));
        var innerEnd = new System.Windows.Point(center.X + innerR * Math.Cos(startRad), center.Y + innerR * Math.Sin(startRad));

        var fig = new System.Windows.Media.PathFigure { StartPoint = outerStart, IsClosed = true, IsFilled = true };
        fig.Segments.Add(new System.Windows.Media.ArcSegment
        {
            Point = outerEnd, Size = new System.Windows.Size(outerR, outerR),
            IsLargeArc = isLarge, SweepDirection = System.Windows.Media.SweepDirection.Clockwise
        });
        fig.Segments.Add(new System.Windows.Media.LineSegment(innerStart, true));
        fig.Segments.Add(new System.Windows.Media.ArcSegment
        {
            Point = innerEnd, Size = new System.Windows.Size(innerR, innerR),
            IsLargeArc = isLarge, SweepDirection = System.Windows.Media.SweepDirection.Counterclockwise
        });

        var geom = new System.Windows.Media.PathGeometry();
        geom.Figures.Add(fig);
        return new System.Windows.Shapes.Path
        {
            Fill = new System.Windows.Media.SolidColorBrush(color),
            Data = geom
        };
    }

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var m in _machines.Where(m => m.Status == MachineStatus.Online))
        {
            var existing = _db.GetPendingCommands(m.AgentId);
            if (!existing.Any(c => c.CommandType == "scan"))
            {
                _db.AddCommand(new PendingCommand
                {
                    AgentId = m.AgentId,
                    CommandType = "scan",
                    Payload = ""
                });
            }
        }
        RefreshMachines();
        StatusText.Text = "Scan requested for all online machines";
    }

    // ── Machine selection (Machine View grid) ──

    private void MachineGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (MachineGrid.SelectedItem is MachineInfo machine)
        {
            _selectedMachine = machine;
            LoadMachineDetails(machine);
        }
    }

    private void DashPatchSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var search = DashPatchSearch.Text;
        if (string.IsNullOrWhiteSpace(search))
        {
            DashPatchGrid.ItemsSource = _allPatchSummary;
            DashPatchCount.Text = $"Showing {_allPatchSummary.Count} patches";
        }
        else
        {
            var filtered = _allPatchSummary
                .Where(p => p.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                         || p.KbArticle.Contains(search, StringComparison.OrdinalIgnoreCase)
                         || p.AffectedMachines.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();
            DashPatchGrid.ItemsSource = filtered;
            DashPatchCount.Text = $"Showing {filtered.Count} of {_allPatchSummary.Count} patches";
        }
    }

    private void ExportPatchCsv_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV Files (*.csv)|*.csv",
            FileName = $"SystemWatch_Patches_{DateTime.Now:yyyyMMdd}.csv"
        };
        if (dlg.ShowDialog() == true)
        {
            var lines = new List<string> { "Patch Name,KB,Severity,Unpatched Devices,Affected Machines" };
            foreach (var p in _allPatchSummary)
                lines.Add($"\"{p.Title}\",\"{p.KbArticle}\",\"{p.Severity}\",{p.UnpatchedCount},\"{p.AffectedMachines}\"");
            System.IO.File.WriteAllLines(dlg.FileName, lines);
            StatusText.Text = $"Exported {_allPatchSummary.Count} patches to {dlg.FileName}";
        }
    }

    private void LoadMachineDetails(MachineInfo machine)
    {
        SelectedMachineLabel.Text = $"{machine.Hostname}  •  {machine.IpAddress}  •  {machine.OsDisplay}  •  Agent: {machine.AgentStateDisplay}";
        InstallSelectedBtn.Visibility = Visibility.Visible;

        SoftwareGrid.ItemsSource = machine.InstalledSoftware;
        SoftwareCount.Text = $"{machine.InstalledSoftware.Count} packages";
        SoftwareSearch.Text = "";

        UpdatesGrid.ItemsSource = machine.AvailableUpdates;
        UpdateSelectionCount.Text = $"{machine.AvailableUpdates.Count} available";
        UpdateSearch.Text = "";

        ThirdPartyGrid.ItemsSource = machine.ThirdPartyUpdates;
        ThirdPartyCount.Text = machine.ThirdPartyUpdates.Count > 0
            ? $"{machine.ThirdPartyUpdates.Count} updates available"
            : "No updates";
        if (!machine.WingetAvailable && machine.OsType.Contains("Windows", StringComparison.OrdinalIgnoreCase))
        {
            WingetNotAvailable.Visibility = Visibility.Visible;
            ThirdPartyEmpty.Visibility = Visibility.Collapsed;
            ThirdPartyGrid.Visibility = Visibility.Collapsed;
        }
        else
        {
            WingetNotAvailable.Visibility = Visibility.Collapsed;
            ThirdPartyEmpty.Visibility = machine.ThirdPartyUpdates.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ThirdPartyGrid.Visibility = machine.ThirdPartyUpdates.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        ThirdPartySearchBox.Text = "";

        var otel = machine.OtelCollector;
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

        // Docker
        var dockerInfo = _db.GetDockerInfo(machine.AgentId);
        if (dockerInfo.DockerInstalled)
        {
            DockerVersionLabel.Text = dockerInfo.DockerVersion;
            DockerImageCount.Text = $"{dockerInfo.Images.Count} images, {dockerInfo.Containers.Count} containers";
            DockerImagesGrid.ItemsSource = dockerInfo.Images;
            DockerContainersGrid.ItemsSource = dockerInfo.Containers;
            DockerTab.Visibility = Visibility.Visible;
        }
        else
        {
            DockerVersionLabel.Text = "Docker not installed";
            DockerImageCount.Text = "";
            DockerImagesGrid.ItemsSource = null;
            DockerContainersGrid.ItemsSource = null;
            DockerTab.Visibility = Visibility.Collapsed;
        }

        var machineCommands = _db.GetRecentCommands(50)
            .Where(c => c.AgentId == machine.AgentId).ToList();
        DeployHistoryGrid.ItemsSource = machineCommands;
    }

    // ── Context menu (Popup-based for guaranteed dark theme) ──

    private System.Windows.Controls.Primitives.Popup? _ctxPopup;

    private void MachineGrid_SuppressContextMenu(object sender, ContextMenuEventArgs e)
    {
        e.Handled = true;
    }

    private void MachineGrid_RightClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (_ctxPopup != null) _ctxPopup.IsOpen = false;

        var selected = MachineGrid.SelectedItems.Cast<MachineInfo>().ToList();
        if (selected.Count == 0) return;

        var popup = new System.Windows.Controls.Primitives.Popup
        {
            StaysOpen = false,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
            AllowsTransparency = true,
            PopupAnimation = System.Windows.Controls.Primitives.PopupAnimation.Fade,
        };

        var border = new Border
        {
            Background = Brush("#161822"), BorderBrush = Brush("#2a2e3f"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8),
            Padding = new Thickness(0, 6, 0, 6), MinWidth = 220,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            { Color = System.Windows.Media.Colors.Black, BlurRadius = 20, Opacity = 0.6, ShadowDepth = 4 }
        };

        var stack = new StackPanel();
        var label = selected.Count > 1 ? $"  {selected.Count} machines selected" : $"  {selected[0].Hostname}";
        stack.Children.Add(MenuLabel(label));
        stack.Children.Add(MenuSep());

        stack.Children.Add(MenuItem("Scan for Updates", () => { popup.IsOpen = false; ScanSelectedMachines(); }));
        stack.Children.Add(MenuItem("Install Missing Patches", () => { popup.IsOpen = false; CtxInstallPatches_Click(null!, null!); }));
        stack.Children.Add(MenuSep());

        if (selected.Count == 1)
        {
            stack.Children.Add(MenuItem("Connect via RDP", () => { popup.IsOpen = false; ConnectRdp(selected[0]); }));
            stack.Children.Add(MenuSep());
        }

        stack.Children.Add(MenuItem("Restart Machine", () => { popup.IsOpen = false; PowerAction(selected, "restart_machine", "Restart"); }));
        stack.Children.Add(MenuItem("Shutdown Machine", () => { popup.IsOpen = false; PowerAction(selected, "shutdown_machine", "Shutdown"); }));
        stack.Children.Add(MenuSep());

        stack.Children.Add(MenuItem("Run Remote Script...", () => { popup.IsOpen = false; ShowRemoteScriptDialog(selected); }));
        stack.Children.Add(MenuSep());

        stack.Children.Add(MenuItem("Update Agent", () => { popup.IsOpen = false; CtxUpdateAgent_Click(null!, null!); }, bold: true));

        if (selected.Count == 1)
        {
            stack.Children.Add(MenuItem("Configure OTel Collector", () => { popup.IsOpen = false; CtxConfigureOtel_Click(null!, null!); }));
            stack.Children.Add(MenuSep());
            stack.Children.Add(MenuItem("Machine Properties...", () => { popup.IsOpen = false; ShowMachineProperties(selected[0]); }));
        }

        stack.Children.Add(MenuSep());
        var credLabel = selected.Count == 1 && !string.IsNullOrEmpty(selected[0].CredentialName)
            ? $"Assign Credential ({selected[0].CredentialName})" : "Assign Credential";
        stack.Children.Add(MenuItem(credLabel, () => { popup.IsOpen = false; AssignCredential(selected); }));
        stack.Children.Add(MenuItem("Export to CSV...", () => { popup.IsOpen = false; ExportToCsv(selected); }));

        if (selected.Count == 1)
            stack.Children.Add(MenuItem("Delete Machine", () => { popup.IsOpen = false; DeleteMachine(selected[0]); }, danger: true));

        border.Child = stack;
        popup.Child = border;
        _ctxPopup = popup;
        popup.IsOpen = true;
    }

    private static System.Windows.Media.SolidColorBrush Brush(string hex) =>
        new((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex));

    private static Border MenuItem(string text, Action onClick, bool bold = false, bool danger = false)
    {
        var fg = danger ? "#ef4444" : "#e2e8f0";
        var item = new Border { Background = System.Windows.Media.Brushes.Transparent, Padding = new Thickness(16, 8, 16, 8), Cursor = System.Windows.Input.Cursors.Hand };
        item.Child = new TextBlock { Text = text, Foreground = Brush(fg), FontSize = 12, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal };
        item.MouseEnter += (_, _) => item.Background = Brush("#2a2e45");
        item.MouseLeave += (_, _) => item.Background = System.Windows.Media.Brushes.Transparent;
        item.MouseLeftButtonUp += (_, _) => onClick();
        return item;
    }

    private static Border MenuSep() =>
        new() { Height = 1, Background = Brush("#2a2e3f"), Margin = new Thickness(10, 4, 10, 4) };

    private static Border MenuLabel(string text)
    {
        var item = new Border { Padding = new Thickness(16, 6, 16, 4) };
        item.Child = new TextBlock { Text = text, Foreground = Brush("#5a6178"), FontSize = 11, FontWeight = FontWeights.SemiBold };
        return item;
    }

    // ── Context menu actions: Power ──

    private void PowerAction(List<MachineInfo> machines, string commandType, string actionName)
    {
        var names = string.Join(", ", machines.Select(m => m.Hostname));
        var msg = commandType == "shutdown_machine"
            ? $"{actionName} {machines.Count} machine(s)?\n\n{names}\n\nMachines will shut down in 30 seconds."
            : $"{actionName} {machines.Count} machine(s)?\n\n{names}\n\nMachines will restart in 30 seconds.";

        if (MessageBox.Show(msg, $"Confirm {actionName}", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
        {
            foreach (var m in machines)
                _db.AddCommand(new PendingCommand { AgentId = m.AgentId, CommandType = commandType });
            StatusText.Text = $"{actionName} queued for {machines.Count} machine(s)";
        }
    }

    // ── Context menu actions: RDP ──

    private void ConnectRdp(MachineInfo machine)
    {
        var target = string.IsNullOrEmpty(machine.IpAddress) ? machine.Hostname : machine.IpAddress;
        try
        {
            System.Diagnostics.Process.Start("mstsc", $"/v:{target}");
            StatusText.Text = $"RDP connecting to {machine.Hostname}...";
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to launch RDP: {ex.Message}", "RDP Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ── Context menu actions: Remote Script ──

    private void ShowRemoteScriptDialog(List<MachineInfo> machines)
    {
        var dlg = new Window
        {
            Title = $"Run Remote Script — {machines.Count} machine(s)",
            Width = 600, Height = 400, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this, Background = Brush("#0d0f14"), Foreground = Brush("#e2e8f0")
        };

        var grid = new Grid { Margin = new Thickness(16) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var header = new TextBlock
        {
            Text = $"PowerShell script to run on: {string.Join(", ", machines.Select(m => m.Hostname))}",
            Foreground = Brush("#8b92a5"), FontSize = 12, Margin = new Thickness(0, 0, 0, 8)
        };
        Grid.SetRow(header, 0);

        var scriptBox = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.NoWrap, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 13,
            Background = Brush("#111318"), Foreground = Brush("#e2e8f0"), BorderBrush = Brush("#2a2e3f"),
            Padding = new Thickness(8), Text = "Get-Service | Select-Object Name, Status"
        };
        Grid.SetRow(scriptBox, 1);

        var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var cancelBtn = new Button { Content = "Cancel", Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 8, 0), Background = Brush("#161822"), Foreground = Brush("#e2e8f0"), BorderBrush = Brush("#2a2e3f") };
        cancelBtn.Click += (_, _) => dlg.Close();
        var runBtn = new Button { Content = "Run Script", Padding = new Thickness(16, 8, 16, 8), Background = Brush("#3b82f6"), Foreground = Brush("#ffffff"), BorderBrush = Brush("#3b82f6") };
        runBtn.Click += (_, _) =>
        {
            foreach (var m in machines)
            {
                _db.AddCommand(new PendingCommand
                {
                    AgentId = m.AgentId,
                    CommandType = "run_powershell",
                    Payload = JsonSerializer.Serialize(new { script = scriptBox.Text })
                });
            }
            StatusText.Text = $"Script queued for {machines.Count} machine(s)";
            dlg.Close();
        };
        btnPanel.Children.Add(cancelBtn);
        btnPanel.Children.Add(runBtn);
        Grid.SetRow(btnPanel, 2);

        grid.Children.Add(header);
        grid.Children.Add(scriptBox);
        grid.Children.Add(btnPanel);
        dlg.Content = grid;
        dlg.ShowDialog();
    }

    // ── Context menu actions: Machine Properties ──

    private void ShowMachineProperties(MachineInfo machine)
    {
        var dlg = new Window
        {
            Title = $"Machine Properties — {machine.Hostname}",
            Width = 500, Height = 420, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this, Background = Brush("#0d0f14"), Foreground = Brush("#e2e8f0"), ResizeMode = ResizeMode.NoResize
        };

        var stack = new StackPanel { Margin = new Thickness(20) };

        void AddProp(string label, string value)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var lbl = new TextBlock { Text = label, Foreground = Brush("#5a6178"), FontSize = 12, FontWeight = FontWeights.SemiBold };
            var val = new TextBlock { Text = value, Foreground = Brush("#e2e8f0"), FontSize = 12, TextWrapping = TextWrapping.Wrap };
            Grid.SetColumn(val, 1);
            row.Children.Add(lbl);
            row.Children.Add(val);
            stack.Children.Add(row);
        }

        stack.Children.Add(new TextBlock { Text = machine.Hostname, FontSize = 18, FontWeight = FontWeights.Bold, Foreground = Brush("#e2e8f0"), Margin = new Thickness(0, 0, 0, 16) });
        AddProp("Agent ID", machine.AgentId);
        AddProp("IP Address", machine.IpAddress);
        AddProp("OS", machine.OsDisplay);
        AddProp("Agent Version", machine.AgentVersion);
        AddProp("Agent State", machine.AgentStateDisplay);
        AddProp("Last Check-in", machine.LastSeenFormatted);
        AddProp("Software Installed", machine.InstalledCount.ToString());
        AddProp("Missing Patches", machine.MissingCount.ToString());
        AddProp("Health", machine.HealthDisplay);

        if (machine.OtelCollector != null)
        {
            AddProp("OTel Installed", machine.OtelCollector.IsInstalled ? "Yes" : "No");
            AddProp("OTel Version", string.IsNullOrEmpty(machine.OtelCollector.Version) ? "—" : machine.OtelCollector.Version);
            AddProp("OTel Status", string.IsNullOrEmpty(machine.OtelCollector.ServiceStatus) ? "—" : machine.OtelCollector.ServiceStatus);
        }

        var closeBtn = new Button { Content = "Close", HorizontalAlignment = HorizontalAlignment.Right, Padding = new Thickness(20, 8, 20, 8), Margin = new Thickness(0, 16, 0, 0), Background = Brush("#161822"), Foreground = Brush("#e2e8f0"), BorderBrush = Brush("#2a2e3f") };
        closeBtn.Click += (_, _) => dlg.Close();
        stack.Children.Add(closeBtn);

        dlg.Content = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        dlg.ShowDialog();
    }

    // ── Context menu actions: Export CSV ──

    private void ExportToCsv(List<MachineInfo> machines)
    {
        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "CSV Files (*.csv)|*.csv",
            FileName = $"SystemWatch_Export_{DateTime.Now:yyyyMMdd}.csv"
        };
        if (dlg.ShowDialog() == true)
        {
            var lines = new List<string> { "Hostname,IP Address,OS,Agent Version,Agent State,Installed Software,Missing Patches,Health %,Last Check-in" };
            foreach (var m in machines)
                lines.Add($"\"{m.Hostname}\",\"{m.IpAddress}\",\"{m.OsDisplay}\",\"{m.AgentVersion}\",\"{m.AgentStateDisplay}\",{m.InstalledCount},{m.MissingCount},{m.HealthPercent},\"{m.LastSeenFormatted}\"");
            System.IO.File.WriteAllLines(dlg.FileName, lines);
            StatusText.Text = $"Exported {machines.Count} machine(s) to {dlg.FileName}";
        }
    }

    // ── Context menu actions: Delete Machine ──

    private void AssignCredential(List<MachineInfo> machines)
    {
        var creds = _db.GetCredentials();
        if (creds.Count == 0)
        {
            MessageBox.Show("No credentials saved. Go to Credentials in the menu to add one first.", "Info", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new Window
        {
            Title = "Assign Credential", Width = 400, Height = 220,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#161822")),
            ResizeMode = ResizeMode.NoResize
        };
        var stack = new StackPanel { Margin = new Thickness(24) };

        var names = string.Join(", ", machines.Select(m => m.Hostname));
        stack.Children.Add(new TextBlock { Text = $"Assign credential to: {names}", Foreground = System.Windows.Media.Brushes.LightGray, FontSize = 12, Margin = new Thickness(0, 0, 0, 16), TextWrapping = TextWrapping.Wrap });

        stack.Children.Add(new TextBlock { Text = "Credential:", Foreground = System.Windows.Media.Brushes.LightGray, FontSize = 12, Margin = new Thickness(0, 0, 0, 6) });
        var credCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 8) };
        credCombo.Items.Add(new ComboBoxItem { Content = "(None)", Tag = -1 });
        foreach (var c in creds) credCombo.Items.Add(new ComboBoxItem { Content = $"{c.Name} ({c.Username} — {c.TypeDisplay})", Tag = c.Id });
        var currentCred = machines.Count == 1 ? machines[0].CredentialId : null;
        credCombo.SelectedIndex = currentCred.HasValue ? creds.FindIndex(c => c.Id == currentCred.Value) + 1 : 0;
        if (credCombo.SelectedIndex < 0) credCombo.SelectedIndex = 0;
        stack.Children.Add(credCombo);

        var saveBtn = new Button
        {
            Content = "Save", Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1d4ed8")),
            Foreground = System.Windows.Media.Brushes.White, Padding = new Thickness(16, 6, 16, 6),
            Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right,
            Cursor = System.Windows.Input.Cursors.Hand, BorderThickness = new Thickness(0)
        };
        saveBtn.Click += (_, _) =>
        {
            var selectedItem = credCombo.SelectedItem as ComboBoxItem;
            var credId = selectedItem?.Tag is int id && id >= 0 ? (int?)id : null;
            foreach (var m in machines)
                _db.SetMachineCredential(m.AgentId, credId);
            dlg.DialogResult = true;
        };
        stack.Children.Add(saveBtn);
        dlg.Content = stack;

        if (dlg.ShowDialog() == true) RefreshMachines();
    }

    private void DeleteMachine(MachineInfo machine)
    {
        if (MessageBox.Show($"Remove {machine.Hostname} from SystemWatch?\n\nThis does not uninstall the agent. The machine will reappear on next heartbeat if the agent is still running.",
            "Confirm Delete", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
        {
            _db.DeleteMachine(machine.AgentId);
            RefreshMachines();
            StatusText.Text = $"Removed {machine.Hostname}";
        }
    }

    private void ScanSelectedMachines()
    {
        var selected = MachineGrid.SelectedItems.Cast<MachineInfo>().ToList();
        foreach (var m in selected.Where(m => m.Status == MachineStatus.Online))
        {
            _db.AddCommand(new PendingCommand
            {
                AgentId = m.AgentId,
                CommandType = "scan",
                Payload = ""
            });
        }
        RefreshMachines();
        StatusText.Text = $"Scan requested for {selected.Count} machine(s)";
    }

    // ── Context menu actions ──

    private void CtxInstallPatches_Click(object sender, RoutedEventArgs e)
    {
        var selected = MachineGrid.SelectedItems.Cast<MachineInfo>().ToList();
        if (selected.Count == 0) return;

        var names = string.Join(", ", selected.Select(m => m.Hostname));
        var totalMissing = selected.Sum(m => m.MissingCount);

        var result = MessageBox.Show(
            $"Install all missing patches on {selected.Count} machine(s)?\n\n{names}\n\n{totalMissing} total patches to install.\nThis may require reboots.",
            "Install Missing Patches", MessageBoxButton.YesNo, MessageBoxImage.Question);

        if (result == MessageBoxResult.Yes)
        {
            foreach (var machine in selected)
            {
                _db.AddCommand(new PendingCommand
                {
                    AgentId = machine.AgentId,
                    CommandType = "install_os_updates",
                    Payload = ""
                });
            }
            StatusText.Text = $"Patch install queued for {selected.Count} machine(s)";
        }
    }

    private async void CtxUpdateAgent_Click(object sender, RoutedEventArgs e)
    {
        var selected = MachineGrid.SelectedItems.Cast<MachineInfo>().ToList();
        if (selected.Count == 0) return;

        try
        {
            var needsLinux = selected.Any(m => m.OsType?.Contains("Linux", StringComparison.OrdinalIgnoreCase) == true);
            var needsWindows = selected.Any(m => m.OsType?.Contains("Linux", StringComparison.OrdinalIgnoreCase) != true);
            var winZip = System.IO.Path.Combine(_updateDir, "SystemWatchAgent-win-x64.zip");
            var linuxTar = System.IO.Path.Combine(_updateDir, "SystemWatchAgent-linux-x64.tar.gz");
            var missingWin = needsWindows && !System.IO.File.Exists(winZip);
            var missingLinux = needsLinux && !System.IO.File.Exists(linuxTar);

            if (missingWin || missingLinux)
            {
                if (string.IsNullOrEmpty(_latestAgentDownloadUrl))
                    await CheckLatestAgentRelease();

                if ((missingWin && string.IsNullOrEmpty(_latestAgentDownloadUrl)) ||
                    (missingLinux && string.IsNullOrEmpty(_latestAgentDownloadUrlLinux)))
                {
                    MessageBox.Show("No agent release found on GitHub.\n\nPush a tag (e.g. v1.0.1) to trigger a release build.",
                        "No Release", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                var platforms = (missingWin && missingLinux) ? "Windows + Linux" : missingLinux ? "Linux" : "Windows";
                var dl = MessageBox.Show(
                    $"Agent package for {platforms} not cached locally.\n\nDownload latest release from GitHub?",
                    "Download Agent", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (dl != MessageBoxResult.Yes) return;

                await DownloadAgentFromGitHub();
            }

            var names = string.Join(", ", selected.Select(m => m.Hostname));
            var confirm = MessageBox.Show(
                $"Deploy agent update to {selected.Count} machine(s)?\n\n{names}",
                "Confirm Deploy", MessageBoxButton.YesNo, MessageBoxImage.Question);

            if (confirm == MessageBoxResult.Yes)
            {
                var localIp = GetLocalIp();
                var serverUrl = $"http://{localIp}:5000";

                foreach (var machine in selected)
                {
                    var isLinux = machine.OsType?.Contains("Linux", StringComparison.OrdinalIgnoreCase) == true;
                    var fileName = isLinux ? "SystemWatchAgent-linux-x64.tar.gz" : "SystemWatchAgent-win-x64.zip";
                    var downloadUrl = $"http://{localIp}:5001/agent-update/{fileName}";
                    var updateScript = isLinux
                        ? GenerateLinuxUpdateScript(downloadUrl, serverUrl)
                        : GenerateWindowsUpdateScript(downloadUrl, serverUrl);

                    _db.AddCommand(new PendingCommand
                    {
                        AgentId = machine.AgentId,
                        CommandType = "run_powershell",
                        Payload = JsonSerializer.Serialize(new { script = updateScript })
                    });
                }
                StatusText.Text = $"Agent deploy queued for {selected.Count} machine(s)";
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Error: {ex.Message}", "Deploy Agent Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string GenerateWindowsUpdateScript(string downloadUrl, string serverUrl)
    {
        var script = @"
$ErrorActionPreference = 'Stop'
$tempDir = Join-Path $env:TEMP 'SystemWatchUpdate'
$zipPath = Join-Path $tempDir 'agent-update.zip'
$extractDir = Join-Path $tempDir 'agent-files'
$scriptPath = Join-Path $tempDir 'do-update.ps1'
$downloadUrl = '__DOWNLOAD_URL__'
$serverUrl = '__SERVER_URL__'

# Find install dir
$installDir = if (Test-Path (Join-Path $env:ProgramFiles 'SystemWatch Agent')) {
    Join-Path $env:ProgramFiles 'SystemWatch Agent'
} else {
    Split-Path -Parent ([System.Diagnostics.Process]::GetCurrentProcess().MainModule.FileName)
}

New-Item -ItemType Directory -Force -Path $tempDir | Out-Null

# Download ZIP from manager
Write-Output ""Downloading from $downloadUrl...""
Invoke-WebRequest -Uri $downloadUrl -OutFile $zipPath -UseBasicParsing
if (-not (Test-Path $zipPath)) { throw 'Download failed' }
$size = [math]::Round((Get-Item $zipPath).Length / 1MB, 1)
Write-Output ""Downloaded $size MB""

# Write update script (runs as scheduled task, detached from agent service)
$updateScript = @""
Start-Sleep -Seconds 5
`$installDir = '$($installDir -replace ""'"", ""''"")'
`$tempDir = '$($tempDir -replace ""'"", ""''"")'
`$serverUrl = '$serverUrl'
`$zipPath = Join-Path `$tempDir 'agent-update.zip'
`$extractDir = Join-Path `$tempDir 'agent-files'
`$configFile = Join-Path `$installDir 'appsettings.json'
`$configBackup = Join-Path `$tempDir 'appsettings.backup.json'

try {
    if (Test-Path `$configFile) { Copy-Item `$configFile `$configBackup -Force }
    Stop-Service 'SystemWatch Agent' -Force -ErrorAction SilentlyContinue
    Start-Sleep -Seconds 5
    if (Test-Path `$extractDir) { Remove-Item `$extractDir -Recurse -Force }
    Expand-Archive -Path `$zipPath -DestinationPath `$extractDir -Force
    Copy-Item (Join-Path `$extractDir '*') `$installDir -Recurse -Force
    if (Test-Path `$configBackup) {
        `$cfg = Get-Content `$configBackup -Raw | ConvertFrom-Json
        `$cfg.ServerUrl = `$serverUrl
        `$cfg | ConvertTo-Json -Depth 10 | Set-Content `$configFile -Encoding UTF8
    }
    Start-Service 'SystemWatch Agent'
} catch {
    if (Test-Path `$configBackup) { Copy-Item `$configBackup `$configFile -Force }
    Start-Service 'SystemWatch Agent' -ErrorAction SilentlyContinue
} finally {
    `$svc = Get-Service 'SystemWatch Agent' -ErrorAction SilentlyContinue
    if (`$svc -and `$svc.Status -ne 'Running') { Start-Service 'SystemWatch Agent' -ErrorAction SilentlyContinue }
    Remove-Item `$tempDir -Recurse -Force -ErrorAction SilentlyContinue
}
""@

Set-Content -Path $scriptPath -Value $updateScript

# Create scheduled task to run as SYSTEM (independent of agent service)
$taskName = 'SystemWatchAgentUpdate'
$action = New-ScheduledTaskAction -Execute 'powershell.exe' -Argument ""-NoProfile -ExecutionPolicy Bypass -File `""$scriptPath`""""
$trigger = New-ScheduledTaskTrigger -Once -At (Get-Date).AddSeconds(10)
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Principal $principal -Force | Out-Null
Start-ScheduledTask -TaskName $taskName

Write-Output ""Agent update scheduled. Service will restart in ~20 seconds. Install dir: $installDir""
";
        return script.Replace("__DOWNLOAD_URL__", downloadUrl).Replace("__SERVER_URL__", serverUrl);
    }

    private static string GenerateLinuxUpdateScript(string downloadUrl, string serverUrl)
    {
        return $@"#!/bin/bash
set -e
TEMP_DIR=/tmp/SystemWatchUpdate
ARCHIVE=$TEMP_DIR/agent-update.tar.gz
EXTRACT_DIR=$TEMP_DIR/agent-files

# Find install dir
if [ -d /opt/systemwatch-agent ]; then
    INSTALL_DIR=/opt/systemwatch-agent
else
    INSTALL_DIR=$(dirname $(readlink -f /proc/$PPID/exe 2>/dev/null || echo /opt/systemwatch-agent))
fi

mkdir -p $TEMP_DIR

# Download from manager
echo ""Downloading from {downloadUrl}...""
wget -q -O $ARCHIVE '{downloadUrl}' || curl -sL -o $ARCHIVE '{downloadUrl}'
echo ""Downloaded $(du -h $ARCHIVE | cut -f1)""

# Write update script (runs detached)
cat > $TEMP_DIR/do-update.sh << 'UPDATEEOF'
#!/bin/bash
sleep 5
INSTALL_DIR=""$1""
TEMP_DIR=""$2""
SERVER_URL=""$3""
ARCHIVE=$TEMP_DIR/agent-update.tar.gz
CONFIG=$INSTALL_DIR/appsettings.json
CONFIG_BACKUP=$TEMP_DIR/appsettings.backup.json

# Backup config
[ -f ""$CONFIG"" ] && cp ""$CONFIG"" ""$CONFIG_BACKUP""

# Stop service
systemctl stop systemwatch-agent 2>/dev/null || true
sleep 3

# Extract and copy
mkdir -p $TEMP_DIR/agent-files
tar -xzf ""$ARCHIVE"" -C $TEMP_DIR/agent-files
cp -rf $TEMP_DIR/agent-files/* ""$INSTALL_DIR/""

# Restore config with correct ServerUrl
if [ -f ""$CONFIG_BACKUP"" ]; then
    cp ""$CONFIG_BACKUP"" ""$CONFIG""
    if command -v python3 &>/dev/null; then
        python3 -I -c ""
import json, sys
with open(sys.argv[1]) as f: cfg = json.load(f)
cfg['ServerUrl'] = sys.argv[2]
with open(sys.argv[1], 'w') as f: json.dump(cfg, f, indent=2)
"" ""$CONFIG"" ""$SERVER_URL""
    else
        sed -i 's|""ServerUrl"":.*|""ServerUrl"": ""'""$SERVER_URL""'"",|' ""$CONFIG""
    fi
fi

# Start service
systemctl start systemwatch-agent
rm -rf ""$TEMP_DIR""
UPDATEEOF

chmod +x $TEMP_DIR/do-update.sh
nohup $TEMP_DIR/do-update.sh ""$INSTALL_DIR"" ""$TEMP_DIR"" ""{serverUrl}"" > /dev/null 2>&1 &

echo ""Agent update scheduled. Service will restart in ~10 seconds. Install dir: $INSTALL_DIR""
";
    }

    private void CtxConfigureOtel_Click(object sender, RoutedEventArgs e)
    {
        if (MachineGrid.SelectedItem is MachineInfo machine)
        {
            _selectedMachine = machine;
            LoadMachineDetails(machine);
            DetailTabs.SelectedIndex = 2;
        }
    }

    private void ActivityResult_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBlock tb && tb.Tag is PendingCommand cmd)
        {
            var result = !string.IsNullOrEmpty(cmd.Output) ? cmd.Output : cmd.Error ?? "No details";
            MessageBox.Show(result, $"{cmd.CommandDisplay} — {cmd.TargetHostname}", MessageBoxButton.OK,
                cmd.Status == CommandStatus.Failed ? MessageBoxImage.Error : MessageBoxImage.Information);
        }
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

    // ── OS Updates ──

    private void InstallSelectedUpdates_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;

        var selectedUpdates = _selectedMachine.AvailableUpdates.Where(u => u.IsSelected).ToList();
        if (selectedUpdates.Count == 0)
        {
            MessageBox.Show("No updates selected.\n\nUse the checkboxes to select which patches to install.",
                "No Selection", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var titles = string.Join("\n", selectedUpdates.Select(u => $"  • {u.Title}"));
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

    private void UpdateSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        var search = UpdateSearch.Text;
        UpdateSearchPlaceholder.Visibility = string.IsNullOrEmpty(search) ? Visibility.Visible : Visibility.Collapsed;

        if (_selectedMachine == null) return;

        if (string.IsNullOrWhiteSpace(search))
        {
            UpdatesGrid.ItemsSource = _selectedMachine.AvailableUpdates;
            UpdateSelectionCount.Text = $"{_selectedMachine.AvailableUpdates.Count} available";
        }
        else
        {
            var filtered = _selectedMachine.AvailableUpdates
                .Where(u => u.Title.Contains(search, StringComparison.OrdinalIgnoreCase)
                         || u.KbArticle.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();
            UpdatesGrid.ItemsSource = filtered;
            UpdateSelectionCount.Text = $"{filtered.Count} of {_selectedMachine.AvailableUpdates.Count}";
        }
    }

    private void UpdatesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) { }

    private void ThirdPartySearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_selectedMachine == null) return;
        var search = ThirdPartySearchBox.Text;

        if (string.IsNullOrWhiteSpace(search))
        {
            ThirdPartyGrid.ItemsSource = _selectedMachine.ThirdPartyUpdates;
            ThirdPartyCount.Text = $"{_selectedMachine.ThirdPartyUpdates.Count} updates available";
        }
        else
        {
            var filtered = _selectedMachine.ThirdPartyUpdates
                .Where(u => u.AppName.Contains(search, StringComparison.OrdinalIgnoreCase)
                         || u.AppId.Contains(search, StringComparison.OrdinalIgnoreCase))
                .ToList();
            ThirdPartyGrid.ItemsSource = filtered;
            ThirdPartyCount.Text = $"{filtered.Count} of {_selectedMachine.ThirdPartyUpdates.Count}";
        }
    }

    private void UpdateThirdPartyApps_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;
        var selected = _selectedMachine.ThirdPartyUpdates.Where(u => u.IsSelected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("Select apps to update.", "No Selection", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var appIds = selected.Select(s => s.AppId).ToList();
        var payload = System.Text.Json.JsonSerializer.Serialize(new { app_ids = appIds });
        foreach (var appId in appIds)
        {
            var cmd = new PendingCommand
            {
                AgentId = _selectedMachine.AgentId,
                CommandType = "update_third_party",
                Payload = System.Text.Json.JsonSerializer.Serialize(new { app_id = appId })
            };
            _db.AddCommand(cmd);
        }
        RefreshMachines();
        RefreshActivityLog();
    }

    private async void InstallWinget_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;
        var confirm = MessageBox.Show(
            $"Install winget (Windows Package Manager) on {_selectedMachine.Hostname}?\n\nThe manager will download winget from GitHub and serve it to the agent.",
            "Install winget", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        try
        {
            var vcLibsPath = System.IO.Path.Combine(_updateDir, "vclibs.appx");
            var msixPath = System.IO.Path.Combine(_updateDir, "winget.msixbundle");
            var licensePath = System.IO.Path.Combine(_updateDir, "winget-license.xml");

            if (!System.IO.File.Exists(msixPath))
            {
                MessageBox.Show("Downloading winget files from GitHub... This may take a minute.", "Downloading", MessageBoxButton.OK, MessageBoxImage.Information);

                var json = await _http.GetStringAsync("https://api.github.com/repos/microsoft/winget-cli/releases/latest");
                var release = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(json);
                var assets = release.GetProperty("assets");

                string? msixUrl = null, licenseUrl = null;
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.GetProperty("name").GetString() ?? "";
                    if (name.EndsWith(".msixbundle")) msixUrl = asset.GetProperty("browser_download_url").GetString();
                    if (name.Contains("License") && name.EndsWith(".xml")) licenseUrl = asset.GetProperty("browser_download_url").GetString();
                }

                if (msixUrl == null) { MessageBox.Show("Could not find winget download URL.", "Error", MessageBoxButton.OK, MessageBoxImage.Error); return; }

                if (!System.IO.File.Exists(vcLibsPath))
                {
                    var vcData = await _http.GetByteArrayAsync("https://aka.ms/Microsoft.VCLibs.x64.14.00.Desktop.appx");
                    await System.IO.File.WriteAllBytesAsync(vcLibsPath, vcData);
                }
                var msixData = await _http.GetByteArrayAsync(msixUrl);
                await System.IO.File.WriteAllBytesAsync(msixPath, msixData);
                if (licenseUrl != null)
                {
                    var licData = await _http.GetByteArrayAsync(licenseUrl);
                    await System.IO.File.WriteAllBytesAsync(licensePath, licData);
                }
            }

            var localIp = GetLocalIp();
            var baseUrl = $"http://{localIp}:5001/agent-update";
            var hasLicense = System.IO.File.Exists(licensePath);

            var script = $@"
$ErrorActionPreference = 'Stop'
$tempDir = Join-Path $env:TEMP 'winget-install'
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
Invoke-WebRequest -Uri '{baseUrl}/vclibs.appx' -OutFile (Join-Path $tempDir 'vclibs.appx')
Add-AppxProvisionedPackage -Online -PackagePath (Join-Path $tempDir 'vclibs.appx') -SkipLicense -ErrorAction SilentlyContinue
Invoke-WebRequest -Uri '{baseUrl}/winget.msixbundle' -OutFile (Join-Path $tempDir 'winget.msixbundle')
{(hasLicense ? $"Invoke-WebRequest -Uri '{baseUrl}/winget-license.xml' -OutFile (Join-Path $tempDir 'license.xml')\nAdd-AppxProvisionedPackage -Online -PackagePath (Join-Path $tempDir 'winget.msixbundle') -LicensePath (Join-Path $tempDir 'license.xml')" : "Add-AppxPackage -Path (Join-Path $tempDir 'winget.msixbundle') -ForceApplicationShutdown")}
Remove-Item $tempDir -Recurse -Force -ErrorAction SilentlyContinue
Write-Output 'winget installed successfully'
";
            var cmd = new PendingCommand
            {
                AgentId = _selectedMachine.AgentId,
                CommandType = "run_powershell",
                Payload = System.Text.Json.JsonSerializer.Serialize(new { script }),
                TargetHostname = _selectedMachine.Hostname
            };
            _db.AddCommand(cmd);
            RefreshActivityLog();
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to download winget: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ── Settings ──

    private string _settingsPath = "";
    private Dictionary<string, string> _settings = new();

    private void InitSettings()
    {
        _settingsPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SystemWatch", "settings.json");
        if (System.IO.File.Exists(_settingsPath))
        {
            try { _settings = JsonSerializer.Deserialize<Dictionary<string, string>>(System.IO.File.ReadAllText(_settingsPath)) ?? new(); }
            catch { _settings = new(); }
        }

        if (_settings.TryGetValue("CacheDir", out var dir) && !string.IsNullOrEmpty(dir))
        {
            _updateDir = dir;
            System.IO.Directory.CreateDirectory(_updateDir);
        }
    }

    private void SaveSettings()
    {
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_settingsPath)!);
        System.IO.File.WriteAllText(_settingsPath, JsonSerializer.Serialize(_settings, new JsonSerializerOptions { WriteIndented = true }));
    }

    private string GetSetting(string key, string defaultValue) =>
        _settings.TryGetValue(key, out var val) ? val : defaultValue;

    private void SetSetting(string key, string value)
    {
        _settings[key] = value;
        SaveSettings();
    }

    private void LoadSettings()
    {
        CacheDirBox.Text = _updateDir;
        CachePathText.Text = $"Cache: {_updateDir}";
        DbPathText.Text = $"Database: {System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SystemWatch", "systemwatch.db")}";

        var retentionDays = GetSetting("CacheRetentionDays", "30");
        foreach (ComboBoxItem item in CacheRetentionCombo.Items)
            if ((string)item.Tag == retentionDays) { CacheRetentionCombo.SelectedItem = item; break; }

        var timeoutSec = GetSetting("HeartbeatTimeoutSeconds", "300");
        foreach (ComboBoxItem item in HeartbeatTimeoutCombo.Items)
            if ((string)item.Tag == timeoutSec) { HeartbeatTimeoutCombo.SelectedItem = item; break; }

        UpdateCacheSize();
        LoadCredentials();
    }

    private void UpdateCacheSize()
    {
        try
        {
            var dir = new System.IO.DirectoryInfo(_updateDir);
            if (!dir.Exists) { CacheSizeText.Text = "0 MB"; return; }
            var totalBytes = dir.GetFiles("*", System.IO.SearchOption.AllDirectories).Sum(f => f.Length);
            var mb = totalBytes / (1024.0 * 1024.0);
            CacheSizeText.Text = mb < 1024 ? $"{mb:F1} MB ({dir.GetFiles().Length} files)" : $"{mb / 1024:F1} GB ({dir.GetFiles().Length} files)";
        }
        catch { CacheSizeText.Text = "Unknown"; }
    }

    private void BrowseCacheDir_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Select cache directory", InitialDirectory = _updateDir };
        if (dialog.ShowDialog() == true)
        {
            _updateDir = dialog.FolderName;
            SetSetting("CacheDir", _updateDir);
            CacheDirBox.Text = _updateDir;
            CachePathText.Text = $"Cache: {_updateDir}";
            UpdateCacheSize();
        }
    }

    private void ClearCache_Click(object sender, RoutedEventArgs e)
    {
        var confirm = MessageBox.Show("Delete all cached files (agent packages, winget installer, etc.)?\n\nThey will be re-downloaded when needed.",
            "Clear Cache", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes) return;
        try
        {
            foreach (var file in System.IO.Directory.GetFiles(_updateDir))
                System.IO.File.Delete(file);
            UpdateCacheSize();
            MessageBox.Show("Cache cleared.", "Done", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex) { MessageBox.Show($"Error: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error); }
    }

    private void CacheRetention_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(_settingsPath) || CacheRetentionCombo?.SelectedItem is not ComboBoxItem item) return;
        SetSetting("CacheRetentionDays", (string)item.Tag);
    }

    private void HeartbeatTimeout_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (string.IsNullOrEmpty(_settingsPath) || HeartbeatTimeoutCombo?.SelectedItem is not ComboBoxItem item) return;
        SetSetting("HeartbeatTimeoutSeconds", (string)item.Tag);
    }

    private void CleanExpiredCache()
    {
        var daysStr = GetSetting("CacheRetentionDays", "30");
        if (!int.TryParse(daysStr, out var days) || days <= 0) return;
        try
        {
            var cutoff = DateTime.Now.AddDays(-days);
            foreach (var file in System.IO.Directory.GetFiles(_updateDir))
            {
                if (System.IO.File.GetLastWriteTime(file) < cutoff)
                    System.IO.File.Delete(file);
            }
        }
        catch { }
    }

    // ── Credentials ──

    private void LoadCredentials()
    {
        var creds = _db.GetCredentials();
        CredentialsGrid.ItemsSource = creds;
    }

    private void AddCredential_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Window
        {
            Title = "Add Credential", Width = 400, Height = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#161822")),
            ResizeMode = ResizeMode.NoResize
        };
        var grid = new Grid { Margin = new Thickness(20) };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var darkBrush = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1e2130"));

        var nameLabel = new TextBlock { Text = "Name:", Foreground = System.Windows.Media.Brushes.LightGray, Margin = new Thickness(0, 0, 10, 10), VerticalAlignment = VerticalAlignment.Center };
        var nameBox = new TextBox { Background = darkBrush, Foreground = System.Windows.Media.Brushes.White, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 10) };
        Grid.SetRow(nameLabel, 0); Grid.SetColumn(nameLabel, 0);
        Grid.SetRow(nameBox, 0); Grid.SetColumn(nameBox, 1);

        var userLabel = new TextBlock { Text = "Username:", Foreground = System.Windows.Media.Brushes.LightGray, Margin = new Thickness(0, 0, 10, 10), VerticalAlignment = VerticalAlignment.Center };
        var userBox = new TextBox { Background = darkBrush, Foreground = System.Windows.Media.Brushes.White, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 10) };
        Grid.SetRow(userLabel, 1); Grid.SetColumn(userLabel, 0);
        Grid.SetRow(userBox, 1); Grid.SetColumn(userBox, 1);

        var passLabel = new TextBlock { Text = "Password:", Foreground = System.Windows.Media.Brushes.LightGray, Margin = new Thickness(0, 0, 10, 10), VerticalAlignment = VerticalAlignment.Center };
        var passBox = new System.Windows.Controls.PasswordBox { Background = darkBrush, Foreground = System.Windows.Media.Brushes.White, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 0, 0, 10) };
        Grid.SetRow(passLabel, 2); Grid.SetColumn(passLabel, 0);
        Grid.SetRow(passBox, 2); Grid.SetColumn(passBox, 1);

        var keyLabel = new TextBlock { Text = "SSH Key:", Foreground = System.Windows.Media.Brushes.LightGray, Margin = new Thickness(0, 0, 10, 10), VerticalAlignment = VerticalAlignment.Center };
        var keyPanel = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        var keyBrowseBtn = new Button { Content = "Browse...", Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#374151")), Foreground = System.Windows.Media.Brushes.White, Padding = new Thickness(8, 4, 8, 4), Margin = new Thickness(6, 0, 0, 0), Cursor = System.Windows.Input.Cursors.Hand, BorderThickness = new Thickness(0) };
        DockPanel.SetDock(keyBrowseBtn, System.Windows.Controls.Dock.Right);
        var keyBox = new TextBox { Background = darkBrush, Foreground = System.Windows.Media.Brushes.White, Padding = new Thickness(6, 4, 6, 4) };
        keyPanel.Children.Add(keyBrowseBtn);
        keyPanel.Children.Add(keyBox);
        Grid.SetRow(keyLabel, 3); Grid.SetColumn(keyLabel, 0);
        Grid.SetRow(keyPanel, 3); Grid.SetColumn(keyPanel, 1);

        keyBrowseBtn.Click += (_, _) =>
        {
            var ofd = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select SSH Private Key",
                Filter = "All files (*.*)|*.*|PEM files (*.pem)|*.pem",
                InitialDirectory = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh")
            };
            if (ofd.ShowDialog() == true) keyBox.Text = ofd.FileName;
        };

        var orLabel = new TextBlock { Text = "(password OR SSH key — leave one empty)", Foreground = System.Windows.Media.Brushes.Gray, FontSize = 11, Margin = new Thickness(0, -6, 0, 10), FontStyle = FontStyles.Italic };
        Grid.SetRow(orLabel, 4); Grid.SetColumn(orLabel, 1);

        var typeLabel = new TextBlock { Text = "Type:", Foreground = System.Windows.Media.Brushes.LightGray, Margin = new Thickness(0, 0, 10, 10), VerticalAlignment = VerticalAlignment.Center };
        var typeCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 10) };
        typeCombo.Items.Add("Windows");
        typeCombo.Items.Add("Linux");
        typeCombo.SelectedIndex = 0;
        Grid.SetRow(typeLabel, 5); Grid.SetColumn(typeLabel, 0);
        Grid.SetRow(typeCombo, 5); Grid.SetColumn(typeCombo, 1);

        var saveBtn = new Button { Content = "Save", Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1d4ed8")), Foreground = System.Windows.Media.Brushes.White, Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Right, Cursor = System.Windows.Input.Cursors.Hand, BorderThickness = new Thickness(0) };
        Grid.SetRow(saveBtn, 6); Grid.SetColumn(saveBtn, 1);

        grid.Children.Add(nameLabel); grid.Children.Add(nameBox);
        grid.Children.Add(userLabel); grid.Children.Add(userBox);
        grid.Children.Add(passLabel); grid.Children.Add(passBox);
        grid.Children.Add(keyLabel); grid.Children.Add(keyPanel);
        grid.Children.Add(orLabel);
        grid.Children.Add(typeLabel); grid.Children.Add(typeCombo);
        grid.Children.Add(saveBtn);
        dlg.Content = grid;

        saveBtn.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text) || string.IsNullOrWhiteSpace(userBox.Text))
            { MessageBox.Show("Name and username are required.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (string.IsNullOrEmpty(passBox.Password) && string.IsNullOrWhiteSpace(keyBox.Text))
            { MessageBox.Show("Enter either a password or an SSH key path.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (!string.IsNullOrWhiteSpace(keyBox.Text) && !System.IO.File.Exists(keyBox.Text))
            { MessageBox.Show($"SSH key file not found:\n{keyBox.Text}", "Error", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            _db.AddCredential(new StoredCredential { Name = nameBox.Text.Trim(), Username = userBox.Text.Trim(), Password = passBox.Password, SshKeyPath = keyBox.Text.Trim(), Type = typeCombo.SelectedItem?.ToString() ?? "Windows" });
            dlg.DialogResult = true;
        };
        if (dlg.ShowDialog() == true) LoadCredentials();
    }

    private void DeleteCredential_Click(object sender, RoutedEventArgs e)
    {
        if (CredentialsGrid.SelectedItem is not StoredCredential cred) { MessageBox.Show("Select a credential first.", "Info", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var confirm = MessageBox.Show($"Delete credential '{cred.Name}'?", "Confirm", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes) { _db.DeleteCredential(cred.Id); LoadCredentials(); }
    }

    private void EditCredentialPassword_Click(object sender, RoutedEventArgs e)
    {
        if (CredentialsGrid.SelectedItem is not StoredCredential cred)
        { MessageBox.Show("Select a credential first.", "Info", MessageBoxButton.OK, MessageBoxImage.Information); return; }

        var dlg = new Window
        {
            Title = $"Change Password — {cred.Name}", Width = 400, Height = 200,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#161822")),
            ResizeMode = ResizeMode.NoResize
        };
        var stack = new StackPanel { Margin = new Thickness(24) };

        var info = new TextBlock { Text = $"Credential: {cred.Name} ({cred.Username})", Foreground = System.Windows.Media.Brushes.LightGray, FontSize = 12, Margin = new Thickness(0, 0, 0, 16) };
        stack.Children.Add(info);

        var passLabel = new TextBlock { Text = "New Password:", Foreground = System.Windows.Media.Brushes.LightGray, FontSize = 12, Margin = new Thickness(0, 0, 0, 6) };
        stack.Children.Add(passLabel);

        var passBox = new System.Windows.Controls.PasswordBox
        {
            Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1e2130")),
            Foreground = System.Windows.Media.Brushes.White, Padding = new Thickness(8, 6, 8, 6), FontSize = 13
        };
        stack.Children.Add(passBox);

        var saveBtn = new Button
        {
            Content = "Save", Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1d4ed8")),
            Foreground = System.Windows.Media.Brushes.White, Padding = new Thickness(16, 6, 16, 6),
            Margin = new Thickness(0, 16, 0, 0), HorizontalAlignment = HorizontalAlignment.Right,
            Cursor = System.Windows.Input.Cursors.Hand, BorderThickness = new Thickness(0)
        };
        saveBtn.Click += (_, _) =>
        {
            if (string.IsNullOrEmpty(passBox.Password)) { MessageBox.Show("Password cannot be empty.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            _db.UpdateCredentialPassword(cred.Id, passBox.Password);
            dlg.DialogResult = true;
        };
        stack.Children.Add(saveBtn);
        dlg.Content = stack;

        if (dlg.ShowDialog() == true)
        {
            MessageBox.Show("Password updated.", "Success", MessageBoxButton.OK, MessageBoxImage.Information);
            LoadCredentials();
        }
    }

    private void AddMachine_Click(object sender, RoutedEventArgs e)
    {
        var creds = _db.GetCredentials();

        var dlg = new Window
        {
            Title = "Add Machine", Width = 500, Height = 420,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#161822")),
            ResizeMode = ResizeMode.NoResize
        };

        var stack = new StackPanel { Margin = new Thickness(24) };

        var title = new TextBlock { Text = "Deploy agent to a new machine", Foreground = System.Windows.Media.Brushes.White, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 16) };
        stack.Children.Add(title);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        for (int i = 0; i < 4; i++) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var ipLabel = new TextBlock { Text = "IP / Hostname:", Foreground = System.Windows.Media.Brushes.LightGray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 10) };
        var ipBox = new TextBox { Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1e2130")), Foreground = System.Windows.Media.Brushes.White, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 8, 10) };
        var dnsBtn = new Button { Content = "Check DNS", Foreground = System.Windows.Media.Brushes.White, Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#374151")), Padding = new Thickness(10, 4, 10, 4), BorderThickness = new Thickness(0), Cursor = System.Windows.Input.Cursors.Hand, Margin = new Thickness(0, 0, 0, 10), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(ipLabel, 0); Grid.SetColumn(ipLabel, 0);
        Grid.SetRow(ipBox, 0); Grid.SetColumn(ipBox, 1);
        Grid.SetRow(dnsBtn, 0); Grid.SetColumn(dnsBtn, 2);

        var osLabel = new TextBlock { Text = "OS Type:", Foreground = System.Windows.Media.Brushes.LightGray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 10) };
        var osCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 10) };
        osCombo.Items.Add(new ComboBoxItem { Content = "Windows" });
        osCombo.Items.Add(new ComboBoxItem { Content = "Linux" });
        osCombo.SelectedIndex = 0;
        Grid.SetRow(osLabel, 1); Grid.SetColumn(osLabel, 0);
        Grid.SetRow(osCombo, 1); Grid.SetColumn(osCombo, 1); Grid.SetColumnSpan(osCombo, 2);

        var credLabel = new TextBlock { Text = "Credential:", Foreground = System.Windows.Media.Brushes.LightGray, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 10) };
        var credCombo = new ComboBox { Margin = new Thickness(0, 0, 0, 10) };
        foreach (var c in creds) credCombo.Items.Add(c);
        if (creds.Count > 0) credCombo.SelectedIndex = 0;
        Grid.SetRow(credLabel, 2); Grid.SetColumn(credLabel, 0);
        Grid.SetRow(credCombo, 2); Grid.SetColumn(credCombo, 1); Grid.SetColumnSpan(credCombo, 2);

        grid.Children.Add(ipLabel); grid.Children.Add(ipBox); grid.Children.Add(dnsBtn);
        grid.Children.Add(osLabel); grid.Children.Add(osCombo);
        grid.Children.Add(credLabel); grid.Children.Add(credCombo);
        stack.Children.Add(grid);

        var dnsResult = new TextBlock { Foreground = System.Windows.Media.Brushes.LightGray, FontSize = 11, Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(dnsResult);

        dnsBtn.Click += async (_, _) =>
        {
            var host = ipBox.Text?.Trim();
            if (string.IsNullOrEmpty(host)) { dnsResult.Text = "Enter an IP or hostname first."; dnsResult.Foreground = System.Windows.Media.Brushes.OrangeRed; return; }
            dnsResult.Text = "Resolving...";
            dnsResult.Foreground = System.Windows.Media.Brushes.LightGray;
            try
            {
                var entry = await System.Threading.Tasks.Task.Run(() => System.Net.Dns.GetHostEntry(host));
                var ips = string.Join(", ", entry.AddressList.Select(a => a.ToString()));
                dnsResult.Text = $"✓ Resolved: {entry.HostName} → {ips}";
                dnsResult.Foreground = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#22c55e"));
                if (System.Net.IPAddress.TryParse(host, out _) && !string.IsNullOrEmpty(entry.HostName))
                    dnsResult.Text += $"\n  Hostname: {entry.HostName}";
            }
            catch (Exception ex)
            {
                dnsResult.Text = $"✗ DNS lookup failed: {ex.Message}";
                dnsResult.Foreground = System.Windows.Media.Brushes.OrangeRed;
            }
        };

        var noCredsNote = new TextBlock { Foreground = System.Windows.Media.Brushes.OrangeRed, FontSize = 11, Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap };
        if (creds.Count == 0) noCredsNote.Text = "No credentials saved. Go to Credentials in the menu to add one first.";
        stack.Children.Add(noCredsNote);

        var deployBtn = new Button { Content = "Deploy Agent", Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1d4ed8")), Foreground = System.Windows.Media.Brushes.White, Padding = new Thickness(16, 8, 16, 8), Cursor = System.Windows.Input.Cursors.Hand, BorderThickness = new Thickness(0), FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
        stack.Children.Add(deployBtn);

        dlg.Content = stack;

        deployBtn.Click += async (_, _) =>
        {
            var ip = ipBox.Text?.Trim();
            if (string.IsNullOrEmpty(ip)) { MessageBox.Show("Enter an IP address or hostname.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            if (credCombo.SelectedItem is not StoredCredential cred) { MessageBox.Show("Select a credential first.", "Error", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            var osType = (osCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Windows";

            deployBtn.IsHitTestVisible = false;
            deployBtn.Focusable = false;
            deployBtn.Content = "Deploying...";
            deployBtn.Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#374151"));
            deployBtn.Foreground = System.Windows.Media.Brushes.White;
            noCredsNote.Foreground = System.Windows.Media.Brushes.LightGray;
            noCredsNote.Text = "Connecting to target machine...";

            try
            {
                await DeployAgentToMachine(ip, osType, cred, (status) =>
                {
                    Dispatcher.Invoke(() => noCredsNote.Text = status);
                });
                dlg.Close();
            }
            catch
            {
                deployBtn.IsHitTestVisible = true;
                deployBtn.Focusable = true;
                deployBtn.Content = "Deploy Agent";
                deployBtn.Background = new System.Windows.Media.SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#1d4ed8"));
            }
        };

        dlg.ShowDialog();
    }

    private async Task DeployAgentToMachine(string ip, string osType, StoredCredential cred, Action<string>? onProgress = null)
    {
        void Report(string msg) => onProgress?.Invoke(msg);

        var localIp = GetLocalIp();
        var serverUrl = $"http://{localIp}:5000";

        var zipPath = System.IO.Path.Combine(_updateDir, "SystemWatchAgent-win-x64.zip");
        var tarPath = System.IO.Path.Combine(_updateDir, "SystemWatchAgent-linux-x64.tar.gz");

        if (osType == "Windows" && !System.IO.File.Exists(zipPath))
        {
            if (string.IsNullOrEmpty(_latestAgentDownloadUrl))
            {
                MessageBox.Show("No agent release available on GitHub.\n\nPush a version tag (e.g. v1.0.10) to trigger a release build.", "No Release", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            Report("Downloading Windows agent package from GitHub...");
            try { await DownloadAgentFromGitHub(); }
            catch (Exception ex) { MessageBox.Show($"Failed to download agent package:\n{ex.Message}", "Download Failed", MessageBoxButton.OK, MessageBoxImage.Error); return; }
        }
        if (osType == "Linux" && !System.IO.File.Exists(tarPath))
        {
            if (string.IsNullOrEmpty(_latestAgentDownloadUrlLinux))
            {
                MessageBox.Show("No Linux agent release available on GitHub.\n\nMake sure the GitHub Actions workflow builds linux-x64.", "No Release", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            Report("Downloading Linux agent package from GitHub...");
            try { await DownloadAgentFromGitHub(); }
            catch (Exception ex) { MessageBox.Show($"Failed to download agent package:\n{ex.Message}", "Download Failed", MessageBoxButton.OK, MessageBoxImage.Error); return; }
        }

        try
        {
            if (osType == "Windows")
            {
                Report("Step 1/7: Checking WinRM...");

                var winrmReady = await Task.Run(() =>
                {
                    var checkPsi = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "powershell",
                        Arguments = "-NoProfile -Command \"try { $v = (Get-Item WSMan:\\localhost\\Client\\TrustedHosts -ErrorAction Stop).Value; if ($v -eq '*') { 'READY' } else { 'NEED_TRUSTED' } } catch { $svc = Get-Service WinRM -ErrorAction SilentlyContinue; if ($svc -and $svc.Status -eq 'Running') { 'NEED_TRUSTED' } else { 'NEED_WINRM' } }\"",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using var checkProc = System.Diagnostics.Process.Start(checkPsi);
                    if (checkProc == null) return "NEED_WINRM";
                    var result = checkProc.StandardOutput.ReadToEnd().Trim();
                    checkProc.WaitForExit(10000);
                    return result;
                });

                if (winrmReady != "READY")
                {
                    var setupMsg = winrmReady == "NEED_WINRM"
                        ? "WinRM service is not running on this PC.\n\nSystemWatch needs WinRM to deploy agents remotely.\nThis will start WinRM and allow connections to all hosts.\n\nClick Yes to configure (UAC prompt will appear).\nThis is a one-time setup."
                        : "WinRM TrustedHosts needs to be configured.\n\nClick Yes to allow connections to all hosts (UAC prompt).\nThis is a one-time setup.";

                    var uacResult = MessageBox.Show(setupMsg, "WinRM Setup Required", MessageBoxButton.YesNo, MessageBoxImage.Question);
                    if (uacResult != MessageBoxResult.Yes)
                    {
                        MessageBox.Show("Deployment cancelled.", "Cancelled", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }

                    Report("Configuring WinRM (admin approval required)...");
                    var markerFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sw-winrm-{Guid.NewGuid():N}.ok");
                    var setupScript = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sw-winrm-setup-{Guid.NewGuid():N}.ps1");
                    System.IO.File.WriteAllText(setupScript,
                        $"Start-Service WinRM -ErrorAction SilentlyContinue\n" +
                        $"Set-Service WinRM -StartupType Automatic -ErrorAction SilentlyContinue\n" +
                        $"Set-Item WSMan:\\localhost\\Client\\TrustedHosts -Value '*' -Force\n" +
                        $"'OK' | Out-File '{markerFile}' -NoNewline\n",
                        System.Text.Encoding.UTF8);

                    var setupOk = await Task.Run(() =>
                    {
                        try
                        {
                            var elevPsi = new System.Diagnostics.ProcessStartInfo
                            {
                                FileName = "powershell",
                                Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{setupScript}\"",
                                Verb = "runas",
                                UseShellExecute = true
                            };
                            using var elevProc = System.Diagnostics.Process.Start(elevPsi);
                            if (elevProc == null) return false;
                            elevProc.WaitForExit(30000);
                            return System.IO.File.Exists(markerFile);
                        }
                        catch { return false; }
                        finally
                        {
                            try { System.IO.File.Delete(setupScript); } catch { }
                            try { System.IO.File.Delete(markerFile); } catch { }
                        }
                    });

                    if (!setupOk)
                    {
                        MessageBox.Show("WinRM setup failed or was cancelled.\n\nYou can configure it manually in an admin PowerShell:\n\nStart-Service WinRM\nSet-Item WSMan:\\localhost\\Client\\TrustedHosts -Value '*' -Force", "Setup Failed", MessageBoxButton.OK, MessageBoxImage.Error);
                        return;
                    }

                    var verifyOk = await Task.Run(() =>
                    {
                        var vPsi = new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = "powershell",
                            Arguments = "-NoProfile -Command \"(Get-Item WSMan:\\localhost\\Client\\TrustedHosts).Value\"",
                            RedirectStandardOutput = true,
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };
                        using var vProc = System.Diagnostics.Process.Start(vPsi);
                        if (vProc == null) return false;
                        var val = vProc.StandardOutput.ReadToEnd().Trim();
                        vProc.WaitForExit(10000);
                        return val == "*";
                    });

                    if (!verifyOk)
                    {
                        MessageBox.Show("WinRM TrustedHosts verification failed.\n\nPlease run in an admin PowerShell:\n\nStart-Service WinRM\nSet-Item WSMan:\\localhost\\Client\\TrustedHosts -Value '*' -Force", "Verification Failed", MessageBoxButton.OK, MessageBoxImage.Error);
                        return;
                    }

                    Report("WinRM configured successfully.");
                }

                Report("Step 2/7: Connecting and checking ports...");
                var preCheckFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sw-precheck-{Guid.NewGuid():N}.ps1");
                System.IO.File.WriteAllText(preCheckFile, $@"
$ErrorActionPreference = 'Stop'
try {{
    $secpwd = ConvertTo-SecureString '{cred.Password.Replace("'", "''")}' -AsPlainText -Force
    $cred = New-Object System.Management.Automation.PSCredential('{cred.Username.Replace("'", "''")}', $secpwd)
    $session = New-PSSession -ComputerName '{ip}' -Credential $cred -ErrorAction Stop
    $result = Invoke-Command -Session $session -ErrorAction Stop -ScriptBlock {{
        $r5000 = Test-NetConnection -ComputerName '{localIp}' -Port 5000 -WarningAction SilentlyContinue
        $r5001 = Test-NetConnection -ComputerName '{localIp}' -Port 5001 -WarningAction SilentlyContinue
        return @{{ Port5000 = $r5000.TcpTestSucceeded; Port5001 = $r5001.TcpTestSucceeded }}
    }}
    Remove-PSSession $session
    if ($result.Port5000) {{ Write-Output 'PORT5000:OK' }} else {{ Write-Output 'PORT5000:BLOCKED' }}
    if ($result.Port5001) {{ Write-Output 'PORT5001:OK' }} else {{ Write-Output 'PORT5001:BLOCKED' }}
}} catch {{
    Write-Error $_.Exception.Message
    exit 1
}}
", System.Text.Encoding.UTF8);

                var preCheckResult = await Task.Run(() =>
                {
                    var psi2 = new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = "powershell",
                        Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{preCheckFile}\"",
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        UseShellExecute = false,
                        CreateNoWindow = true
                    };
                    using var proc2 = System.Diagnostics.Process.Start(psi2);
                    if (proc2 == null) return (false, "", "");
                    var out2 = proc2.StandardOutput.ReadToEnd();
                    var err2 = proc2.StandardError.ReadToEnd();
                    proc2.WaitForExit(120000);
                    try { System.IO.File.Delete(preCheckFile); } catch { }
                    return (proc2.ExitCode == 0, out2.Trim(), err2.Trim());
                });

                if (!preCheckResult.Item1)
                {
                    MessageBox.Show($"Cannot connect to {ip}:\n\n{preCheckResult.Item3}", "Connection Failed", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                var blockedPorts = new List<string>();
                bool port5000Blocked = preCheckResult.Item2.Contains("PORT5000:BLOCKED");
                bool port5001Blocked = preCheckResult.Item2.Contains("PORT5001:BLOCKED");
                if (port5000Blocked) blockedPorts.Add("5000 (gRPC — agent communication)");
                if (port5001Blocked) blockedPorts.Add("5001 (file transfer — agent updates)");

                if (blockedPorts.Count > 0)
                {
                    var portList = string.Join("\n• ", blockedPorts);
                    var openResult = MessageBox.Show(
                        $"Connectivity check from {ip} to manager ({localIp}):\n\nBlocked ports:\n• {portList}\n\nWould you like to open the firewall on the manager PC for {ip}?\n\n(This creates inbound rules allowing only {ip} to reach ports 5000-5001)",
                        "Ports Blocked — Open Firewall?", MessageBoxButton.YesNoCancel, MessageBoxImage.Warning);

                    if (openResult == MessageBoxResult.Cancel) return;

                    if (openResult == MessageBoxResult.Yes)
                    {
                        Report("Opening firewall ports for target machine...");
                        var fwScript = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sw-fw-{Guid.NewGuid():N}.ps1");
                        var fwCommands = "";
                        if (port5000Blocked) fwCommands += $"New-NetFirewallRule -DisplayName 'SystemWatch gRPC ({ip})' -Direction Inbound -Protocol TCP -LocalPort 5000 -RemoteAddress '{ip}' -Action Allow -ErrorAction Stop\n";
                        if (port5001Blocked) fwCommands += $"New-NetFirewallRule -DisplayName 'SystemWatch Files ({ip})' -Direction Inbound -Protocol TCP -LocalPort 5001 -RemoteAddress '{ip}' -Action Allow -ErrorAction Stop\n";
                        fwCommands += "'OK' | Out-File '" + fwScript.Replace("\\", "\\\\") + ".done'\n";
                        System.IO.File.WriteAllText(fwScript, fwCommands, System.Text.Encoding.UTF8);

                        var fwPsi = new System.Diagnostics.ProcessStartInfo
                        {
                            FileName = "powershell",
                            Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{fwScript}\"",
                            UseShellExecute = true,
                            Verb = "runas",
                            CreateNoWindow = false
                        };
                        try
                        {
                            var fwProc = System.Diagnostics.Process.Start(fwPsi);
                            fwProc?.WaitForExit(30000);
                        }
                        catch (System.ComponentModel.Win32Exception)
                        {
                            MessageBox.Show("UAC was declined. Firewall rules were not created.\n\nYou can manually run in an admin PowerShell:\n\n" +
                                $"New-NetFirewallRule -DisplayName 'SystemWatch' -Direction Inbound -Protocol TCP -LocalPort 5000,5001 -RemoteAddress '{ip}' -Action Allow",
                                "Firewall Not Configured", MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }

                        var markerFile = fwScript + ".done";
                        if (System.IO.File.Exists(markerFile))
                        {
                            try { System.IO.File.Delete(markerFile); } catch { }
                            try { System.IO.File.Delete(fwScript); } catch { }

                            Report("Firewall rules created. Re-checking ports...");
                            await Task.Delay(2000);
                            System.IO.File.WriteAllText(preCheckFile, $@"
$ErrorActionPreference = 'Stop'
try {{
    $secpwd = ConvertTo-SecureString '{cred.Password.Replace("'", "''")}' -AsPlainText -Force
    $cred = New-Object System.Management.Automation.PSCredential('{cred.Username.Replace("'", "''")}', $secpwd)
    $session = New-PSSession -ComputerName '{ip}' -Credential $cred -ErrorAction Stop
    $result = Invoke-Command -Session $session -ErrorAction Stop -ScriptBlock {{
        $r5000 = Test-NetConnection -ComputerName '{localIp}' -Port 5000 -WarningAction SilentlyContinue
        $r5001 = Test-NetConnection -ComputerName '{localIp}' -Port 5001 -WarningAction SilentlyContinue
        return @{{ Port5000 = $r5000.TcpTestSucceeded; Port5001 = $r5001.TcpTestSucceeded }}
    }}
    Remove-PSSession $session
    if ($result.Port5000) {{ Write-Output 'PORT5000:OK' }} else {{ Write-Output 'PORT5000:BLOCKED' }}
    if ($result.Port5001) {{ Write-Output 'PORT5001:OK' }} else {{ Write-Output 'PORT5001:BLOCKED' }}
}} catch {{
    Write-Error $_.Exception.Message
    exit 1
}}
", System.Text.Encoding.UTF8);
                            var reCheck = await Task.Run(() =>
                            {
                                var rpsi = new System.Diagnostics.ProcessStartInfo
                                {
                                    FileName = "powershell",
                                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{preCheckFile}\"",
                                    RedirectStandardOutput = true, RedirectStandardError = true,
                                    UseShellExecute = false, CreateNoWindow = true
                                };
                                using var rp = System.Diagnostics.Process.Start(rpsi);
                                if (rp == null) return (false, "");
                                var ro = rp.StandardOutput.ReadToEnd();
                                rp.WaitForExit(120000);
                                try { System.IO.File.Delete(preCheckFile); } catch { }
                                return (rp.ExitCode == 0, ro.Trim());
                            });

                            if (reCheck.Item2.Contains("PORT5000:BLOCKED") || reCheck.Item2.Contains("PORT5001:BLOCKED"))
                            {
                                var stillBlocked = new List<string>();
                                if (reCheck.Item2.Contains("PORT5000:BLOCKED")) stillBlocked.Add("5000");
                                if (reCheck.Item2.Contains("PORT5001:BLOCKED")) stillBlocked.Add("5001");
                                var continueResult = MessageBox.Show($"Port(s) {string.Join(", ", stillBlocked)} are still blocked after firewall update.\n\nContinue with installation anyway?",
                                    "Ports Still Blocked", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                                if (continueResult != MessageBoxResult.Yes) return;
                            }
                            else
                            {
                                Report("Ports now open. Installing agent...");
                            }
                        }
                        else
                        {
                            try { System.IO.File.Delete(fwScript); } catch { }
                            MessageBox.Show("Firewall setup did not complete. Installation cancelled.", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
                            return;
                        }
                    }
                    else
                    {
                        var skipResult = MessageBox.Show("Ports are blocked. Continue with installation anyway?\n\nThe agent will not be able to connect until the firewall is configured.",
                            "Continue Without Ports?", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                        if (skipResult != MessageBoxResult.Yes) return;
                    }
                }
                else
                {
                    Report("Ports OK. Installing agent...");
                }

                var scriptFile = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"sw-deploy-{Guid.NewGuid():N}.ps1");

                var scriptContent = $@"
$ErrorActionPreference = 'Stop'
try {{
    Write-Output 'STEP:Connecting to {ip}'
    $secpwd = ConvertTo-SecureString '{cred.Password.Replace("'", "''")}' -AsPlainText -Force
    $cred = New-Object System.Management.Automation.PSCredential('{cred.Username.Replace("'", "''")}', $secpwd)
    $session = New-PSSession -ComputerName '{ip}' -Credential $cred -ErrorAction Stop
    if (-not $session) {{ throw 'Failed to create remote session to {ip}' }}
    Write-Output 'STEP:Copying agent package to {ip}'
    Invoke-Command -Session $session -ErrorAction Stop -ScriptBlock {{
        New-Item -ItemType Directory -Path 'C:\Temp\SystemWatchInstall' -Force | Out-Null
    }}
    Copy-Item -Path '{zipPath.Replace("'", "''")}' -Destination 'C:\Temp\SystemWatchInstall\agent.zip' -ToSession $session -ErrorAction Stop
    # Verify file arrived
    $remoteSize = Invoke-Command -Session $session -ErrorAction Stop -ScriptBlock {{
        (Get-Item 'C:\Temp\SystemWatchInstall\agent.zip' -ErrorAction Stop).Length
    }}
    Write-Output ""STEP:Package copied ($remoteSize bytes). Installing agent""
    $installResult = Invoke-Command -Session $session -ErrorAction Stop -ScriptBlock {{
        $ErrorActionPreference = 'Stop'
        $installDir = 'C:\Program Files\SystemWatch Agent'
        $tempDir = 'C:\Temp\SystemWatchInstall'
        $zipPath = Join-Path $tempDir 'agent.zip'
        $svc = Get-Service 'SystemWatch Agent' -ErrorAction SilentlyContinue
        if ($svc) {{
            Stop-Service 'SystemWatch Agent' -Force -ErrorAction SilentlyContinue
            Start-Sleep 2
        }}
        $configPath = Join-Path $installDir 'appsettings.json'
        $hadConfig = Test-Path $configPath
        if ($hadConfig) {{ Copy-Item $configPath (Join-Path $tempDir 'appsettings.backup.json') -Force }}
        New-Item -ItemType Directory -Path $installDir -Force | Out-Null
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $archive = [System.IO.Compression.ZipFile]::OpenRead($zipPath)
        foreach ($entry in $archive.Entries) {{
            $destPath = Join-Path $installDir $entry.FullName
            $destDir = [System.IO.Path]::GetDirectoryName($destPath)
            if (-not (Test-Path $destDir)) {{ New-Item -ItemType Directory -Path $destDir -Force | Out-Null }}
            if ($entry.Name) {{ [System.IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $destPath, $true) }}
        }}
        $archive.Dispose()
        if (-not (Test-Path (Join-Path $installDir 'SystemWatch.Agent.exe'))) {{
            throw 'Agent executable not found after extraction'
        }}
        $config = @{{
            Logging = @{{ LogLevel = @{{ Default = 'Information'; 'Microsoft.Hosting.Lifetime' = 'Information' }} }}
            ServerUrl = '{serverUrl}'
            ReportIntervalMinutes = '30'
            HeartbeatIntervalSeconds = '60'
        }} | ConvertTo-Json -Depth 5
        Set-Content $configPath $config -Encoding UTF8
        if (-not $svc) {{
            New-Service -Name 'SystemWatch Agent' -DisplayName 'SystemWatch Agent' -BinaryPathName (Join-Path $installDir 'SystemWatch.Agent.exe') -StartupType Automatic -Description 'SystemWatch monitoring agent' | Out-Null
            sc.exe failure 'SystemWatch Agent' reset= 86400 actions= restart/10000/restart/30000/restart/60000 | Out-Null
        }}
        Start-Service 'SystemWatch Agent' -ErrorAction Stop
        Start-Sleep 3
        $svcCheck = Get-Service 'SystemWatch Agent'
        if ($svcCheck.Status -ne 'Running') {{ throw ""Service status is $($svcCheck.Status), expected Running"" }}
        Remove-Item $tempDir -Recurse -Force -ErrorAction SilentlyContinue
        return ""OK: Service running as $($svcCheck.Status)""
    }}
    Write-Output ""STEP:Install result: $installResult""
    Write-Output 'STEP:Deployment complete'
    Remove-PSSession $session
}} catch {{
    Write-Error ""DEPLOY FAILED: $($_.Exception.Message)""
    Write-Error ""At: $($_.InvocationInfo.PositionMessage)""
    exit 1
}}
";
                System.IO.File.WriteAllText(scriptFile, scriptContent, System.Text.Encoding.UTF8);
                var psi = new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "powershell",
                    Arguments = $"-NoProfile -ExecutionPolicy Bypass -File \"{scriptFile}\"",
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                var deployResult = await Task.Run(() =>
                {
                    using var proc = System.Diagnostics.Process.Start(psi);
                    if (proc == null) return (false, "", "Failed to start PowerShell");

                    var outputLines = new List<string>();
                    var errorLines = new List<string>();
                    int stepNum = 1;
                    proc.OutputDataReceived += (_, e) =>
                    {
                        if (e.Data == null) return;
                        if (e.Data.StartsWith("STEP:"))
                        {
                            stepNum++;
                            Report($"Step {stepNum}/7: {e.Data[5..]}");
                        }
                        outputLines.Add(e.Data);
                    };
                    proc.ErrorDataReceived += (_, e) => { if (e.Data != null) errorLines.Add(e.Data); };
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                    proc.WaitForExit(300000);

                    var output = string.Join("\n", outputLines);
                    var error = string.Join("\n", errorLines);
                    try { System.IO.File.Delete(scriptFile); } catch { }
                    return (proc.ExitCode == 0, output.Trim(), error.Trim());
                });

                if (deployResult.Item1)
                {
                    Report("Waiting for agent to connect...");
                    bool connected = false;
                    for (int i = 0; i < 12; i++)
                    {
                        await Task.Delay(5000);
                        Report($"Waiting for agent to connect... ({(i + 1) * 5}s)");
                        var machines = _db.GetAllMachines();
                        if (machines.Any(m => m.IpAddress == ip || m.Hostname.Equals(ip, StringComparison.OrdinalIgnoreCase)))
                        {
                            connected = true;
                            break;
                        }
                    }
                    if (connected)
                    {
                        await Dispatcher.InvokeAsync(RefreshMachines);
                        MessageBox.Show($"Agent deployed and connected successfully to {ip}.", "Success", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else
                    {
                        await Dispatcher.InvokeAsync(RefreshMachines);
                        MessageBox.Show($"Agent installed and started on {ip}, but it hasn't connected yet.\n\nService is running — it may take up to 60 seconds for the first heartbeat.", "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }
                else
                    MessageBox.Show($"Deployment failed:\n{deployResult.Item3}\n\n{deployResult.Item2}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            else
            {
                Report("Step 1/5: Checking SSH connectivity and ports...");
                var sshUser = cred.Username;
                var sshKeyArg = !string.IsNullOrEmpty(cred.SshKeyPath) ? $"-i \"{cred.SshKeyPath}\" " : "";
                var sshArgs = $"-o StrictHostKeyChecking=no -o ConnectTimeout=10 {sshKeyArg}{sshUser}@{ip}";

                var sshCheck = await Task.Run(() =>
                {
                    var connCheck = RunLocalShell("ssh", $"{sshArgs} \"id -u && (echo PORT5000_CHECK && timeout 3 bash -c '</dev/tcp/{localIp}/5000' 2>/dev/null && echo PORT5000:OK || echo PORT5000:BLOCKED) && (echo PORT5001_CHECK && timeout 3 bash -c '</dev/tcp/{localIp}/5001' 2>/dev/null && echo PORT5001:OK || echo PORT5001:BLOCKED)\"");
                    return connCheck;
                });

                if (!sshCheck.success)
                {
                    MessageBox.Show($"Cannot connect to {ip} via SSH:\n\n{sshCheck.error}", "SSH Connection Failed", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }

                var linuxBlockedPorts = new List<string>();
                if (sshCheck.output.Contains("PORT5000:BLOCKED")) linuxBlockedPorts.Add("5000 (gRPC — agent communication)");
                if (sshCheck.output.Contains("PORT5001:BLOCKED")) linuxBlockedPorts.Add("5001 (file transfer — agent updates)");

                if (linuxBlockedPorts.Count > 0)
                {
                    var portList = string.Join("\n• ", linuxBlockedPorts);
                    var portResult = MessageBox.Show(
                        $"Connectivity check from {ip} to manager ({localIp}):\n\nBlocked ports:\n• {portList}\n\nThe agent needs these ports to communicate with the manager.\n\nContinue with installation anyway?",
                        "Ports Blocked", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                    if (portResult != MessageBoxResult.Yes) return;
                }
                else
                {
                    Report("Ports OK.");
                }

                var isRoot = sshCheck.output.TrimStart().StartsWith("0");
                var sudo = isRoot ? "" : "sudo ";

                Report("Step 2/5: Copying agent package via SCP...");
                var deployResult = await Task.Run(() =>
                {
                    var configTmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sw-agent-config.json");
                    var serviceTmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "systemwatch-agent.service");
                    System.IO.File.WriteAllText(configTmp, "{\n  \"Logging\": {\n    \"LogLevel\": {\n      \"Default\": \"Information\"\n    }\n  },\n  \"ServerUrl\": \"" + serverUrl + "\",\n  \"ReportIntervalMinutes\": \"30\",\n  \"HeartbeatIntervalSeconds\": \"60\"\n}");
                    System.IO.File.WriteAllText(serviceTmp, "[Unit]\nDescription=SystemWatch Agent\nAfter=network.target\n\n[Service]\nExecStart=/opt/systemwatch-agent/SystemWatch.Agent\nWorkingDirectory=/opt/systemwatch-agent\nRestart=on-failure\nRestartSec=10\n\n[Install]\nWantedBy=multi-user.target\n");

                    var scpResult = RunLocalShell("scp", $"-o StrictHostKeyChecking=no {sshKeyArg}\"{tarPath}\" \"{configTmp}\" \"{serviceTmp}\" {sshUser}@{ip}:/tmp/");
                    if (!scpResult.success) return (false, "", $"SCP failed: {scpResult.error}");

                    Report("Step 3/5: Extracting and configuring agent...");
                    var tarFilename = System.IO.Path.GetFileName(tarPath);
                    var installScript = $"{sudo}mkdir -p /opt/systemwatch-agent && {sudo}tar xzf /tmp/{tarFilename} -C /opt/systemwatch-agent && {sudo}chmod +x /opt/systemwatch-agent/SystemWatch.Agent && {sudo}cp /tmp/sw-agent-config.json /opt/systemwatch-agent/appsettings.json && {sudo}cp /tmp/systemwatch-agent.service /etc/systemd/system/systemwatch-agent.service && {sudo}systemctl daemon-reload && {sudo}systemctl enable systemwatch-agent && {sudo}systemctl restart systemwatch-agent && rm -f /tmp/{tarFilename} /tmp/sw-agent-config.json /tmp/systemwatch-agent.service && echo DEPLOY_OK";
                    Report("Step 4/5: Installing and starting service...");
                    var sshResult = RunLocalShell("ssh", $"{sshArgs} \"{installScript}\"");
                    try { System.IO.File.Delete(configTmp); System.IO.File.Delete(serviceTmp); } catch { }
                    return (sshResult.success && sshResult.output.Contains("DEPLOY_OK"), sshResult.output, sshResult.error);
                });

                if (deployResult.Item1)
                {
                    Report("Step 5/5: Waiting for agent to connect...");
                    bool connected = false;
                    for (int i = 0; i < 12; i++)
                    {
                        await Task.Delay(5000);
                        Report($"Step 5/5: Waiting for agent to connect... ({(i + 1) * 5}s)");
                        var machines = _db.GetAllMachines();
                        if (machines.Any(m => m.IpAddress == ip || m.Hostname.Equals(ip, StringComparison.OrdinalIgnoreCase)))
                        {
                            connected = true;
                            break;
                        }
                    }
                    if (connected)
                    {
                        await Dispatcher.InvokeAsync(RefreshMachines);
                        MessageBox.Show($"Agent deployed and connected successfully to {ip}.", "Success", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                    else
                    {
                        await Dispatcher.InvokeAsync(RefreshMachines);
                        MessageBox.Show($"Agent installed and started on {ip}, but it hasn't connected yet.\n\nService is running — it may take up to 60 seconds for the first heartbeat.", "Info", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }
                else
                    MessageBox.Show($"Deployment failed:\n{deployResult.Item3}\n{deployResult.Item2}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Deployment failed: {ex.Message}", "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static (bool success, string output, string error) RunLocalShell(string command, string arguments)
    {
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = command, Arguments = arguments,
                RedirectStandardOutput = true, RedirectStandardError = true,
                UseShellExecute = false, CreateNoWindow = true
            };
            using var proc = System.Diagnostics.Process.Start(psi);
            if (proc == null) return (false, "", "Failed to start process");
            var output = proc.StandardOutput.ReadToEnd();
            var error = proc.StandardError.ReadToEnd();
            proc.WaitForExit(300000);
            return (proc.ExitCode == 0, output.Trim(), error.Trim());
        }
        catch (Exception ex) { return (false, "", ex.Message); }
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
            DashAgentVersion.Text = tag;

            foreach (var asset in release.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (name.Contains("win-x64") && name.EndsWith(".zip"))
                    _latestAgentDownloadUrl = asset.GetProperty("browser_download_url").GetString();
                else if (name.Contains("linux-x64") && name.EndsWith(".tar.gz"))
                    _latestAgentDownloadUrlLinux = asset.GetProperty("browser_download_url").GetString();
            }
            AgentUpdateStatus.Text = _latestAgentDownloadUrl != null ? "Available" : "";

            var localIp = GetLocalIp();
            var updateUrl = $"http://{localIp}:5001/agent-update/SystemWatchAgent-win-x64.zip";
            _db.SetLatestAgentUpdate(tag.TrimStart('v'), updateUrl);
            var linuxUrl = $"http://{localIp}:5001/agent-update/SystemWatchAgent-linux-x64.tar.gz";
            _db.SetLatestAgentUpdateLinux(linuxUrl);
        }
        catch
        {
            LatestAgentVersion.Text = "No releases yet";
            DashAgentVersion.Text = "—";
        }
    }

    private async void DownloadLatestAgent_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_latestAgentDownloadUrl))
        {
            MessageBox.Show("No agent release available on GitHub yet.\n\nPush a tag (e.g. v1.0.1) to trigger a release build.",
                "No Release", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            await DownloadAgentFromGitHub();
            MessageBox.Show($"Agent package downloaded and cached.\n\nRight-click machines and select 'Update Agent' to deploy.",
                "Download Complete", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Download failed: {ex.Message}";
            AgentUpdateStatus.Text = "Download failed";
        }
    }

    private async Task DownloadAgentFromGitHub()
    {
        var downloads = new List<(string url, string fileName)>();
        if (!string.IsNullOrEmpty(_latestAgentDownloadUrl))
            downloads.Add((_latestAgentDownloadUrl!, "SystemWatchAgent-win-x64.zip"));
        if (!string.IsNullOrEmpty(_latestAgentDownloadUrlLinux))
            downloads.Add((_latestAgentDownloadUrlLinux!, "SystemWatchAgent-linux-x64.tar.gz"));

        if (downloads.Count == 0) throw new Exception("No download URLs available");

        foreach (var (url, fileName) in downloads)
        {
            var destPath = System.IO.Path.Combine(_updateDir, fileName);

            StatusText.Text = $"Downloading {fileName}...";
            AgentUpdateStatus.Text = "Downloading...";

            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? 0;
            await using var contentStream = await response.Content.ReadAsStreamAsync();
            await using var fileStream = new System.IO.FileStream(destPath, System.IO.FileMode.Create);

            var buffer = new byte[81920];
            long downloaded = 0;
            int bytesRead;
            while ((bytesRead = await contentStream.ReadAsync(buffer)) > 0)
            {
                await fileStream.WriteAsync(buffer.AsMemory(0, bytesRead));
                downloaded += bytesRead;
                if (totalBytes > 0)
                {
                    var pct = (int)(downloaded * 100 / totalBytes);
                    var mb = downloaded / 1024.0 / 1024.0;
                    var totalMb = totalBytes / 1024.0 / 1024.0;
                    StatusText.Text = $"Downloading {fileName}... {mb:F1} / {totalMb:F1} MB ({pct}%)";
                }
                else
                {
                    StatusText.Text = $"Downloading {fileName}... {downloaded / 1024.0 / 1024.0:F1} MB";
                }
            }
            StatusText.Text = $"Downloaded: {fileName} ({downloaded / 1024 / 1024} MB)";
        }

        AgentUpdateStatus.Text = "Ready to deploy";
        StatusText.Text = $"Agent packages downloaded ({downloads.Count} platform(s))";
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

    // ── Docker ──

    private async void DockerCheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        var selected = MachineGrid.SelectedItem as MachineInfo;
        if (selected == null) return;

        var dockerInfo = _db.GetDockerInfo(selected.AgentId);
        if (!dockerInfo.DockerInstalled || dockerInfo.Images.Count == 0)
        {
            System.Windows.MessageBox.Show("No Docker images to check.", "Docker", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        DockerVersionLabel.Text = "Checking for updates...";
        var images = dockerInfo.Images.ToList();

        await Task.Run(async () =>
        {
            foreach (var img in images)
            {
                if (img.Tag == "<none>" || string.IsNullOrEmpty(img.Repository)) continue;
                try
                {
                    var remoteDigest = await GetDockerHubDigest(img.Repository, img.Tag);
                    img.RemoteDigest = remoteDigest;
                }
                catch { img.RemoteDigest = ""; }
            }
        });

        Dispatcher.Invoke(() =>
        {
            DockerImagesGrid.ItemsSource = null;
            DockerImagesGrid.ItemsSource = images;
            var updatesAvailable = images.Count(i => i.UpdateAvailable);
            DockerVersionLabel.Text = dockerInfo.DockerVersion;
            DockerImageCount.Text = updatesAvailable > 0
                ? $"{dockerInfo.Images.Count} images, {updatesAvailable} update(s) available"
                : $"{dockerInfo.Images.Count} images — all up to date";
        });
    }

    private async Task<string> GetDockerHubDigest(string repository, string tag)
    {
        var repo = repository.Contains('/') ? repository : $"library/{repository}";
        var tokenUrl = $"https://auth.docker.io/token?service=registry.docker.io&scope=repository:{repo}:pull";
        var tokenResponse = await _http.GetStringAsync(tokenUrl);
        var tokenDoc = System.Text.Json.JsonDocument.Parse(tokenResponse);
        var token = tokenDoc.RootElement.GetProperty("token").GetString();

        var manifestUrl = $"https://registry-1.docker.io/v2/{repo}/manifests/{tag}";
        var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Head, manifestUrl);
        request.Headers.Add("Authorization", $"Bearer {token}");
        request.Headers.Add("Accept", "application/vnd.docker.distribution.manifest.v2+json");
        request.Headers.Add("Accept", "application/vnd.oci.image.index.v1+json");

        var response = await _http.SendAsync(request);
        if (response.Headers.TryGetValues("Docker-Content-Digest", out var digests))
            return digests.First();
        return "";
    }

    private async void DockerPullSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = MachineGrid.SelectedItem as MachineInfo;
        if (selected == null) return;

        var images = DockerImagesGrid.ItemsSource as IEnumerable<DockerImageModel>;
        if (images == null) return;

        var toPull = images.Where(i => i.IsSelected).ToList();
        if (toPull.Count == 0)
        {
            System.Windows.MessageBox.Show("Select images with checkbox to pull.", "Docker", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var localIp = GetLocalIp();

        foreach (var img in toPull)
        {
            try
            {
                img.UpdateStatus = "Downloading on manager...";
                img.UpdateStatusColor = "#e5a84b";
                DockerImagesGrid.Items.Refresh();

                var tarPath = await DownloadDockerImageAsync(img.Repository, img.Tag, status =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        img.UpdateStatus = status;
                        DockerImagesGrid.Items.Refresh();
                    });
                });

                if (tarPath == null)
                {
                    img.UpdateStatus = "Download failed";
                    img.UpdateStatusColor = "#ff5555";
                    DockerImagesGrid.Items.Refresh();
                    continue;
                }

                var fileName = System.IO.Path.GetFileName(tarPath);
                var downloadUrl = $"http://{localIp}:5001/agent-update/{fileName}";

                var payload = System.Text.Json.JsonSerializer.Serialize(new
                {
                    download_url = downloadUrl,
                    image = img.FullName
                });
                var cmd = new PendingCommand
                {
                    AgentId = selected.AgentId,
                    CommandType = "docker_load",
                    Payload = payload,
                    TargetHostname = selected.Hostname
                };
                _db.AddCommand(cmd);

                img.UpdateStatus = "Sent to agent";
                img.UpdateStatusColor = "#6b9fff";
                DockerImagesGrid.Items.Refresh();
            }
            catch (Exception ex)
            {
                img.UpdateStatus = $"Error: {ex.Message.Split('\n')[0]}";
                img.UpdateStatusColor = "#ff5555";
                DockerImagesGrid.Items.Refresh();
            }
        }

        RefreshActivityLog();
    }

    private async Task<string?> DownloadDockerImageAsync(string repository, string tag, Action<string>? progress = null)
    {
        var repo = repository.Contains('/') ? repository : $"library/{repository}";
        var safeImageName = $"docker-{repository.Replace('/', '_').Replace(':', '_')}-{tag}.tar";
        var tarPath = System.IO.Path.Combine(_updateDir, safeImageName);

        if (System.IO.File.Exists(tarPath))
        {
            progress?.Invoke("Using cached image");
            return tarPath;
        }

        var tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SystemWatchDocker", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(tempDir);

        try
        {
            // 1. Auth
            progress?.Invoke("Authenticating with Docker Hub...");
            var tokenUrl = $"https://auth.docker.io/token?service=registry.docker.io&scope=repository:{repo}:pull";
            var tokenResponse = await _http.GetStringAsync(tokenUrl);
            var tokenDoc = System.Text.Json.JsonDocument.Parse(tokenResponse);
            var token = tokenDoc.RootElement.GetProperty("token").GetString()!;

            // 2. Get manifest (handle manifest list for multi-arch images)
            progress?.Invoke("Fetching manifest...");
            var manifestJson = await GetDockerManifestContent(repo, tag, token);
            if (manifestJson == null) return null;

            var manifest = System.Text.Json.JsonDocument.Parse(manifestJson);

            // Handle manifest list (multi-platform)
            if (manifest.RootElement.TryGetProperty("manifests", out var manifestList))
            {
                string? platformDigest = null;
                foreach (var m in manifestList.EnumerateArray())
                {
                    if (m.TryGetProperty("platform", out var platform))
                    {
                        var os = platform.TryGetProperty("os", out var o) ? o.GetString() : "";
                        var arch = platform.TryGetProperty("architecture", out var a) ? a.GetString() : "";
                        if (os == "linux" && arch == "amd64")
                        {
                            platformDigest = m.GetProperty("digest").GetString();
                            break;
                        }
                    }
                }
                if (platformDigest == null) { progress?.Invoke("No linux/amd64 manifest found"); return null; }

                manifestJson = await GetDockerManifestContent(repo, platformDigest, token);
                if (manifestJson == null) return null;
                manifest.Dispose();
                manifest = System.Text.Json.JsonDocument.Parse(manifestJson);
            }

            // 3. Download config blob
            var configDigest = manifest.RootElement.GetProperty("config").GetProperty("digest").GetString()!;
            var configHash = configDigest.Replace("sha256:", "");
            var configPath = System.IO.Path.Combine(tempDir, $"{configHash}.json");
            progress?.Invoke("Downloading config...");
            await DownloadDockerBlob(repo, configDigest, token, configPath);

            // 4. Download layer blobs
            var layers = manifest.RootElement.GetProperty("layers");
            var layerIds = new List<string>();
            int layerIndex = 0;
            int totalLayers = layers.GetArrayLength();

            foreach (var layer in layers.EnumerateArray())
            {
                layerIndex++;
                var layerDigest = layer.GetProperty("digest").GetString()!;
                var layerSize = layer.GetProperty("size").GetInt64();
                var sizeMB = layerSize / (1024 * 1024);
                progress?.Invoke($"Downloading layer {layerIndex}/{totalLayers} ({sizeMB}MB)...");

                var layerId = layerDigest.Replace("sha256:", "");
                layerIds.Add(layerId);

                var layerDir = System.IO.Path.Combine(tempDir, layerId);
                System.IO.Directory.CreateDirectory(layerDir);
                await DownloadDockerBlob(repo, layerDigest, token, System.IO.Path.Combine(layerDir, "layer.tar"));
                System.IO.File.WriteAllText(System.IO.Path.Combine(layerDir, "VERSION"), "1.0");

                var parentId = layerIndex > 1 ? layerIds[layerIndex - 2] : "";
                var layerMeta = parentId != ""
                    ? $"{{\"id\":\"{layerId}\",\"parent\":\"{parentId}\"}}"
                    : $"{{\"id\":\"{layerId}\"}}";
                System.IO.File.WriteAllText(System.IO.Path.Combine(layerDir, "json"), layerMeta);
            }

            // 5. Create manifest.json + repositories
            var layerEntries = layerIds.Select(id => $"{id}/layer.tar").ToArray();
            var dockerManifest = $"[{{\"Config\":\"{configHash}.json\",\"RepoTags\":[\"{repository}:{tag}\"],\"Layers\":[{string.Join(",", layerEntries.Select(l => $"\"{l}\""))}]}}]";
            System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "manifest.json"), dockerManifest);

            var repositories = $"{{\"{repository}\":{{\"{tag}\":\"{layerIds.Last()}\"}}}}";
            System.IO.File.WriteAllText(System.IO.Path.Combine(tempDir, "repositories"), repositories);

            // 6. Create tar archive
            progress?.Invoke("Creating image archive...");
            using (var fs = System.IO.File.Create(tarPath))
            using (var tarWriter = new TarWriter(fs, leaveOpen: false))
            {
                await AddFileToTar(tarWriter, "manifest.json", System.IO.Path.Combine(tempDir, "manifest.json"));
                await AddFileToTar(tarWriter, "repositories", System.IO.Path.Combine(tempDir, "repositories"));
                await AddFileToTar(tarWriter, $"{configHash}.json", configPath);

                for (int li = 0; li < layerIds.Count; li++)
                {
                    progress?.Invoke($"Packing layer {li + 1}/{layerIds.Count}...");
                    var layerDir = System.IO.Path.Combine(tempDir, layerIds[li]);
                    await AddFileToTar(tarWriter, $"{layerIds[li]}/VERSION", System.IO.Path.Combine(layerDir, "VERSION"));
                    await AddFileToTar(tarWriter, $"{layerIds[li]}/json", System.IO.Path.Combine(layerDir, "json"));
                    await AddFileToTar(tarWriter, $"{layerIds[li]}/layer.tar", System.IO.Path.Combine(layerDir, "layer.tar"));
                }
            }

            manifest.Dispose();
            progress?.Invoke("Image cached on manager");
            return tarPath;
        }
        catch
        {
            if (System.IO.File.Exists(tarPath)) System.IO.File.Delete(tarPath);
            throw;
        }
        finally
        {
            try { System.IO.Directory.Delete(tempDir, true); } catch { }
        }
    }

    private async Task<string?> GetDockerManifestContent(string repo, string reference, string token)
    {
        var url = $"https://registry-1.docker.io/v2/{repo}/manifests/{reference}";
        var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, url);
        request.Headers.Add("Authorization", $"Bearer {token}");
        request.Headers.Add("Accept", "application/vnd.docker.distribution.manifest.v2+json");
        request.Headers.Add("Accept", "application/vnd.docker.distribution.manifest.list.v2+json");
        request.Headers.Add("Accept", "application/vnd.oci.image.index.v1+json");
        request.Headers.Add("Accept", "application/vnd.oci.image.manifest.v1+json");
        var response = await _http.SendAsync(request);
        if (!response.IsSuccessStatusCode) return null;
        return await response.Content.ReadAsStringAsync();
    }

    private async Task DownloadDockerBlob(string repo, string digest, string token, string outputPath)
    {
        var url = $"https://registry-1.docker.io/v2/{repo}/blobs/{digest}";
        var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, url);
        request.Headers.Add("Authorization", $"Bearer {token}");
        var response = await _http.SendAsync(request, System.Net.Http.HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        using var stream = await response.Content.ReadAsStreamAsync();
        using var fs = System.IO.File.Create(outputPath);
        await stream.CopyToAsync(fs);
    }

    private async Task AddFileToTar(TarWriter writer, string entryName, string sourceFile)
    {
        var fi = new System.IO.FileInfo(sourceFile);
        var entry = new PaxTarEntry(TarEntryType.RegularFile, entryName)
        {
            DataStream = System.IO.File.OpenRead(sourceFile)
        };
        await writer.WriteEntryAsync(entry);
        entry.DataStream?.Dispose();
    }

    protected override void OnClosed(EventArgs e)
    {
        _refreshTimer.Stop();
        _http.Dispose();
        _grpcServer?.StopAsync().Wait(2000);
        base.OnClosed(e);
    }
}
