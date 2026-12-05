using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using NetPortMonitor.Native;
using NetPortMonitor.Services;

namespace NetPortMonitor.UI;

internal sealed class TaskbarWidget : IDisposable
{
    private const string WidgetClassName = "NetPortMonitorWidget";
    public const string HostClassName = "NetPortMonitorHost";
    public const string ActivateMessageName = "NetPortMonitor_ActivateFlyout";

    private const int IDC_ARROW = 32512;
    private const uint TTM_ACTIVATE = 0x0401;
    private const uint TTM_ADDTOOLW = 0x0432;
    private const uint TTM_UPDATETIPTEXTW = 0x0439;
    private const uint TTM_SETMAXTIPWIDTH = 0x0418;
    private const uint TTF_IDISHWND = 0x0001;
    private const uint TTF_SUBCLASS = 0x0010;
    private const int TTS_ALWAYSTIP = 0x01;
    private const int TTS_NOPREFIX = 0x02;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TOOLINFO
    {
        public uint cbSize;
        public uint uFlags;
        public IntPtr hwnd;
        public IntPtr uId;
        public Win32Taskbar.RECT rect;
        public IntPtr hinst;
        public string? lpszText;
        public IntPtr lParam;
        public IntPtr lpReserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, ref TOOLINFO lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
    private static extern int SetWindowTheme(IntPtr hwnd, string? pszSubAppName, string? pszSubIdList);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(
        IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);

    private static readonly Typeface TaskbarTypeface =
        new(new System.Windows.Media.FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    private readonly Win32Taskbar.WndProcDelegate _widgetWndProc;
    private readonly Win32Taskbar.WndProcDelegate _hostWndProc;
    private readonly Win32Taskbar.WinEventDelegate _winEventProc;
    private readonly IntPtr _hInstance;
    private readonly uint _taskbarCreatedMsg;
    private readonly uint _activateMsg;
    private readonly DrawingVisual _visual;

    private IntPtr _hostHwnd;
    private IntPtr _widgetHwnd;
    private IntPtr _tooltipHwnd;
    private IntPtr _trayHwnd;
    private IntPtr _hookShowHide;
    private IntPtr _hookLocation;

    // Remember recently visible sibling widgets so brief hide/show flashes (e.g. mouse wake/refresh) do not jitter or collide
    private readonly Dictionary<IntPtr, SiblingSlot> _siblingMemory = new();
    private const double SiblingHideHoldSeconds = 2.5;
    private bool _inLayout;

    // Reusable render surface & native DIB (prevents WPF RenderTargetBitmap / GDI / handle leaks)
    private RenderTargetBitmap? _rtb;
    private byte[]? _pixelBuffer;
    private IntPtr _memDc;
    private IntPtr _hBitmap;
    private IntPtr _oldBitmap;
    private IntPtr _dibBits;
    private int _surfaceW;
    private int _surfaceH;
    private string _lastRenderKey = "";
    private double _cachedMetricFontPx = -1;
    private double _cachedGlyphTop;
    private double _cachedGlyphHeight;

    private bool _classesRegistered;
    private bool _isHovered;
    private bool _trackingMouse;
    private bool _isLightTaskbar;
    private uint _dpi = 96;
    private int _width = 88;
    private int _height = 48;
    private int _lastX = -1;
    private int _lastY = -1;
    private int _lastW = -1;
    private int _lastH = -1;

    private NetworkSnapshot? _latestSnapshot;
    private TaskbarDisplayMode _displayMode = TaskbarDisplayMode.TotalCount;
    private string _lastTooltipText = "";
    private bool _disposed;

    private readonly record struct SiblingSlot(int Width, int LeftRel, int RightRel, DateTime LastVisibleUtc);
    private readonly record struct HorizontalSpan(int Left, int Right);

    public event Action? LeftClicked;
    public event Action<int, int>? RightClicked;
    public event Action? ActivateRequested;

    public TaskbarWidget()
    {
        _hInstance = Win32Taskbar.GetModuleHandle(null);
        _widgetWndProc = WidgetWndProc;
        _hostWndProc = HostWndProc;
        _winEventProc = OnWinEvent;
        _taskbarCreatedMsg = Win32Taskbar.RegisterWindowMessage("TaskbarCreated");
        _activateMsg = Win32Taskbar.RegisterWindowMessage(ActivateMessageName);

        _visual = new DrawingVisual();
        TextOptions.SetTextFormattingMode(_visual, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(_visual, TextRenderingMode.Grayscale);

        RegisterWindowClasses();
        CreateHostWindow();
        AttachToTaskbar();
        InstallWinEventHooks();
    }

    public TaskbarDisplayMode DisplayMode
    {
        get => _displayMode;
        set
        {
            if (_displayMode != value)
            {
                _displayMode = value;
                RenderAndPosition(forceLayout: true);
            }
        }
    }

    public bool TryGetScreenRect(out Win32Taskbar.RECT rect)
    {
        if (_widgetHwnd != IntPtr.Zero && Win32Taskbar.IsWindow(_widgetHwnd))
            return Win32Taskbar.GetWindowRect(_widgetHwnd, out rect);
        rect = default;
        return false;
    }

    public uint CurrentDpi => _dpi;

    public void UpdateSnapshot(NetworkSnapshot snapshot)
    {
        _latestSnapshot = snapshot;
        EnsureAttached();
        RenderAndPosition(forceLayout: false);
        UpdateTooltip(snapshot);
    }

    public void RefreshLayout()
    {
        EnsureAttached();
        bool prevLight = _isLightTaskbar;
        _isLightTaskbar = ReadIsLightTaskbar();
        RenderAndPosition(forceLayout: prevLight != _isLightTaskbar);
    }

    private void RegisterWindowClasses()
    {
        var hostCls = new Win32Taskbar.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<Win32Taskbar.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_hostWndProc),
            hInstance = _hInstance,
            lpszClassName = HostClassName
        };
        Win32Taskbar.RegisterClassEx(ref hostCls);

        var widgetCls = new Win32Taskbar.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<Win32Taskbar.WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_widgetWndProc),
            hInstance = _hInstance,
            hCursor = Win32Taskbar.LoadCursor(IntPtr.Zero, IDC_ARROW),
            lpszClassName = WidgetClassName
        };
        Win32Taskbar.RegisterClassEx(ref widgetCls);
        _classesRegistered = true;
    }

    private void CreateHostWindow()
    {
        _hostHwnd = Win32Taskbar.CreateWindowEx(
            Win32Taskbar.WS_EX_TOOLWINDOW,
            HostClassName,
            "NetPortMonitor",
            Win32Taskbar.WS_POPUP,
            0, 0, 0, 0,
            IntPtr.Zero, IntPtr.Zero, _hInstance, IntPtr.Zero);
    }

    private void EnsureAttached()
    {
        IntPtr currentTray = Win32Taskbar.FindWindow("Shell_TrayWnd", null);
        if (currentTray == IntPtr.Zero) return;

        if (_widgetHwnd == IntPtr.Zero || !Win32Taskbar.IsWindow(_widgetHwnd) || currentTray != _trayHwnd)
        {
            AttachToTaskbar();
        }
    }

    private void AttachToTaskbar()
    {
        DestroyWidgetAndTooltip();

        _trayHwnd = Win32Taskbar.FindWindow("Shell_TrayWnd", null);
        if (_trayHwnd == IntPtr.Zero) return;

        _dpi = Win32Taskbar.GetDpiForWindow(_trayHwnd);
        if (_dpi == 0) _dpi = 96;
        _isLightTaskbar = ReadIsLightTaskbar();

        Win32Taskbar.GetWindowRect(_trayHwnd, out var trayRect);
        _height = Math.Max(32, trayRect.Height);
        _width = (int)Math.Round(60 * (_dpi / 96.0));

        _widgetHwnd = Win32Taskbar.CreateWindowEx(
            Win32Taskbar.WS_EX_LAYERED | Win32Taskbar.WS_EX_NOACTIVATE,
            WidgetClassName,
            "",
            Win32Taskbar.WS_CHILD | Win32Taskbar.WS_VISIBLE | Win32Taskbar.WS_CLIPSIBLINGS,
            0, 0, _width, _height,
            _trayHwnd, IntPtr.Zero, _hInstance, IntPtr.Zero);

        if (_widgetHwnd == IntPtr.Zero)
        {
            AppLogger.Warn($"AttachToTaskbar: CreateWindowEx failed, err={Marshal.GetLastWin32Error()}");
            return;
        }

        _lastX = _lastY = _lastW = _lastH = -1;
        _lastRenderKey = "";
        _siblingMemory.Clear();
        CreateTooltip();
        RenderAndPosition(forceLayout: true);
        AppLogger.Info($"Attached to taskbar Shell_TrayWnd=0x{_trayHwnd.ToInt64():X}, DPI={_dpi}, Size={_width}x{_height}");
    }

    private void CreateTooltip()
    {
        if (_widgetHwnd == IntPtr.Zero) return;

        _tooltipHwnd = Win32Taskbar.CreateWindowEx(
            Win32Taskbar.WS_EX_TOPMOST | Win32Taskbar.WS_EX_TOOLWINDOW,
            "tooltips_class32",
            "",
            Win32Taskbar.WS_POPUP | TTS_ALWAYSTIP | TTS_NOPREFIX,
            0, 0, 0, 0,
            _hostHwnd, IntPtr.Zero, _hInstance, IntPtr.Zero);

        if (_tooltipHwnd == IntPtr.Zero) return;

        if (!_isLightTaskbar)
            SetWindowTheme(_tooltipHwnd, "DarkMode_Explorer", null);

        SendMessage(_tooltipHwnd, TTM_SETMAXTIPWIDTH, IntPtr.Zero, (IntPtr)440);
        SendMessage(_tooltipHwnd, TTM_ACTIVATE, (IntPtr)1, IntPtr.Zero);

        var ti = new TOOLINFO
        {
            cbSize = (uint)Marshal.SizeOf<TOOLINFO>(),
            uFlags = TTF_IDISHWND | TTF_SUBCLASS,
            hwnd = _trayHwnd,
            uId = _widgetHwnd,
            hinst = _hInstance,
            lpszText = "网络连接监控（点击打开实时面板）"
        };
        SendMessage(_tooltipHwnd, TTM_ADDTOOLW, IntPtr.Zero, ref ti);
    }

    private void UpdateTooltip(NetworkSnapshot s)
    {
        if (_tooltipHwnd == IntPtr.Zero || !Win32Taskbar.IsWindow(_tooltipHwnd)) return;

        var top3 = s.MergedProcesses
            .Where(p => !p.IsKernelTimeWait)
            .OrderByDescending(p => p.Total)
            .Take(3)
            .Select(p => $"{p.Name}({p.Total})");

        string topLine = top3.Any() ? string.Join(", ", top3) : "无";
        string text =
            $"连接总数: {s.TotalConnections:N0} (TCP {s.TotalTcp:N0} · TW {s.TcpTimeWait:N0} · UDP {s.TotalUdp:N0})\r\n" +
            $"动态端口剩余: TCP {s.RemainingTcpPorts:N0} · UDP {s.RemainingUdpPorts:N0}\r\n" +
            $"占用 Top: {topLine}\r\n" +
            $"左键实时面板 · 右键菜单";

        if (text == _lastTooltipText) return;
        _lastTooltipText = text;

        var ti = new TOOLINFO
        {
            cbSize = (uint)Marshal.SizeOf<TOOLINFO>(),
            uFlags = TTF_IDISHWND | TTF_SUBCLASS,
            hwnd = _trayHwnd,
            uId = _widgetHwnd,
            hinst = _hInstance,
            lpszText = text
        };
        SendMessage(_tooltipHwnd, TTM_UPDATETIPTEXTW, IntPtr.Zero, ref ti);
    }

    private void RenderAndPosition(bool forceLayout)
    {
        if (_inLayout || _disposed) return;
        if (_widgetHwnd == IntPtr.Zero || !Win32Taskbar.IsWindow(_widgetHwnd) || _trayHwnd == IntPtr.Zero)
            return;

        _inLayout = true;
        try
        {
            uint newDpi = Win32Taskbar.GetDpiForWindow(_trayHwnd);
            if (newDpi > 0 && newDpi != _dpi)
            {
                _dpi = newDpi;
                forceLayout = true;
            }

            if (!Win32Taskbar.GetWindowRect(_trayHwnd, out var trayRect) || trayRect.Height <= 0)
                return;

            double scale = _dpi / 96.0;
            int trayHeight = trayRect.Height;
            string label = FormatTaskbarText(_latestSnapshot, _displayMode);
            var fgColor = ResolveForegroundColor(_latestSnapshot, _isLightTaskbar);

            double fontPx = Math.Round(13.0 * scale);
            double iconW = Math.Round(13.5 * scale); // ~20px at 150% DPI
            double gap = Math.Round(5.5 * scale);    // ~8px at 150% DPI (matching WirelessBattery's 8px gap)
            double padX = Math.Round(8.0 * scale);   // ~12px at 150% DPI

            int minWidth = _displayMode == TaskbarDisplayMode.UsedAndRemaining
                ? (int)Math.Round(84 * scale)
                : (int)Math.Round(56 * scale);

            // Fast early-out: verify BOTH logical state AND real screen rect + Z-order
            string fastKey = $"{label}|{fgColor.R},{fgColor.G},{fgColor.B}|{_isHovered}|{_isLightTaskbar}|{_dpi}|{trayHeight}|{_displayMode}";
            if (!forceLayout && fastKey == _lastRenderKey && _lastW > 0)
            {
                int curX = ComputeDockedX(trayRect, _lastW, scale);
                bool rectDrifted = !Win32Taskbar.GetWindowRect(_widgetHwnd, out var curRect) ||
                                   (curRect.Left - trayRect.Left) != curX ||
                                   (curRect.Top - trayRect.Top) != 0 ||
                                   curRect.Width != _lastW ||
                                   curRect.Height != trayHeight;
                bool zCovered = IsBehindTaskbarContentBridge(_widgetHwnd);

                if (!rectDrifted && !zCovered && curX == _lastX && trayHeight == _lastH)
                    return;

                // Only position or Z-order changed; reposition without re-rendering bitmap
                if ((rectDrifted || zCovered) && trayHeight == _lastH)
                {
                    ApplyWindowPosition(curX, 0, _lastW, trayHeight, ensureAboveBridge: zCovered);
                    return;
                }
            }

            var fgBrush = new SolidColorBrush(fgColor);
            fgBrush.Freeze();

            var ft = new FormattedText(
                label,
                System.Globalization.CultureInfo.CurrentUICulture,
                System.Windows.FlowDirection.LeftToRight,
                TaskbarTypeface,
                fontPx,
                fgBrush,
                null,
                TextFormattingMode.Display,
                1.0);

            // Cache exact inked vertical cap-height bounds once per fontPx (avoids allocating BuildGeometry every tick)
            if (Math.Abs(_cachedMetricFontPx - fontPx) > 0.01)
            {
                var sampleFt = new FormattedText(
                    "82%",
                    System.Globalization.CultureInfo.CurrentUICulture,
                    System.Windows.FlowDirection.LeftToRight,
                    TaskbarTypeface,
                    fontPx,
                    fgBrush,
                    null,
                    TextFormattingMode.Display,
                    1.0);
                var sb = sampleFt.BuildGeometry(new System.Windows.Point(0, 0)).Bounds;
                _cachedGlyphTop = sb.IsEmpty ? 0 : sb.Top;
                _cachedGlyphHeight = sb.IsEmpty ? sampleFt.Height : sb.Height;
                _cachedMetricFontPx = fontPx;
            }

            double inkedTextW = ft.Width;
            int rawWidth = (int)Math.Ceiling(padX * 2 + iconW + gap + inkedTextW);
            int targetWidth = Math.Max(minWidth, ((rawWidth + 7) / 8) * 8);

            int x = ComputeDockedX(trayRect, targetWidth, scale);
            int y = 0;

            bool rectChanged = !Win32Taskbar.GetWindowRect(_widgetHwnd, out var actualRect) ||
                               (actualRect.Left - trayRect.Left) != x ||
                               (actualRect.Top - trayRect.Top) != y ||
                               actualRect.Width != targetWidth ||
                               actualRect.Height != trayHeight;
            bool sizeChanged = targetWidth != _lastW || trayHeight != _lastH;
            bool needZFix = forceLayout || IsBehindTaskbarContentBridge(_widgetHwnd);
            bool geometryChanged = forceLayout || rectChanged || x != _lastX || y != _lastY || sizeChanged;

            _width = targetWidth;
            _height = trayHeight;

            if (geometryChanged || needZFix)
            {
                ApplyWindowPosition(x, y, _width, _height, ensureAboveBridge: needZFix);
            }

            if (!forceLayout && !sizeChanged && fastKey == _lastRenderKey)
                return;

            _lastRenderKey = fastKey;
            var textBounds = new Rect(0, _cachedGlyphTop, inkedTextW, _cachedGlyphHeight);
            RenderDirectWriteSurface(ft, textBounds, fgBrush, iconW, gap, scale);
        }
        finally
        {
            _inLayout = false;
        }
    }

    private void ApplyWindowPosition(int x, int y, int width, int height, bool ensureAboveBridge)
    {
        uint flags = Win32Taskbar.SWP_NOACTIVATE | Win32Taskbar.SWP_SHOWWINDOW;
        IntPtr insertAfter = Win32Taskbar.HWND_TOP;

        if (!ensureAboveBridge)
        {
            // Keep current Z-order so we never fight sibling widgets (like WirelessBattery) for HWND_TOP
            flags |= Win32Taskbar.SWP_NOZORDER;
        }
        else
        {
            // Place right behind an existing top sibling widget if it is above DesktopWindowContentBridge
            IntPtr firstChild = Win32Taskbar.GetWindow(_trayHwnd, Win32Taskbar.GW_CHILD);
            if (firstChild != IntPtr.Zero && firstChild != _widgetHwnd &&
                !IsSystemTaskbarChildClass(Win32Taskbar.GetClassNameFast(firstChild)) &&
                !IsBehindTaskbarContentBridge(firstChild))
            {
                insertAfter = firstChild;
            }
        }

        Win32Taskbar.SetWindowPos(_widgetHwnd, insertAfter, x, y, width, height, flags);
        _lastX = x;
        _lastY = y;
        _lastW = width;
        _lastH = height;
    }

    private bool IsBehindTaskbarContentBridge(IntPtr targetHwnd)
    {
        if (targetHwnd == IntPtr.Zero) return false;
        IntPtr cur = Win32Taskbar.GetWindow(targetHwnd, Win32Taskbar.GW_HWNDPREV);
        int guard = 0;
        while (cur != IntPtr.Zero && guard++ < 64)
        {
            if (Win32Taskbar.GetClassNameFast(cur) == "Windows.UI.Composition.DesktopWindowContentBridge")
                return true;
            cur = Win32Taskbar.GetWindow(cur, Win32Taskbar.GW_HWNDPREV);
        }
        return false;
    }

    private static bool IsSystemTaskbarChildClass(string cls) => cls is
        "TrayNotifyWnd" or
        "ReBarWindow32" or
        "TrayDummySearchControl" or
        "MSTaskSwWClass" or
        "Windows.UI.Composition.DesktopWindowContentBridge" or
        "Windows.UI.Core.CoreWindow" or
        "Start" or
        "TrayButton" or
        "ShellFeedsTaskbarViewWindow" or
        "Shell_SecondaryTrayWnd" or
        "TrayShowDesktopButtonWClass" or
        "ToolbarWindow32" or
        "SysPager" or
        "Button";

    private int ComputeDockedX(Win32Taskbar.RECT trayRect, int myWidth, double scale)
    {
        IntPtr notifyHwnd = Win32Taskbar.FindWindowEx(_trayHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
        int notifyLeftRel = trayRect.Width - (int)(220 * scale);
        if (notifyHwnd != IntPtr.Zero && Win32Taskbar.GetWindowRect(notifyHwnd, out var notifyRect) && notifyRect.Left > trayRect.Left)
        {
            notifyLeftRel = notifyRect.Left - trayRect.Left;
        }

        int margin = (int)Math.Round(2 * scale);
        int halfTray = trayRect.Width / 2;
        int maxSiblingW = (int)(450 * scale);
        int minSiblingH = Math.Max(16, trayRect.Height / 2);
        var nowUtc = DateTime.UtcNow;

        var occupied = new List<HorizontalSpan>(4);
        var seenHandles = new HashSet<IntPtr>();

        Win32Taskbar.EnumChildWindows(_trayHwnd, (hChild, _) =>
        {
            if (hChild == _widgetHwnd || hChild == notifyHwnd) return true;
            if (Win32Taskbar.GetParent(hChild) != _trayHwnd) return true;

            string cls = Win32Taskbar.GetClassNameFast(hChild);
            if (IsSystemTaskbarChildClass(cls)) return true;

            bool visible = Win32Taskbar.IsWindowVisible(hChild);
            if (!Win32Taskbar.GetWindowRect(hChild, out var r)) return true;

            if (visible)
            {
                if (r.Width <= 0 || r.Width > maxSiblingW || r.Height < minSiblingH)
                    return true;

                int leftRel = r.Left - trayRect.Left;
                int rightRel = r.Right - trayRect.Left;

                // Consider ANY third-party widget in the right half of the taskbar (never drop siblings whose right edge temporarily extends into an expanding TrayNotifyWnd)
                if (leftRel < halfTray || leftRel >= trayRect.Width)
                    return true;

                seenHandles.Add(hChild);
                _siblingMemory[hChild] = new SiblingSlot(r.Width, leftRel, rightRel, nowUtc);

                if (rightRel > notifyLeftRel)
                {
                    // TrayNotifyWnd just expanded left over this sibling; reserve both its current span and the slot it will slide into
                    int predRight = notifyLeftRel - margin;
                    int predLeft = predRight - r.Width;
                    occupied.Add(new HorizontalSpan(Math.Min(leftRel, predLeft), Math.Max(rightRel, predRight)));
                }
                else
                {
                    occupied.Add(new HorizontalSpan(leftRel, rightRel));
                }
            }
            else if (_siblingMemory.TryGetValue(hChild, out var mem))
            {
                seenHandles.Add(hChild);
                // Hold the sibling's slot briefly on transient hides (e.g. refresh / quick wake) so we do not flash into its slot
                if ((nowUtc - mem.LastVisibleUtc).TotalSeconds <= SiblingHideHoldSeconds)
                {
                    int holdRight = Math.Min(mem.RightRel, notifyLeftRel - margin);
                    int holdLeft = holdRight - mem.Width;
                    occupied.Add(new HorizontalSpan(holdLeft, holdRight));
                }
            }

            return true;
        }, IntPtr.Zero);

        // Prune destroyed or long-gone sibling records
        if (_siblingMemory.Count > 0)
        {
            List<IntPtr>? stale = null;
            foreach (var kv in _siblingMemory)
            {
                if (!seenHandles.Contains(kv.Key) && (!Win32Taskbar.IsWindow(kv.Key) || (nowUtc - kv.Value.LastVisibleUtc).TotalSeconds > 30))
                {
                    stale ??= new List<IntPtr>();
                    stale.Add(kv.Key);
                }
            }
            if (stale != null)
            {
                foreach (var k in stale) _siblingMemory.Remove(k);
            }
        }

        // Pack into the rightmost non-overlapping slot to the left of TrayNotifyWnd
        occupied.Sort((a, b) => b.Right.CompareTo(a.Right));
        int candRight = notifyLeftRel - margin;

        for (int pass = 0; pass <= occupied.Count; pass++)
        {
            bool collided = false;
            int candLeft = candRight - myWidth;

            foreach (var span in occupied)
            {
                if (candLeft < span.Right + margin && candRight > span.Left - margin)
                {
                    candRight = Math.Min(candRight, span.Left - margin);
                    collided = true;
                    break;
                }
            }

            if (!collided) break;
        }

        int x = candRight - myWidth;
        return Math.Max(halfTray, x);
    }

    private void InstallWinEventHooks()
    {
        if (_hookShowHide == IntPtr.Zero)
        {
            _hookShowHide = Win32Taskbar.SetWinEventHook(
                Win32Taskbar.EVENT_OBJECT_CREATE,
                Win32Taskbar.EVENT_OBJECT_HIDE,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                Win32Taskbar.WINEVENT_OUTOFCONTEXT | Win32Taskbar.WINEVENT_SKIPOWNPROCESS);
        }

        if (_hookLocation == IntPtr.Zero)
        {
            _hookLocation = Win32Taskbar.SetWinEventHook(
                Win32Taskbar.EVENT_OBJECT_LOCATIONCHANGE,
                Win32Taskbar.EVENT_OBJECT_LOCATIONCHANGE,
                IntPtr.Zero,
                _winEventProc,
                0,
                0,
                Win32Taskbar.WINEVENT_OUTOFCONTEXT | Win32Taskbar.WINEVENT_SKIPOWNPROCESS);
        }
    }

    private void UninstallWinEventHooks()
    {
        if (_hookShowHide != IntPtr.Zero)
        {
            Win32Taskbar.UnhookWinEvent(_hookShowHide);
            _hookShowHide = IntPtr.Zero;
        }
        if (_hookLocation != IntPtr.Zero)
        {
            Win32Taskbar.UnhookWinEvent(_hookLocation);
            _hookLocation = IntPtr.Zero;
        }
    }

    private void OnWinEvent(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (_disposed || _inLayout) return;
        if (idObject != Win32Taskbar.OBJID_WINDOW || idChild != Win32Taskbar.CHILDID_SELF) return;
        if (hwnd == IntPtr.Zero || hwnd == _widgetHwnd || _trayHwnd == IntPtr.Zero) return;

        // O(1) filter: only react to Shell_TrayWnd itself or its direct children (TrayNotifyWnd, WirelessBatteryWidget, etc.)
        if (hwnd != _trayHwnd && Win32Taskbar.GetParent(hwnd) != _trayHwnd)
            return;

        RenderAndPosition(forceLayout: false);
    }

    private void RenderDirectWriteSurface(
        FormattedText ft,
        Rect textBounds,
        System.Windows.Media.Brush fgBrush,
        double iconW,
        double gap,
        double scale)
    {
        if (_width <= 0 || _height <= 0) return;

        EnsureRenderResources(_width, _height);
        if (_rtb == null || _pixelBuffer == null || _dibBits == IntPtr.Zero || _memDc == IntPtr.Zero)
            return;

        using (var dc = _visual.RenderOpen())
        {
            if (_isHovered)
            {
                var hoverBrush = _isLightTaskbar
                    ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(16, 0, 0, 0))
                    : new SolidColorBrush(System.Windows.Media.Color.FromArgb(20, 255, 255, 255));
                hoverBrush.Freeze();
                double insetX = Math.Round(2 * scale);
                double insetY = Math.Round(4 * scale);
                double radius = Math.Round(4 * scale);
                dc.DrawRoundedRectangle(hoverBrush, null,
                    new Rect(insetX, insetY, _width - insetX * 2, _height - insetY * 2), radius, radius);
            }

            double inkedW = textBounds.IsEmpty ? ft.Width : textBounds.Width;
            double contentW = iconW + gap + inkedW;
            double startX = Math.Round((_width - contentW) / 2.0);
            double visualCenterY = _height / 2.0; // Exact 36.0 -> pixel rows centered at 35.5 (Y=[29..42], 0px delta vs WirelessBattery)

            DrawCrispConnectionIcon(dc, startX, visualCenterY, iconW, fgBrush, scale);

            double textDrawX = Math.Round(startX + iconW + gap - (textBounds.IsEmpty ? 0 : textBounds.Left));
            double textDrawY = textBounds.IsEmpty
                ? Math.Round(visualCenterY - ft.Height / 2.0)
                : Math.Round(visualCenterY - (textBounds.Top + textBounds.Height / 2.0));

            dc.DrawText(ft, new System.Windows.Point(textDrawX, textDrawY));
        }

        _rtb.Clear();
        _rtb.Render(_visual);

        int stride = _width * 4;
        _rtb.CopyPixels(_pixelBuffer, stride, 0);
        CommitCachedSurface(_width, _height);
    }

    private void EnsureRenderResources(int w, int h)
    {
        if (_surfaceW == w && _surfaceH == h && _rtb != null && _memDc != IntPtr.Zero && _hBitmap != IntPtr.Zero)
            return;

        ReleaseRenderResources();

        _rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        _pixelBuffer = new byte[w * h * 4];

        IntPtr screenDc = Win32Taskbar.GetDC(IntPtr.Zero);
        try
        {
            _memDc = Win32Taskbar.CreateCompatibleDC(screenDc);
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };
            _hBitmap = CreateDIBSection(screenDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
            if (_memDc != IntPtr.Zero && _hBitmap != IntPtr.Zero)
                _oldBitmap = Win32Taskbar.SelectObject(_memDc, _hBitmap);
        }
        finally
        {
            Win32Taskbar.ReleaseDC(IntPtr.Zero, screenDc);
        }

        _surfaceW = w;
        _surfaceH = h;
    }

    private void ReleaseRenderResources()
    {
        if (_memDc != IntPtr.Zero && _oldBitmap != IntPtr.Zero)
            Win32Taskbar.SelectObject(_memDc, _oldBitmap);
        if (_hBitmap != IntPtr.Zero)
            Win32Taskbar.DeleteObject(_hBitmap);
        if (_memDc != IntPtr.Zero)
            Win32Taskbar.DeleteDC(_memDc);

        _oldBitmap = IntPtr.Zero;
        _hBitmap = IntPtr.Zero;
        _memDc = IntPtr.Zero;
        _dibBits = IntPtr.Zero;
        _rtb = null;
        _pixelBuffer = null;
        _surfaceW = 0;
        _surfaceH = 0;
    }

    private void CommitCachedSurface(int w, int h)
    {
        if (_pixelBuffer == null || _dibBits == IntPtr.Zero || _memDc == IntPtr.Zero) return;

        Marshal.Copy(_pixelBuffer, 0, _dibBits, _pixelBuffer.Length);

        IntPtr screenDc = Win32Taskbar.GetDC(IntPtr.Zero);
        try
        {
            var size = new Win32Taskbar.SIZE(w, h);
            var srcPt = new Win32Taskbar.POINT(0, 0);
            var blend = new Win32Taskbar.BLENDFUNCTION
            {
                BlendOp = Win32Taskbar.AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = Win32Taskbar.AC_SRC_ALPHA
            };

            Win32Taskbar.UpdateLayeredWindow(
                _widgetHwnd,
                screenDc,
                IntPtr.Zero,
                ref size,
                _memDc,
                ref srcPt,
                0,
                ref blend,
                Win32Taskbar.ULW_ALPHA);
        }
        finally
        {
            Win32Taskbar.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static void DrawCrispConnectionIcon(
        DrawingContext dc,
        double x,
        double visualCenterY,
        double iconW,
        System.Windows.Media.Brush fgBrush,
        double scale)
    {
        double stroke = Math.Max(1.0, Math.Round(1.33 * scale)); // exact 2px at 150% DPI
        double snapOffset = ((int)stroke % 2 == 0) ? 0.0 : 0.5;
        double SnapCoord(double v) => Math.Floor(v) + snapOffset;

        var pen = new System.Windows.Media.Pen(fgBrush, stroke)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();

        double halfSpanY = Math.Round(3.5 * scale); // ~5px above/below center
        double head = Math.Round(3.3 * scale);      // ~5px crisp 45-degree arrowhead

        double topY = SnapCoord(visualCenterY - halfSpanY);
        double botY = SnapCoord(visualCenterY + halfSpanY);
        double left = SnapCoord(x + 1.0);
        double right = SnapCoord(x + iconW - 1.0);

        // Top arrow ->
        dc.DrawLine(pen, new System.Windows.Point(left, topY), new System.Windows.Point(right, topY));
        var topHead = new StreamGeometry();
        using (var ctx = topHead.Open())
        {
            ctx.BeginFigure(new System.Windows.Point(right - head, topY - head), false, false);
            ctx.LineTo(new System.Windows.Point(right, topY), true, true);
            ctx.LineTo(new System.Windows.Point(right - head, topY + head), true, true);
        }
        topHead.Freeze();
        dc.DrawGeometry(null, pen, topHead);

        // Bottom arrow <-
        dc.DrawLine(pen, new System.Windows.Point(right, botY), new System.Windows.Point(left, botY));
        var botHead = new StreamGeometry();
        using (var ctx = botHead.Open())
        {
            ctx.BeginFigure(new System.Windows.Point(left + head, botY - head), false, false);
            ctx.LineTo(new System.Windows.Point(left, botY), true, true);
            ctx.LineTo(new System.Windows.Point(left + head, botY + head), true, true);
        }
        botHead.Freeze();
        dc.DrawGeometry(null, pen, botHead);
    }

    private static System.Windows.Media.Color ResolveForegroundColor(NetworkSnapshot? s, bool isLightTaskbar)
    {
        if (s != null)
        {
            if (s.PeakUsagePercent >= 80.0 || s.FailedConnectsPerSec >= 30.0)
                return System.Windows.Media.Color.FromRgb(255, 92, 92);
            if (s.PeakUsagePercent >= 60.0)
                return System.Windows.Media.Color.FromRgb(255, 148, 56);
            if (s.PeakUsagePercent >= 35.0 || s.FailedConnectsPerSec >= 10.0)
                return System.Windows.Media.Color.FromRgb(255, 198, 64);
        }

        return isLightTaskbar
            ? System.Windows.Media.Color.FromRgb(20, 20, 20)
            : System.Windows.Media.Color.FromRgb(255, 255, 255);
    }

    private static string FormatTaskbarText(NetworkSnapshot? s, TaskbarDisplayMode mode)
    {
        if (s == null) return "--";

        return mode switch
        {
            TaskbarDisplayMode.TotalCount => FormatCompactInt(s.TotalConnections),
            TaskbarDisplayMode.UsedAndRemaining => $"{FormatCompactInt(s.UsedDynamicTcpPorts)}/{FormatCompactInt(s.RemainingTcpPorts)}",
            TaskbarDisplayMode.UsagePercent => s.PeakUsagePercent < 10.0
                ? $"{s.PeakUsagePercent:0.0}%"
                : $"{s.PeakUsagePercent:0}%",
            _ => FormatCompactInt(s.TotalConnections)
        };
    }

    private static string FormatCompactInt(int n)
    {
        if (n >= 10000) return $"{n / 1000.0:0.#}k";
        if (n >= 1000) return $"{n / 1000.0:0.0}k";
        return n.ToString();
    }

    private static bool ReadIsLightTaskbar()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("SystemUsesLightTheme") is int v)
                return v != 0;
        }
        catch { }
        return false;
    }

    private IntPtr HostWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == _taskbarCreatedMsg && _taskbarCreatedMsg != 0)
        {
            AppLogger.Info("Received TaskbarCreated; re-attaching widget.");
            AttachToTaskbar();
            return IntPtr.Zero;
        }
        if (msg == _activateMsg && _activateMsg != 0)
        {
            AppLogger.Info("Received second-instance activate request.");
            ActivateRequested?.Invoke();
            return IntPtr.Zero;
        }
        if (msg == Win32Taskbar.WM_SETTINGCHANGE || msg == Win32Taskbar.WM_DISPLAYCHANGE)
        {
            RefreshLayout();
        }
        return Win32Taskbar.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private IntPtr WidgetWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32Taskbar.WM_MOUSEMOVE:
                if (!_trackingMouse)
                {
                    var tme = new Win32Taskbar.TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<Win32Taskbar.TRACKMOUSEEVENT>(),
                        dwFlags = Win32Taskbar.TME_LEAVE,
                        hwndTrack = hWnd
                    };
                    Win32Taskbar.TrackMouseEvent(ref tme);
                    _trackingMouse = true;
                }
                if (!_isHovered)
                {
                    _isHovered = true;
                    RenderAndPosition(forceLayout: false);
                }
                return IntPtr.Zero;

            case Win32Taskbar.WM_MOUSELEAVE:
                _trackingMouse = false;
                if (_isHovered)
                {
                    _isHovered = false;
                    RenderAndPosition(forceLayout: false);
                }
                return IntPtr.Zero;

            case Win32Taskbar.WM_LBUTTONUP:
                LeftClicked?.Invoke();
                return IntPtr.Zero;

            case Win32Taskbar.WM_RBUTTONUP:
                if (Win32Taskbar.GetWindowRect(hWnd, out var r))
                {
                    int lx = (short)(lParam.ToInt64() & 0xFFFF);
                    int ly = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    RightClicked?.Invoke(r.Left + lx, r.Top + ly);
                }
                return IntPtr.Zero;

            case Win32Taskbar.WM_DPICHANGED:
                RefreshLayout();
                return IntPtr.Zero;
        }

        return Win32Taskbar.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void DestroyWidgetAndTooltip()
    {
        if (_tooltipHwnd != IntPtr.Zero && Win32Taskbar.IsWindow(_tooltipHwnd))
            Win32Taskbar.DestroyWindow(_tooltipHwnd);
        _tooltipHwnd = IntPtr.Zero;

        if (_widgetHwnd != IntPtr.Zero && Win32Taskbar.IsWindow(_widgetHwnd))
            Win32Taskbar.DestroyWindow(_widgetHwnd);
        _widgetHwnd = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UninstallWinEventHooks();
        ReleaseRenderResources();
        DestroyWidgetAndTooltip();
        if (_hostHwnd != IntPtr.Zero && Win32Taskbar.IsWindow(_hostHwnd))
            Win32Taskbar.DestroyWindow(_hostHwnd);
        _hostHwnd = IntPtr.Zero;

        if (_classesRegistered)
        {
            Win32Taskbar.UnregisterClass(WidgetClassName, _hInstance);
            Win32Taskbar.UnregisterClass(HostClassName, _hInstance);
            _classesRegistered = false;
        }
    }
}
