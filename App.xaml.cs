using System.Drawing;
using System.Windows;
using System.Windows.Threading;
using NetPortMonitor.Native;
using NetPortMonitor.Services;
using NetPortMonitor.UI;

namespace NetPortMonitor;

public partial class App : System.Windows.Application
{
    private Mutex? _singleInstanceMutex;
    private bool _ownsMutex;
    private AppSettings _settings = new();
    private NetworkMonitorService? _monitor;
    private TaskbarWidget? _taskbarWidget;
    private FlyoutWindow? _flyout;
    private DispatcherTimer? _pollTimer;
    private DispatcherTimer? _layoutTimer;
    private System.Windows.Forms.ContextMenuStrip? _contextMenu;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        DispatcherUnhandledException += (_, args) =>
        {
            AppLogger.Error("DispatcherUnhandledException", args.Exception);
            args.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
                AppLogger.Error($"AppDomain.UnhandledException (Terminating={args.IsTerminating})", ex);
            else
                AppLogger.Warn($"AppDomain.UnhandledException: {args.ExceptionObject}");
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLogger.Error("UnobservedTaskException", args.Exception);
            args.SetObserved();
        };
        SessionEnding += (_, args) => AppLogger.Info($"SessionEnding: {args.ReasonSessionEnding}");

        _singleInstanceMutex = new Mutex(true, @"Local\NetPortMonitor_SingleInstance_Mutex", out bool createdNew);
        _ownsMutex = createdNew;
        if (!createdNew)
        {
            // Notify existing instance to open its Flyout panel instead of silently vanishing
            IntPtr existingHost = Win32Taskbar.FindWindow(TaskbarWidget.HostClassName, "NetPortMonitor");
            if (existingHost != IntPtr.Zero)
            {
                uint activateMsg = Win32Taskbar.RegisterWindowMessage(TaskbarWidget.ActivateMessageName);
                if (activateMsg != 0)
                    Win32Taskbar.PostMessage(existingHost, activateMsg, IntPtr.Zero, IntPtr.Zero);
            }
            AppLogger.Info("Second instance detected; signaled existing instance and exiting.");
            Shutdown();
            return;
        }

        AppLogger.Info($"Starting NetPortMonitor (OS={Environment.OSVersion}, .NET={Environment.Version}, Exe={Environment.ProcessPath})");

        _settings = SettingsStore.Load();
        _monitor = new NetworkMonitorService();
        _taskbarWidget = new TaskbarWidget
        {
            DisplayMode = _settings.DisplayMode
        };
        _flyout = new FlyoutWindow(_settings);

        _taskbarWidget.LeftClicked += OnWidgetLeftClicked;
        _taskbarWidget.RightClicked += OnWidgetRightClicked;
        _taskbarWidget.ActivateRequested += OnActivateFromSecondInstance;

        _flyout.DisplayModeChanged += () =>
        {
            if (_taskbarWidget != null)
                _taskbarWidget.DisplayMode = _settings.DisplayMode;
        };
        _flyout.RefreshIntervalChanged += () =>
        {
            if (_pollTimer != null)
                _pollTimer.Interval = TimeSpan.FromMilliseconds(_settings.RefreshIntervalMs);
        };
        _flyout.ExitRequested += () =>
        {
            AppLogger.Info("Exit requested from Flyout.");
            Shutdown();
        };

        BuildContextMenu();

        // Immediate initial sample
        PollOnce();

        _pollTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(Math.Clamp(_settings.RefreshIntervalMs, 500, 10000))
        };
        _pollTimer.Tick += (_, _) => PollOnce();
        _pollTimer.Start();

        // Periodically verify taskbar docking (handles sibling widgets appearing/exiting or Explorer resize)
        _layoutTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2)
        };
        _layoutTimer.Tick += (_, _) =>
        {
            try { _taskbarWidget?.RefreshLayout(); }
            catch (Exception ex) { AppLogger.ErrorThrottled("RefreshLayout", ex); }
        };
        _layoutTimer.Start();
    }

    private void PollOnce()
    {
        if (_monitor == null) return;
        try
        {
            var snapshot = _monitor.Collect();
            _taskbarWidget?.UpdateSnapshot(snapshot);
            _flyout?.UpdateSnapshot(snapshot);
        }
        catch (Exception ex)
        {
            AppLogger.ErrorThrottled("PollOnce", ex);
        }
    }

    private void OnActivateFromSecondInstance()
    {
        if (_flyout == null || _taskbarWidget == null) return;
        _taskbarWidget.RefreshLayout();
        if (_taskbarWidget.TryGetScreenRect(out var rect))
        {
            PollOnce();
            _flyout.SyncToolbarVisuals();
            _flyout.ShowAnchoredAbove(rect, _taskbarWidget.CurrentDpi);
        }
    }

    private void OnWidgetLeftClicked()
    {
        if (_flyout == null || _taskbarWidget == null) return;

        // If user just clicked the widget while flyout was open, Deactivated hid it <250ms ago
        if ((DateTime.UtcNow - _flyout.LastAutoHideUtc).TotalMilliseconds < 250)
            return;

        if (_flyout.IsVisible)
        {
            _flyout.Hide();
            return;
        }

        if (_taskbarWidget.TryGetScreenRect(out var rect))
        {
            PollOnce();
            _flyout.SyncToolbarVisuals();
            _flyout.ShowAnchoredAbove(rect, _taskbarWidget.CurrentDpi);
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private void OnWidgetRightClicked(int screenX, int screenY)
    {
        if (_contextMenu == null) return;
        RefreshContextMenuChecks();
        if (_flyout != null && _flyout.IsVisible) _flyout.Hide();
        if (_contextMenu.Handle != IntPtr.Zero)
            SetForegroundWindow(_contextMenu.Handle);
        _contextMenu.Show(new System.Drawing.Point(screenX, screenY));
    }

    private void BuildContextMenu()
    {
        _contextMenu = new System.Windows.Forms.ContextMenuStrip
        {
            Renderer = new DarkMenuRenderer(),
            ShowImageMargin = false,
            ShowCheckMargin = false,
            Font = new Font("Microsoft YaHei UI", 9.5f)
        };

        var openItem = new System.Windows.Forms.ToolStripMenuItem("   打开实时监控面板");
        openItem.Click += (_, _) => OnWidgetLeftClicked();

        var modeTotal = new System.Windows.Forms.ToolStripMenuItem { Tag = TaskbarDisplayMode.TotalCount };
        var modeUsedRem = new System.Windows.Forms.ToolStripMenuItem { Tag = TaskbarDisplayMode.UsedAndRemaining };
        var modePct = new System.Windows.Forms.ToolStripMenuItem { Tag = TaskbarDisplayMode.UsagePercent };

        EventHandler modeClick = (s, _) =>
        {
            if (s is System.Windows.Forms.ToolStripMenuItem item && item.Tag is TaskbarDisplayMode m)
            {
                _settings.DisplayMode = m;
                SettingsStore.Save(_settings);
                if (_taskbarWidget != null) _taskbarWidget.DisplayMode = m;
                _flyout?.SyncToolbarVisuals();
            }
        };
        modeTotal.Click += modeClick;
        modeUsedRem.Click += modeClick;
        modePct.Click += modeClick;

        var autoStartItem = new System.Windows.Forms.ToolStripMenuItem { Name = "AutoStart" };
        autoStartItem.Click += (_, _) =>
        {
            bool next = !SettingsStore.IsAutoStartEnabled();
            SettingsStore.SetAutoStart(next);
            _flyout?.SyncToolbarVisuals();
        };

        var exitItem = new System.Windows.Forms.ToolStripMenuItem("   退出 NetPortMonitor");
        exitItem.Click += (_, _) =>
        {
            AppLogger.Info("Exit requested from context menu.");
            Shutdown();
        };

        _contextMenu.Items.Add(openItem);
        _contextMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        _contextMenu.Items.Add(modeTotal);
        _contextMenu.Items.Add(modeUsedRem);
        _contextMenu.Items.Add(modePct);
        _contextMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        _contextMenu.Items.Add(autoStartItem);
        _contextMenu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        _contextMenu.Items.Add(exitItem);
    }

    private void RefreshContextMenuChecks()
    {
        if (_contextMenu == null) return;
        foreach (System.Windows.Forms.ToolStripItem item in _contextMenu.Items)
        {
            if (item is System.Windows.Forms.ToolStripMenuItem mi)
            {
                if (mi.Tag is TaskbarDisplayMode m)
                {
                    string mark = _settings.DisplayMode == m ? "✓ " : "   ";
                    mi.Text = m switch
                    {
                        TaskbarDisplayMode.TotalCount => $"{mark}显示模式: 总连接数 (如 285)",
                        TaskbarDisplayMode.UsedAndRemaining => $"{mark}显示模式: 已占/剩余 (如 285/55k)",
                        TaskbarDisplayMode.UsagePercent => $"{mark}显示模式: 动态端口占用率 (%)",
                        _ => mi.Text
                    };
                }
                else if (mi.Name == "AutoStart")
                {
                    string mark = SettingsStore.IsAutoStartEnabled() ? "✓ " : "   ";
                    mi.Text = $"{mark}开机自动启动";
                }
            }
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLogger.Info($"OnExit (code={e.ApplicationExitCode}, ownsMutex={_ownsMutex})");
        _pollTimer?.Stop();
        _layoutTimer?.Stop();
        _flyout?.Close();
        _taskbarWidget?.Dispose();
        _contextMenu?.Dispose();
        if (_ownsMutex)
        {
            try { _singleInstanceMutex?.ReleaseMutex(); } catch { }
        }
        _singleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private sealed class DarkMenuRenderer : System.Windows.Forms.ToolStripProfessionalRenderer
    {
        public DarkMenuRenderer() : base(new DarkColorTable()) { }

        protected override void OnRenderItemText(System.Windows.Forms.ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = Color.FromArgb(240, 240, 240);
            base.OnRenderItemText(e);
        }

        protected override void OnRenderToolStripBackground(System.Windows.Forms.ToolStripRenderEventArgs e)
        {
            using var b = new SolidBrush(Color.FromArgb(36, 36, 36));
            e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderMenuItemBackground(System.Windows.Forms.ToolStripItemRenderEventArgs e)
        {
            var rect = new Rectangle(4, 1, e.Item.Width - 8, e.Item.Height - 2);
            if (e.Item.Selected)
            {
                using var b = new SolidBrush(Color.FromArgb(62, 62, 62));
                e.Graphics.FillRectangle(b, rect);
            }
        }

        protected override void OnRenderSeparator(System.Windows.Forms.ToolStripSeparatorRenderEventArgs e)
        {
            using var p = new Pen(Color.FromArgb(62, 62, 62));
            int y = e.Item.Height / 2;
            e.Graphics.DrawLine(p, 8, y, e.Item.Width - 8, y);
        }
    }

    private sealed class DarkColorTable : System.Windows.Forms.ProfessionalColorTable
    {
        public override Color MenuBorder => Color.FromArgb(70, 70, 70);
        public override Color MenuItemBorder => Color.Transparent;
        public override Color ToolStripDropDownBackground => Color.FromArgb(36, 36, 36);
    }
}
