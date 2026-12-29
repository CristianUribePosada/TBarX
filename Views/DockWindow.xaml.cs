using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TBarX.Core;
using TBarX.Models;

namespace TBarX.Views;

public sealed class DockAppItem : INotifyPropertyChanged
{
    private IntPtr _handle;
    private IReadOnlyList<IntPtr> _handles = [];
    private string _name = string.Empty;
    private ImageSource? _icon;
    private bool _isRunning;
    private string _windowTitle = string.Empty;

    public bool IsPinned { get; init; }
    public string ShortcutPath { get; init; } = string.Empty;
    public string ExecutablePath { get; init; } = string.Empty;
    public string ProcessName { get; init; } = string.Empty;
    public string Arguments { get; init; } = string.Empty;
    public bool IsFileExplorer { get; init; }
    public string OrderKey => IsPinned
        ? $"pinned:{ShortcutPath}"
        : $"running:{(!string.IsNullOrEmpty(ExecutablePath) ? ExecutablePath : (!string.IsNullOrEmpty(ProcessName) ? ProcessName : Name))}";

    public IntPtr Handle
    {
        get => _handle;
        set
        {
            if (_handle == value)
            {
                return;
            }

            _handle = value;
            OnPropertyChanged();
        }
    }

    public IReadOnlyList<IntPtr> Handles
    {
        get => _handles;
        set
        {
            _handles = value ?? [];
            Handle = _handles.FirstOrDefault();
        }
    }

    public string Name
    {
        get => _name;
        set
        {
            if (_name == value)
            {
                return;
            }

            _name = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ApplicationName));
        }
    }

    public string ApplicationName => IsPinned
        ? Name
        : !string.IsNullOrWhiteSpace(ProcessName)
            ? ProcessName
            : !string.IsNullOrWhiteSpace(ExecutablePath)
                ? Path.GetFileNameWithoutExtension(ExecutablePath)
                : Name;

    public string WindowTitle
    {
        get => _windowTitle;
        set
        {
            if (_windowTitle == value)
            {
                return;
            }

            _windowTitle = value;
            OnPropertyChanged();
        }
    }

    public ImageSource? Icon
    {
        get => _icon;
        set
        {
            if (Equals(_icon, value))
            {
                return;
            }

            _icon = value;
            OnPropertyChanged();
        }
    }

    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            if (_isRunning == value)
            {
                return;
            }

            _isRunning = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(RunningVisibility));
        }
    }

    public Visibility RunningVisibility => IsRunning ? Visibility.Visible : Visibility.Collapsed;
    public Visibility PinVisibility => IsPinned ? Visibility.Collapsed : Visibility.Visible;
    public Visibility UnpinVisibility => IsPinned ? Visibility.Visible : Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public partial class DockWindow : Window
{
    private const int WmNcHitTest = 0x0084;
    private static readonly IntPtr HtTransparent = new(-1);

    private sealed record WifiNetworkItem(string Name, int Signal, bool IsSecure)
    {
        public string SignalText => Signal > 0 ? $"{Signal}%" : string.Empty;
        public Visibility LockIconVisibility => IsSecure ? Visibility.Visible : Visibility.Collapsed;
    }

    private static readonly TimeSpan AutoHideDelay = TimeSpan.FromMilliseconds(1000);
    private static readonly Brush BatteryNormalBrush = new SolidColorBrush(Color.FromRgb(244, 244, 245));
    private static readonly Brush BatteryChargingBrush = new SolidColorBrush(Color.FromRgb(74, 222, 128));
    private static readonly Brush BatteryLowBrush = new SolidColorBrush(Color.FromRgb(239, 68, 68));

    private sealed record RunningWindowInfo(
        IntPtr Handle,
        string Title,
        string ClassName,
        uint Pid,
        string ExecutablePath,
        string ProcessName,
        ImageSource? Icon);

    private static readonly HashSet<string> ExcludedShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Progman",
        "WorkerW",
        "Windows.UI.Core.CoreWindow"
    };

    private readonly Action _openSettingsAction;
    private readonly Action _saveSettings;
    private readonly TaskbarSettings _settings;
    private StatusAreaBackgroundMediaController _statusBackgroundMedia = null!;
    private readonly StatusAreaEdgeFadeLayer _statusAreaEdgeFadeLayer;
    private readonly PinnedAppsService _pinnedAppsService = new();
    private readonly ObservableCollection<DockAppItem> _apps = [];
    private readonly ObservableCollection<DockAppItem> _runningWindows = [];
    private readonly ObservableCollection<WifiNetworkItem> _availableWifiNetworks = [];
    private readonly Dictionary<string, ImageSource?> _windowIconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _windowIconCacheOrder = [];
    private readonly object _windowIconCacheLock = new();
    private Dictionary<IntPtr, string> _lastWindowTitles = [];
    private bool _hasWindowSnapshot;
    private readonly DispatcherTimer _clockTimer;
    private readonly DispatcherTimer _batteryTimer;
    private readonly DispatcherTimer _windowsTimer;
    private readonly DispatcherTimer _taskbarVisibilityTimer;
    private readonly DispatcherTimer _autoHideTimer;
    private readonly DispatcherTimer _cursorDetectionTimer;
    private readonly DispatcherTimer _networkTimer;
    private readonly DispatcherTimer _startMenuPreloadTimer;
    private readonly DispatcherTimer _previewShowTimer;
    private readonly DispatcherTimer _previewHideTimer;
    private readonly uint _currentProcessId;

    private FileSystemWatcher? _pinnedWatcher;
    private volatile bool _pinnedDirty = true;
    private IReadOnlyList<PinnedAppEntry> _pinnedEntries = [];
    private IReadOnlyList<PinnedAppEntry> _startMenuCatalog = [];
    private IReadOnlyList<PinnedAppEntry> _startMenuApps = [];
    private bool _animateHover;
    private bool _autoHideEnabled;
    private bool _isDockHidden;
    private bool _isAnimatingHide;
    private bool _isContextMenuOpen;
    private bool _isDragging;
    private bool _isRefreshing;
    private bool _isCheckingDock;
    private bool _isClosed;
    private bool _isTogglingStartMenu;
    private bool _suppressNextAppClick;
    private bool _isInitializingPowerPlan;
    private bool _isRefreshingNetwork;
    private bool _isRefreshingAvailableNetworks;
    private int _networkRefreshVersion;
    private DockAppItem? _draggedItem;
    private Button? _previewTargetButton;
    private DockAppItem? _previewTargetItem;
    private IntPtr _previewTargetHandle;
    private bool _previewTooltipWasEnabled;
    private Window? _settingsWindow;
    private WindowPreviewPopup? _windowPreviewPopup;
    private StartMenuWindow? _startMenuWindow;
    private ControlPanelWindow? _controlPanelWindow;
    private HwndSource? _dockWindowSource;
    private Point _dragStartPoint;
    private double _visibleTop;
    private int _marginBottom = 1;
    private string _connectedWifiSsid = string.Empty;
    private bool? _connectedWifiIsSecure;

    public DockWindow(Action openSettingsAction, TaskbarSettings settings, Action saveSettings)
    {
        InitializeComponent();
        _statusAreaEdgeFadeLayer = new StatusAreaEdgeFadeLayer();
        StatusAreaBackgroundEdgeFadeLayer.Children.Add(_statusAreaEdgeFadeLayer);
        _statusBackgroundMedia = new StatusAreaBackgroundMediaController(
            StatusAreaBackgroundImage,
            StatusAreaBackgroundVideo);
        _statusBackgroundMedia.SourceFailed += StatusBackgroundMedia_SourceFailed;
        StatusAreaBackgroundVideo.MediaOpened += StatusAreaBackgroundVideo_MediaOpened;
        IsVisibleChanged += DockWindow_IsVisibleChanged;
        SourceInitialized += DockWindow_SourceInitialized;
        _openSettingsAction = openSettingsAction ?? throw new ArgumentNullException(nameof(openSettingsAction));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _saveSettings = saveSettings ?? throw new ArgumentNullException(nameof(saveSettings));
        _currentProcessId = (uint)Environment.ProcessId;

        AppsItemsControl.ItemsSource = _apps;
        RunningWindowsItemsControl.ItemsSource = _runningWindows;
        AvailableWifiNetworksItemsControl.ItemsSource = _availableWifiNetworks;
        RunningAppsPopup.PlacementTarget = DockBorder;
        RunningAppsPopup.CustomPopupPlacementCallback = PlacePopupAboveDock;
        NetworkPopup.PlacementTarget = DockBorder;
        NetworkPopup.CustomPopupPlacementCallback = PlacePopupAboveDock;
        PowerPopup.PlacementTarget = DockBorder;
        PowerPopup.CustomPopupPlacementCallback = PlacePopupAboveDock;
        RunningAppsPopup.Opened += DockPopup_Opened;
        NetworkPopup.Opened += DockPopup_Opened;
        PowerPopup.Opened += DockPopup_Opened;
        _settingsWindow = Application.Current?.MainWindow;
        if (_settingsWindow != null)
        {
            _settingsWindow.IsVisibleChanged += DockOverlay_IsVisibleChanged;
            _settingsWindow.Activated += DockOverlay_ActivationChanged;
            _settingsWindow.Deactivated += DockOverlay_ActivationChanged;
            _settingsWindow.StateChanged += DockOverlay_StateChanged;
        }

        _clockTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _clockTimer.Tick += (_, _) => UpdateClock();

        _batteryTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(10)
        };
        _batteryTimer.Tick += (_, _) => UpdateBatteryStatus();

        _windowsTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(2500)
        };
        _windowsTimer.Tick += (_, _) => RefreshDockItems();

        _taskbarVisibilityTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(5)
        };
        _taskbarVisibilityTimer.Tick += (_, _) => Win32Native.SetNativeTaskbarVisible(false);

        _autoHideTimer = new DispatcherTimer
        {
            Interval = AutoHideDelay
        };
        _autoHideTimer.Tick += (_, _) =>
        {
            _autoHideTimer.Stop();
            if (!_autoHideEnabled || !Win32Native.GetCursorPos(out Win32Native.POINT cursor) ||
                PauseAutoHideForOverlay(cursor))
            {
                return;
            }

            if (CanAutoHideDock() &&
                TryGetCursorOverDockWindow(cursor, out bool cursorOverDock) &&
                !cursorOverDock)
            {
                HideDockAnimated();
            }
        };

        _cursorDetectionTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(500)
        };
        _cursorDetectionTimer.Tick += CheckCursorForAutoHideAndReveal;

        _previewShowTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(300)
        };
        _previewShowTimer.Tick += WindowPreviewShowTimer_Tick;

        _previewHideTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(150)
        };
        _previewHideTimer.Tick += WindowPreviewHideTimer_Tick;

        _networkTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(10)
        };
        _networkTimer.Tick += (_, _) => _ = RefreshNetworkStatusAsync();

        _startMenuPreloadTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(1200)
        };
        _startMenuPreloadTimer.Tick += async (_, _) =>
        {
            _startMenuPreloadTimer.Stop();
            StartMenuWindow window = EnsureStartMenuWindow();
            window.Opacity = 0;
            window.Show();
            window.Hide();
            window.Opacity = 1;
            await LoadStartMenuAppsAsync();
        };

        AddHandler(ContextMenuService.ContextMenuOpeningEvent,
            new ContextMenuEventHandler(Dock_ContextMenuOpening), true);
        AddHandler(ContextMenuService.ContextMenuClosingEvent,
            new ContextMenuEventHandler(Dock_ContextMenuClosing), true);

        SetupPinnedFolderWatcher();

        Loaded += (_, _) =>
        {
            UpdateClock();
            UpdateBatteryStatus();
            RefreshDockItems();
            _ = RefreshNetworkStatusAsync();
            _clockTimer.Start();
            _batteryTimer.Start();
            _windowsTimer.Start();
            _networkTimer.Start();
            _startMenuPreloadTimer.Start();
            Win32Native.SetNativeTaskbarVisible(false);
            _taskbarVisibilityTimer.Start();
            RepositionAtBottomCenter();
        };

        SizeChanged += (_, _) => RepositionAtBottomCenter();

        Closed += (_, _) =>
        {
            _statusBackgroundMedia.SourceFailed -= StatusBackgroundMedia_SourceFailed;
            StatusAreaBackgroundVideo.MediaOpened -= StatusAreaBackgroundVideo_MediaOpened;
            IsVisibleChanged -= DockWindow_IsVisibleChanged;
            _statusBackgroundMedia.Dispose();
            _previewShowTimer.Stop();
            _previewHideTimer.Stop();
            _windowPreviewPopup?.Close();
            _windowPreviewPopup = null;
            if (_dockWindowSource != null)
            {
                _dockWindowSource.RemoveHook(DockWindow_WndProc);
                _dockWindowSource = null;
            }

            if (_settingsWindow != null)
            {
                _settingsWindow.IsVisibleChanged -= DockOverlay_IsVisibleChanged;
                _settingsWindow.Activated -= DockOverlay_ActivationChanged;
                _settingsWindow.Deactivated -= DockOverlay_ActivationChanged;
                _settingsWindow.StateChanged -= DockOverlay_StateChanged;
                _settingsWindow = null;
            }

            CloseWindowIfOpen(_startMenuWindow);
            CloseWindowIfOpen(_controlPanelWindow);
            PowerPopup.IsOpen = false;
            NetworkPopup.IsOpen = false;
            _clockTimer.Stop();
            _batteryTimer.Stop();
            _windowsTimer.Stop();
            _networkTimer.Stop();
            _startMenuPreloadTimer.Stop();
            _taskbarVisibilityTimer.Stop();
            _autoHideTimer.Stop();
            _cursorDetectionTimer.Stop();
            _pinnedWatcher?.Dispose();
            _pinnedWatcher = null;
            RunningAppsPopup.IsOpen = false;
            lock (_windowIconCacheLock)
            {
                _isClosed = true;
                _windowIconCache.Clear();
                _windowIconCacheOrder.Clear();
            }
        };
    }

    private void SetupPinnedFolderWatcher()
    {
        try
        {
            string folder = _pinnedAppsService.FolderPath;
            if (!Directory.Exists(folder))
            {
                return;
            }

            _pinnedWatcher = new FileSystemWatcher(folder, "*.lnk")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite | NotifyFilters.CreationTime,
                EnableRaisingEvents = true
            };

            _pinnedWatcher.Created += (_, _) => _pinnedDirty = true;
            _pinnedWatcher.Deleted += (_, _) => _pinnedDirty = true;
            _pinnedWatcher.Renamed += (_, _) => _pinnedDirty = true;
            _pinnedWatcher.Changed += (_, _) => _pinnedDirty = true;
        }
        catch
        {
            // Sin watcher, se cargan las apps ancladas al iniciar
        }
    }

    public void ApplySettings(TaskbarSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _windowPreviewPopup?.SetMaxPreviewWidth(settings.WindowPreviewWidth);
        _windowPreviewPopup?.ApplyBorderSettings(settings);
        _controlPanelWindow?.ApplySettings(settings);
        ApplyPopupBorder(RunningAppsPopupBorder, settings);
        ApplyPopupBorder(NetworkPopupBorder, settings);
        ApplyPopupBorder(PowerPopupBorder, settings);
        if (!settings.EnableWindowPreviews)
        {
            HideWindowPreview();
        }

        _startMenuWindow?.ApplySettings(settings);

        // Radio de esquinas (cápsula / píldora)
        int radius = settings.CornerRadius > 0 ? settings.CornerRadius : 22;
        DockBorder.CornerRadius = new CornerRadius(radius);
        DockBorder.Margin = new Thickness(10, 0, 10, 4);
        double auraPadding = settings.EnableAuraShadow
            ? Math.Clamp(settings.AuraIntensity, 8, 40)
            : 0;
        DockRootGrid.MinHeight = DockBorder.MinHeight + DockBorder.Margin.Top +
                                 DockBorder.Margin.Bottom + auraPadding;
        ApplyStatusAreaBackground(settings);

        DockBorder.Background = CreateDockBackgroundBrush(settings);
        _statusAreaEdgeFadeLayer.SetDockBackgroundBrush(DockBorder.Background);
        BorderLightingService.ApplyBorder(DockBorder, settings, Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));
        DockBorder.Effect = null;
        AuraLayer.BorderBrush = settings.EnableAuraShadow
            ? BorderLightingService.CreateAuraBrush(settings)
            : Brushes.Transparent;
        BorderLightingService.ApplyAura(AuraLayer, settings);
        AuraLayer.Visibility = settings.EnableAuraShadow ? Visibility.Visible : Visibility.Collapsed;

        DockRootGrid.Margin = new Thickness(0);
        DockBorder.Width = double.NaN;
        Width = SystemParameters.PrimaryScreenWidth;
        Left = 0;
        SizeToContent = SizeToContent.Height;

        if (settings.FullWidthDock)
        {
            DockBorder.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        else
        {
            DockBorder.HorizontalAlignment = HorizontalAlignment.Center;
        }
        StartAppsPanel.HorizontalAlignment = settings.FullWidthDock && settings.AlignAppsLeftInFullWidth
            ? HorizontalAlignment.Left
            : HorizontalAlignment.Center;

        // Visibilidad de elementos
        StartButton.Visibility = settings.ShowStartButton ? Visibility.Visible : Visibility.Collapsed;
        ClockPanel.Visibility = settings.ShowTrayAndClock ? Visibility.Visible : Visibility.Collapsed;
        UpdateClock();
        WifiStatusButton.Visibility = settings.ShowWifiStatus ? Visibility.Visible : Visibility.Collapsed;
        BatteryStatusButton.Visibility = settings.ShowBatteryStatus ? Visibility.Visible : Visibility.Collapsed;
        NotificationsButton.Visibility = settings.ShowNotifications ? Visibility.Visible : Visibility.Collapsed;

        Visibility sepVisibility = settings.ShowSeparators ? Visibility.Visible : Visibility.Collapsed;
        LeftSeparator.Visibility = settings.ShowStartButton ? sepVisibility : Visibility.Collapsed;
        RightSeparator.Visibility = sepVisibility;

        // Animación de hover
        _animateHover = settings.AnimationType != TaskbarAnimationType.None;

        // Margen inferior y reposicionamiento
        _marginBottom = Math.Max(0, settings.MarginBottom);
        RepositionAtBottomCenter();

        _autoHideEnabled = settings.AutoHideDock;
        if (_autoHideEnabled)
        {
            _cursorDetectionTimer.Start();
        }
        else
        {
            _autoHideTimer.Stop();
            _cursorDetectionTimer.Stop();
            if (_isDockHidden || _isAnimatingHide)
            {
                ShowDockAnimated();
            }
        }
    }

    private void ApplyStatusAreaBackground(TaskbarSettings settings)
    {
        bool isActive = settings.StatusAreaBackgroundEnabled &&
                        _statusBackgroundMedia.SetSource(settings.StatusAreaBackgroundPath);
        Visibility visibility = isActive ? Visibility.Visible : Visibility.Collapsed;
        StatusAreaBackgroundDimLayer.Visibility = visibility;
        StatusAreaBackgroundShadowLayer.Visibility = visibility;
        StatusAreaBackgroundEdgeFadeLayer.Visibility =
            isActive && settings.StatusAreaBackgroundEdgeFadeEnabled
                ? Visibility.Visible
                : Visibility.Collapsed;
        if (!isActive)
        {
            _statusBackgroundMedia.Stop();
            return;
        }

        StatusAreaBackgroundDimLayer.Opacity = settings.StatusAreaBackgroundDimOpacity;
        StatusAreaBackgroundShadowLayer.Opacity = settings.StatusAreaBackgroundShadowOpacity;
        UpdateStatusAreaClip();
        UpdateStatusAreaBackgroundTransform();
    }

    private void StatusAreaGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateStatusAreaClip();
        UpdateStatusAreaBackgroundTransform();
    }

    private void UpdateStatusAreaClip()
    {
        double width = StatusAreaGrid.ActualWidth;
        double height = StatusAreaGrid.ActualHeight;
        if (width <= 0 || height <= 0)
        {
            StatusAreaGrid.Clip = null;
            return;
        }

        double radius = Math.Clamp(
            DockBorder.CornerRadius.TopRight,
            0,
            Math.Min(width / 2, height / 2));
        if (radius <= 0)
        {
            StatusAreaGrid.Clip = new RectangleGeometry(new Rect(0, 0, width, height));
            return;
        }

        var clip = new StreamGeometry();
        using (StreamGeometryContext context = clip.Open())
        {
            context.BeginFigure(new Point(0, 0), isFilled: true, isClosed: true);
            context.LineTo(new Point(width - radius, 0), isStroked: true, isSmoothJoin: false);
            context.ArcTo(
                new Point(width, radius),
                new Size(radius, radius),
                0,
                isLargeArc: false,
                SweepDirection.Clockwise,
                isStroked: true,
                isSmoothJoin: false);
            context.LineTo(new Point(width, height - radius), isStroked: true, isSmoothJoin: false);
            context.ArcTo(
                new Point(width - radius, height),
                new Size(radius, radius),
                0,
                isLargeArc: false,
                SweepDirection.Clockwise,
                isStroked: true,
                isSmoothJoin: false);
            context.LineTo(new Point(0, height), isStroked: true, isSmoothJoin: false);
        }

        clip.Freeze();
        StatusAreaGrid.Clip = clip;
    }

    private void UpdateStatusAreaBackgroundTransform()
    {
        double width = StatusAreaBackgroundViewport.ActualWidth;
        double height = StatusAreaBackgroundViewport.ActualHeight;
        (double sourceWidth, double sourceHeight) = GetStatusAreaMediaSize();
        double scale = _settings.StatusAreaBackgroundScale;
        (double drawWidth, double drawHeight, double maxPanX, double maxPanY) = CalculateImageLayout(
            width,
            height,
            sourceWidth,
            sourceHeight,
            scale);
        StatusAreaBackgroundImage.Width = drawWidth;
        StatusAreaBackgroundImage.Height = drawHeight;
        StatusAreaBackgroundVideo.Width = drawWidth;
        StatusAreaBackgroundVideo.Height = drawHeight;
        double left = -maxPanX + (_settings.StatusAreaBackgroundOffsetX * maxPanX);
        double top = -maxPanY + (_settings.StatusAreaBackgroundOffsetY * maxPanY);
        Canvas.SetLeft(StatusAreaBackgroundImage, left);
        Canvas.SetTop(StatusAreaBackgroundImage, top);
        Canvas.SetLeft(StatusAreaBackgroundVideo, left);
        Canvas.SetTop(StatusAreaBackgroundVideo, top);
    }

    private (double Width, double Height) GetStatusAreaMediaSize()
    {
        if (StatusAreaBackgroundVideo.Visibility == Visibility.Visible &&
            StatusAreaBackgroundVideo.NaturalVideoWidth > 0 &&
            StatusAreaBackgroundVideo.NaturalVideoHeight > 0)
        {
            return (
                StatusAreaBackgroundVideo.NaturalVideoWidth,
                StatusAreaBackgroundVideo.NaturalVideoHeight);
        }

        if (StatusAreaBackgroundImage.Source is BitmapSource imageSource &&
            imageSource.PixelWidth > 0 &&
            imageSource.PixelHeight > 0)
        {
            return (imageSource.PixelWidth, imageSource.PixelHeight);
        }

        return (StatusAreaBackgroundViewport.ActualWidth, StatusAreaBackgroundViewport.ActualHeight);
    }

    private static (double Width, double Height, double MaxPanX, double MaxPanY) CalculateImageLayout(
        double viewportWidth,
        double viewportHeight,
        double sourceWidth,
        double sourceHeight,
        double zoom)
    {
        if (!double.IsFinite(viewportWidth) ||
            !double.IsFinite(viewportHeight) ||
            !double.IsFinite(sourceWidth) ||
            !double.IsFinite(sourceHeight) ||
            viewportWidth <= 0 ||
            viewportHeight <= 0 ||
            sourceWidth <= 0 ||
            sourceHeight <= 0)
        {
            return (viewportWidth, viewportHeight, 0, 0);
        }

        double baseScale = Math.Max(viewportWidth / sourceWidth, viewportHeight / sourceHeight);
        double drawWidth = sourceWidth * baseScale * zoom;
        double drawHeight = sourceHeight * baseScale * zoom;
        double extraWidth = Math.Max(0, drawWidth - viewportWidth);
        double extraHeight = Math.Max(0, drawHeight - viewportHeight);
        return (
            drawWidth,
            drawHeight,
            extraWidth / 2,
            extraHeight / 2);
    }

    private void StatusAreaBackgroundVideo_MediaOpened(object sender, RoutedEventArgs e)
        => UpdateStatusAreaBackgroundTransform();

    private void StatusBackgroundMedia_SourceFailed(object? sender, EventArgs e)
    {
        StatusAreaBackgroundDimLayer.Visibility = Visibility.Collapsed;
        StatusAreaBackgroundShadowLayer.Visibility = Visibility.Collapsed;
        StatusAreaBackgroundEdgeFadeLayer.Visibility = Visibility.Collapsed;
    }

    internal static SolidColorBrush CreateDockBackgroundBrush(TaskbarSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        uint abgr = settings.GradientColorAbgr;
        byte alpha = (byte)((abgr >> 24) & 0xFF);
        byte blue = (byte)((abgr >> 16) & 0xFF);
        byte green = (byte)((abgr >> 8) & 0xFF);
        byte red = (byte)(abgr & 0xFF);
        switch (settings.StyleMode)
        {
            case TaskbarStyleMode.Transparent:
                alpha = Math.Min(alpha, (byte)0x55);
                break;
            case TaskbarStyleMode.Blur:
                alpha = Math.Clamp(alpha, (byte)0x66, (byte)0xCC);
                break;
            case TaskbarStyleMode.Acrylic:
                alpha = Math.Clamp(alpha, (byte)0x80, (byte)0xE6);
                break;
        }

        return new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
    }

    private void ApplyPopupBorder(Border border, TaskbarSettings settings)
    {
        BorderLightingService.ApplyModalBorder(
            border,
            settings,
            TryFindResource("SurfaceBorderBrush") as Brush
                ?? new SolidColorBrush(Color.FromRgb(0x32, 0x32, 0x38)),
            Color.FromRgb(0x32, 0x32, 0x38));
    }

    public void UpdateWindowPreviewWidth(double width)
    {
        _windowPreviewPopup?.SetMaxPreviewWidth(width);
        if (_windowPreviewPopup?.IsVisible == true && _previewTargetButton != null)
        {
            PositionWindowPreview(_previewTargetButton, _windowPreviewPopup);
        }
    }

    private void RepositionAtBottomCenter()
    {
        Rect workArea = SystemParameters.WorkArea;
        double width = ActualWidth > 0 ? ActualWidth : DesiredSize.Width;
        double height = ActualHeight > 0 ? ActualHeight : DesiredSize.Height;

        if (width <= 0 || height <= 0)
        {
            return;
        }

        Left = 0;
        // Anchor the capsule, not the larger transparent window, to the taskbar edge.
        _visibleTop = workArea.Bottom - height - _marginBottom +
                      DockRootGrid.Margin.Bottom + DockBorder.Margin.Bottom - 3;
        if (!_isDockHidden && !_isAnimatingHide)
        {
            Top = _visibleTop;
        }
    }

    public void ShowDockAnimated()
    {
        _autoHideTimer.Stop();
        if (!IsVisible)
        {
            Show();
        }

        RepositionAtBottomCenter();
        if (!_isDockHidden && !_isAnimatingHide)
        {
            return;
        }

        _isDockHidden = false;
        _isAnimatingHide = false;
        UpdateDockMediaActivity();
        AnimateTop(_visibleTop, () => _isDockHidden = false);
    }

    public void ToggleStartMenu()
    {
        App.LogDiagnostic($"DockWindow.ToggleStartMenu entered (reentrant={_isTogglingStartMenu})");
        if (_isTogglingStartMenu)
        {
            App.LogDiagnostic("DockWindow.ToggleStartMenu exited (reentrant call ignored)");
            return;
        }

        _isTogglingStartMenu = true;
        try
        {
            if (_isDockHidden || _isAnimatingHide || !IsVisible)
            {
                ShowDockAnimated();
            }

            if (_startMenuWindow is { IsLoaded: true } existingWindow)
            {
                if (existingWindow.IsVisible)
                {
                    if (!IsWindowAlive(existingWindow))
                    {
                        App.LogDiagnostic("DockWindow.ToggleStartMenu skipped Hide (StartMenuWindow has no PresentationSource)");
                        return;
                    }

                    if (existingWindow.IsClosingAnimated)
                    {
                        existingWindow.ShowMenuAnimated();
                    }
                    else
                    {
                        existingWindow.HideMenuAnimated();
                    }
                }
                else
                {
                    if (!IsWindowAlive(existingWindow))
                    {
                        App.LogDiagnostic("DockWindow.ToggleStartMenu skipped Show/Activate (StartMenuWindow has no PresentationSource)");
                        return;
                    }

                    existingWindow.ShowMenuAnimated();
                    existingWindow.Activate();
                }

                return;
            }

            StartMenuWindow window = EnsureStartMenuWindow();
            _ = LoadStartMenuAppsAsync();
            window.ShowMenuAnimated();
            window.Activate();
        }
        finally
        {
            _isTogglingStartMenu = false;
            App.LogDiagnostic("DockWindow.ToggleStartMenu exited");
        }
    }

    private StartMenuWindow EnsureStartMenuWindow()
    {
        if (_startMenuWindow is { IsLoaded: true } existing)
        {
            return existing;
        }

        var window = new StartMenuWindow(
            _pinnedEntries,
            _openSettingsAction,
            this,
            _settings,
            IsStartMenuAppPinned,
            ToggleStartMenuAppPin);
        _startMenuWindow = window;
        window.ShowActivated = false;
        _autoHideTimer.Stop();
        window.Closing += (_, e) =>
        {
            if (_isTogglingStartMenu)
            {
                e.Cancel = true;
            }
        };
        window.IsVisibleChanged += DockOverlay_IsVisibleChanged;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_startMenuWindow, window))
            {
                _startMenuWindow = null;
            }

            UpdateFloatingPanelAutoHide();
        };
        return window;
    }

    private async Task LoadStartMenuAppsAsync()
    {
        IReadOnlyList<PinnedAppEntry> apps = await _pinnedAppsService.LoadStartMenuAppsAsync();
        if (_isClosed)
        {
            return;
        }

        _startMenuCatalog = apps;
        RefreshStartMenuApps();
    }

    private void RefreshStartMenuApps()
    {
        _startMenuApps = _startMenuCatalog
            .Concat(_pinnedEntries.Where(pinned =>
                !_startMenuCatalog.Any(app => PinnedAppsService.MatchesApp(pinned, app))))
            .GroupBy(app => app.ShortcutPath, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToArray();
        _startMenuWindow?.SetApps(_startMenuApps);
    }

    private bool IsStartMenuAppPinned(PinnedAppEntry app)
        => _pinnedEntries.Any(pinned => PinnedAppsService.MatchesApp(pinned, app));

    private void ToggleStartMenuAppPin(PinnedAppEntry app)
    {
        try
        {
            PinnedAppEntry? pinned = _pinnedAppsService.FindPinnedApp(app);
            if (pinned != null)
            {
                File.Delete(pinned.ShortcutPath);
                _settings.DockAppOrder.Remove($"pinned:{pinned.ShortcutPath}");
            }
            else
            {
                string? shortcutPath = _pinnedAppsService.PinApp(app);
                if (shortcutPath == null)
                {
                    MessageBox.Show(this, $"No se pudo anclar {app.DisplayName} al Dock.",
                        "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                string orderKey = $"pinned:{shortcutPath}";
                if (!_settings.DockAppOrder.Contains(orderKey, StringComparer.OrdinalIgnoreCase))
                {
                    _settings.DockAppOrder.Add(orderKey);
                }
            }

            _pinnedEntries = _pinnedAppsService.LoadPinnedApps();
            _pinnedDirty = false;
            SyncPinnedItems();
            ApplySavedAppOrder();
            _saveSettings();
            RefreshDockItems(forceUiUpdate: true);
            RefreshStartMenuApps();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or Win32Exception)
        {
            MessageBox.Show(this, $"No se pudo actualizar el anclaje de {app.DisplayName}.\n{exception.Message}",
                "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ToggleControlPanel()
    {
        if (IsWindowAlive(_controlPanelWindow))
        {
            if (_controlPanelWindow!.IsVisible)
            {
                _controlPanelWindow.Close();
            }
            else
            {
                _controlPanelWindow.Show();
                _controlPanelWindow.Activate();
            }

            return;
        }

        _controlPanelWindow = null;
        var window = new ControlPanelWindow(_openSettingsAction, this, _settings);
        _controlPanelWindow = window;
        window.IsVisibleChanged += DockOverlay_IsVisibleChanged;
        _autoHideTimer.Stop();
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_controlPanelWindow, window))
            {
                _controlPanelWindow = null;
            }

            UpdateFloatingPanelAutoHide();
        };
        window.Show();
        window.Activate();
    }

    private static bool IsWindowAlive(Window? window)
        => window is { IsLoaded: true } && PresentationSource.FromVisual(window) != null;

    private static void CloseWindowIfOpen(Window? window)
    {
        if (IsWindowAlive(window))
        {
            window!.Close();
        }
    }

    public double GetVisibleDockTop() => _visibleTop;

    public double GetControlPanelRight()
        => Left + DockBorder.TranslatePoint(new Point(DockBorder.ActualWidth, 0), this).X;

    public double GetVisibleDockCapsuleTop()
        => _visibleTop + DockBorder.TranslatePoint(new Point(0, 0), this).Y;

    private static CustomPopupPlacement[] PlacePopupAboveDock(Size popupSize, Size targetSize, Point offset)
    {
        const double gap = 6;
        return
        [
            new CustomPopupPlacement(
                new Point(targetSize.Width - popupSize.Width + offset.X, -popupSize.Height - gap + offset.Y),
                PopupPrimaryAxis.Vertical)
        ];
    }

    private void UpdateFloatingPanelAutoHide()
    {
        if (IsAnyDockOverlayOpen())
        {
            ResetAutoHideCountdown();
            if (_isDockHidden || _isAnimatingHide)
            {
                ShowDockAnimated();
            }

            return;
        }

        RestartAutoHideCountdown();
    }

    public void HideDockAnimated()
    {
        if (!IsVisible || _isDockHidden || _isAnimatingHide || !CanAutoHideDock())
        {
            return;
        }

        _autoHideTimer.Stop();
        _isAnimatingHide = true;
        double hiddenTop = SystemParameters.PrimaryScreenHeight + 8;
        AnimateTop(hiddenTop, () =>
        {
            _isDockHidden = true;
            _isAnimatingHide = false;
            UpdateDockMediaActivity();
        });
    }

    private void DockWindow_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        => UpdateDockMediaActivity();

    private void UpdateDockMediaActivity()
    {
        bool active = IsVisible && Visibility == Visibility.Visible && !_isDockHidden;
        _statusBackgroundMedia.SetActive(active);
        BorderLightingService.SetAnimationsEnabled(active);
    }

    private void AnimateTop(double targetTop, Action completed)
    {
        double currentTop = Top;
        BeginAnimation(TopProperty, null);
        Top = currentTop;

        var animation = new DoubleAnimation
        {
            From = currentTop,
            To = targetTop,
            Duration = TimeSpan.FromMilliseconds(280),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut },
            FillBehavior = FillBehavior.Stop
        };
        animation.Completed += (_, _) =>
        {
            Top = targetTop;
            BeginAnimation(TopProperty, null);
            completed();
        };

        BeginAnimation(TopProperty, animation, HandoffBehavior.SnapshotAndReplace);
    }

    private void CheckCursorForAutoHideAndReveal(object? sender, EventArgs e)
    {
        if (_isCheckingDock)
        {
            return;
        }

        _isCheckingDock = true;
        try
        {
            if (!_autoHideEnabled || !Win32Native.GetCursorPos(out Win32Native.POINT cursor))
            {
                return;
            }

            int screenWidth = Win32Native.GetSystemMetrics(Win32Native.SM_CXSCREEN);
            int screenHeight = Win32Native.GetSystemMetrics(Win32Native.SM_CYSCREEN);
            if (PauseAutoHideForOverlay(cursor))
            {
                return;
            }

            bool atBottomEdge = cursor.X >= 0 && cursor.X < screenWidth &&
                                cursor.Y >= screenHeight - 5;
            if (_isDockHidden)
            {
                if (atBottomEdge)
                {
                    ShowDockAnimated();
                }

                return;
            }

            if (!IsVisible)
            {
                return;
            }

            if (TryGetCursorOverDockWindow(cursor, out bool cursorOverDock))
            {
                if (cursorOverDock)
                {
                    _autoHideTimer.Stop();
                    if (_isAnimatingHide)
                    {
                        ShowDockAnimated();
                    }
                }
                else if (CanAutoHideDock() && !_autoHideTimer.IsEnabled)
                {
                    _autoHideTimer.Start();
                }
            }
        }
        finally
        {
            _isCheckingDock = false;
        }
    }

    private bool CanAutoHideDock()
        => !_isDragging && !IsAnyDockOverlayOpen();

    private bool IsAnyDockOverlayOpen()
        => (Application.Current?.MainWindow is TBarX.MainWindow mainWindow &&
            mainWindow.IsVisible &&
            mainWindow.WindowState != WindowState.Minimized &&
            mainWindow.IsActive) ||
           (_startMenuWindow != null && _startMenuWindow.IsVisible) ||
           (_controlPanelWindow != null && _controlPanelWindow.IsVisible) ||
           NetworkPopup.IsOpen ||
           PowerPopup.IsOpen ||
           RunningAppsPopup.IsOpen ||
           (_windowPreviewPopup?.IsVisible == true) ||
           DockContextMenu.IsOpen ||
           _isContextMenuOpen;

    private bool PauseAutoHideForOverlay(Win32Native.POINT cursor)
    {
        bool cursorOverOverlay = IsCursorOverOpenDockOverlay(cursor);
        if (!cursorOverOverlay && !IsAnyDockOverlayOpen())
        {
            return false;
        }

        ResetAutoHideCountdown();
        if (_isDockHidden || _isAnimatingHide)
        {
            ShowDockAnimated();
        }

        return true;
    }

    private void ResetAutoHideCountdown()
        => _autoHideTimer.Stop();

    private void RestartAutoHideCountdown()
    {
        ResetAutoHideCountdown();
        if (_autoHideEnabled && !_isDockHidden && !IsAnyDockOverlayOpen())
        {
            _autoHideTimer.Start();
        }
    }

    private void DockOverlay_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        => UpdateFloatingPanelAutoHide();

    private void DockOverlay_ActivationChanged(object? sender, EventArgs e)
        => UpdateFloatingPanelAutoHide();

    private void DockOverlay_StateChanged(object? sender, EventArgs e)
        => UpdateFloatingPanelAutoHide();

    private void DockPopup_Opened(object? sender, EventArgs e)
        => UpdateFloatingPanelAutoHide();

    private bool IsCursorOverOpenDockOverlay(Win32Native.POINT cursor)
    {
        if (IsCursorOverWindow(cursor, Application.Current?.MainWindow) ||
            IsCursorOverWindow(cursor, _startMenuWindow) ||
            IsCursorOverWindow(cursor, _controlPanelWindow) ||
            IsCursorOverPopup(cursor, NetworkPopup) ||
            IsCursorOverPopup(cursor, PowerPopup) ||
            IsCursorOverPopup(cursor, RunningAppsPopup) ||
            (DockContextMenu.IsOpen && IsCursorOverVisualOverlay(cursor, DockContextMenu)))
        {
            return true;
        }

        return _isContextMenuOpen;
    }

    private static bool IsCursorOverWindow(Win32Native.POINT cursor, Window? window)
    {
        if (window is not { IsLoaded: true, IsVisible: true })
        {
            return false;
        }

        IntPtr handle = new WindowInteropHelper(window).Handle;
        return handle != IntPtr.Zero &&
               Win32Native.GetWindowRect(handle, out Win32Native.RECT rect) &&
               IsCursorWithinRect(cursor, rect);
    }

    private static bool IsCursorOverPopup(Win32Native.POINT cursor, Popup popup)
        => popup.IsOpen &&
           popup.Child is Visual visual &&
           IsCursorOverVisualOverlay(cursor, visual);

    private static bool IsCursorOverVisualOverlay(Win32Native.POINT cursor, Visual visual)
    {
        if (visual is not UIElement { IsVisible: true } ||
            PresentationSource.FromVisual(visual) is not HwndSource source ||
            source.Handle == IntPtr.Zero ||
            !Win32Native.GetWindowRect(source.Handle, out Win32Native.RECT rect))
        {
            return false;
        }

        return IsCursorWithinRect(cursor, rect);
    }

    private static bool IsCursorWithinRect(Win32Native.POINT cursor, Win32Native.RECT rect)
        => cursor.X >= rect.Left &&
           cursor.X < rect.Right &&
           cursor.Y >= rect.Top &&
           cursor.Y < rect.Bottom;

    private bool TryGetCursorOverDockWindow(
        Win32Native.POINT cursor,
        out bool cursorOverDock)
    {
        cursorOverDock = false;
        if (!IsLoaded || !IsVisible)
        {
            return false;
        }

        IntPtr dockHandle = new WindowInteropHelper(this).Handle;
        if (dockHandle == IntPtr.Zero ||
            !Win32Native.GetWindowRect(dockHandle, out Win32Native.RECT rect))
        {
            return false;
        }

        cursorOverDock = cursor.X >= rect.Left &&
                         cursor.X < rect.Right &&
                         cursor.Y >= rect.Top &&
                         cursor.Y < rect.Bottom;
        return true;
    }

    private void Dock_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (ShouldSuppressDockContextMenu(e.OriginalSource as DependencyObject))
        {
            e.Handled = true;
            return;
        }

        _isContextMenuOpen = true;
        ResetAutoHideCountdown();
        if (_isDockHidden || _isAnimatingHide)
        {
            ShowDockAnimated();
        }
    }

    private void Dock_ContextMenuClosing(object sender, ContextMenuEventArgs e)
    {
        _isContextMenuOpen = false;
        UpdateFloatingPanelAutoHide();
    }

    private void DockBorder_PreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        DependencyObject? source = e.OriginalSource as DependencyObject;
        if (HasOwnDockContextMenu(source))
        {
            return;
        }

        if (ShouldSuppressDockContextMenu(source))
        {
            e.Handled = true;
            return;
        }

        DockContextMenu.PlacementTarget = DockBorder;
        DockContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        DockContextMenu.IsOpen = true;
        e.Handled = true;
    }

    private bool HasOwnDockContextMenu(DependencyObject? source)
    {
        while (source != null && !ReferenceEquals(source, DockBorder))
        {
            if (source is FrameworkElement { ContextMenu: not null } ||
                source is FrameworkContentElement { ContextMenu: not null })
            {
                return true;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return false;
    }

    private bool ShouldSuppressDockContextMenu(DependencyObject? source)
    {
        while (source != null && !ReferenceEquals(source, DockBorder))
        {
            if (source is ButtonBase button)
            {
                return button.ContextMenu == null;
            }

            if (ReferenceEquals(source, ClockPanel))
            {
                return true;
            }

            source = source is Visual
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return false;
    }

    private void DockContextMenu_Opened(object? sender, RoutedEventArgs e)
    {
        _isContextMenuOpen = true;
        ResetAutoHideCountdown();
        LockDockMenuItem.IsChecked = _settings.LockDock;
        if (_isDockHidden || _isAnimatingHide)
        {
            ShowDockAnimated();
        }
    }

    private void DockContextMenu_Closed(object? sender, RoutedEventArgs e)
    {
        _isContextMenuOpen = false;
        UpdateFloatingPanelAutoHide();
    }

    private void DockWindow_SourceInitialized(object? sender, EventArgs e)
    {
        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            _dockWindowSource = source;
            source.AddHook(DockWindow_WndProc);
        }
    }

    private IntPtr DockWindow_WndProc(
        IntPtr hwnd,
        int message,
        IntPtr wParam,
        IntPtr lParam,
        ref bool handled)
    {
        if (message == WmNcHitTest && !IsCursorWithinDockBorder())
        {
            handled = true;
            return HtTransparent;
        }

        return IntPtr.Zero;
    }

    private bool IsCursorWithinDockBorder()
    {
        if (!DockBorder.IsLoaded ||
            !DockBorder.IsVisible ||
            DockBorder.ActualWidth <= 0 ||
            DockBorder.ActualHeight <= 0 ||
            PresentationSource.FromVisual(DockBorder) is not HwndSource ||
            !Win32Native.GetCursorPos(out Win32Native.POINT cursor))
        {
            return false;
        }

        Point topLeft = DockBorder.PointToScreen(new Point(0, 0));
        Point bottomRight = DockBorder.PointToScreen(
            new Point(DockBorder.ActualWidth, DockBorder.ActualHeight));

        return cursor.X >= topLeft.X &&
               cursor.X < bottomRight.X &&
               cursor.Y >= topLeft.Y &&
               cursor.Y < bottomRight.Y;
    }

    private void TaskManagerMenuItem_Click(object sender, RoutedEventArgs e)
    {
        ActivateTaskManagerOrLaunch();
    }

    private void LockDockMenuItem_Click(object sender, RoutedEventArgs e)
    {
        _settings.LockDock = LockDockMenuItem.IsChecked;
        _saveSettings();
    }

    private void DockSettingsMenuItem_Click(object sender, RoutedEventArgs e)
        => _openSettingsAction.Invoke();

    private void UpdateClock()
    {
        DateTime now = DateTime.Now;
        ClockTimeText.Text = now.ToString(_settings.Use24HourClock ? "HH:mm" : "h:mm");
        ClockAmPmText.Text = now.ToString("tt", CultureInfo.CurrentCulture);
        ClockAmPmText.Visibility = _settings.Use24HourClock ? Visibility.Collapsed : Visibility.Visible;
        ClockDateText.Text = now.ToString("dd/MM/yyyy");
    }

    private void UpdateBatteryStatus()
    {
        if (!Win32Native.GetSystemPowerStatus(out Win32Native.SYSTEM_POWER_STATUS status) ||
            status.BatteryLifePercent == byte.MaxValue ||
            (status.BatteryFlag & 0x80) != 0)
        {
            BatteryStatusButton.ToolTip = "Estado de batería no disponible";
            BatteryFill.Width = 0;
            BatteryFill.Fill = BatteryNormalBrush;
            BatteryChargingIcon.Visibility = Visibility.Collapsed;
            BatteryPercentText.Text = "--%";
            BatteryPowerStateText.Text = "Estado de batería no disponible";
            return;
        }

        int percent = Math.Clamp((int)status.BatteryLifePercent, 0, 100);
        bool isCharging = status.ACLineStatus == 1;
        bool isLow = percent <= 20 && status.ACLineStatus == 0;
        string powerState = status.ACLineStatus switch
        {
            0 => "En batería",
            1 => "Cargando",
            _ => "Estado de alimentación desconocido"
        };
        BatteryFill.Width = 15 * percent / 100d;
        BatteryFill.Fill = isCharging
            ? BatteryChargingBrush
            : isLow
                ? BatteryLowBrush
                : BatteryNormalBrush;
        BatteryChargingIcon.Visibility = isCharging ? Visibility.Visible : Visibility.Collapsed;
        BatteryStatusButton.ToolTip = $"Batería: {percent}% · {powerState}";
        BatteryPercentText.Text = $"{percent}%";
        BatteryPowerStateText.Text = status.ACLineStatus switch
        {
            0 => "En batería",
            1 => "Conectado y cargando",
            _ => "Estado de alimentación desconocido"
        };
    }

    private async Task RefreshNetworkStatusAsync()
    {
        if (_isRefreshingNetwork || _isClosed)
        {
            return;
        }

        _isRefreshingNetwork = true;
        int refreshVersion = ++_networkRefreshVersion;
        try
        {
            (int exitCode, string output, string error) =
                await RunNetshCommandAsync("wlan", "show", "interfaces");
            if (_isClosed || refreshVersion != _networkRefreshVersion)
            {
                return;
            }

            if (exitCode != 0)
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(error) ? "netsh no pudo consultar las interfaces WLAN." : error.Trim());
            }

            (bool connected, string ssid) = ParseWirelessNetworkStatus(output);
            SetNetworkStatus(connected, ssid);
        }
        catch (Exception exception) when (
            exception is IOException or InvalidOperationException or TimeoutException or Win32Exception)
        {
            if (_isClosed || refreshVersion != _networkRefreshVersion)
            {
                return;
            }

            NetworkStatusText.Text = "No se pudo consultar la red Wi-Fi.";
            WifiStatusButton.ToolTip = $"Estado de Wi-Fi no disponible: {exception.Message}";
            WifiStatusText.Text = "\uF384";
            DisconnectWifiButton.IsEnabled = false;
        }
        finally
        {
            _isRefreshingNetwork = false;
        }
    }

    private void SetNetworkStatus(bool connected, string ssid)
    {
        string networkName = connected && !string.IsNullOrWhiteSpace(ssid)
            ? ssid
            : "Sin conexión Wi-Fi";
        string activeSsid = connected ? ssid : string.Empty;
        if (!string.Equals(_connectedWifiSsid, activeSsid, StringComparison.OrdinalIgnoreCase))
        {
            _connectedWifiIsSecure = null;
        }

        _connectedWifiSsid = activeSsid;
        WifiStatusText.Text = connected ? "\uE701" : "\uF384";
        WifiStatusText.Foreground = connected
            ? new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD8))
            : new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF));
        WifiStatusButton.ToolTip = connected
            ? $"Wi-Fi: {networkName}"
            : "Wi-Fi: Sin conexión";
        ConnectedWifiNameText.Text = networkName;
        NetworkStatusText.Text = connected
            ? _connectedWifiIsSecure switch
            {
                true => "Conectada, segura",
                false => "Conectada, red abierta",
                _ => "Conectada"
            }
            : "Conéctate a una red disponible";
        DisconnectWifiButton.IsEnabled = connected;
    }

    private async Task RefreshAvailableNetworksAsync()
    {
        if (_isRefreshingAvailableNetworks || _isClosed)
        {
            return;
        }

        _isRefreshingAvailableNetworks = true;
        _availableWifiNetworks.Clear();
        AvailableNetworksEmptyText.Text = "Buscando redes disponibles...";
        AvailableNetworksEmptyText.Visibility = Visibility.Visible;
        try
        {
            try
            {
                (int statusExitCode, string statusOutput, string statusError) = await Task.Run(
                    async () => await RunNetshCommandAsync("wlan", "show", "interfaces"));
                if (statusExitCode == 0)
                {
                    (bool connected, string ssid) = ParseWirelessNetworkStatus(statusOutput);
                    SetNetworkStatus(connected, ssid);
                }
                else if (!string.IsNullOrWhiteSpace(statusError))
                {
                    WifiStatusButton.ToolTip = $"Estado de Wi-Fi no disponible: {statusError.Trim()}";
                }
            }
            catch (Exception exception) when (
                exception is IOException or InvalidOperationException or TimeoutException or Win32Exception)
            {
                WifiStatusButton.ToolTip = $"Estado de Wi-Fi no disponible: {exception.Message}";
            }

            if (_isClosed)
            {
                return;
            }

            (int exitCode, string output, string error) = await Task.Run(
                async () => await RunNetshCommandAsync("wlan", "show", "networks", "mode=bssid"));
            if (_isClosed)
            {
                return;
            }

            if (exitCode != 0)
            {
                throw new InvalidOperationException(
                    string.IsNullOrWhiteSpace(error) ? "netsh no pudo consultar las redes WLAN." : error.Trim());
            }

            List<WifiNetworkItem> networks = ParseAvailableWirelessNetworks(output);
            WifiNetworkItem? connectedNetwork = networks.FirstOrDefault(network =>
                string.Equals(network.Name, _connectedWifiSsid, StringComparison.OrdinalIgnoreCase));
            _connectedWifiIsSecure = connectedNetwork?.IsSecure;

            foreach (WifiNetworkItem network in networks)
            {
                if (!string.Equals(network.Name, _connectedWifiSsid, StringComparison.OrdinalIgnoreCase))
                {
                    _availableWifiNetworks.Add(network);
                }
            }

            NetworkStatusText.Text = string.IsNullOrWhiteSpace(_connectedWifiSsid)
                ? "Conéctate a una red disponible"
                : _connectedWifiIsSecure == true
                    ? "Conectada, segura"
                    : _connectedWifiIsSecure == false
                        ? "Conectada, red abierta"
                        : "Conectada";
            AvailableNetworksEmptyText.Visibility = _availableWifiNetworks.Count == 0
                ? Visibility.Visible
                : Visibility.Collapsed;
            if (_availableWifiNetworks.Count == 0)
            {
                AvailableNetworksEmptyText.Text = "No se encontraron otras redes disponibles.";
            }
        }
        catch (Exception exception) when (
            exception is IOException or InvalidOperationException or TimeoutException or Win32Exception)
        {
            if (_isClosed)
            {
                return;
            }

            AvailableNetworksEmptyText.Text = "No se pudieron consultar las redes Wi-Fi.";
            AvailableNetworksEmptyText.Visibility = Visibility.Visible;
            WifiStatusButton.ToolTip = $"No se pudieron consultar las redes Wi-Fi: {exception.Message}";
        }
        finally
        {
            _isRefreshingAvailableNetworks = false;
        }
    }

    private static List<WifiNetworkItem> ParseAvailableWirelessNetworks(string output)
    {
        var networks = new List<WifiNetworkItem>();
        string? name = null;
        string authentication = string.Empty;
        string encryption = string.Empty;
        int signal = 0;

        void AddCurrentNetwork()
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                return;
            }

            bool openNetwork =
                authentication.Contains("open", StringComparison.OrdinalIgnoreCase) ||
                authentication.Contains("abiert", StringComparison.OrdinalIgnoreCase) ||
                encryption.Contains("none", StringComparison.OrdinalIgnoreCase) ||
                encryption.Contains("ningun", StringComparison.OrdinalIgnoreCase);
            bool isSecure = !openNetwork &&
                (!string.IsNullOrWhiteSpace(authentication) || !string.IsNullOrWhiteSpace(encryption));
            networks.Add(new WifiNetworkItem(name, signal, isSecure));
        }

        foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = line.IndexOf(':');
            if (separator < 0)
            {
                continue;
            }

            string key = line[..separator].Trim();
            string value = line[(separator + 1)..].Trim();
            if (key.StartsWith("SSID ", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(key.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out _))
            {
                AddCurrentNetwork();
                name = value;
                authentication = string.Empty;
                encryption = string.Empty;
                signal = 0;
            }
            else if (name != null &&
                     (key.Contains("auth", StringComparison.OrdinalIgnoreCase) ||
                      key.Contains("autentic", StringComparison.OrdinalIgnoreCase)))
            {
                authentication = value;
            }
            else if (name != null &&
                     (key.Contains("encrypt", StringComparison.OrdinalIgnoreCase) ||
                      key.Contains("cifrad", StringComparison.OrdinalIgnoreCase)))
            {
                encryption = value;
            }
            else if (name != null &&
                     (key.Contains("signal", StringComparison.OrdinalIgnoreCase) ||
                      key.Contains("señal", StringComparison.OrdinalIgnoreCase) ||
                      key.Contains("senal", StringComparison.OrdinalIgnoreCase)) &&
                     int.TryParse(value.TrimEnd('%'), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedSignal))
            {
                signal = Math.Max(signal, parsedSignal);
            }
        }

        AddCurrentNetwork();
        return networks
            .GroupBy(network => network.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => new WifiNetworkItem(
                group.First().Name,
                group.Max(network => network.Signal),
                group.Any(network => network.IsSecure)))
            .ToList();
    }

    private static (bool Connected, string Ssid) ParseWirelessNetworkStatus(string output)
    {
        foreach (string line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            int separator = line.IndexOf(':');
            if (separator < 0)
            {
                continue;
            }

            string key = line[..separator].Trim();
            string value = line[(separator + 1)..].Trim();
            if (key.Equals("SSID", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(value))
            {
                return (true, value);
            }
        }

        return (false, string.Empty);
    }

    private static async Task<(int ExitCode, string Output, string Error)> RunNetshCommandAsync(
        params string[] arguments)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo("netsh.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            }
        };
        foreach (string argument in arguments)
        {
            process.StartInfo.ArgumentList.Add(argument);
        }

        if (!process.Start())
        {
            throw new InvalidOperationException("No se pudo iniciar netsh.");
        }

        Task<string> outputTask = process.StandardOutput.ReadToEndAsync();
        Task<string> errorTask = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            await process.WaitForExitAsync();
            throw;
        }

        return (process.ExitCode, await outputTask, await errorTask);
    }

    private void TaskViewButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshDockItems();
        RunningAppsPopup.IsOpen = !RunningAppsPopup.IsOpen;
        if (RunningAppsPopup.IsOpen)
        {
            _autoHideTimer.Stop();
        }
        else
        {
            UpdateFloatingPanelAutoHide();
        }
    }

    private void RunningAppsPopup_Closed(object? sender, EventArgs e)
    {
        UpdateFloatingPanelAutoHide();
    }

    private void RunningAppActivate_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: DockAppItem item })
        {
            return;
        }

        if (IsTaskManagerItem(item))
        {
            ActivateTaskManagerOrLaunch();
            RunningAppsPopup.IsOpen = false;
            return;
        }

        if (item.Handle == IntPtr.Zero || !Win32Native.IsWindow(item.Handle))
        {
            return;
        }

        if (Win32Native.IsIconic(item.Handle))
        {
            Win32Native.ShowWindow(item.Handle, Win32Native.SW_RESTORE);
        }

        Win32Native.SetForegroundWindow(item.Handle);
        RunningAppsPopup.IsOpen = false;
    }

    private void RunningAppClose_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: DockAppItem item } &&
            item.Handle != IntPtr.Zero &&
            Win32Native.IsWindow(item.Handle))
        {
            Win32Native.PostMessage(item.Handle, Win32Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }

        RunningAppsPopup.IsOpen = false;
    }

    private void WifiButton_Click(object sender, RoutedEventArgs e)
    {
        NetworkPopup.IsOpen = !NetworkPopup.IsOpen;
        if (NetworkPopup.IsOpen)
        {
            RunningAppsPopup.IsOpen = false;
            PowerPopup.IsOpen = false;
            _autoHideTimer.Stop();
            _ = RefreshAvailableNetworksAsync();
        }
        else
        {
            UpdateFloatingPanelAutoHide();
        }
    }

    private void NetworkPopup_Closed(object? sender, EventArgs e) => UpdateFloatingPanelAutoHide();

    private void DisconnectWifiButton_Click(object sender, RoutedEventArgs e)
    {
        _ = DisconnectWifiAsync();
    }

    private async Task DisconnectWifiAsync()
    {
        DisconnectWifiButton.IsEnabled = false;
        NetworkStatusText.Text = "Desconectando...";
        try
        {
            (int exitCode, string output, string error) = await RunNetshCommandAsync("wlan", "disconnect");
            if (exitCode != 0)
            {
                string detail = string.IsNullOrWhiteSpace(error) ? output.Trim() : error.Trim();
                NetworkStatusText.Text = "No se pudo desconectar.";
                MessageBox.Show(this,
                    string.IsNullOrWhiteSpace(detail) ? "Windows no pudo desconectar la red Wi-Fi." : detail,
                    "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _networkRefreshVersion++;
            SetNetworkStatus(false, string.Empty);
        }
        catch (Exception exception) when (
            exception is IOException or InvalidOperationException or TimeoutException or Win32Exception)
        {
            NetworkStatusText.Text = "No se pudo desconectar.";
            WifiStatusButton.ToolTip = $"No se pudo desconectar de la red Wi-Fi: {exception.Message}";
            MessageBox.Show(this, exception.Message, "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void WifiPropertiesButton_Click(object sender, RoutedEventArgs e)
        => OpenSettingsPage("ms-settings:network-wifi");

    private void NetworkSettingsButton_Click(object sender, RoutedEventArgs e)
        => OpenSettingsPage("ms-settings:network");

    private void WifiQuickButton_Click(object sender, RoutedEventArgs e)
        => OpenSettingsPage("ms-settings:network-wifi");

    private void AirplaneQuickButton_Click(object sender, RoutedEventArgs e)
        => OpenSettingsPage("ms-settings:network-airplanemode");

    private void HotspotQuickButton_Click(object sender, RoutedEventArgs e)
        => OpenSettingsPage("ms-settings:network-mobilehotspot");

    private void NativeNetworksButton_Click(object sender, RoutedEventArgs e)
        => OpenNativeNetworksPanel();

    private bool OpenNativeNetworksPanel()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "ms-availablenetworks:")
            {
                UseShellExecute = true
            });
            return true;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, $"No se pudo abrir el panel de redes de Windows.\n{exception.Message}",
                "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private async void ConnectWifiNetwork_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: WifiNetworkItem network })
        {
            return;
        }

        NetworkStatusText.Text = $"Conectando a {network.Name}...";
        try
        {
            (int exitCode, string output, string error) = await RunNetshCommandAsync(
                "wlan", "connect", $"name=\"{network.Name.Replace("\"", "\\\"")}\"");
            if (exitCode == 0)
            {
                await Task.Delay(900);
                await RefreshNetworkStatusAsync();
                return;
            }

            string detail = string.IsNullOrWhiteSpace(error) ? output.Trim() : error.Trim();
            NetworkStatusText.Text = $"Abre Windows para conectarte a {network.Name}.";
            if (!OpenNativeNetworksPanel() && !string.IsNullOrWhiteSpace(detail))
            {
                WifiStatusButton.ToolTip = detail;
            }
        }
        catch (Exception exception) when (
            exception is IOException or InvalidOperationException or TimeoutException or Win32Exception)
        {
            NetworkStatusText.Text = $"Abre Windows para conectarte a {network.Name}.";
            if (!OpenNativeNetworksPanel())
            {
                WifiStatusButton.ToolTip = exception.Message;
            }
        }
    }

    private void BatteryButton_Click(object sender, RoutedEventArgs e)
    {
        UpdateBatteryStatus();
        PowerPopup.IsOpen = !PowerPopup.IsOpen;
        if (PowerPopup.IsOpen)
        {
            _autoHideTimer.Stop();
            SelectActivePowerPlan();
        }
        else
        {
            UpdateFloatingPanelAutoHide();
        }
    }

    private void PowerPopup_Closed(object? sender, EventArgs e) => UpdateFloatingPanelAutoHide();

    private void SelectActivePowerPlan()
    {
        _isInitializingPowerPlan = true;
        try
        {
            using Process? process = Process.Start(new ProcessStartInfo("powercfg.exe", "/getactivescheme")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            });
            if (process == null)
            {
                PowerPlanStatusText.Text = "No se pudo consultar el plan de energía.";
                return;
            }

            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            RadioButton[] plans = [PowerSaverRadio, BalancedRadio, HighPerformanceRadio];
            RadioButton? activePlan = plans.FirstOrDefault(plan =>
                plan.Tag is string guid && output.Contains(guid, StringComparison.OrdinalIgnoreCase));
            if (activePlan != null)
            {
                activePlan.IsChecked = true;
                PowerPlanStatusText.Text = "Plan de energía actual";
            }
            else
            {
                PowerPlanStatusText.Text = "Selecciona un plan de energía.";
            }
        }
        catch (Win32Exception)
        {
            PowerPlanStatusText.Text = "Abre Opciones de energía para cambiar el plan.";
        }
        catch (InvalidOperationException)
        {
            PowerPlanStatusText.Text = "Abre Opciones de energía para cambiar el plan.";
        }
        finally
        {
            _isInitializingPowerPlan = false;
        }
    }

    private void PowerPlanRadio_Checked(object sender, RoutedEventArgs e)
    {
        if (_isInitializingPowerPlan || !PowerPopup.IsOpen ||
            sender is not RadioButton { Tag: string planGuid })
        {
            return;
        }

        try
        {
            using Process? process = Process.Start(new ProcessStartInfo("powercfg.exe", $"/setactive {planGuid}")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            });
            if (process == null)
            {
                OpenSettingsPage("ms-settings:powersleep");
                return;
            }

            process.WaitForExit();
            if (process.ExitCode == 0)
            {
                PowerPlanStatusText.Text = "Plan de energía actualizado";
            }
            else
            {
                PowerPlanStatusText.Text = "No se pudo aplicar; se abren Opciones de energía.";
                OpenSettingsPage("ms-settings:powersleep");
            }
        }
        catch (Win32Exception)
        {
            PowerPlanStatusText.Text = "No se pudo aplicar; se abren Opciones de energía.";
            OpenSettingsPage("ms-settings:powersleep");
        }
        catch (InvalidOperationException)
        {
            PowerPlanStatusText.Text = "No se pudo aplicar; se abren Opciones de energía.";
            OpenSettingsPage("ms-settings:powersleep");
        }
    }

    private void NotificationsButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleControlPanel();
    }

    private void OpenSettingsPage(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch (Win32Exception ex)
        {
            MessageBox.Show(this, $"No se pudo abrir la página solicitada.\n{ex.Message}",
                "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch (InvalidOperationException ex)
        {
            MessageBox.Show(this, $"No se pudo abrir la página solicitada.\n{ex.Message}",
                "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RefreshDockItems(bool forceUiUpdate = false)
    {
        if (_isRefreshing || _isClosed)
        {
            return;
        }

        _isRefreshing = true;
        try
        {
            bool pinnedItemsChanged = _pinnedDirty;
            if (_pinnedDirty)
            {
                _pinnedDirty = false;
                _pinnedEntries = _pinnedAppsService.LoadPinnedApps();
                SyncPinnedItems();
                RefreshStartMenuApps();
            }

            List<RunningWindowInfo> openWindows = await Task.Run(EnumerateOpenWindows);
            bool windowSnapshotChanged = !_hasWindowSnapshot ||
                                         !HasSameWindowSnapshot(openWindows);
            if (!_isClosed && (forceUiUpdate || pinnedItemsChanged || windowSnapshotChanged))
            {
                _lastWindowTitles = openWindows.ToDictionary(window => window.Handle, window => window.Title);
                _hasWindowSnapshot = true;
                UpdateDockItems(openWindows);
            }
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private bool HasSameWindowSnapshot(IReadOnlyCollection<RunningWindowInfo> openWindows)
    {
        if (_lastWindowTitles.Count != openWindows.Count)
        {
            return false;
        }

        foreach (RunningWindowInfo window in openWindows)
        {
            if (!_lastWindowTitles.TryGetValue(window.Handle, out string? previousTitle) ||
                !string.Equals(previousTitle, window.Title, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void UpdateDockItems(List<RunningWindowInfo> openWindows)
    {
        var activeHandles = new HashSet<IntPtr>();
        var claimedWindowHandles = new HashSet<IntPtr>();

        foreach (RunningWindowInfo win in openWindows)
        {
            activeHandles.Add(win.Handle);
        }

        // 1. Actualizar estado de las apps ancladas y evitar duplicados con ventanas abiertas
        foreach (DockAppItem item in _apps)
        {
            if (!item.IsPinned)
            {
                continue;
            }

            List<RunningWindowInfo> matches = FindMatchingWindows(item, openWindows, claimedWindowHandles);
            if (matches.Count > 0)
            {
                item.Handles = matches.Select(win => win.Handle).ToArray();
                item.WindowTitle = matches[0].Title;
                item.IsRunning = true;
            }
            else
            {
                item.Handles = [];
                item.WindowTitle = string.Empty;
                item.IsRunning = false;
            }
        }

        // 2. Eliminar ventanas no ancladas que ya se cerraron o ahora coinciden con una anclada
        for (int i = _apps.Count - 1; i >= 0; i--)
        {
            DockAppItem item = _apps[i];
            if (!item.IsPinned && (!activeHandles.Contains(item.Handle) || claimedWindowHandles.Contains(item.Handle)))
            {
                _apps.RemoveAt(i);
            }
        }

        // Agregar o actualizar ventanas abiertas que no estén ancladas.
        foreach (RunningWindowInfo win in openWindows)
        {
            if (claimedWindowHandles.Contains(win.Handle))
            {
                continue;
            }

            DockAppItem? existing = null;
            foreach (DockAppItem item in _apps)
            {
                if (!item.IsPinned && item.Handle == win.Handle)
                {
                    existing = item;
                    break;
                }
            }

            if (existing != null)
            {
                existing.Name = win.Title;
                existing.WindowTitle = win.Title;
                existing.Icon = win.Icon;
                existing.IsRunning = true;
                existing.Handles = [win.Handle];
                continue;
            }

            _apps.Add(new DockAppItem
            {
                IsPinned = false,
                Handle = win.Handle,
                Name = win.Title,
                WindowTitle = win.Title,
                ExecutablePath = win.ExecutablePath,
                ProcessName = win.ProcessName,
                Icon = win.Icon,
                Handles = [win.Handle],
                IsRunning = true
            });
        }

        UpdateRunningWindowItems(openWindows);
        ApplySavedAppOrder();
    }

    private void UpdateRunningWindowItems(List<RunningWindowInfo> openWindows)
    {
        var activeHandles = openWindows.Select(win => win.Handle).ToHashSet();
        for (int i = _runningWindows.Count - 1; i >= 0; i--)
        {
            if (!activeHandles.Contains(_runningWindows[i].Handle))
            {
                _runningWindows.RemoveAt(i);
            }
        }

        foreach (RunningWindowInfo win in openWindows)
        {
            DockAppItem? item = _runningWindows.FirstOrDefault(candidate => candidate.Handle == win.Handle);
            if (item == null)
            {
                _runningWindows.Add(new DockAppItem
                {
                    Handle = win.Handle,
                    Handles = [win.Handle],
                    Name = win.Title,
                    ExecutablePath = win.ExecutablePath,
                    ProcessName = win.ProcessName,
                    Icon = win.Icon,
                    IsRunning = true
                });
            }
            else
            {
                item.Name = win.Title;
                item.Icon = win.Icon;
            }
        }

        RunningAppsEmptyText.Visibility = _runningWindows.Count == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void SyncPinnedItems()
    {
        var desiredPaths = new HashSet<string>(
            _pinnedEntries.Select(p => p.ShortcutPath),
            StringComparer.OrdinalIgnoreCase);

        // Quitar anclados que ya no existen en la carpeta
        for (int i = _apps.Count - 1; i >= 0; i--)
        {
            if (_apps[i].IsPinned && !desiredPaths.Contains(_apps[i].ShortcutPath))
            {
                _apps.RemoveAt(i);
            }
        }

        // Insertar/actualizar anclados al inicio manteniendo su orden
        int insertIndex = 0;
        foreach (PinnedAppEntry entry in _pinnedEntries)
        {
            DockAppItem? existing = null;
            foreach (DockAppItem item in _apps)
            {
                if (item.IsPinned && item.ShortcutPath.Equals(entry.ShortcutPath, StringComparison.OrdinalIgnoreCase))
                {
                    existing = item;
                    break;
                }
            }

            if (existing != null)
            {
                existing.Name = entry.DisplayName;
                if (entry.Icon != null)
                {
                    existing.Icon = entry.Icon;
                }

                int currentIndex = _apps.IndexOf(existing);
                if (currentIndex != insertIndex)
                {
                    _apps.Move(currentIndex, insertIndex);
                }
            }
            else
            {
                _apps.Insert(insertIndex, new DockAppItem
                {
                    IsPinned = true,
                    ShortcutPath = entry.ShortcutPath,
                    ExecutablePath = entry.TargetPath,
                    ProcessName = entry.ProcessName,
                    Arguments = entry.Arguments,
                    IsFileExplorer = entry.IsFileExplorer,
                    Name = entry.DisplayName,
                    Icon = entry.Icon,
                    IsRunning = false,
                    Handle = IntPtr.Zero
                });
            }

            insertIndex++;
        }
    }

    private void ApplySavedAppOrder()
    {
        if (_settings.DockAppOrder.Count == 0 || _apps.Count < 2)
        {
            return;
        }

        var savedPositions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < _settings.DockAppOrder.Count; i++)
        {
            savedPositions.TryAdd(_settings.DockAppOrder[i], i);
        }

        DockAppItem[] orderedItems = _apps
            .Select((item, index) => new
            {
                Item = item,
                CurrentIndex = index,
                SavedIndex = savedPositions.TryGetValue(item.OrderKey, out int savedIndex)
                    ? savedIndex
                    : int.MaxValue
            })
            .OrderBy(entry => entry.SavedIndex)
            .ThenBy(entry => entry.CurrentIndex)
            .Select(entry => entry.Item)
            .ToArray();

        for (int targetIndex = 0; targetIndex < orderedItems.Length; targetIndex++)
        {
            int currentIndex = _apps.IndexOf(orderedItems[targetIndex]);
            if (currentIndex != targetIndex)
            {
                _apps.Move(currentIndex, targetIndex);
            }
        }
    }

    private static List<RunningWindowInfo> FindMatchingWindows(
        DockAppItem pinned,
        List<RunningWindowInfo> openWindows,
        HashSet<IntPtr> alreadyClaimed)
    {
        var matches = new List<RunningWindowInfo>();
        foreach (RunningWindowInfo win in openWindows)
        {
            if (!alreadyClaimed.Contains(win.Handle) && MatchesPinnedApp(pinned, win))
            {
                alreadyClaimed.Add(win.Handle);
                matches.Add(win);
            }
        }

        return matches;
    }

    private static bool MatchesPinnedApp(DockAppItem pinned, RunningWindowInfo win)
    {
        // Caso especial: Explorador de archivos (CabinetWClass)
        if (pinned.IsFileExplorer)
        {
            return win.ClassName.Equals("CabinetWClass", StringComparison.OrdinalIgnoreCase);
        }

        string pinnedProcessName = NormalizeExecutableName(
            !string.IsNullOrEmpty(pinned.ProcessName) ? pinned.ProcessName : pinned.ExecutablePath);
        string windowProcessName = NormalizeExecutableName(
            !string.IsNullOrEmpty(win.ProcessName) ? win.ProcessName : win.ExecutablePath);

        if (!string.IsNullOrEmpty(pinnedProcessName) &&
            pinnedProcessName.Equals(windowProcessName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string pinnedPath = NormalizeExecutablePath(pinned.ExecutablePath);
        string windowPath = NormalizeExecutablePath(win.ExecutablePath);
        if (!string.IsNullOrEmpty(pinnedPath) &&
            pinnedPath.Equals(windowPath, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static string NormalizeExecutableName(string value)
        => string.IsNullOrWhiteSpace(value)
            ? string.Empty
            : Path.GetFileNameWithoutExtension(value.Trim()).ToLowerInvariant();

    private static string NormalizeExecutablePath(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        try
        {
            return Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        }
        catch (ArgumentException)
        {
            return value.Trim();
        }
        catch (NotSupportedException)
        {
            return value.Trim();
        }
        catch (PathTooLongException)
        {
            return value.Trim();
        }
    }

    private static string TryGetProcessName(uint pid)
    {
        try
        {
            using Process process = Process.GetProcessById((int)pid);
            return process.ProcessName;
        }
        catch (ArgumentException)
        {
            return string.Empty;
        }
        catch (Win32Exception)
        {
            return string.Empty;
        }
        catch (UnauthorizedAccessException)
        {
            return string.Empty;
        }
        catch (InvalidOperationException)
        {
            return string.Empty;
        }
    }

    private static bool IsProcessRunning(uint pid)
    {
        try
        {
            using Process process = Process.GetProcessById((int)pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
        catch (Win32Exception)
        {
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private List<RunningWindowInfo> EnumerateOpenWindows()
    {
        var discovered = new List<RunningWindowInfo>();
        var pidPathCache = new Dictionary<uint, string>();
        var classSb = new StringBuilder(128);

        Win32Native.EnumWindows((hWnd, _) =>
        {
            try
            {
                if (!Win32Native.IsWindow(hWnd) || !Win32Native.IsWindowVisible(hWnd))
                {
                    return true;
                }

                if (IsWindowCloaked(hWnd))
                {
                    return true;
                }

                int exStyle = Win32Native.GetWindowLong(hWnd, Win32Native.GWL_EXSTYLE);
                if ((exStyle & Win32Native.WS_EX_TOOLWINDOW) != 0 &&
                    (exStyle & Win32Native.WS_EX_APPWINDOW) == 0)
                {
                    return true;
                }

                int length = Win32Native.GetWindowTextLength(hWnd);
                if (length == 0)
                {
                    return true;
                }

                Win32Native.GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid == 0 || pid == _currentProcessId || !IsProcessRunning(pid))
                {
                    return true;
                }

                classSb.Clear();
                Win32Native.GetClassName(hWnd, classSb, classSb.Capacity);
                string className = classSb.ToString();
                if (ExcludedShellClasses.Contains(className))
                {
                    return true;
                }

                var titleSb = new StringBuilder(length + 1);
                Win32Native.GetWindowText(hWnd, titleSb, titleSb.Capacity);
                string title = titleSb.ToString().Trim();
                if (string.IsNullOrEmpty(title))
                {
                    return true;
                }

                if (!pidPathCache.TryGetValue(pid, out string? exePath))
                {
                    exePath = TryGetProcessExecutablePath(pid);
                    pidPathCache[pid] = exePath;
                }

                string procName = !string.IsNullOrEmpty(exePath)
                    ? Path.GetFileNameWithoutExtension(exePath)
                    : className.Equals("TaskManagerWindow", StringComparison.OrdinalIgnoreCase)
                        ? "taskmgr"
                        : TryGetProcessName(pid);

                string iconKey = !string.IsNullOrWhiteSpace(exePath)
                    ? NormalizeExecutablePath(exePath)
                    : !string.IsNullOrWhiteSpace(procName)
                        ? procName
                        : $"pid:{pid}";
                ImageSource? icon = GetCachedWindowIcon(iconKey, hWnd, exePath);

                if (Win32Native.IsWindow(hWnd) &&
                    Win32Native.IsWindowVisible(hWnd) &&
                    IsProcessRunning(pid))
                {
                    discovered.Add(new RunningWindowInfo(hWnd, title, className, pid, exePath, procName, icon));
                }
            }
            catch (Exception exception)
            {
                // Una excepción administrada no debe cruzar la frontera del callback nativo.
                App.LogException("Enumerating a window in EnumWindows", exception);
            }

            return true;
        }, IntPtr.Zero);

        return discovered;
    }

    private ImageSource? GetCachedWindowIcon(string cacheKey, IntPtr hWnd, string exePath)
    {
        lock (_windowIconCacheLock)
        {
            if (_windowIconCache.TryGetValue(cacheKey, out ImageSource? cachedIcon))
            {
                return cachedIcon;
            }

            if (_isClosed)
            {
                return null;
            }
        }

        ImageSource? icon = ExtractWindowIcon(hWnd, exePath);
        lock (_windowIconCacheLock)
        {
            if (_isClosed)
            {
                return icon;
            }

            if (_windowIconCache.TryGetValue(cacheKey, out ImageSource? cachedIcon))
            {
                return cachedIcon;
            }

            const int MaxCachedIcons = 512;
            if (_windowIconCache.Count >= MaxCachedIcons)
            {
                string oldestKey = _windowIconCacheOrder.Dequeue();
                _windowIconCache.Remove(oldestKey);
            }

            _windowIconCache[cacheKey] = icon;
            _windowIconCacheOrder.Enqueue(cacheKey);
        }

        return icon;
    }

    private static bool IsWindowCloaked(IntPtr hWnd)
    {
        return Win32Native.DwmGetWindowAttribute(hWnd, Win32Native.DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0
               && cloaked != 0;
    }

    private static string TryGetProcessExecutablePath(uint pid)
    {
        IntPtr hProcess = Win32Native.OpenProcess(Win32Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProcess == IntPtr.Zero)
        {
            return string.Empty;
        }

        try
        {
            var sb = new StringBuilder(520);
            uint size = (uint)sb.Capacity;
            if (Win32Native.QueryFullProcessImageName(hProcess, 0, sb, ref size))
            {
                return sb.ToString();
            }
        }
        catch (Win32Exception)
        {
            // El proceso puede estar elevado o terminar durante la consulta.
        }
        catch (UnauthorizedAccessException)
        {
            // El proceso puede estar elevado o protegido por Windows.
        }
        finally
        {
            Win32Native.CloseHandle(hProcess);
        }

        return string.Empty;
    }

    private static ImageSource? ExtractWindowIcon(IntPtr hWnd, string exePath)
    {
        IntPtr hIcon = Win32Native.SendMessage(hWnd, Win32Native.WM_GETICON, Win32Native.ICON_BIG, IntPtr.Zero);
        if (hIcon == IntPtr.Zero)
        {
            hIcon = Win32Native.SendMessage(hWnd, Win32Native.WM_GETICON, Win32Native.ICON_SMALL2, IntPtr.Zero);
        }
        if (hIcon == IntPtr.Zero)
        {
            hIcon = Win32Native.SendMessage(hWnd, Win32Native.WM_GETICON, Win32Native.ICON_SMALL, IntPtr.Zero);
        }
        if (hIcon == IntPtr.Zero)
        {
            hIcon = Win32Native.GetClassLongPtr(hWnd, Win32Native.GCL_HICON);
        }
        if (hIcon == IntPtr.Zero)
        {
            hIcon = Win32Native.GetClassLongPtr(hWnd, Win32Native.GCL_HICONSM);
        }

        if (hIcon != IntPtr.Zero)
        {
            IntPtr ownedIcon = Win32Native.CopyIcon(hIcon);
            if (ownedIcon != IntPtr.Zero)
            {
                try
                {
                    return CreateFrozenImageSource(ownedIcon);
                }
                finally
                {
                    Win32Native.DestroyIcon(ownedIcon);
                }
            }
        }

        if (!string.IsNullOrEmpty(exePath))
        {
            var shfi = new Win32Native.SHFILEINFO();
            IntPtr result = Win32Native.SHGetFileInfo(
                exePath,
                0,
                ref shfi,
                (uint)Marshal.SizeOf<Win32Native.SHFILEINFO>(),
                Win32Native.SHGFI_ICON | Win32Native.SHGFI_LARGEICON);

            if (shfi.hIcon != IntPtr.Zero)
            {
                try
                {
                    if (result == IntPtr.Zero)
                    {
                        return null;
                    }

                    return CreateFrozenImageSource(shfi.hIcon);
                }
                finally
                {
                    Win32Native.DestroyIcon(shfi.hIcon);
                }
            }
        }

        return null;
    }

    private static ImageSource? CreateFrozenImageSource(IntPtr hIcon)
    {
        try
        {
            BitmapSource src = Imaging.CreateBitmapSourceFromHIcon(
                hIcon,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        catch
        {
            return null;
        }
    }

    private void StartButton_Click(object sender, RoutedEventArgs e)
    {
        ToggleStartMenu();
    }

    private void DockAppOpen_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMenuAppItem(sender) is { } item)
        {
            if (IsTaskManagerItem(item))
            {
                ActivateTaskManagerOrLaunch();
                return;
            }

            LaunchDockApp(item, runAsAdministrator: false);
        }
    }

    private void DockAppRunAs_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMenuAppItem(sender) is { } item)
        {
            LaunchDockApp(item, runAsAdministrator: true);
        }
    }

    private void DockAppPin_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMenuAppItem(sender) is { } item)
        {
            ToggleDockAppPin(item);
        }
    }

    private void DockAppClose_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMenuAppItem(sender) is not { IsRunning: true } item)
        {
            return;
        }

        IntPtr handle = item.Handles.FirstOrDefault(candidate =>
            candidate != IntPtr.Zero && Win32Native.IsWindow(candidate));
        if (handle != IntPtr.Zero)
        {
            Win32Native.PostMessage(handle, Win32Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private void DockAppCloseAll_Click(object sender, RoutedEventArgs e)
    {
        if (GetContextMenuAppItem(sender) is not { IsRunning: true } item)
        {
            return;
        }

        foreach (IntPtr handle in item.Handles)
        {
            if (handle != IntPtr.Zero && Win32Native.IsWindow(handle))
            {
                Win32Native.PostMessage(handle, Win32Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            }
        }
    }

    private static DockAppItem? GetContextMenuAppItem(object sender)
        => sender is MenuItem { DataContext: DockAppItem item } ? item : null;

    private void LaunchDockApp(DockAppItem item, bool runAsAdministrator)
    {
        if (IsTaskManagerItem(item))
        {
            ActivateTaskManagerOrLaunch();
            return;
        }

        string launchPath = !string.IsNullOrWhiteSpace(item.ShortcutPath)
            ? item.ShortcutPath
            : item.ExecutablePath;
        if (string.IsNullOrWhiteSpace(launchPath))
        {
            MessageBox.Show(this, $"No se encontró una ruta de inicio para {item.ApplicationName}.",
                "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = launchPath,
                Arguments = string.IsNullOrWhiteSpace(item.ShortcutPath) ? item.Arguments : string.Empty,
                UseShellExecute = true
            };
            if (runAsAdministrator)
            {
                startInfo.Verb = "runas";
            }

            Process.Start(startInfo);
        }
        catch (Win32Exception exception) when (runAsAdministrator && exception.NativeErrorCode == 1223)
        {
            // La solicitud de elevación fue cancelada por el usuario.
        }
        catch (Exception exception) when (
            exception is Win32Exception or InvalidOperationException or IOException or ArgumentException)
        {
            string action = runAsAdministrator ? "ejecutar como administrador" : "abrir";
            MessageBox.Show(this, $"No se pudo {action} {item.ApplicationName}.\n{exception.Message}",
                "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static bool IsTaskManagerItem(DockAppItem item)
        => NormalizeExecutableName(item.ProcessName).Equals("taskmgr", StringComparison.OrdinalIgnoreCase) ||
           NormalizeExecutableName(item.ExecutablePath).Equals("taskmgr", StringComparison.OrdinalIgnoreCase) ||
           NormalizeExecutableName(item.ShortcutPath).Equals("taskmgr", StringComparison.OrdinalIgnoreCase) ||
           item.Name.Equals("Administrador de tareas", StringComparison.OrdinalIgnoreCase) ||
           item.Name.Equals("Task Manager", StringComparison.OrdinalIgnoreCase);

    private bool ActivateTaskManagerOrLaunch()
    {
        bool restoredAndFocused = false;
        var className = new StringBuilder(128);
        Win32Native.EnumWindows((hWnd, _) =>
        {
            if (!Win32Native.IsWindow(hWnd) || !Win32Native.IsWindowVisible(hWnd))
            {
                return true;
            }

            className.Clear();
            if (Win32Native.GetClassName(hWnd, className, className.Capacity) == 0 ||
                !className.ToString().Equals("TaskManagerWindow", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            Win32Native.ShowWindow(hWnd, Win32Native.SW_RESTORE);
            Win32Native.SetForegroundWindow(hWnd);
            restoredAndFocused = GetForegroundWindow() == hWnd && !Win32Native.IsIconic(hWnd);
            return false;
        }, IntPtr.Zero);

        if (restoredAndFocused)
        {
            return true;
        }

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "taskmgr.exe",
                UseShellExecute = true,
                Verb = "runas"
            });
            return true;
        }
        catch (Win32Exception exception) when (exception.NativeErrorCode == 1223)
        {
            return false;
        }
        catch (Exception exception) when (exception is Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, $"No se pudo abrir el Administrador de tareas.\n{exception.Message}",
                "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    private void ToggleDockAppPin(DockAppItem item)
    {
        try
        {
            if (item.IsPinned)
            {
                if (!string.IsNullOrWhiteSpace(item.ShortcutPath) && File.Exists(item.ShortcutPath))
                {
                    File.Delete(item.ShortcutPath);
                }

                string orderKey = $"pinned:{item.ShortcutPath}";
                _settings.DockAppOrder.RemoveAll(key =>
                    key.Equals(orderKey, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                if (string.IsNullOrWhiteSpace(item.ExecutablePath))
                {
                    MessageBox.Show(this, $"No se encontró una ruta de inicio para {item.ApplicationName}.",
                        "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                var app = new PinnedAppEntry(
                    item.ApplicationName,
                    item.ShortcutPath,
                    item.ExecutablePath,
                    item.Arguments,
                    item.ProcessName,
                    item.IsFileExplorer,
                    item.Icon);
                string? shortcutPath = _pinnedAppsService.PinApp(app);
                if (shortcutPath == null)
                {
                    MessageBox.Show(this, $"No se pudo anclar {item.ApplicationName} al Dock.",
                        "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                string orderKey = $"pinned:{shortcutPath}";
                if (!_settings.DockAppOrder.Contains(orderKey, StringComparer.OrdinalIgnoreCase))
                {
                    _settings.DockAppOrder.Add(orderKey);
                }
            }

            _pinnedEntries = _pinnedAppsService.LoadPinnedApps();
            _pinnedDirty = false;
            SyncPinnedItems();
            ApplySavedAppOrder();
            _saveSettings();
            RefreshDockItems(forceUiUpdate: true);
            RefreshStartMenuApps();
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or Win32Exception)
        {
            string action = item.IsPinned ? "desanclar" : "anclar";
            MessageBox.Show(this, $"No se pudo {action} {item.ApplicationName} al Dock.\n{exception.Message}",
                "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void AppButton_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressNextAppClick)
        {
            _suppressNextAppClick = false;
            return;
        }

        if (sender is not FrameworkElement { Tag: DockAppItem item })
        {
            return;
        }

        if (IsTaskManagerItem(item))
        {
            ActivateTaskManagerOrLaunch();
            return;
        }

        // Si la app tiene ventana abierta, traerla al frente
        if (item.IsRunning)
        {
            foreach (IntPtr handle in item.Handles)
            {
                if (handle == IntPtr.Zero || !Win32Native.IsWindow(handle))
                {
                    continue;
                }

                if (Win32Native.IsIconic(handle))
                {
                    Win32Native.ShowWindow(handle, Win32Native.SW_RESTORE);
                }

                Win32Native.SetForegroundWindow(handle);
                return;
            }
        }

        // Si la ventana ya se cerró, actualizar estado
        if (item.IsRunning)
        {
            if (item.IsPinned)
            {
                item.IsRunning = false;
                item.Handle = IntPtr.Zero;
            }
            else
            {
                _apps.Remove(item);
                return;
            }
        }

        // Si es una app anclada cerrada, ejecutarla
        string launchPath = !string.IsNullOrEmpty(item.ShortcutPath)
            ? item.ShortcutPath
            : item.ExecutablePath;

        if (!string.IsNullOrEmpty(launchPath))
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = launchPath,
                    UseShellExecute = true
                });
            }
            catch
            {
                // Ignorar si el acceso directo ya no es válido
            }
        }
    }

    private void AppButton_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _suppressNextAppClick = false;
        if (_settings.LockDock)
        {
            _draggedItem = null;
            return;
        }

        if (sender is FrameworkElement { Tag: DockAppItem item } button)
        {
            _draggedItem = item;
            _dragStartPoint = e.GetPosition(button);
        }
    }

    private void AppButton_PreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        _draggedItem = null;
    }

    private void AppButton_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_settings.LockDock ||
            e.LeftButton != MouseButtonState.Pressed ||
            _draggedItem is not { } item ||
            sender is not FrameworkElement button)
        {
            return;
        }

        Point currentPosition = e.GetPosition(button);
        if (Math.Abs(currentPosition.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance)
        {
            return;
        }

        _autoHideTimer.Stop();
        _isDragging = true;
        try
        {
            DragDrop.DoDragDrop(button, item, DragDropEffects.Move);
            _suppressNextAppClick = true;
            e.Handled = true;
        }
        finally
        {
            _isDragging = false;
            _draggedItem = null;
        }
    }

    private void AppButton_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_settings.LockDock && e.Data.GetDataPresent(typeof(DockAppItem))
            ? DragDropEffects.Move
            : DragDropEffects.None;
        e.Handled = true;
    }

    private void AppButton_Drop(object sender, DragEventArgs e)
    {
        if (_settings.LockDock ||
            e.Data.GetData(typeof(DockAppItem)) is not DockAppItem dragged ||
            sender is not FrameworkElement { Tag: DockAppItem target })
        {
            return;
        }

        int sourceIndex = _apps.IndexOf(dragged);
        int targetIndex = _apps.IndexOf(target);
        if (sourceIndex >= 0 && targetIndex >= 0 && sourceIndex != targetIndex)
        {
            _apps.Move(sourceIndex, targetIndex);
            _settings.DockAppOrder = _apps.Select(item => item.OrderKey).ToList();
            _saveSettings();
        }

        e.Handled = true;
    }

    private void SettingsButton_Click(object sender, RoutedEventArgs e)
    {
        _openSettingsAction.Invoke();
    }

    private void ClockPanel_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            ToggleControlPanel();
            e.Handled = true;
        }
    }

    private static ScaleTransform GetMutableScaleTransform(UIElement element)
    {
        if (element.RenderTransform is ScaleTransform existing && !existing.IsFrozen)
        {
            return existing;
        }

        var fresh = new ScaleTransform(1.0, 1.0);
        element.RenderTransform = fresh;
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        return fresh;
    }

    private void AnimatedElement_MouseEnter(object sender, MouseEventArgs e)
    {
        if (sender is not UIElement element)
        {
            return;
        }

        if (_animateHover)
        {
            AnimateScale(GetMutableScaleTransform(element), 1.18, 120);
        }

        if (element is FrameworkElement { Tag: DockAppItem item } button)
        {
            StartWindowPreview(button, item);
        }
    }

    private void AnimatedElement_MouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is not UIElement element)
        {
            return;
        }

        if (_animateHover)
        {
            AnimateScale(GetMutableScaleTransform(element), 1.0, 120);
        }

        if (ReferenceEquals(sender, _previewTargetButton) && _windowPreviewPopup != null)
        {
            _previewHideTimer.Stop();
            _previewHideTimer.Start();
        }
    }

    private void StartWindowPreview(FrameworkElement button, DockAppItem item)
    {
        if (!_settings.EnableWindowPreviews || !item.IsRunning || _isDragging)
        {
            return;
        }

        if (ReferenceEquals(_previewTargetButton, button) && _windowPreviewPopup?.IsVisible == true)
        {
            _previewHideTimer.Stop();
            _windowPreviewPopup.CancelHideAnimation();
            return;
        }

        IntPtr handle = item.Handles.FirstOrDefault(candidate =>
            candidate != IntPtr.Zero && Win32Native.IsWindow(candidate));
        if (handle == IntPtr.Zero)
        {
            return;
        }

        _previewShowTimer.Stop();
        _previewHideTimer.Stop();
        if (!ReferenceEquals(_previewTargetButton, button))
        {
            WindowPreviewPopup? previousPopup = _windowPreviewPopup;
            _windowPreviewPopup = null;
            ClearPreviewTarget();
            previousPopup?.HidePreview();
        }

        _previewTargetButton = button as Button;
        _previewTargetItem = item;
        _previewTargetHandle = handle;
        if (_previewTargetButton != null)
        {
            _previewTooltipWasEnabled = ToolTipService.GetIsEnabled(_previewTargetButton);
            ToolTipService.SetIsEnabled(_previewTargetButton, false);
            _previewShowTimer.Start();
        }
    }

    private void WindowPreviewShowTimer_Tick(object? sender, EventArgs e)
    {
        _previewShowTimer.Stop();
        if (!_settings.EnableWindowPreviews ||
            _previewTargetButton is not { IsMouseOver: true } button ||
            _previewTargetItem is not { IsRunning: true } item ||
            _previewTargetHandle == IntPtr.Zero ||
            !Win32Native.IsWindow(_previewTargetHandle))
        {
            ClearPreviewTarget();
            RestartAutoHideCountdown();
            return;
        }

        var popup = new WindowPreviewPopup(
            _previewTargetHandle,
            item.WindowTitle,
            item.Icon,
            _settings.WindowPreviewWidth,
            handle => ActivatePreviewWindow(handle, item),
            () => RefreshDockItems());
        popup.ApplyBorderSettings(_settings);
        popup.MouseEnter += WindowPreviewPopup_MouseEnter;
        popup.MouseLeave += WindowPreviewPopup_MouseLeave;
        popup.Closed += WindowPreviewPopup_Closed;
        _windowPreviewPopup = popup;

        if (!popup.ShowPreview())
        {
            popup.Close();
            return;
        }

        PositionWindowPreview(button, popup);
        ResetAutoHideCountdown();
    }

    private void WindowPreviewHideTimer_Tick(object? sender, EventArgs e)
    {
        _previewHideTimer.Stop();
        if (_windowPreviewPopup?.IsMouseOver == true ||
            _previewTargetButton?.IsMouseOver == true)
        {
            return;
        }

        HideWindowPreview();
    }

    private void WindowPreviewPopup_MouseEnter(object sender, MouseEventArgs e)
    {
        _previewHideTimer.Stop();
    }

    private void WindowPreviewPopup_MouseLeave(object sender, MouseEventArgs e)
    {
        _previewHideTimer.Stop();
        _previewHideTimer.Start();
    }

    private void WindowPreviewPopup_Closed(object? sender, EventArgs e)
    {
        if (!ReferenceEquals(sender, _windowPreviewPopup))
        {
            return;
        }

        _windowPreviewPopup = null;
        ClearPreviewTarget();
        RestartAutoHideCountdown();
    }

    private void HideWindowPreview()
    {
        _previewShowTimer.Stop();
        _previewHideTimer.Stop();

        WindowPreviewPopup? popup = _windowPreviewPopup;
        if (popup?.IsVisible == true)
        {
            popup.HidePreview();
            return;
        }

        _windowPreviewPopup = null;
        ClearPreviewTarget();
        popup?.Close();
        RestartAutoHideCountdown();
    }

    private void ClearPreviewTarget()
    {
        if (_previewTargetButton != null)
        {
            ToolTipService.SetIsEnabled(_previewTargetButton, _previewTooltipWasEnabled);
        }

        _previewTargetButton = null;
        _previewTargetItem = null;
        _previewTargetHandle = IntPtr.Zero;
    }

    private static void PositionWindowPreview(FrameworkElement button, WindowPreviewPopup popup)
    {
        Point iconTopLeft = button.PointToScreen(new Point(0, 0));
        Point iconTopRight = button.PointToScreen(new Point(button.ActualWidth, 0));
        Rect workArea = SystemParameters.WorkArea;

        popup.Left = Math.Clamp(
            (iconTopLeft.X + iconTopRight.X - popup.ActualWidth) / 2,
            workArea.Left,
            Math.Max(workArea.Left, workArea.Right - popup.ActualWidth));
        popup.Top = Math.Max(workArea.Top, iconTopLeft.Y - popup.ActualHeight - 12);
    }

    private void ActivatePreviewWindow(IntPtr handle, DockAppItem item)
    {
        if (IsTaskManagerItem(item))
        {
            ActivateTaskManagerOrLaunch();
            return;
        }

        if (handle == IntPtr.Zero || !Win32Native.IsWindow(handle))
        {
            return;
        }

        if (Win32Native.IsIconic(handle))
        {
            Win32Native.ShowWindow(handle, Win32Native.SW_RESTORE);
        }

        Win32Native.SetForegroundWindow(handle);
    }

    private static void AnimateScale(ScaleTransform? transform, double target, int durationMs)
    {
        if (transform is null || transform.IsFrozen)
        {
            return;
        }

        var anim = new DoubleAnimation
        {
            To = target,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
        };

        transform.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        transform.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }
}
