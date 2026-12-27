using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using TBarX.Core;
using TBarX.Models;
using TBarX.Views;

namespace TBarX;

public partial class MainWindow : Window
{
    private static readonly TimeSpan SmoothScrollDuration = TimeSpan.FromMilliseconds(220);
    private static readonly JsonSerializerOptions BackupJsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly TaskbarStyleService _styleService = new();
    private readonly TaskbarElementsService _elementsService = new();
    private readonly TaskbarGeometryService _geometryService = new();
    private readonly SettingsStorageService _storageService = new();
    private readonly TaskbarSettings _settings;
    private IReadOnlyList<FontFamily> _installedFontFamilies = [];
    private readonly TaskbarWatcherService _watcherService;
    private readonly TrayIconService _trayIconService;
    private readonly DispatcherTimer _scrollAnimationTimer = new(DispatcherPriority.Render)
    {
        Interval = TimeSpan.FromMilliseconds(16)
    };

    private DockWindow? _dockWindow;
    private StatusAreaBackgroundMediaController? _statusAreaSettingsPreviewMedia;
    private StatusAreaPreviewContent? _statusAreaSettingsPreviewIcons;
    private StatusAreaEdgeFadeLayer? _statusAreaSettingsPreviewEdgeFade;
    private KeyboardHookService? _keyboardHookService;
    private bool _isCleanedUp;
    private bool _isExplicitExit;
    private bool _isUpdatingUi;
    private string _activeSection = "Dock";
    private long _scrollAnimationStartedAt;
    private double _scrollStartOffset;
    private double _scrollTargetOffset;

    public MainWindow()
    {
        InitializeComponent();

        _settings = _storageService.Load();
        InitializeStatusAreaSettingsPreview();
        _installedFontFamilies = Fonts.SystemFontFamilies
            .OrderBy(font => font.Source, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        FontFamilyComboBox.ItemsSource = _installedFontFamilies;
        ApplyAppFontFamily(_settings.FontFamilyName);
        _watcherService = new TaskbarWatcherService(_styleService, _geometryService, _settings);
        _trayIconService = new TrayIconService(BringSettingsToFront, ExitApplication);

        SyncUiFromSettings();
        ApplySharedPanelTheme();

        if (Application.Current is App app)
        {
            app.RegisterCleanup(RestoreAndCleanup);
        }

        _scrollAnimationTimer.Tick += SmoothScrollAnimation_Tick;
        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "desarrollo";
        VersionTextBlock.Text = $"TBarX · versión {version}";
        SetActiveSection("Dock");
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateDockPreviewLayout();
        if (_settings.IsDockModeEnabled)
        {
            EnableDockMode(save: false);
        }
        else
        {
            ApplyNonDockSettings();
            _watcherService.Start();
            StatusTextBlock.Text = "Listo — usa el icono de la bandeja para salir";
        }
    }

    private void MainWindow_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized && !_isExplicitExit)
        {
            HideToTray();
            return;
        }

        MainWindowBorder.CornerRadius = WindowState == WindowState.Maximized
            ? new CornerRadius(0)
            : new CornerRadius(16);
        MaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "Restaurar" : "Maximizar";
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_isExplicitExit)
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        RestoreAndCleanup();
        base.OnClosing(e);
    }

    private void HideToTray()
    {
        _scrollAnimationTimer.Stop();
        Hide();
    }

    private void ExitApplication()
    {
        _isExplicitExit = true;
        RestoreAndCleanup();
        Application.Current.Shutdown();
    }

    public void RestoreAndCleanup()
    {
        if (_isCleanedUp)
        {
            return;
        }

        _isCleanedUp = true;
        _scrollAnimationTimer.Stop();
        _scrollAnimationTimer.Tick -= SmoothScrollAnimation_Tick;

        try
        {
            RunCleanupStep("Flush pending settings", _storageService.FlushPendingSave);
            RunCleanupStep("Dispose status background preview", DisposeStatusAreaSettingsPreview);
            RunCleanupStep("Remove keyboard hook", () =>
            {
                _keyboardHookService?.Dispose();
                _keyboardHookService = null;
            });
            RunCleanupStep("Dispose tray icon", _trayIconService.Dispose);
            RunCleanupStep("Dispose settings storage", _storageService.Dispose);
            RunCleanupStep("Close dock window", CloseDockWindow);
            RunCleanupStep("Stop taskbar watcher", _watcherService.Stop);
            RunCleanupStep("Restore taskbar style",
                () => _styleService.ApplyStyle(TaskbarStyleMode.Normal, 0x00000000));
            RunCleanupStep("Reset taskbar geometry", () => _geometryService.ResetGeometry());
            RunCleanupStep("Restore taskbar start button", () => _elementsService.SetStartButtonVisible(true));
            RunCleanupStep("Restore taskbar tray and clock", () => _elementsService.SetTrayAndClockVisible(true));
        }
        finally
        {
            Win32Native.SetNativeTaskbarVisible(true);
        }
    }

    private static void RunCleanupStep(string description, Action cleanup)
    {
        try
        {
            cleanup();
        }
        catch (Exception exception)
        {
            App.LogException($"Cleanup: {description}", exception);
        }
    }

    private void SyncUiFromSettings()
    {
        _isUpdatingUi = true;
        try
        {
            FontFamilyComboBox.SelectedItem = FindInstalledFont(_settings.FontFamilyName)
                ?? FindInstalledFont("Plus Jakarta Sans")
                ?? FindInstalledFont("Segoe UI")
                ?? _installedFontFamilies.FirstOrDefault();
            DockModeToggle.IsChecked = _settings.IsDockModeEnabled;
            CaptureWinKeyToggle.IsChecked = _settings.CaptureWinKey;
            AutoFocusSearchOnOpenToggle.IsChecked = _settings.AutoFocusSearchOnOpen;
            ShowPinnedAppsInStartToggle.IsChecked = _settings.ShowPinnedAppsInStart;
            ShowRecentAppsInStartToggle.IsChecked = _settings.ShowRecentAppsInStart;
            ShowPowerButtonsInStartToggle.IsChecked = _settings.ShowPowerButtonsInStart;
            StartMenuHeightSlider.Value = _settings.StartMenuHeight;
            StartMenuHeightValueText.Text = $"{_settings.StartMenuHeight} px";

            switch (_settings.StyleMode)
            {
                case TaskbarStyleMode.Transparent:
                    ModeTransparentRadio.IsChecked = true;
                    break;
                case TaskbarStyleMode.Blur:
                    ModeBlurRadio.IsChecked = true;
                    break;
                case TaskbarStyleMode.Acrylic:
                    ModeAcrylicRadio.IsChecked = true;
                    break;
                default:
                    ModeNormalRadio.IsChecked = true;
                    break;
            }

            uint abgr = _settings.GradientColorAbgr;
            byte alpha = (byte)((abgr >> 24) & 0xFF);
            uint bgr = abgr & 0x00FFFFFFu;
            int opacityPercent = (int)Math.Round(alpha / 255.0 * 100.0);

            if (alpha == 0 && bgr == 0)
            {
                TintNoneRadio.IsChecked = true;
                OpacitySlider.Value = 0;
                OpacityValueText.Text = "0%";
            }
            else
            {
                OpacitySlider.Value = opacityPercent;
                OpacityValueText.Text = $"{opacityPercent}%";
                SelectTintSwatchByBgr(bgr);
            }

            CornerRadiusSlider.Value = _settings.CornerRadius;
            CornerRadiusValueText.Text = $"{_settings.CornerRadius} px";

            MarginSlider.Value = _settings.MarginLeft;
            MarginValueText.Text = $"{_settings.MarginLeft} px";

            if (_settings.AnimationType == TaskbarAnimationType.None)
            {
                AnimNoneRadio.IsChecked = true;
            }
            else
            {
                AnimFadeRadio.IsChecked = true;
            }

            StartButtonToggle.IsChecked = _settings.ShowStartButton;
            TrayToggle.IsChecked = _settings.ShowTrayAndClock;
            SeparatorsToggle.IsChecked = _settings.ShowSeparators;
            WifiToggle.IsChecked = _settings.ShowWifiStatus;
            BatteryToggle.IsChecked = _settings.ShowBatteryStatus;
            NotificationsToggle.IsChecked = _settings.ShowNotifications;
            Clock24HourRadio.IsChecked = _settings.Use24HourClock;
            Clock12HourRadio.IsChecked = !_settings.Use24HourClock;
            StatusAreaBackgroundEnabledToggle.IsChecked = _settings.StatusAreaBackgroundEnabled;
            StatusAreaBackgroundEdgeFadeEnabledToggle.IsChecked = _settings.StatusAreaBackgroundEdgeFadeEnabled;
            UpdateStatusAreaBackgroundFileState();
            AutoHideDockToggle.IsChecked = _settings.AutoHideDock;
            WindowPreviewsToggle.IsChecked = _settings.EnableWindowPreviews;
            WindowPreviewWidthSlider.Value = _settings.WindowPreviewWidth;
            WindowPreviewWidthValueText.Text = $"{_settings.WindowPreviewWidth:0} px";
            FullWidthDockToggle.IsChecked = _settings.FullWidthDock;
            BorderGlowToggle.IsChecked = _settings.EnableBorderGlow;
            BorderRgbRadio.IsChecked = _settings.BorderRgbMode;
            BorderStaticRadio.IsChecked = !_settings.BorderRgbMode;
            BorderColorHexTextBox.Text = _settings.BorderStaticColorHex;
            BorderThicknessSlider.Value = _settings.BorderThicknessPx;
            BorderThicknessValueText.Text = $"{_settings.BorderThicknessPx:0.0} px";
            RgbSpeedSlider.Value = _settings.RgbSpeed;
            RgbSpeedValueText.Text = $"{_settings.RgbSpeed:0.0}×";
            AuraShadowToggle.IsChecked = _settings.EnableAuraShadow;
            AuraFollowsRgbToggle.IsChecked = _settings.AuraFollowsRgb;
            AuraColorHexTextBox.Text = _settings.AuraColorHex;
            AuraIntensitySlider.Value = _settings.AuraIntensity;
            AuraIntensityValueText.Text = $"{_settings.AuraIntensity:0} px";
            SyncLightingToModalsToggle.IsChecked = _settings.SyncLightingToModals;
            SetSwatchSelection(GetBorderColorSwatches(), _settings.BorderStaticColorHex);
            SetSwatchSelection(GetAuraColorSwatches(), _settings.AuraColorHex);
            UpdateLightingControlVisibility();
            FullWidthAppsAlignmentPanel.Visibility = _settings.FullWidthDock
                ? Visibility.Visible
                : Visibility.Collapsed;
            AppsCenteredRadio.IsChecked = !_settings.AlignAppsLeftInFullWidth;
            AppsLeftRadio.IsChecked = _settings.AlignAppsLeftInFullWidth;
            SyncThemeAcrossWindowsToggle.IsChecked = _settings.SyncThemeAcrossWindows;
            uint panelAbgr = _settings.PanelTintColorAbgr;
            PanelOpacitySlider.Value = (int)Math.Round(((panelAbgr >> 24) & 0xFF) / 255.0 * 100.0);
            PanelOpacityValueText.Text = $"{(int)PanelOpacitySlider.Value}%";
            SelectPanelTintSwatchByBgr(panelAbgr & 0x00FFFFFFu);
            PanelThemeCustomizationPanel.Visibility = _settings.SyncThemeAcrossWindows
                ? Visibility.Collapsed
                : Visibility.Visible;
            RefreshDockPreview();
            UpdateStatusAreaSettingsPreview();
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void SetActiveSection(string section)
    {
        if (!string.Equals(_activeSection, section, StringComparison.Ordinal))
        {
            _scrollAnimationTimer.Stop();
            SettingsScrollViewer.ScrollToTop();
        }

        _activeSection = section;
        DockPage.Visibility = section == "Dock" ? Visibility.Visible : Visibility.Collapsed;
        AppearancePage.Visibility = section == "Appearance" ? Visibility.Visible : Visibility.Collapsed;
        LightingPage.Visibility = section == "Lighting" ? Visibility.Visible : Visibility.Collapsed;
        HomePage.Visibility = section == "Home" ? Visibility.Visible : Visibility.Collapsed;
        StatusPage.Visibility = section == "Status" ? Visibility.Visible : Visibility.Collapsed;
        StatusBackgroundPage.Visibility = section == "StatusBackground" ? Visibility.Visible : Visibility.Collapsed;
        AboutPage.Visibility = section == "About" ? Visibility.Visible : Visibility.Collapsed;
        UpdateStatusAreaSettingsPreview();

        (PageTitleText.Text, PageDescriptionText.Text) = section switch
        {
            "Appearance" => ("Apariencia", "Elige el acabado y el color de la barra de tareas."),
            "Lighting" => ("Iluminación", "Personaliza el borde RGB y el aura luminosa del dock."),
            "Home" => ("Inicio y búsqueda", "Abre el menú integrado y encuentra aplicaciones y archivos."),
            "Status" => ("Área de estado", "Decide qué accesos y separadores aparecen en el Dock."),
            "StatusBackground" => ("Fondo de estado", "Personaliza el fondo de la cápsula derecha del Dock."),
            "About" => ("Acerca de y respaldo", "Consulta la versión, restaura ajustes o administra una copia JSON."),
            _ => ("Dock", "Ajusta la forma y el comportamiento del dock flotante.")
        };

        foreach (Button button in NavigationPanel.Children.OfType<Button>())
        {
            bool selected = string.Equals(button.Tag as string, section, StringComparison.Ordinal);
            button.Background = selected
                ? new SolidColorBrush(Color.FromRgb(28, 43, 61))
                : Brushes.Transparent;
            button.BorderBrush = selected
                ? new SolidColorBrush(Color.FromRgb(59, 130, 246))
                : Brushes.Transparent;
            button.Foreground = selected
                ? Brushes.White
                : new SolidColorBrush(Color.FromRgb(161, 161, 170));
        }
    }

    private void RefreshDockPreview()
    {
        if (PreviewDockCapsule is null)
        {
            return;
        }

        UpdateDockPreviewLayout();

        uint abgr = GetCurrentColorAbgr();
        byte alpha = (byte)((abgr >> 24) & 0xFF);
        switch (GetSelectedStyleMode())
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

        byte red = (byte)(abgr & 0xFF);
        byte green = (byte)((abgr >> 8) & 0xFF);
        byte blue = (byte)((abgr >> 16) & 0xFF);
        var previewBackground = new SolidColorBrush(Color.FromArgb(alpha, red, green, blue));
        PreviewDockCapsule.Background = previewBackground;
        LightingPreviewCapsule.Background = previewBackground;
        var previewCornerRadius = new CornerRadius(_settings.CornerRadius);
        PreviewDockCapsule.CornerRadius = previewCornerRadius;
        LightingPreviewCapsule.CornerRadius = previewCornerRadius;
        PreviewDockCapsule.Effect = null;
        LightingPreviewCapsule.Effect = null;
        BorderLightingService.ApplyBorder(
            PreviewDockCapsule,
            _settings,
            Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF));
        BorderLightingService.ApplyBorder(
            LightingPreviewCapsule,
            _settings,
            Color.FromArgb(0x42, 0xFF, 0xFF, 0xFF));
        ApplyPreviewAura(PreviewDockAuraLayer, _settings);
        ApplyPreviewAura(LightingPreviewAuraLayer, _settings);
    }

    private void UpdateDockPreviewLayout()
    {
        if (PreviewDockCapsule is null)
        {
            return;
        }

        if (_settings.FullWidthDock)
        {
            PreviewDockCapsule.Width = double.NaN;
            PreviewDockCapsule.Margin = new Thickness(24, 0, 24, 0);
            PreviewDockCapsule.HorizontalAlignment = HorizontalAlignment.Stretch;
            LightingPreviewCapsule.Width = double.NaN;
            LightingPreviewCapsule.Margin = new Thickness(24, 0, 24, 0);
            LightingPreviewCapsule.HorizontalAlignment = HorizontalAlignment.Stretch;
        }
        else
        {
            PreviewDockCapsule.Width = 320;
            PreviewDockCapsule.Margin = new Thickness(0);
            PreviewDockCapsule.HorizontalAlignment = HorizontalAlignment.Center;
            LightingPreviewCapsule.Width = 320;
            LightingPreviewCapsule.Margin = new Thickness(0);
            LightingPreviewCapsule.HorizontalAlignment = HorizontalAlignment.Center;
        }
    }

    private static void ApplyPreviewAura(Border auraLayer, TaskbarSettings settings)
    {
        auraLayer.BorderBrush = settings.EnableAuraShadow
            ? BorderLightingService.CreateAuraBrush(settings)
            : Brushes.Transparent;
        BorderLightingService.ApplyAura(auraLayer, settings);
        auraLayer.Visibility = settings.EnableAuraShadow ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateLightingControlVisibility()
    {
        bool isRgbMode = _settings.BorderRgbMode;
        BorderStaticColorPanel.Visibility = isRgbMode ? Visibility.Collapsed : Visibility.Visible;
        RgbSpeedPanel.Visibility = isRgbMode ? Visibility.Visible : Visibility.Collapsed;
        AuraFollowsRgbPanel.Visibility = isRgbMode ? Visibility.Visible : Visibility.Collapsed;
    }

    private RadioButton[] GetBorderColorSwatches() =>
    [
        BorderBlueRadio,
        BorderCyanRadio,
        BorderGreenRadio,
        BorderRedRadio,
        BorderAmberRadio,
        BorderWhiteRadio,
        BorderVioletRadio
    ];

    private RadioButton[] GetAuraColorSwatches() =>
    [
        AuraBlueRadio,
        AuraCyanRadio,
        AuraGreenRadio,
        AuraRedRadio,
        AuraAmberRadio,
        AuraWhiteRadio,
        AuraVioletRadio
    ];

    private void SetSwatchSelection(RadioButton[] swatches, string colorHex)
    {
        bool wasUpdatingUi = _isUpdatingUi;
        _isUpdatingUi = true;
        try
        {
            foreach (RadioButton swatch in swatches)
            {
                swatch.IsChecked = string.Equals(
                    swatch.Tag as string,
                    colorHex,
                    StringComparison.OrdinalIgnoreCase);
            }
        }
        finally
        {
            _isUpdatingUi = wasUpdatingUi;
        }
    }

    private void ApplyLightingChanges(string status)
    {
        UpdateLightingControlVisibility();
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        RefreshDockPreview();
        StatusTextBlock.Text = status;
    }

    private void BorderGlowToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.EnableBorderGlow = BorderGlowToggle.IsChecked == true;
        ApplyLightingChanges(_settings.EnableBorderGlow
            ? "Borde iluminado activado."
            : "Borde iluminado desactivado.");
    }

    private void BorderRgbMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi || sender is not RadioButton { IsChecked: true })
        {
            return;
        }

        _settings.BorderRgbMode = ReferenceEquals(sender, BorderRgbRadio);
        ApplyLightingChanges(_settings.BorderRgbMode
            ? "Modo RGB activado."
            : "Modo de color fijo activado.");
    }

    private void BorderColorSwatch_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi || sender is not RadioButton { IsChecked: true, Tag: string colorHex } ||
            !BorderLightingService.TryParseHexColor(colorHex, out _))
        {
            return;
        }

        _settings.BorderStaticColorHex = colorHex;
        BorderColorHexTextBox.Text = colorHex;
        ApplyLightingChanges($"Color del borde: {colorHex}.");
    }

    private void AuraColorSwatch_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi || sender is not RadioButton { IsChecked: true, Tag: string colorHex } ||
            !BorderLightingService.TryParseHexColor(colorHex, out _))
        {
            return;
        }

        _settings.AuraColorHex = colorHex;
        AuraColorHexTextBox.Text = colorHex;
        ApplyLightingChanges($"Color del aura: {colorHex}.");
    }

    private void BorderColorHex_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi || !BorderLightingService.TryParseHexColor(BorderColorHexTextBox.Text, out _))
        {
            return;
        }

        _settings.BorderStaticColorHex = BorderColorHexTextBox.Text.ToUpperInvariant();
        SetSwatchSelection(GetBorderColorSwatches(), _settings.BorderStaticColorHex);
        ApplyLightingChanges($"Color del borde: {_settings.BorderStaticColorHex}.");
    }

    private void AuraColorHex_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi || !BorderLightingService.TryParseHexColor(AuraColorHexTextBox.Text, out _))
        {
            return;
        }

        _settings.AuraColorHex = AuraColorHexTextBox.Text.ToUpperInvariant();
        SetSwatchSelection(GetAuraColorSwatches(), _settings.AuraColorHex);
        ApplyLightingChanges($"Color del aura: {_settings.AuraColorHex}.");
    }

    private void BorderColorHex_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!BorderLightingService.TryParseHexColor(BorderColorHexTextBox.Text, out _))
        {
            BorderColorHexTextBox.Text = _settings.BorderStaticColorHex;
            StatusTextBlock.Text = "Introduce un color válido con formato #RRGGBB.";
        }
    }

    private void AuraColorHex_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!BorderLightingService.TryParseHexColor(AuraColorHexTextBox.Text, out _))
        {
            AuraColorHexTextBox.Text = _settings.AuraColorHex;
            StatusTextBlock.Text = "Introduce un color válido con formato #RRGGBB.";
        }
    }

    private void BorderThicknessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.BorderThicknessPx = e.NewValue;
        BorderThicknessValueText.Text = $"{e.NewValue:0.0} px";
        ApplyLightingChanges($"Grosor del borde: {e.NewValue:0.0} px.");
    }

    private void RgbSpeedSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.RgbSpeed = e.NewValue;
        RgbSpeedValueText.Text = $"{e.NewValue:0.0}×";
        ApplyLightingChanges($"Velocidad RGB: {e.NewValue:0.0}×.");
    }

    private void AuraShadowToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.EnableAuraShadow = AuraShadowToggle.IsChecked == true;
        ApplyLightingChanges(_settings.EnableAuraShadow
            ? "Aura luminosa activada."
            : "Aura luminosa desactivada.");
    }

    private void AuraFollowsRgbToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.AuraFollowsRgb = AuraFollowsRgbToggle.IsChecked == true;
        ApplyLightingChanges(_settings.AuraFollowsRgb
            ? "El aura seguirá el ciclo RGB."
            : "El aura usará su color elegido.");
    }

    private void AuraIntensitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.AuraIntensity = e.NewValue;
        AuraIntensityValueText.Text = $"{e.NewValue:0} px";
        ApplyLightingChanges($"Intensidad del aura: {e.NewValue:0} px.");
    }

    private void SyncLightingToModalsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.SyncLightingToModals = SyncLightingToModalsToggle.IsChecked == true;
        ApplyLightingChanges(_settings.SyncLightingToModals
            ? "Iluminación sincronizada con modales y ventanas."
            : "Iluminación de modales desactivada.");
    }

    private void SectionNavigation_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string section })
        {
            _scrollAnimationTimer.Stop();
            SetActiveSection(section);
            SettingsScrollViewer.ScrollToTop();
        }
    }

    private void SettingsScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || SettingsScrollViewer.ScrollableHeight <= 0)
        {
            return;
        }

        double wheelLines = SystemParameters.WheelScrollLines;
        double step = wheelLines == -1
            ? SettingsScrollViewer.ViewportHeight * 0.85
            : Math.Max(1, wheelLines) * 36;
        double baseOffset = _scrollAnimationTimer.IsEnabled
            ? _scrollTargetOffset
            : SettingsScrollViewer.VerticalOffset;

        _scrollStartOffset = SettingsScrollViewer.VerticalOffset;
        _scrollTargetOffset = Math.Clamp(
            baseOffset - (e.Delta / 120d * step),
            0,
            SettingsScrollViewer.ScrollableHeight);
        _scrollAnimationStartedAt = Stopwatch.GetTimestamp();
        if (Math.Abs(_scrollTargetOffset - _scrollStartOffset) > 0.1)
        {
            _scrollAnimationTimer.Start();
        }

        e.Handled = true;
    }

    private void SettingsScrollViewer_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        _scrollAnimationTimer.Stop();
    }

    private void SmoothScrollAnimation_Tick(object? sender, EventArgs e)
    {
        double progress = Math.Clamp(
            Stopwatch.GetElapsedTime(_scrollAnimationStartedAt).TotalMilliseconds /
            SmoothScrollDuration.TotalMilliseconds,
            0,
            1);
        double easedProgress = 1 - Math.Pow(1 - progress, 3);
        double offset = _scrollStartOffset +
                        ((_scrollTargetOffset - _scrollStartOffset) * easedProgress);
        SettingsScrollViewer.ScrollToVerticalOffset(offset);

        if (progress >= 1)
        {
            SettingsScrollViewer.ScrollToVerticalOffset(_scrollTargetOffset);
            _scrollAnimationTimer.Stop();
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (SearchHintText is null || SearchBox is null)
        {
            return;
        }

        string query = SearchBox.Text.Trim();
        SearchHintText.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!IsLoaded)
        {
            return;
        }

        string searchText = NormalizeSearchText(query);
        foreach (Button button in NavigationPanel.Children.OfType<Button>())
        {
            string key = (button.Tag as string) ?? string.Empty;
            string terms = key switch
            {
                "Appearance" => "apariencia normal transparente blur acrilico opacidad tinte color",
                "Dock" => "dock flotante auto ocultar ancho completo esquinas radio margenes animacion",
                "Lighting" => "iluminacion rgb borde iluminado arcoiris color fijo aura sombra luminosa velocidad grosor intensidad",
                "Home" => "inicio busqueda menu aplicaciones archivos vista previa",
                "Status" => "area estado boton inicio separadores reloj wifi bateria notificaciones",
                "StatusBackground" => "fondo area estado imagen gif video oscurecimiento sombra zoom posicion encuadre",
                "About" => "acerca respaldo version restaurar valores exportar importar json",
                _ => string.Empty
            };
            string label = key switch
            {
                "Appearance" => "apariencia",
                "Dock" => "dock",
                "Lighting" => "iluminacion",
                "Home" => "inicio y busqueda",
                "Status" => "area de estado",
                "StatusBackground" => "fondo de estado",
                "About" => "acerca de y respaldo",
                _ => string.Empty
            };
            button.Visibility = searchText.Length == 0 ||
                                NormalizeSearchText(terms).Contains(searchText, StringComparison.Ordinal) ||
                                NormalizeSearchText(label).Contains(searchText, StringComparison.Ordinal)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        Button? firstVisible = NavigationPanel.Children.OfType<Button>()
            .FirstOrDefault(button => button.Visibility == Visibility.Visible);
        SearchEmptyText.Visibility = firstVisible is null ? Visibility.Visible : Visibility.Collapsed;
        if (firstVisible?.Tag is string firstSection &&
            NavigationPanel.Children.OfType<Button>().First(button => Equals(button.Tag, _activeSection)).Visibility == Visibility.Collapsed)
        {
            SetActiveSection(firstSection);
        }
    }

    private static string NormalizeSearchText(string text)
    {
        string normalized = text.Normalize(NormalizationForm.FormD);
        return string.Concat(normalized
                .Where(character => CharUnicodeInfo.GetUnicodeCategory(character) != UnicodeCategory.NonSpacingMark))
            .ToLowerInvariant();
    }

    private void SelectTintSwatchByBgr(uint bgr)
    {
        RadioButton[] swatches =
        [
            TintBlackRadio,
            TintCharcoalRadio,
            TintSlateRadio,
            TintNavyRadio,
            TintIndigoRadio
        ];

        foreach (RadioButton swatch in swatches)
        {
            if (swatch.Tag is string hex &&
                uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint swatchBgr) &&
                swatchBgr == bgr)
            {
                swatch.IsChecked = true;
                return;
            }
        }

        TintBlackRadio.IsChecked = true;
    }

    private void ApplyNonDockSettings()
    {
        uint preservedAbgr = _settings.GradientColorAbgr;
        uint styleAbgr = _settings.StyleMode == TaskbarStyleMode.Normal ? 0x00000000u : preservedAbgr;
        _watcherService.RequestStyleUpdate(_settings.StyleMode, styleAbgr);
        _settings.GradientColorAbgr = preservedAbgr;
        _geometryService.ApplyGeometry(_settings, force: true);
        _elementsService.SetStartButtonVisible(_settings.ShowStartButton);
        _elementsService.SetTrayAndClockVisible(_settings.ShowTrayAndClock);
    }

    private void EnableDockMode(bool save = true)
    {
        _settings.IsDockModeEnabled = true;
        _watcherService.Stop();

        Win32Native.SetNativeTaskbarVisible(false);

        if (_dockWindow == null)
        {
            _dockWindow = new DockWindow(
                BringSettingsToFront,
                _settings,
                () => _storageService.ScheduleSave(_settings));
        }

        _dockWindow.ApplySettings(_settings);
        _dockWindow.Show();
        InstallKeyboardHook();

        if (save)
        {
            _storageService.ScheduleSave(_settings);
        }

        StatusTextBlock.Text = "Dock flotante activo.";
    }

    private void CloseDockWindow()
    {
        if (_dockWindow != null)
        {
            _dockWindow.Close();
            _dockWindow = null;
        }
    }

    private void DisableDockMode(bool updateStatus = true, bool save = true)
    {
        _settings.IsDockModeEnabled = false;
        _keyboardHookService?.Dispose();
        _keyboardHookService = null;
        CloseDockWindow();

        Win32Native.SetNativeTaskbarVisible(true);

        if (save)
        {
            _storageService.ScheduleSave(_settings);
        }

        if (updateStatus)
        {
            ApplyNonDockSettings();
            _watcherService.Start();
            StatusTextBlock.Text = "Dock desactivado — barra nativa restaurada.";
        }
    }

    private void InstallKeyboardHook()
    {
        if (_keyboardHookService != null)
        {
            return;
        }

        var hook = new KeyboardHookService(() =>
        {
            if (_settings.IsDockModeEnabled)
            {
                _dockWindow?.ToggleStartMenu();
            }
        }, () => _settings.CaptureWinKey);

        try
        {
            hook.Install();
            _keyboardHookService = hook;
        }
        catch (Win32Exception ex)
        {
            hook.Dispose();
            StatusTextBlock.Text = $"No se pudo activar la tecla Inicio: {ex.Message}";
        }
    }

    private void BringSettingsToFront()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    private void SyncDockIfActive()
    {
        ApplySharedPanelTheme();
        _dockWindow?.ApplySettings(_settings);
        _statusAreaSettingsPreviewIcons?.Refresh();
        UpdateStatusAreaSettingsPreview();
    }

    private void StartMenuToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi || sender is not CheckBox toggle)
        {
            return;
        }

        bool enabled = toggle.IsChecked == true;
        if (ReferenceEquals(toggle, CaptureWinKeyToggle))
        {
            _settings.CaptureWinKey = enabled;
        }
        else if (ReferenceEquals(toggle, AutoFocusSearchOnOpenToggle))
        {
            _settings.AutoFocusSearchOnOpen = enabled;
        }
        else if (ReferenceEquals(toggle, ShowPinnedAppsInStartToggle))
        {
            _settings.ShowPinnedAppsInStart = enabled;
        }
        else if (ReferenceEquals(toggle, ShowRecentAppsInStartToggle))
        {
            _settings.ShowRecentAppsInStart = enabled;
        }
        else if (ReferenceEquals(toggle, ShowPowerButtonsInStartToggle))
        {
            _settings.ShowPowerButtonsInStart = enabled;
        }

        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = $"{toggle.Tag}: {(enabled ? "activado" : "desactivado")}.";
    }

    private void StartMenuHeightSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.StartMenuHeight = (int)Math.Round(StartMenuHeightSlider.Value);
        StartMenuHeightValueText.Text = $"{_settings.StartMenuHeight} px";
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = $"Altura del menú de Inicio: {_settings.StartMenuHeight} px.";
    }

    private void ApplySharedPanelTheme()
    {
        uint abgr = _settings.SyncThemeAcrossWindows
            ? _settings.GradientColorAbgr
            : _settings.PanelTintColorAbgr;
        byte alpha = (byte)((abgr >> 24) & 0xFF);
        byte red = (byte)(abgr & 0xFF);
        byte green = (byte)((abgr >> 8) & 0xFF);
        byte blue = (byte)((abgr >> 16) & 0xFF);

        if (_settings.SyncThemeAcrossWindows)
        {
            switch (_settings.StyleMode)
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

        }

        if (abgr == 0 && _settings.SyncThemeAcrossWindows && TintNoneRadio.IsChecked == true)
        {
            if (_settings.StyleMode == TaskbarStyleMode.Normal)
            {
                alpha = 0xE6;
            }

            red = 0x14;
            green = 0x14;
            blue = 0x16;
        }

        Color panelColor = Color.FromArgb(alpha, red, green, blue);
        Color cardColor = Color.FromArgb(
            (byte)Math.Min(255, (int)Math.Round(alpha * 0.9)),
            (byte)Math.Min(255, red + 8),
            (byte)Math.Min(255, green + 8),
            (byte)Math.Min(255, blue + 10));
        Application.Current.Resources["SurfacePanelBrush"] = new SolidColorBrush(panelColor);
        Application.Current.Resources["SurfaceCardBrush"] = new SolidColorBrush(cardColor);
        Application.Current.Resources["SurfaceBorderBrush"] = new SolidColorBrush(
            Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
        Application.Current.Resources["PanelCornerRadius"] = new CornerRadius(
            _settings.SyncThemeAcrossWindows ? Math.Clamp(_settings.CornerRadius, 0, 24) : 14);
    }

    private FontFamily? FindInstalledFont(string familyName)
        => _installedFontFamilies.FirstOrDefault(font =>
            string.Equals(font.Source, familyName, StringComparison.OrdinalIgnoreCase));

    private void ApplyAppFontFamily(string familyName)
    {
        FontFamily effectiveFont = FindInstalledFont(familyName)
            ?? FindInstalledFont("Segoe UI")
            ?? new FontFamily("Segoe UI");
        Application.Current.Resources["AppFontFamily"] = effectiveFont;
    }

    private void FontFamilyComboBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi || FontFamilyComboBox.SelectedItem is not FontFamily fontFamily)
        {
            return;
        }

        _settings.FontFamilyName = fontFamily.Source;
        ApplyAppFontFamily(_settings.FontFamilyName);
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = $"Tipografía aplicada: {fontFamily.Source}.";
    }

    private void SyncThemeAcrossWindowsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.SyncThemeAcrossWindows = SyncThemeAcrossWindowsToggle.IsChecked == true;
        PanelThemeCustomizationPanel.Visibility = _settings.SyncThemeAcrossWindows
            ? Visibility.Collapsed
            : Visibility.Visible;
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = _settings.SyncThemeAcrossWindows
            ? "Tema del Dock sincronizado con todos los paneles."
            : "Personalización independiente de paneles activada.";
    }

    private void PanelTintColor_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi || sender is not RadioButton { IsChecked: true, Tag: string hex } ||
            !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint bgr))
        {
            return;
        }

        byte alpha = (byte)Math.Round(PanelOpacitySlider.Value / 100.0 * 255.0);
        _settings.PanelTintColorAbgr = ((uint)alpha << 24) | (bgr & 0x00FFFFFFu);
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = "Tinte de paneles actualizado.";
    }

    private void PanelOpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        int percent = (int)e.NewValue;
        PanelOpacityValueText.Text = $"{percent}%";
        _settings.PanelTintColorAbgr =
            ((uint)Math.Round(percent / 100.0 * 255.0) << 24) |
            (_settings.PanelTintColorAbgr & 0x00FFFFFFu);
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = $"Opacidad de paneles: {percent}%";
    }

    private void SelectPanelTintSwatchByBgr(uint bgr)
    {
        RadioButton[] swatches =
        [
            PanelTintBlackRadio,
            PanelTintCharcoalRadio,
            PanelTintSlateRadio,
            PanelTintNavyRadio,
            PanelTintIndigoRadio
        ];

        foreach (RadioButton swatch in swatches)
        {
            if (swatch.Tag is string hex &&
                uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint swatchBgr) &&
                swatchBgr == bgr)
            {
                swatch.IsChecked = true;
                return;
            }
        }

        PanelTintCharcoalRadio.IsChecked = true;
    }

    private void DockModeToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        if (DockModeToggle.IsChecked == true)
        {
            EnableDockMode();
        }
        else
        {
            DisableDockMode();
        }
    }

    private void SeparatorsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        bool visible = SeparatorsToggle.IsChecked == true;
        _settings.ShowSeparators = visible;
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = $"Separadores: {(visible ? "visibles" : "ocultos")}";
    }

    private void AutoHideDockToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.AutoHideDock = AutoHideDockToggle.IsChecked == true;
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = _settings.AutoHideDock
            ? "Auto-ocultamiento del Dock activado."
            : "Auto-ocultamiento del Dock desactivado.";
    }

    private void WindowPreviewsToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.EnableWindowPreviews = WindowPreviewsToggle.IsChecked == true;
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = _settings.EnableWindowPreviews
            ? "Vistas previas del Dock activadas."
            : "Vistas previas del Dock desactivadas.";
    }

    private void WindowPreviewWidthSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.WindowPreviewWidth = WindowPreviewWidthSlider.Value;
        WindowPreviewWidthValueText.Text = $"{_settings.WindowPreviewWidth:0} px";
        _dockWindow?.UpdateWindowPreviewWidth(_settings.WindowPreviewWidth);
        _storageService.ScheduleSave(_settings);
    }

    private void FullWidthDockToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.FullWidthDock = FullWidthDockToggle.IsChecked == true;
        UpdateDockPreviewLayout();
        FullWidthAppsAlignmentPanel.Visibility = _settings.FullWidthDock
            ? Visibility.Visible
            : Visibility.Collapsed;
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = _settings.FullWidthDock
            ? "Dock expandido a casi todo el ancho de la pantalla."
            : "Dock compacto activado.";
    }

    private void FullWidthAppsAlignment_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi || AppsLeftRadio.IsChecked != true && AppsCenteredRadio.IsChecked != true)
        {
            return;
        }

        _settings.AlignAppsLeftInFullWidth = AppsLeftRadio.IsChecked == true;
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = _settings.AlignAppsLeftInFullWidth
            ? "Iconos alineados a la izquierda."
            : "Iconos centrados.";
    }

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState.Minimized;
    }

    private void MaximizeButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        HideToTray();
    }

    private TaskbarStyleMode GetSelectedStyleMode()
    {
        if (ModeTransparentRadio.IsChecked == true) return TaskbarStyleMode.Transparent;
        if (ModeBlurRadio.IsChecked == true) return TaskbarStyleMode.Blur;
        if (ModeAcrylicRadio.IsChecked == true) return TaskbarStyleMode.Acrylic;
        return TaskbarStyleMode.Normal;
    }

    private uint GetCurrentColorAbgr()
    {
        if (TintNoneRadio.IsChecked == true)
        {
            return 0x00000000;
        }

        byte alpha = (byte)Math.Round(OpacitySlider.Value / 100.0 * 255.0);
        uint bgr = GetSelectedTintBgr();
        return ((uint)alpha << 24) | (bgr & 0x00FFFFFFu);
    }

    private uint GetSelectedTintBgr()
    {
        RadioButton[] swatches =
        [
            TintBlackRadio,
            TintCharcoalRadio,
            TintSlateRadio,
            TintNavyRadio,
            TintIndigoRadio
        ];

        foreach (RadioButton swatch in swatches)
        {
            if (swatch.IsChecked == true &&
                swatch.Tag is string hex &&
                uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint bgr))
            {
                return bgr;
            }
        }

        return 0x000000u;
    }

    private void ApplyCurrentStyle(string reason)
    {
        TaskbarStyleMode mode = GetSelectedStyleMode();
        uint abgr = GetCurrentColorAbgr();

        _settings.StyleMode = mode;
        _settings.GradientColorAbgr = abgr;

        bool ok = _settings.IsDockModeEnabled ||
                  _watcherService.RequestStyleUpdate(mode, mode == TaskbarStyleMode.Normal ? 0x00000000u : abgr);
        _settings.GradientColorAbgr = abgr;
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        RefreshDockPreview();

        StatusTextBlock.Text = _settings.IsDockModeEnabled || ok
            ? reason
            : "No se encontró Shell_TrayWnd o falló Win32.";
    }

    private void StyleMode_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        TaskbarStyleMode mode = GetSelectedStyleMode();
        string label = mode switch
        {
            TaskbarStyleMode.Transparent => "Transparente",
            TaskbarStyleMode.Blur => "Blur",
            TaskbarStyleMode.Acrylic => "Acrílico",
            _ => "Normal"
        };

        ApplyCurrentStyle($"Estilo: {label}");
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        int percent = (int)e.NewValue;
        OpacityValueText.Text = $"{percent}%";

        TaskbarStyleMode mode = GetSelectedStyleMode();
        if (mode != TaskbarStyleMode.Normal)
        {
            ApplyCurrentStyle($"Opacidad: {percent}%");
        }
        else
        {
            _settings.GradientColorAbgr = GetCurrentColorAbgr();
            SyncDockIfActive();
            _storageService.ScheduleSave(_settings);
            RefreshDockPreview();
            StatusTextBlock.Text = $"Opacidad: {percent}%";
        }
    }

    private void TintColor_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi || sender is not RadioButton radio)
        {
            return;
        }

        string label = radio.ToolTip as string ?? "Tinte";
        TaskbarStyleMode mode = GetSelectedStyleMode();
        if (mode != TaskbarStyleMode.Normal)
        {
            ApplyCurrentStyle($"Tinte: {label}");
        }
        else
        {
            _settings.GradientColorAbgr = GetCurrentColorAbgr();
            SyncDockIfActive();
            _storageService.ScheduleSave(_settings);
            RefreshDockPreview();
            StatusTextBlock.Text = $"Tinte seleccionado: {label}";
        }
    }

    private void CornerRadiusSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        int radius = (int)e.NewValue;
        _settings.CornerRadius = radius;
        CornerRadiusValueText.Text = $"{radius} px";

        bool ok = _settings.IsDockModeEnabled || _geometryService.ApplyGeometry(_settings);
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        RefreshDockPreview();
        StatusTextBlock.Text = ok
            ? $"Esquinas: {radius} px"
            : "No se pudo aplicar el radio de esquinas.";
    }

    private void MarginSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        int lateral = (int)e.NewValue;
        int vertical = lateral;

        _settings.MarginLeft = lateral;
        _settings.MarginRight = lateral;
        _settings.MarginTop = vertical;
        _settings.MarginBottom = vertical;
        MarginValueText.Text = $"{lateral} px";

        bool ok = _settings.IsDockModeEnabled || _geometryService.ApplyGeometry(_settings);
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = ok
            ? $"Márgenes: {lateral} px"
            : "No se pudo aplicar el margen.";
    }

    private void AnimationType_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        bool isFade = AnimFadeRadio.IsChecked == true;
        _settings.AnimationType = isFade ? TaskbarAnimationType.Fade : TaskbarAnimationType.None;
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = isFade ? "Animación: Fade suave" : "Animación: Ninguna";
    }

    private void StartButtonToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        bool visible = StartButtonToggle.IsChecked == true;
        _settings.ShowStartButton = visible;

        bool ok = _settings.IsDockModeEnabled || _elementsService.SetStartButtonVisible(visible);
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = ok
            ? $"Botón de Inicio: {(visible ? "visible" : "oculto")}"
            : "No se encontró el botón de Inicio.";
    }

    private void TrayToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        bool visible = TrayToggle.IsChecked == true;
        _settings.ShowTrayAndClock = visible;

        bool ok = _settings.IsDockModeEnabled || _elementsService.SetTrayAndClockVisible(visible);
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = ok
            ? $"Bandeja/Reloj: {(visible ? "visible" : "oculto")}"
            : "No se encontró la bandeja del sistema.";
    }

    private void StatusElementToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi || sender is not CheckBox toggle)
        {
            return;
        }

        bool isVisible = toggle.IsChecked == true;
        if (ReferenceEquals(toggle, WifiToggle))
        {
            _settings.ShowWifiStatus = isVisible;
        }
        else if (ReferenceEquals(toggle, BatteryToggle))
        {
            _settings.ShowBatteryStatus = isVisible;
        }
        else if (ReferenceEquals(toggle, NotificationsToggle))
        {
            _settings.ShowNotifications = isVisible;
        }

        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        string label = ReferenceEquals(toggle, WifiToggle) ? "Wi-Fi"
            : ReferenceEquals(toggle, BatteryToggle) ? "Batería"
            : "Notificaciones";
        StatusTextBlock.Text = $"{label}: {(isVisible ? "visible" : "oculto")}";
    }

    private void StatusAreaBackgroundEnabledToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.StatusAreaBackgroundEnabled = StatusAreaBackgroundEnabledToggle.IsChecked == true;
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = _settings.StatusAreaBackgroundEnabled
            ? "Fondo del área de estado activado."
            : "Fondo del área de estado desactivado.";
    }

    private void StatusAreaBackgroundEdgeFadeEnabledToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi)
        {
            return;
        }

        _settings.StatusAreaBackgroundEdgeFadeEnabled =
            StatusAreaBackgroundEdgeFadeEnabledToggle.IsChecked == true;
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = _settings.StatusAreaBackgroundEdgeFadeEnabled
            ? "Integración de bordes activada."
            : "Integración de bordes desactivada.";
    }

    private void SelectStatusAreaBackgroundButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Seleccionar fondo del área de estado",
            Filter = "Imagen, GIF o video|*.png;*.jpg;*.jpeg;*.webp;*.gif;*.mp4;*.mov|Todos los archivos|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) == true)
        {
            OpenStatusAreaBackgroundEditor(dialog.FileName);
        }
    }

    private void EditStatusAreaBackgroundButton_Click(object sender, RoutedEventArgs e)
    {
        if (File.Exists(_settings.StatusAreaBackgroundPath))
        {
            OpenStatusAreaBackgroundEditor(_settings.StatusAreaBackgroundPath);
        }
    }

    private void RemoveStatusAreaBackgroundButton_Click(object sender, RoutedEventArgs e)
    {
        _settings.StatusAreaBackgroundEnabled = false;
        _settings.StatusAreaBackgroundPath = string.Empty;
        StatusAreaBackgroundEnabledToggle.IsChecked = false;
        UpdateStatusAreaBackgroundFileState();
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = "Fondo del área de estado quitado.";
    }

    private void OpenStatusAreaBackgroundEditor(string path)
    {
        var editor = new StatusAreaBackgroundEditorWindow(path, _settings, ApplyStatusAreaBackgroundAsync)
        {
            Owner = this
        };
        editor.ShowDialog();
    }

    private async Task ApplyStatusAreaBackgroundAsync(StatusAreaBackgroundEditorWindow editor)
    {
        _storageService.FlushPendingSave();
        bool previousEnabled = _settings.StatusAreaBackgroundEnabled;
        string previousPath = _settings.StatusAreaBackgroundPath;
        double previousDimOpacity = _settings.StatusAreaBackgroundDimOpacity;
        double previousShadowOpacity = _settings.StatusAreaBackgroundShadowOpacity;
        double previousScale = _settings.StatusAreaBackgroundScale;
        double previousOffsetX = _settings.StatusAreaBackgroundOffsetX;
        double previousOffsetY = _settings.StatusAreaBackgroundOffsetY;
        bool previousEdgeFadeEnabled = _settings.StatusAreaBackgroundEdgeFadeEnabled;

        _settings.StatusAreaBackgroundEnabled = true;
        _settings.StatusAreaBackgroundPath = editor.BackgroundPath;
        _settings.StatusAreaBackgroundDimOpacity = editor.DimOpacity;
        _settings.StatusAreaBackgroundShadowOpacity = editor.ShadowOpacity;
        _settings.StatusAreaBackgroundScale = editor.Scale;
        _settings.StatusAreaBackgroundOffsetX = editor.OffsetX;
        _settings.StatusAreaBackgroundOffsetY = editor.OffsetY;
        _settings.StatusAreaBackgroundEdgeFadeEnabled = editor.EdgeFadeEnabled;

        bool saved = await Task.Run(() => _storageService.SaveNow(_settings));
        if (!saved)
        {
            _settings.StatusAreaBackgroundEnabled = previousEnabled;
            _settings.StatusAreaBackgroundPath = previousPath;
            _settings.StatusAreaBackgroundDimOpacity = previousDimOpacity;
            _settings.StatusAreaBackgroundShadowOpacity = previousShadowOpacity;
            _settings.StatusAreaBackgroundScale = previousScale;
            _settings.StatusAreaBackgroundOffsetX = previousOffsetX;
            _settings.StatusAreaBackgroundOffsetY = previousOffsetY;
            _settings.StatusAreaBackgroundEdgeFadeEnabled = previousEdgeFadeEnabled;
            throw new IOException("No se pudo guardar la configuración en el archivo JSON.");
        }

        StatusAreaBackgroundEnabledToggle.IsChecked = true;
        StatusAreaBackgroundEdgeFadeEnabledToggle.IsChecked = _settings.StatusAreaBackgroundEdgeFadeEnabled;
        UpdateStatusAreaBackgroundFileState();
        SyncDockIfActive();
        StatusTextBlock.Text = "Fondo aplicado al área de estado.";
    }

    private void InitializeStatusAreaSettingsPreview()
    {
        _statusAreaSettingsPreviewMedia = new StatusAreaBackgroundMediaController(
            StatusAreaSettingsPreviewImage,
            StatusAreaSettingsPreviewVideo);
        _statusAreaSettingsPreviewMedia.SourceFailed += StatusAreaSettingsPreviewMedia_SourceFailed;
        StatusAreaSettingsPreviewVideo.MediaOpened += StatusAreaSettingsPreviewVideo_MediaOpened;

        _statusAreaSettingsPreviewIcons = new StatusAreaPreviewContent(_settings);
        StatusAreaSettingsPreviewContent.Child = _statusAreaSettingsPreviewIcons;
        _statusAreaSettingsPreviewEdgeFade = new StatusAreaEdgeFadeLayer();
        _statusAreaSettingsPreviewEdgeFade.SetDockBackgroundBrush(DockWindow.CreateDockBackgroundBrush(_settings));
        StatusAreaSettingsPreviewEdgeFadeLayer.Children.Add(_statusAreaSettingsPreviewEdgeFade);
    }

    private void DisposeStatusAreaSettingsPreview()
    {
        if (_statusAreaSettingsPreviewMedia is not null)
        {
            _statusAreaSettingsPreviewMedia.SourceFailed -= StatusAreaSettingsPreviewMedia_SourceFailed;
            StatusAreaSettingsPreviewVideo.MediaOpened -= StatusAreaSettingsPreviewVideo_MediaOpened;
            _statusAreaSettingsPreviewMedia.Dispose();
            _statusAreaSettingsPreviewMedia = null;
        }

        _statusAreaSettingsPreviewIcons?.Dispose();
        _statusAreaSettingsPreviewIcons = null;
        _statusAreaSettingsPreviewEdgeFade = null;
    }

    private void UpdateStatusAreaSettingsPreview()
    {
        _statusAreaSettingsPreviewIcons?.Refresh();
        _statusAreaSettingsPreviewEdgeFade?.SetDockBackgroundBrush(DockWindow.CreateDockBackgroundBrush(_settings));
        if (_statusAreaSettingsPreviewMedia is null)
        {
            return;
        }

        if (StatusBackgroundPage.Visibility != Visibility.Visible ||
            !_settings.StatusAreaBackgroundEnabled ||
            string.IsNullOrWhiteSpace(_settings.StatusAreaBackgroundPath) ||
            !File.Exists(_settings.StatusAreaBackgroundPath))
        {
            _statusAreaSettingsPreviewMedia.Stop();
            StatusAreaSettingsPreviewEdgeFadeLayer.Visibility = Visibility.Collapsed;
            StatusAreaSettingsPreviewDimLayer.Visibility = Visibility.Collapsed;
            StatusAreaSettingsPreviewShadowLayer.Visibility = Visibility.Collapsed;
            return;
        }

        if (!_statusAreaSettingsPreviewMedia.SetSource(_settings.StatusAreaBackgroundPath))
        {
            StatusAreaSettingsPreviewEdgeFadeLayer.Visibility = Visibility.Collapsed;
            StatusAreaSettingsPreviewDimLayer.Visibility = Visibility.Collapsed;
            StatusAreaSettingsPreviewShadowLayer.Visibility = Visibility.Collapsed;
            return;
        }

        StatusAreaSettingsPreviewEdgeFadeLayer.Visibility = _settings.StatusAreaBackgroundEdgeFadeEnabled
            ? Visibility.Visible
            : Visibility.Collapsed;
        StatusAreaSettingsPreviewDimLayer.Opacity = _settings.StatusAreaBackgroundDimOpacity;
        StatusAreaSettingsPreviewDimLayer.Visibility = Visibility.Visible;
        StatusAreaSettingsPreviewShadowLayer.Opacity = _settings.StatusAreaBackgroundShadowOpacity;
        StatusAreaSettingsPreviewShadowLayer.Visibility = _settings.StatusAreaBackgroundShadowOpacity > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        UpdateStatusAreaSettingsPreviewTransform();
    }

    private void UpdateStatusAreaSettingsPreviewTransform()
    {
        if (_statusAreaSettingsPreviewMedia is null)
        {
            return;
        }

        double sourceWidth = StatusAreaSettingsPreviewFrame.ActualWidth;
        double sourceHeight = StatusAreaSettingsPreviewFrame.ActualHeight;
        if (StatusAreaSettingsPreviewVideo.Visibility == Visibility.Visible &&
            StatusAreaSettingsPreviewVideo.NaturalVideoWidth > 0 &&
            StatusAreaSettingsPreviewVideo.NaturalVideoHeight > 0)
        {
            sourceWidth = StatusAreaSettingsPreviewVideo.NaturalVideoWidth;
            sourceHeight = StatusAreaSettingsPreviewVideo.NaturalVideoHeight;
        }
        else if (StatusAreaSettingsPreviewImage.Source is System.Windows.Media.Imaging.BitmapSource imageSource &&
                 imageSource.PixelWidth > 0 &&
                 imageSource.PixelHeight > 0)
        {
            sourceWidth = imageSource.PixelWidth;
            sourceHeight = imageSource.PixelHeight;
        }

        (double drawWidth, double drawHeight, double maxPanX, double maxPanY) =
            StatusAreaBackgroundEditorWindow.CalculateImageLayout(
                StatusAreaSettingsPreviewFrame.ActualWidth,
                StatusAreaSettingsPreviewFrame.ActualHeight,
                sourceWidth,
                sourceHeight,
                _settings.StatusAreaBackgroundScale);
        StatusAreaSettingsPreviewImage.Width = drawWidth;
        StatusAreaSettingsPreviewImage.Height = drawHeight;
        StatusAreaSettingsPreviewVideo.Width = drawWidth;
        StatusAreaSettingsPreviewVideo.Height = drawHeight;
        double left = -maxPanX + (_settings.StatusAreaBackgroundOffsetX * maxPanX);
        double top = -maxPanY + (_settings.StatusAreaBackgroundOffsetY * maxPanY);
        Canvas.SetLeft(StatusAreaSettingsPreviewImage, left);
        Canvas.SetTop(StatusAreaSettingsPreviewImage, top);
        Canvas.SetLeft(StatusAreaSettingsPreviewVideo, left);
        Canvas.SetTop(StatusAreaSettingsPreviewVideo, top);
    }

    private void StatusAreaSettingsPreviewFrame_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdateStatusAreaSettingsPreviewTransform();

    private void StatusAreaSettingsPreviewVideo_MediaOpened(object sender, RoutedEventArgs e)
        => UpdateStatusAreaSettingsPreviewTransform();

    private void StatusAreaSettingsPreviewMedia_SourceFailed(object? sender, EventArgs e)
    {
        StatusAreaSettingsPreviewEdgeFadeLayer.Visibility = Visibility.Collapsed;
        StatusAreaSettingsPreviewDimLayer.Visibility = Visibility.Collapsed;
        StatusAreaSettingsPreviewShadowLayer.Visibility = Visibility.Collapsed;
    }

    private void UpdateStatusAreaBackgroundFileState()
    {
        string path = _settings.StatusAreaBackgroundPath;
        bool fileExists = !string.IsNullOrWhiteSpace(path) &&
                          File.Exists(path) &&
                          StatusAreaBackgroundMediaController.IsSupportedPath(path);
        StatusAreaBackgroundPathText.Text = fileExists
            ? path
            : string.IsNullOrWhiteSpace(path)
                ? "No hay ningún fondo seleccionado."
                : "El archivo seleccionado no está disponible o no es compatible.";
        EditStatusAreaBackgroundButton.IsEnabled = fileExists;
        RemoveStatusAreaBackgroundButton.IsEnabled = !string.IsNullOrWhiteSpace(path);
    }

    private void ClockFormat_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isUpdatingUi || sender is not RadioButton { IsChecked: true })
        {
            return;
        }

        _settings.Use24HourClock = ReferenceEquals(sender, Clock24HourRadio);
        SyncDockIfActive();
        _storageService.ScheduleSave(_settings);
        StatusTextBlock.Text = _settings.Use24HourClock
            ? "Formato de hora: 24 horas."
            : "Formato de hora: 12 horas.";
    }

    private void OpenStartMenuPreview_Click(object sender, RoutedEventArgs e)
    {
        if (_settings.IsDockModeEnabled && _dockWindow is not null)
        {
            _dockWindow.ToggleStartMenu();
            StatusTextBlock.Text = "Menú de Inicio abierto.";
        }
        else
        {
            StatusTextBlock.Text = "Activa el Dock para abrir el menú Inicio integrado.";
            SetActiveSection("Dock");
        }
    }

    private void ExportSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Exportar ajustes de TBarX",
            FileName = "TBarX-settings.json",
            DefaultExt = ".json",
            AddExtension = true,
            Filter = "Configuración JSON (*.json)|*.json"
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            string json = JsonSerializer.Serialize(_settings, BackupJsonOptions);
            File.WriteAllText(dialog.FileName, json);
            StatusTextBlock.Text = "Respaldo JSON exportado.";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusTextBlock.Text = "No se pudo exportar el respaldo JSON.";
            MessageBox.Show(
                this,
                $"No se pudo guardar el archivo de configuración.{Environment.NewLine}{exception.Message}",
                "Error al exportar",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void ImportSettingsButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Importar ajustes de TBarX",
            Filter = "Configuración JSON (*.json)|*.json|Todos los archivos (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            string json = File.ReadAllText(dialog.FileName);
            TaskbarSettings? imported = JsonSerializer.Deserialize<TaskbarSettings>(json, BackupJsonOptions);
            if (imported is null)
            {
                throw new JsonException("El archivo no contiene una configuración válida.");
            }

            ApplyImportedSettings(SettingsStorageService.Sanitize(imported));
            if (!_storageService.SaveNow(_settings))
            {
                StatusTextBlock.Text = "Ajustes aplicados, pero no se pudieron guardar en el almacenamiento de TBarX.";
                MessageBox.Show(
                    this,
                    "La configuración se aplicó, pero no se pudo guardar en el almacenamiento de TBarX.",
                    "Error al guardar",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                return;
            }

            StatusTextBlock.Text = "Configuración JSON importada.";
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            StatusTextBlock.Text = "No se pudo importar el archivo JSON.";
            MessageBox.Show(
                this,
                $"No se pudo cargar la configuración.{Environment.NewLine}{exception.Message}",
                "Error al importar",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void ApplyImportedSettings(TaskbarSettings imported)
    {
        _settings.StyleMode = imported.StyleMode;
        _settings.GradientColorAbgr = imported.GradientColorAbgr;
        _settings.CornerRadius = imported.CornerRadius;
        _settings.SyncThemeAcrossWindows = imported.SyncThemeAcrossWindows;
        _settings.PanelTintColorAbgr = imported.PanelTintColorAbgr;
        _settings.Height = imported.Height;
        _settings.MarginLeft = imported.MarginLeft;
        _settings.MarginTop = imported.MarginTop;
        _settings.MarginRight = imported.MarginRight;
        _settings.MarginBottom = imported.MarginBottom;
        _settings.AnimationType = imported.AnimationType;
        _settings.ShowStartButton = imported.ShowStartButton;
        _settings.ShowTrayAndClock = imported.ShowTrayAndClock;
        _settings.ShowSeparators = imported.ShowSeparators;
        _settings.ShowWifiStatus = imported.ShowWifiStatus;
        _settings.ShowBatteryStatus = imported.ShowBatteryStatus;
        _settings.ShowNotifications = imported.ShowNotifications;
        _settings.Use24HourClock = imported.Use24HourClock;
        _settings.StatusAreaBackgroundEnabled = imported.StatusAreaBackgroundEnabled;
        _settings.StatusAreaBackgroundPath = imported.StatusAreaBackgroundPath;
        _settings.StatusAreaBackgroundDimOpacity = imported.StatusAreaBackgroundDimOpacity;
        _settings.StatusAreaBackgroundShadowOpacity = imported.StatusAreaBackgroundShadowOpacity;
        _settings.StatusAreaBackgroundScale = imported.StatusAreaBackgroundScale;
        _settings.StatusAreaBackgroundOffsetX = imported.StatusAreaBackgroundOffsetX;
        _settings.StatusAreaBackgroundOffsetY = imported.StatusAreaBackgroundOffsetY;
        _settings.StatusAreaBackgroundEdgeFadeEnabled = imported.StatusAreaBackgroundEdgeFadeEnabled;
        _settings.IsDockModeEnabled = imported.IsDockModeEnabled;
        _settings.AutoHideDock = imported.AutoHideDock;
        _settings.EnableWindowPreviews = imported.EnableWindowPreviews;
        _settings.WindowPreviewWidth = imported.WindowPreviewWidth;
        _settings.FullWidthDock = imported.FullWidthDock;
        _settings.AlignAppsLeftInFullWidth = imported.AlignAppsLeftInFullWidth;
        _settings.LockDock = imported.LockDock;
        _settings.FontFamilyName = imported.FontFamilyName;
        _settings.DockAppOrder = [.. imported.DockAppOrder];
        _settings.EnableBorderGlow = imported.EnableBorderGlow;
        _settings.SyncLightingToModals = imported.SyncLightingToModals;
        _settings.BorderRgbMode = imported.BorderRgbMode;
        _settings.BorderStaticColorHex = imported.BorderStaticColorHex;
        _settings.BorderThicknessPx = imported.BorderThicknessPx;
        _settings.RgbSpeed = imported.RgbSpeed;
        _settings.EnableAuraShadow = imported.EnableAuraShadow;
        _settings.AuraFollowsRgb = imported.AuraFollowsRgb;
        _settings.AuraColorHex = imported.AuraColorHex;
        _settings.AuraIntensity = imported.AuraIntensity;

        SyncUiFromSettings();
        ApplySharedPanelTheme();
        if (_settings.IsDockModeEnabled)
        {
            EnableDockMode(save: false);
        }
        else
        {
            DisableDockMode(updateStatus: false, save: false);
            ApplyNonDockSettings();
            _watcherService.Start();
        }
    }

    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        MessageBoxResult result = MessageBox.Show(
            this,
            "Se restaurarán los ajustes predeterminados de TBarX. ¿Quieres continuar?",
            "Restaurar valores por defecto",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (result != MessageBoxResult.Yes)
        {
            return;
        }

        ApplyImportedSettings(TaskbarSettings.CreateDefaults());
        if (_storageService.SaveNow(_settings))
        {
            StatusTextBlock.Text = "Valores restaurados por defecto.";
        }
        else
        {
            StatusTextBlock.Text = "Ajustes restaurados, pero no se pudieron guardar.";
            MessageBox.Show(
                this,
                "Los ajustes se restauraron en esta sesión, pero no se pudieron guardar en el almacenamiento de TBarX.",
                "Error al guardar",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }
}
