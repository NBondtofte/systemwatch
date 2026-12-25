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
        else if (sender == NavSettings)
        {
            DashboardPage.Visibility = Visibility.Visible;
            PageTitle.Text = "Settings";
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

    private void InstallWinget_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedMachine == null) return;
        var confirm = MessageBox.Show(
            $"Install winget (Windows Package Manager) on {_selectedMachine.Hostname}?\n\nThis will download and install the latest version from GitHub.",
            "Install winget", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        var script = @"
$ErrorActionPreference = 'Stop'
# Download latest winget from GitHub
$releases = Invoke-RestMethod 'https://api.github.com/repos/microsoft/winget-cli/releases/latest'
$msixUrl = $releases.assets | Where-Object { $_.name -match '\.msixbundle$' } | Select-Object -First 1 -ExpandProperty browser_download_url
$licenseUrl = $releases.assets | Where-Object { $_.name -match 'License.*\.xml$' } | Select-Object -First 1 -ExpandProperty browser_download_url
$vcLibsUrl = 'https://aka.ms/Microsoft.VCLibs.x64.14.00.Desktop.appx'
$uiXamlUrl = ($releases.assets | Where-Object { $_.name -match 'Microsoft\.UI\.Xaml.*\.appx$' } | Select-Object -First 1 -ExpandProperty browser_download_url)
$tempDir = Join-Path $env:TEMP 'winget-install'
New-Item -ItemType Directory -Path $tempDir -Force | Out-Null
# Download VCLibs dependency
Invoke-WebRequest -Uri $vcLibsUrl -OutFile (Join-Path $tempDir 'vclibs.appx')
Add-AppxProvisionedPackage -Online -PackagePath (Join-Path $tempDir 'vclibs.appx') -SkipLicense -ErrorAction SilentlyContinue
# Download and install winget
Invoke-WebRequest -Uri $msixUrl -OutFile (Join-Path $tempDir 'winget.msixbundle')
if ($licenseUrl) { Invoke-WebRequest -Uri $licenseUrl -OutFile (Join-Path $tempDir 'license.xml') }
$licPath = Join-Path $tempDir 'license.xml'
if (Test-Path $licPath) {
    Add-AppxProvisionedPackage -Online -PackagePath (Join-Path $tempDir 'winget.msixbundle') -LicensePath $licPath
} else {
    Add-AppxPackage -Path (Join-Path $tempDir 'winget.msixbundle') -ForceApplicationShutdown
}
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

    protected override void OnClosed(EventArgs e)
    {
        _refreshTimer.Stop();
        _http.Dispose();
        _grpcServer?.StopAsync().Wait(2000);
        base.OnClosed(e);
    }
}
