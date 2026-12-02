using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using NetPortMonitor.Native;
using NetPortMonitor.Services;

namespace NetPortMonitor.UI;

public partial class FlyoutWindow : Window
{
    private readonly AppSettings _settings;
    private NetworkSnapshot? _lastSnapshot;
    private bool _isPinned;
    private string? _selectedKey;

    public DateTime LastAutoHideUtc { get; private set; } = DateTime.MinValue;

    public event Action? DisplayModeChanged;
    public event Action? RefreshIntervalChanged;
    public event Action? ExitRequested;

    public FlyoutWindow(AppSettings settings)
    {
        InitializeComponent();
        _settings = settings;

        AutoStartCheck.IsChecked = SettingsStore.IsAutoStartEnabled();
        SyncToolbarVisuals();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            Win32Taskbar.TrySetRoundedCorners(hwnd);
        };

        Deactivated += (_, _) =>
        {
            if (!_isPinned && IsVisible)
            {
                LastAutoHideUtc = DateTime.UtcNow;
                Hide();
            }
        };

        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Hide();
            }
        };
    }

    internal void ShowAnchoredAbove(Win32Taskbar.RECT widgetScreenRect, uint dpi)
    {
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;

        // First render latest data so DesiredSize is accurate
        if (_lastSnapshot != null) RenderSnapshot(_lastSnapshot);

        UpdateLayout();
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : 520;

        double widgetCenterDipX = (widgetScreenRect.Left + widgetScreenRect.Width / 2.0) / scale;
        double taskbarTopDipY = widgetScreenRect.Top / scale;

        var workArea = SystemParameters.WorkArea;
        double left = widgetCenterDipX - w / 2.0;
        left = Math.Max(workArea.Left + 8, Math.Min(left, workArea.Right - w - 8));
        double top = Math.Max(workArea.Top + 8, taskbarTopDipY - h - 4);

        Left = left;
        Top = top;

        Show();
        Activate();

        // Re-clamp Top once actual rendered height is known on first show
        Dispatcher.BeginInvoke(() =>
        {
            if (ActualHeight > 0)
            {
                double adjustedTop = Math.Max(workArea.Top + 8, taskbarTopDipY - ActualHeight - 4);
                if (Math.Abs(Top - adjustedTop) > 1)
                    Top = adjustedTop;
            }
        });
    }

    public void UpdateSnapshot(NetworkSnapshot snapshot)
    {
        _lastSnapshot = snapshot;
        if (IsVisible)
            RenderSnapshot(snapshot);
    }

    public void SyncToolbarVisuals()
    {
        ModeToggleBtn.Content = _settings.DisplayMode switch
        {
            TaskbarDisplayMode.TotalCount => "任务栏: 总数",
            TaskbarDisplayMode.UsedAndRemaining => "任务栏: 占/剩",
            TaskbarDisplayMode.UsagePercent => "任务栏: %",
            _ => "任务栏: 总数"
        };

        IntervalBtn.Content = $"刷新 {_settings.RefreshIntervalMs / 1000}s";
        MergeToggleBtn.Background = _settings.MergeByProcessName ? BrushFrom("#224466") : BrushFrom("#2D2D2D");
        MergeToggleBtn.BorderBrush = _settings.MergeByProcessName ? BrushFrom("#4CC2FF") : BrushFrom("#3E3E3E");

        HighlightSortButton(SortTotalBtn, _settings.SortMode == "Total");
        HighlightSortButton(SortTcpBtn, _settings.SortMode == "Tcp");
        HighlightSortButton(SortUdpBtn, _settings.SortMode == "Udp");
        HighlightSortButton(SortAbnBtn, _settings.SortMode == "Abnormal");

        PinBtn.Background = _isPinned ? BrushFrom("#224466") : System.Windows.Media.Brushes.Transparent;
        AutoStartCheck.IsChecked = SettingsStore.IsAutoStartEnabled();
    }

    private void RenderSnapshot(NetworkSnapshot s)
    {
        // Header & status dot
        HeaderTotalText.Text = $"· {s.TotalConnections:N0} 连接";
        StatusDot.Fill = s.PeakUsagePercent >= 80 || s.FailedConnectsPerSec >= 30
            ? BrushFrom("#FF6B6B")
            : s.PeakUsagePercent >= 35 || s.FailedConnectsPerSec >= 10
                ? BrushFrom("#FCE100")
                : BrushFrom("#6CCB5F");

        // TCP Card
        TcpRemainText.Text = s.RemainingTcpPorts.ToString("N0");
        TcpPctText.Text = $"{s.TcpUsagePercent:0.0}%";
        TcpSubText.Text = $"已占 {s.UsedDynamicTcpPorts:N0} / {s.PortRange.TcpUsablePorts:N0} ({s.PortRange.TcpStartPort}-{s.PortRange.TcpEndPort})";
        TcpBarFill.Width = Math.Max(3, 180.0 * Math.Min(1.0, s.TcpUsagePercent / 100.0));
        TcpBarFill.Background = UsageBrush(s.TcpUsagePercent, "#4CC2FF");
        TcpPctText.Foreground = UsageBrush(s.TcpUsagePercent, "#4CC2FF");

        // UDP Card
        UdpRemainText.Text = s.RemainingUdpPorts.ToString("N0");
        UdpPctText.Text = $"{s.UdpUsagePercent:0.0}%";
        UdpSubText.Text = $"已占 {s.UsedDynamicUdpPorts:N0} / {s.PortRange.UdpUsablePorts:N0} ({s.PortRange.UdpStartPort}-{s.PortRange.UdpEndPort})";
        UdpBarFill.Width = Math.Max(3, 180.0 * Math.Min(1.0, s.UdpUsagePercent / 100.0));
        UdpBarFill.Background = UsageBrush(s.UdpUsagePercent, "#6CCB5F");
        UdpPctText.Foreground = UsageBrush(s.UdpUsagePercent, "#6CCB5F");

        // State breakdown
        ChipEstab.Text = $"已建立 {s.TcpEstab}";
        ChipTw.Text = $"TIME_WAIT {s.TcpTimeWait} ({s.PortRange.TcpTimedWaitDelaySeconds}s)";
        ChipCw.Text = $"CloseWait {s.TcpCloseWait}";
        ChipCw.Foreground = s.TcpCloseWait >= 10 ? BrushFrom("#FCE100") : BrushFrom("#A6A6A6");
        ChipSyn.Text = $"SynSent {s.TcpSynSent}";
        ChipSyn.Foreground = s.TcpSynSent >= 5 ? BrushFrom("#FF8C42") : BrushFrom("#A6A6A6");
        ChipListen.Text = $"Listen {s.TcpListen}";

        DeltaOpenText.Text = $"新建 {s.ActiveOpensPerSec:0.0}/s";
        DeltaFailText.Text = $"建连失败 {s.FailedConnectsPerSec:0.0}/s";
        DeltaFailText.Foreground = s.FailedConnectsPerSec >= 20
            ? BrushFrom("#FF6B6B")
            : s.FailedConnectsPerSec >= 5
                ? BrushFrom("#FCE100")
                : BrushFrom("#A6A6A6");
        DeltaRetransText.Text = $"重传 {s.RetransmitsPerSec:0.0}/s";
        DeltaRetransText.Foreground = s.RetransmitsPerSec >= 20
            ? BrushFrom("#FCE100")
            : BrushFrom("#A6A6A6");

        // Filter & sort process list
        var source = _settings.MergeByProcessName ? s.MergedProcesses : s.PidProcesses;
        string filter = (FilterBox.Text ?? "").Trim();
        IEnumerable<ProcessConnectionSummary> query = source;
        if (!string.IsNullOrEmpty(filter))
        {
            query = query.Where(p => p.DisplayTitle.Contains(filter, StringComparison.OrdinalIgnoreCase));
        }

        query = _settings.SortMode switch
        {
            "Tcp" => query.OrderByDescending(p => p.TcpTotal).ThenByDescending(p => p.Total),
            "Udp" => query.OrderByDescending(p => p.UdpTotal).ThenByDescending(p => p.Total),
            "Abnormal" => query.OrderByDescending(p => p.AbnormalCount).ThenByDescending(p => p.TcpTimeWait).ThenByDescending(p => p.Total),
            _ => query.OrderByDescending(p => p.Total).ThenByDescending(p => p.TcpTotal)
        };

        var ordered = query.ToList();
        int maxCount = Math.Max(1, ordered.FirstOrDefault()?.Total ?? 1);

        var rows = new List<ProcessRowVm>(ordered.Count);
        ProcessConnectionSummary? selectedProc = null;

        foreach (var p in ordered)
        {
            string key = _settings.MergeByProcessName ? $"M:{p.Name}" : $"P:{p.PrimaryPid}";
            bool isSel = key == _selectedKey;
            if (isSel) selectedProc = p;

            string abnTag = "";
            if (p.TcpCloseWait > 0 && p.TcpSynSent > 0) abnTag = $"CW:{p.TcpCloseWait} SYN:{p.TcpSynSent}";
            else if (p.TcpCloseWait > 0) abnTag = $"CW:{p.TcpCloseWait}";
            else if (p.TcpSynSent > 0) abnTag = $"SYN:{p.TcpSynSent}";

            rows.Add(new ProcessRowVm
            {
                Key = key,
                DisplayTitle = p.DisplayTitle,
                TcpTotal = p.TcpTotal,
                UdpTotal = p.UdpTotal,
                Total = p.Total,
                AbnormalTag = abnTag,
                AbnormalVisibility = string.IsNullOrEmpty(abnTag) ? Visibility.Collapsed : Visibility.Visible,
                BarWidthPx = Math.Max(6, 360.0 * (p.Total / (double)maxCount)),
                BarColor = p.IsKernelTimeWait ? BrushFrom("#4CC2FF") : p.AbnormalCount > 0 ? BrushFrom("#FCE100") : BrushFrom("#6CCB5F"),
                NameBrush = p.IsKernelTimeWait ? BrushFrom("#8CD4FF") : BrushFrom("#EFEFEF"),
                RowBackground = isSel ? BrushFrom("#2A3D52") : System.Windows.Media.Brushes.Transparent
            });
        }

        ProcessList.ItemsSource = rows;

        // Update detail drawer if a process is selected
        if (selectedProc != null)
        {
            DetailDrawer.Visibility = Visibility.Visible;
            DetailTitle.Text = $"{selectedProc.DisplayTitle} · Top 远程目标 (Estab:{selectedProc.TcpEstab} TW:{selectedProc.TcpTimeWait} CW:{selectedProc.TcpCloseWait} SYN:{selectedProc.TcpSynSent})";
            DetailRemoteList.ItemsSource = selectedProc.TopRemotes.Count > 0
                ? selectedProc.TopRemotes
                : new List<RemoteEndpointSummary> { new() { Endpoint = "(当前无活动远程 TCP 连接 / 仅 Listen 或 UDP)", StateSummary = "", Count = selectedProc.Total } };
        }
        else if (_selectedKey != null)
        {
            DetailDrawer.Visibility = Visibility.Collapsed;
            _selectedKey = null;
        }

        TimestampText.Text = $"更新 {s.Timestamp:HH:mm:ss}";
    }

    private static void HighlightSortButton(System.Windows.Controls.Button btn, bool active)
    {
        btn.Background = active ? BrushFrom("#224466") : BrushFrom("#2D2D2D");
        btn.BorderBrush = active ? BrushFrom("#4CC2FF") : BrushFrom("#3E3E3E");
        btn.Foreground = active ? BrushFrom("#FFFFFF") : BrushFrom("#CCCCCC");
    }

    private static SolidColorBrush UsageBrush(double pct, string normalHex)
    {
        if (pct >= 80) return BrushFrom("#FF6B6B");
        if (pct >= 60) return BrushFrom("#FF8C42");
        if (pct >= 35) return BrushFrom("#FCE100");
        return BrushFrom(normalHex);
    }

    private static SolidColorBrush BrushFrom(string hex)
    {
        var c = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(hex);
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private void ModeToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.DisplayMode = (TaskbarDisplayMode)(((int)_settings.DisplayMode + 1) % 3);
        SettingsStore.Save(_settings);
        SyncToolbarVisuals();
        DisplayModeChanged?.Invoke();
    }

    private void PinBtn_Click(object sender, RoutedEventArgs e)
    {
        _isPinned = !_isPinned;
        SyncToolbarVisuals();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Hide();

    private void SortBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Button b && b.Tag is string mode)
        {
            _settings.SortMode = mode;
            SettingsStore.Save(_settings);
            SyncToolbarVisuals();
            if (_lastSnapshot != null) RenderSnapshot(_lastSnapshot);
        }
    }

    private void MergeToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.MergeByProcessName = !_settings.MergeByProcessName;
        _selectedKey = null;
        DetailDrawer.Visibility = Visibility.Collapsed;
        SettingsStore.Save(_settings);
        SyncToolbarVisuals();
        if (_lastSnapshot != null) RenderSnapshot(_lastSnapshot);
    }

    private void FilterBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        FilterPlaceholder.Visibility = string.IsNullOrEmpty(FilterBox.Text) ? Visibility.Visible : Visibility.Collapsed;
        if (_lastSnapshot != null) RenderSnapshot(_lastSnapshot);
    }

    private void ProcessRow_Click(object sender, MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement fe && fe.Tag is string key)
        {
            _selectedKey = _selectedKey == key ? null : key;
            if (_selectedKey == null) DetailDrawer.Visibility = Visibility.Collapsed;
            if (_lastSnapshot != null) RenderSnapshot(_lastSnapshot);
        }
    }

    private void CloseDetailBtn_Click(object sender, RoutedEventArgs e)
    {
        _selectedKey = null;
        DetailDrawer.Visibility = Visibility.Collapsed;
        if (_lastSnapshot != null) RenderSnapshot(_lastSnapshot);
    }

    private void AutoStartCheck_Click(object sender, RoutedEventArgs e)
    {
        SettingsStore.SetAutoStart(AutoStartCheck.IsChecked == true);
    }

    private void IntervalBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings.RefreshIntervalMs = _settings.RefreshIntervalMs switch
        {
            1000 => 2000,
            2000 => 5000,
            _ => 1000
        };
        SettingsStore.Save(_settings);
        SyncToolbarVisuals();
        RefreshIntervalChanged?.Invoke();
    }

    private void ExitBtn_Click(object sender, RoutedEventArgs e) => ExitRequested?.Invoke();

    private sealed class ProcessRowVm
    {
        public string Key { get; init; } = "";
        public string DisplayTitle { get; init; } = "";
        public int TcpTotal { get; init; }
        public int UdpTotal { get; init; }
        public int Total { get; init; }
        public string AbnormalTag { get; init; } = "";
        public Visibility AbnormalVisibility { get; init; }
        public double BarWidthPx { get; init; }
        public SolidColorBrush BarColor { get; init; } = System.Windows.Media.Brushes.Transparent;
        public SolidColorBrush NameBrush { get; init; } = System.Windows.Media.Brushes.White;
        public SolidColorBrush RowBackground { get; init; } = System.Windows.Media.Brushes.Transparent;
    }
}
