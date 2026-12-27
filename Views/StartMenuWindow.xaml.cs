using System.Diagnostics;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using TBarX.Core;
using TBarX.Models;

namespace TBarX.Views;

public partial class StartMenuWindow : Window
{
    private const string SearchPlaceholder = "Buscar apps y archivos...";
    private IReadOnlyList<PinnedAppEntry> _allApps;
    private readonly List<PinnedAppEntry> _recentApps = [];
    private readonly Action _openSettingsAction;
    private readonly Func<PinnedAppEntry, bool> _isPinned;
    private readonly Action<PinnedAppEntry> _togglePinned;
    private readonly DockWindow _dockWindow;
    private readonly TaskbarSettings _settings;
    private bool _showPinnedApps = true;
    private bool _isClosingAnimated;
    private bool _isContextMenuOpen;

    public bool IsClosingAnimated => _isClosingAnimated;

    public StartMenuWindow(
        IReadOnlyList<PinnedAppEntry> initialApps,
        Action openSettingsAction,
        DockWindow dockWindow,
        TaskbarSettings settings,
        Func<PinnedAppEntry, bool> isPinned,
        Action<PinnedAppEntry> togglePinned)
    {
        InitializeComponent();
        _allApps = initialApps ?? throw new ArgumentNullException(nameof(initialApps));
        _openSettingsAction = openSettingsAction ?? throw new ArgumentNullException(nameof(openSettingsAction));
        _dockWindow = dockWindow ?? throw new ArgumentNullException(nameof(dockWindow));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _isPinned = isPinned ?? throw new ArgumentNullException(nameof(isPinned));
        _togglePinned = togglePinned ?? throw new ArgumentNullException(nameof(togglePinned));

        Owner = dockWindow;
        Loaded += (_, _) =>
        {
            PositionAboveDock();
            FilterApps();
            ApplySettings(_settings);
        };
    }

    public void SetApps(IReadOnlyList<PinnedAppEntry> apps)
    {
        _allApps = apps ?? throw new ArgumentNullException(nameof(apps));
        FilterApps();
    }

    public void ApplySettings(TaskbarSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        Height = Math.Clamp(settings.StartMenuHeight, 420, 680);
        PinnedTabButton.Visibility = settings.ShowPinnedAppsInStart
            ? Visibility.Visible
            : Visibility.Collapsed;
        PinnedCountText.Visibility = PinnedTabButton.Visibility;
        RecentAppsPanel.Visibility = settings.ShowRecentAppsInStart
            ? Visibility.Visible
            : Visibility.Collapsed;
        PowerButtonsPanel.Visibility = settings.ShowPowerButtonsInStart
            ? Visibility.Visible
            : Visibility.Collapsed;
        BorderLightingService.ApplyModalBorder(
            MenuBorder,
            settings,
            TryFindResource("SurfaceBorderBrush") as Brush
                ?? new SolidColorBrush(Color.FromRgb(0x32, 0x32, 0x38)),
            Color.FromRgb(0x32, 0x32, 0x38));

        if (!settings.ShowPinnedAppsInStart)
        {
            _showPinnedApps = false;
            UpdateTabSelection();
            FilterApps();
        }

        if (IsLoaded)
        {
            PositionAboveDock();
        }
    }

    public void ShowMenuAnimated()
    {
        ApplySettings(_settings);
        bool wasVisible = IsVisible;
        double currentOpacity = wasVisible ? MenuBorder.Opacity : 0;
        double currentOffset = wasVisible ? MenuTranslation.Y : 18;

        if (!_settings.AutoFocusSearchOnOpen)
        {
            Keyboard.ClearFocus();
        }

        _isClosingAnimated = false;
        MenuBorder.BeginAnimation(UIElement.OpacityProperty, null);
        MenuTranslation.BeginAnimation(TranslateTransform.YProperty, null);
        MenuBorder.Opacity = currentOpacity;
        MenuTranslation.Y = currentOffset;

        if (!wasVisible)
        {
            Show();
        }

        PositionAboveDock();
        Dispatcher.BeginInvoke(
            DispatcherPriority.Input,
            new Action(() =>
            {
                if (!IsVisible)
                {
                    return;
                }

                if (_settings.AutoFocusSearchOnOpen)
                {
                    SearchTextBox.Focus();
                    Keyboard.Focus(SearchTextBox);
                    SearchTextBox.SelectAll();
                }
                else
                {
                    Keyboard.ClearFocus();
                }
            }));

        var fadeIn = new DoubleAnimation(currentOpacity, 1, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        fadeIn.Completed += (_, _) =>
        {
            MenuBorder.BeginAnimation(UIElement.OpacityProperty, null);
            MenuTranslation.BeginAnimation(TranslateTransform.YProperty, null);
            MenuBorder.Opacity = 1;
            MenuTranslation.Y = 0;
        };
        MenuBorder.BeginAnimation(
            UIElement.OpacityProperty,
            fadeIn);
        MenuTranslation.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(currentOffset, 0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                FillBehavior = FillBehavior.HoldEnd
            });
    }

    public void HideMenuAnimated()
    {
        if (!IsVisible || _isClosingAnimated)
        {
            return;
        }

        _isClosingAnimated = true;
        double currentOpacity = MenuBorder.Opacity;
        double currentOffset = MenuTranslation.Y;
        MenuBorder.BeginAnimation(UIElement.OpacityProperty, null);
        MenuTranslation.BeginAnimation(TranslateTransform.YProperty, null);
        MenuBorder.Opacity = currentOpacity;
        MenuTranslation.Y = currentOffset;

        var fadeOut = new DoubleAnimation(currentOpacity, 0, TimeSpan.FromMilliseconds(130))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
            FillBehavior = FillBehavior.HoldEnd
        };
        fadeOut.Completed += (_, _) =>
        {
            MenuBorder.BeginAnimation(UIElement.OpacityProperty, null);
            MenuTranslation.BeginAnimation(TranslateTransform.YProperty, null);
            MenuBorder.Opacity = 1;
            MenuTranslation.Y = 0;
            _isClosingAnimated = false;
            Hide();
        };

        MenuBorder.BeginAnimation(UIElement.OpacityProperty, fadeOut);
        MenuTranslation.BeginAnimation(
            TranslateTransform.YProperty,
            new DoubleAnimation(currentOffset, 14, TimeSpan.FromMilliseconds(130))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
                FillBehavior = FillBehavior.HoldEnd
            });
    }

    private void PositionAboveDock()
    {
        Rect workArea = SystemParameters.WorkArea;
        Left = Math.Clamp(
            _dockWindow.Left + (_dockWindow.ActualWidth - ActualWidth) / 2,
            workArea.Left + 8,
            workArea.Right - ActualWidth - 8);
        Top = Math.Max(workArea.Top + 8, _dockWindow.GetVisibleDockTop() - ActualHeight - 10);
    }

    private void FilterApps()
    {
        string query = SearchTextBox.Text == SearchPlaceholder
            ? string.Empty
            : SearchTextBox.Text.Trim();
        IEnumerable<PinnedAppEntry> source = !string.IsNullOrEmpty(query)
            ? _allApps
            : _showPinnedApps
                ? _allApps.Where(_isPinned)
                : _allApps;
        List<PinnedAppEntry> filtered = string.IsNullOrEmpty(query)
            ? source.ToList()
            : source.Where(app =>
                    app.DisplayName.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
                    app.Aliases.Contains(query, StringComparison.CurrentCultureIgnoreCase))
                .ToList();

        PinnedCountText.Text = $"{_allApps.Count(_isPinned)} fijados";
        AppsItemsControl.ItemsSource = filtered;
        EmptyText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RecentAppsItemsControl.ItemsSource = _recentApps.ToArray();
        RecentEmptyText.Visibility = _recentApps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SearchTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (SearchTextBox.Text == SearchPlaceholder)
        {
            SearchTextBox.Text = string.Empty;
            SearchTextBox.Foreground = System.Windows.Media.Brushes.White;
        }
    }

    private void SearchTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(SearchTextBox.Text))
        {
            SearchTextBox.Text = SearchPlaceholder;
            SearchTextBox.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xA1, 0xA1, 0xAA));
        }
    }

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded)
        {
            FilterApps();
        }
    }

    private void PinnedTabButton_Click(object sender, RoutedEventArgs e)
    {
        _showPinnedApps = true;
        UpdateTabSelection();
        FilterApps();
    }

    private void AllAppsTabButton_Click(object sender, RoutedEventArgs e)
    {
        _showPinnedApps = false;
        UpdateTabSelection();
        FilterApps();
    }

    private void UpdateTabSelection()
    {
        bool showPinned = _showPinnedApps && _settings.ShowPinnedAppsInStart;
        PinnedTabButton.Background = showPinned
            ? new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x2A, 0x2A, 0x30))
            : System.Windows.Media.Brushes.Transparent;
        PinnedTabButton.Foreground = showPinned
            ? System.Windows.Media.Brushes.White
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA1, 0xA1, 0xAA));
        AllAppsTabButton.Background = showPinned
            ? System.Windows.Media.Brushes.Transparent
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x2A, 0x2A, 0x30));
        AllAppsTabButton.Foreground = showPinned
            ? new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA1, 0xA1, 0xAA))
            : System.Windows.Media.Brushes.White;
    }

    private void LaunchApp_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: PinnedAppEntry app })
        {
            return;
        }

        LaunchApp(app, runAsAdministrator: false);
    }

    private void AppContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        _isContextMenuOpen = true;
        if (sender is not ContextMenu menu || menu.DataContext is not PinnedAppEntry app)
        {
            return;
        }

        MenuItem? pinItem = menu.Items.OfType<MenuItem>().FirstOrDefault(item => item.Uid == "pin");
        if (pinItem != null)
        {
            pinItem.Header = _isPinned(app) ? "Desanclar del Dock" : "Anclar al Dock";
        }

        MenuItem? locationItem = menu.Items.OfType<MenuItem>().FirstOrDefault(item => item.Uid == "location");
        if (locationItem != null)
        {
            locationItem.IsEnabled = File.Exists(app.TargetPath) || File.Exists(app.ShortcutPath);
        }
    }

    private void AppContextMenu_Closed(object sender, RoutedEventArgs e) => _isContextMenuOpen = false;

    private void AppContextMenu_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: PinnedAppEntry app } menuItem)
        {
            return;
        }

        switch (menuItem.Uid)
        {
            case "open":
                LaunchApp(app, runAsAdministrator: false);
                break;
            case "admin":
                LaunchApp(app, runAsAdministrator: true);
                break;
            case "location":
                OpenFileLocation(app);
                break;
            case "pin":
                _togglePinned(app);
                FilterApps();
                break;
        }
    }

    private void LaunchApp(PinnedAppEntry app, bool runAsAdministrator)
    {
        string fileName = !string.IsNullOrWhiteSpace(app.LaunchFileName)
            ? app.LaunchFileName
            : app.ShortcutPath;
        string arguments = !string.IsNullOrWhiteSpace(app.LaunchFileName)
            ? app.LaunchArguments
            : string.Empty;
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = fileName,
                Arguments = arguments,
                UseShellExecute = true,
                Verb = runAsAdministrator ? "runas" : string.Empty
            });
            if (!runAsAdministrator)
            {
                _recentApps.RemoveAll(recent =>
                    recent.ShortcutPath.Equals(app.ShortcutPath, StringComparison.OrdinalIgnoreCase));
                _recentApps.Insert(0, app);
                if (_recentApps.Count > 6)
                {
                    _recentApps.RemoveAt(_recentApps.Count - 1);
                }

                RecentAppsItemsControl.ItemsSource = _recentApps.ToArray();
                RecentEmptyText.Visibility = Visibility.Collapsed;
                HideMenuAnimated();
            }
        }
        catch (Win32Exception ex)
        {
            MessageBox.Show(this, $"No se pudo abrir {app.DisplayName}.\n{ex.Message}",
                "TBarX", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        catch (InvalidOperationException ex)
        {
            MessageBox.Show(this, $"No se pudo abrir {app.DisplayName}.\n{ex.Message}",
                "TBarX", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OpenFileLocation(PinnedAppEntry app)
    {
        string target = File.Exists(app.TargetPath) ? app.TargetPath : app.ShortcutPath;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{target}\"")
            {
                UseShellExecute = true
            });
        }
        catch (Win32Exception ex)
        {
            MessageBox.Show(this, $"No se pudo abrir la ubicación de {app.DisplayName}.\n{ex.Message}",
                "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LockButton_Click(object sender, RoutedEventArgs e)
    {
        if (!Win32Native.LockWorkStation())
        {
            ShowPowerError("No se pudo bloquear la sesión.");
        }
    }

    private void SuspendButton_Click(object sender, RoutedEventArgs e)
    {
        if (!Win32Native.SetSuspendState(false, false, false))
        {
            ShowPowerError("Windows no pudo suspender el equipo.");
        }
    }

    private void RestartButton_Click(object sender, RoutedEventArgs e)
        => RunShutdownCommand("/r /t 0");

    private void ShutdownButton_Click(object sender, RoutedEventArgs e)
        => RunShutdownCommand("/s /t 0");

    private void RunShutdownCommand(string arguments)
    {
        try
        {
            Process.Start(new ProcessStartInfo("shutdown.exe", arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch (Win32Exception ex)
        {
            ShowPowerError(ex.Message);
        }
    }

    private void ShowPowerError(string message)
    {
        MessageBox.Show(this, message, "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (!_isContextMenuOpen && IsVisible && IsLoaded && PresentationSource.FromVisual(this) is not null)
        {
            HideMenuAnimated();
        }
    }
}
