using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using TBarX.Core;
using TBarX.Models;

namespace TBarX.Views;

public partial class StatusAreaBackgroundEditorWindow : Window
{
    private readonly StatusAreaBackgroundMediaController _mediaController;
    private readonly StatusAreaPreviewContent _previewIcons;
    private readonly StatusAreaEdgeFadeLayer _edgeFadeLayer;
    private readonly Func<StatusAreaBackgroundEditorWindow, Task> _applyChanges;
    private bool _isInitializing;
    private bool _isInitialized;
    private bool _isApplying;
    private bool _isMediaAvailable;

    public string BackgroundPath { get; }
    public double DimOpacity => DimSlider.Value / 100;
    public double ShadowOpacity => ShadowSlider.Value / 100;
    public double Scale => ScaleSlider.Value;
    public double OffsetX => OffsetXSlider.Value;
    public double OffsetY => OffsetYSlider.Value;
    public bool EdgeFadeEnabled => StatusAreaBackgroundEdgeFadeEnabledToggle.IsChecked == true;

    public StatusAreaBackgroundEditorWindow(
        string backgroundPath,
        TaskbarSettings settings,
        Func<StatusAreaBackgroundEditorWindow, Task> applyChanges)
    {
        ArgumentNullException.ThrowIfNull(settings);
        BackgroundPath = backgroundPath ?? throw new ArgumentNullException(nameof(backgroundPath));
        _applyChanges = applyChanges ?? throw new ArgumentNullException(nameof(applyChanges));

        InitializeComponent();
        _edgeFadeLayer = new StatusAreaEdgeFadeLayer();
        _edgeFadeLayer.SetDockBackgroundBrush(DockWindow.CreateDockBackgroundBrush(settings));
        PreviewEdgeFadeLayer.Children.Add(_edgeFadeLayer);
        _previewIcons = new StatusAreaPreviewContent(settings);
        PreviewContent.Child = _previewIcons;
        _mediaController = new StatusAreaBackgroundMediaController(PreviewImage, PreviewVideo);
        _mediaController.SourceFailed += PreviewMedia_SourceFailed;
        PreviewVideo.MediaOpened += PreviewVideo_MediaOpened;
        Closed += (_, _) =>
        {
            _mediaController.SourceFailed -= PreviewMedia_SourceFailed;
            PreviewVideo.MediaOpened -= PreviewVideo_MediaOpened;
            _mediaController.Dispose();
            _previewIcons.Dispose();
        };

        _isInitializing = true;
        StatusAreaBackgroundEdgeFadeEnabledToggle.IsChecked = settings.StatusAreaBackgroundEdgeFadeEnabled;
        DimSlider.Value = settings.StatusAreaBackgroundDimOpacity * 100;
        ShadowSlider.Value = settings.StatusAreaBackgroundShadowOpacity * 100;
        ScaleSlider.Value = settings.StatusAreaBackgroundScale;
        OffsetXSlider.Value = settings.StatusAreaBackgroundOffsetX;
        OffsetYSlider.Value = settings.StatusAreaBackgroundOffsetY;
        _isInitializing = false;
        _isInitialized = true;
        UpdatePreview();

        _isMediaAvailable = _mediaController.SetSource(BackgroundPath);
        if (!_isMediaAvailable)
        {
            PreviewErrorPanel.Visibility = Visibility.Visible;
        }
        UpdateEdgeFadeVisibility();
        UpdatePreviewTransform();
    }

    private void PreviewSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isInitializing)
        {
            UpdatePreview();
        }
    }

    private void EdgeFadeToggle_Changed(object sender, RoutedEventArgs e)
        => UpdateEdgeFadeVisibility();

    private void UpdateEdgeFadeVisibility()
        => PreviewEdgeFadeLayer.Visibility = _isMediaAvailable && EdgeFadeEnabled
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void PreviewFrame_SizeChanged(object sender, SizeChangedEventArgs e)
        => UpdatePreviewTransform();

    private void UpdatePreview()
    {
        if (!_isInitialized)
        {
            return;
        }

        DimValueText.Text = $"{DimSlider.Value:0}%";
        ShadowValueText.Text = $"{ShadowSlider.Value:0}%";
        ScaleValueText.Text = $"{ScaleSlider.Value:0.00}×";
        OffsetXValueText.Text = $"{OffsetXSlider.Value * 100:0}%";
        OffsetYValueText.Text = $"{OffsetYSlider.Value * 100:0}%";
        PreviewDimLayer.Opacity = DimOpacity;
        PreviewShadowLayer.Opacity = ShadowOpacity;
        UpdatePreviewTransform();
    }

    private void UpdatePreviewTransform()
    {
        if (!_isInitialized)
        {
            return;
        }

        (double sourceWidth, double sourceHeight) = GetPreviewMediaSize();
        (double drawWidth, double drawHeight, double maxPanX, double maxPanY) = CalculateImageLayout(
            PreviewFrame.ActualWidth,
            PreviewFrame.ActualHeight,
            sourceWidth,
            sourceHeight,
            ScaleSlider.Value);
        PreviewImage.Width = drawWidth;
        PreviewImage.Height = drawHeight;
        PreviewVideo.Width = drawWidth;
        PreviewVideo.Height = drawHeight;
        double left = -maxPanX + (OffsetXSlider.Value * maxPanX);
        double top = -maxPanY + (OffsetYSlider.Value * maxPanY);
        Canvas.SetLeft(PreviewImage, left);
        Canvas.SetTop(PreviewImage, top);
        Canvas.SetLeft(PreviewVideo, left);
        Canvas.SetTop(PreviewVideo, top);
    }

    private (double Width, double Height) GetPreviewMediaSize()
    {
        if (PreviewVideo.Visibility == Visibility.Visible &&
            PreviewVideo.NaturalVideoWidth > 0 &&
            PreviewVideo.NaturalVideoHeight > 0)
        {
            return (PreviewVideo.NaturalVideoWidth, PreviewVideo.NaturalVideoHeight);
        }

        if (PreviewImage.Source is BitmapSource imageSource &&
            imageSource.PixelWidth > 0 &&
            imageSource.PixelHeight > 0)
        {
            return (imageSource.PixelWidth, imageSource.PixelHeight);
        }

        return (PreviewFrame.ActualWidth, PreviewFrame.ActualHeight);
    }

    internal static (double Width, double Height, double MaxPanX, double MaxPanY) CalculateImageLayout(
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

    private void PreviewVideo_MediaOpened(object sender, RoutedEventArgs e)
        => UpdatePreviewTransform();

    private async void ApplyButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isApplying)
        {
            return;
        }

        _isApplying = true;
        ApplyButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        EditorCloseButton.IsEnabled = false;
        ApplyButton.Content = "Aplicando...";
        ApplyErrorText.Visibility = Visibility.Collapsed;

        try
        {
            await _applyChanges(this);
            DialogResult = true;
        }
        catch (Exception exception)
        {
            ApplyErrorText.Text = $"No se pudo aplicar el fondo: {exception.Message}";
            ApplyErrorText.Visibility = Visibility.Visible;
            ApplyButton.Content = "Aplicar a la barra";
            ApplyButton.IsEnabled = true;
            CancelButton.IsEnabled = true;
            EditorCloseButton.IsEnabled = true;
            _isApplying = false;
        }
    }

    private void PreviewMedia_SourceFailed(object? sender, EventArgs e)
    {
        _isMediaAvailable = false;
        PreviewErrorPanel.Visibility = Visibility.Visible;
        UpdateEdgeFadeVisibility();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
        => DialogResult = false;

    private void EditorWindow_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && !_isApplying)
        {
            DialogResult = false;
        }
    }

    private void EditorWindow_Loaded(object sender, RoutedEventArgs e)
    {
        Rect workArea = SystemParameters.WorkArea;
        const double dockClearance = 76;
        double availableHeight = Math.Max(0, workArea.Height - dockClearance);
        MaxHeight = availableHeight;
        UpdateLayout();
        Left = workArea.Left + Math.Max(0, (workArea.Width - ActualWidth) / 2);
        Top = workArea.Top + Math.Max(0, (availableHeight - ActualHeight) / 2);
    }

    private void WindowHeader_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            DragMove();
        }
    }
}

internal sealed class StatusAreaPreviewContent : Grid, IDisposable
{
    private static readonly Brush TextBrush = new SolidColorBrush(Color.FromRgb(0xD4, 0xD4, 0xD8));
    private static readonly Brush NormalBatteryBrush = new SolidColorBrush(Color.FromRgb(0xF4, 0xF4, 0xF5));
    private static readonly Brush ChargingBatteryBrush = new SolidColorBrush(Color.FromRgb(0x4A, 0xDE, 0x80));
    private static readonly Brush LowBatteryBrush = new SolidColorBrush(Color.FromRgb(0xEF, 0x44, 0x44));

    private readonly TaskbarSettings _settings;
    private readonly Rectangle _rightSeparator;
    private readonly Grid _wifiButton;
    private readonly Grid _batteryButton;
    private readonly Grid _notificationsButton;
    private readonly Rectangle _batteryFill;
    private readonly Path _batteryChargingIcon;
    private readonly TextBlock _clockTimeText;
    private readonly TextBlock _clockAmPmText;
    private readonly TextBlock _clockDateText;
    private readonly Border _clockPanel;
    private readonly DispatcherTimer _timer;
    private int _batteryRefreshCountdown;
    private bool _disposed;

    public StatusAreaPreviewContent(TaskbarSettings settings)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        Width = 260;
        Height = 52;
        ClipToBounds = true;
        IsHitTestVisible = false;

        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left
        };

        _rightSeparator = new Rectangle
        {
            Width = 1,
            Height = 26,
            Fill = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(8, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        iconPanel.Children.Add(_rightSeparator);

        iconPanel.Children.Add(CreateIconSlot(
            CreateGlyph("\uE713", 16, new SolidColorBrush(Color.FromRgb(0xE4, 0xE4, 0xE7))),
            hasFollowingIcon: true));
        iconPanel.Children.Add(CreateIconSlot(CreateTaskViewIcon(), hasFollowingIcon: true));
        _wifiButton = CreateIconSlot(CreateGlyph("\uE701", 15, TextBrush), hasFollowingIcon: true);
        iconPanel.Children.Add(_wifiButton);
        (_batteryButton, _batteryFill, _batteryChargingIcon) = CreateBatteryIconSlot();
        iconPanel.Children.Add(_batteryButton);
        _notificationsButton = CreateIconSlot(CreateGlyph("\uE7F4", 15, TextBrush), hasFollowingIcon: false);
        iconPanel.Children.Add(_notificationsButton);
        Children.Add(iconPanel);

        _clockTimeText = new TextBlock
        {
            Text = "00:00",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(Color.FromRgb(0xF4, 0xF4, 0xF5)),
            VerticalAlignment = VerticalAlignment.Center,
            LineHeight = 15
        };
        _clockAmPmText = new TextBlock
        {
            Text = "AM",
            FontSize = 9.5,
            Foreground = new SolidColorBrush(Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF)),
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(3, 0, 0, 1)
        };
        var timeRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { _clockTimeText, _clockAmPmText }
        };
        _clockDateText = new TextBlock
        {
            Text = "01/01/2026",
            FontSize = 10,
            Foreground = new SolidColorBrush(Color.FromRgb(0xB4, 0xB8, 0xC4)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 1, 0, 0)
        };
        _clockPanel = new Border
        {
            Margin = new Thickness(14, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = Brushes.Transparent,
            Child = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { timeRow, _clockDateText }
            }
        };
        Grid.SetColumn(_clockPanel, 1);
        Children.Add(_clockPanel);

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _timer.Tick += Timer_Tick;
        _timer.Start();
        Refresh();
    }

    public void Refresh(bool refreshBattery = true)
    {
        if (_disposed)
        {
            return;
        }

        _rightSeparator.Visibility = _settings.ShowSeparators ? Visibility.Visible : Visibility.Collapsed;
        _wifiButton.Visibility = _settings.ShowWifiStatus ? Visibility.Visible : Visibility.Collapsed;
        _batteryButton.Visibility = _settings.ShowBatteryStatus ? Visibility.Visible : Visibility.Collapsed;
        _notificationsButton.Visibility = _settings.ShowNotifications ? Visibility.Visible : Visibility.Collapsed;
        _clockPanel.Visibility = _settings.ShowTrayAndClock ? Visibility.Visible : Visibility.Collapsed;

        DateTime now = DateTime.Now;
        _clockTimeText.Text = now.ToString(_settings.Use24HourClock ? "HH:mm" : "h:mm");
        _clockAmPmText.Text = now.ToString("tt", System.Globalization.CultureInfo.CurrentCulture);
        _clockAmPmText.Visibility = _settings.Use24HourClock ? Visibility.Collapsed : Visibility.Visible;
        _clockDateText.Text = now.ToString("dd/MM/yyyy");

        if (refreshBattery)
        {
            if (!Win32Native.GetSystemPowerStatus(out Win32Native.SYSTEM_POWER_STATUS status) ||
                status.BatteryLifePercent == byte.MaxValue ||
                (status.BatteryFlag & 0x80) != 0)
            {
                _batteryFill.Width = 0;
                _batteryFill.Fill = NormalBatteryBrush;
                _batteryChargingIcon.Visibility = Visibility.Collapsed;
                return;
            }

            int percent = Math.Clamp((int)status.BatteryLifePercent, 0, 100);
            bool isCharging = status.ACLineStatus == 1;
            _batteryFill.Width = 15 * percent / 100d;
            _batteryFill.Fill = isCharging
                ? ChargingBatteryBrush
                : percent <= 20 && status.ACLineStatus == 0
                    ? LowBatteryBrush
                    : NormalBatteryBrush;
            _batteryChargingIcon.Visibility = isCharging ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        _timer.Tick -= Timer_Tick;
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        _batteryRefreshCountdown = (_batteryRefreshCountdown + 1) % 10;
        Refresh(refreshBattery: _batteryRefreshCountdown == 0);
    }

    private static Grid CreateIconSlot(UIElement icon, bool hasFollowingIcon)
    {
        if (icon is FrameworkElement frameworkElement)
        {
            frameworkElement.HorizontalAlignment = HorizontalAlignment.Center;
            frameworkElement.VerticalAlignment = VerticalAlignment.Center;
        }

        var slot = new Grid
        {
            Width = 18,
            Height = 18,
            Margin = new Thickness(0, 0, hasFollowingIcon ? 10 : 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        slot.Children.Add(icon);
        return slot;
    }

    private static Grid CreateTaskViewIcon()
    {
        var icon = new Grid { Width = 17, Height = 17 };
        icon.Children.Add(new Border
        {
            Width = 12,
            Height = 10,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x16)),
            BorderBrush = TextBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(1)
        });
        icon.Children.Add(new Border
        {
            Width = 12,
            Height = 10,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = new SolidColorBrush(Color.FromRgb(0x10, 0x12, 0x16)),
            BorderBrush = TextBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(1)
        });
        return icon;
    }

    private static TextBlock CreateGlyph(string text, double size, Brush foreground)
        => new()
        {
            Text = text,
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = size,
            Foreground = foreground,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

    private static (Grid Button, Rectangle Fill, Path ChargingIcon) CreateBatteryIconSlot()
    {
        var icon = new Grid { Width = 22, Height = 14 };
        var fill = new Rectangle
        {
            Width = 0,
            Height = 6,
            Margin = new Thickness(1, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = NormalBatteryBrush
        };
        icon.Children.Add(new Border
        {
            Width = 18,
            Height = 10,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            BorderBrush = TextBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(1),
            Child = fill
        });
        icon.Children.Add(new Border
        {
            Width = 2,
            Height = 4,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Background = TextBrush,
            CornerRadius = new CornerRadius(0, 1, 1, 0)
        });
        var charging = new Path
        {
            Data = Geometry.Parse("M 5,0 L 0,5 H 3 L 2,10 L 7,4 H 4 Z"),
            Width = 6,
            Height = 9,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Fill = ChargingBatteryBrush,
            Stretch = Stretch.Fill,
            Visibility = Visibility.Collapsed
        };
        icon.Children.Add(charging);
        var viewbox = new Viewbox
        {
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            Child = icon
        };
        return (CreateIconSlot(viewbox, hasFollowingIcon: true), fill, charging);
    }
}

internal sealed class StatusAreaEdgeFadeLayer : Grid
{
    public StatusAreaEdgeFadeLayer()
    {
        IsHitTestVisible = false;
        Children.Add(CreateOverlay(
            new Point(0, 0.5),
            new Point(1, 0.5),
            (0, 255), (0.06, 245), (0.22, 0), (0.78, 0), (0.94, 245), (1, 255)));
        Children.Add(CreateOverlay(
            new Point(0.5, 0),
            new Point(0.5, 1),
            (0, 72), (0.1, 54), (0.42, 0), (1, 0)));
        Children.Add(CreateOverlay(
            new Point(0.5, 0),
            new Point(0.5, 1),
            (0, 0), (0.58, 0), (0.9, 48), (1, 72)));
    }

    public void SetDockBackgroundBrush(Brush background)
    {
        if (background is not SolidColorBrush solid)
        {
            throw new ArgumentException("El fondo actual del Dock debe ser un pincel sólido.", nameof(background));
        }

        Color source = solid.Color;
        var opaqueBrush = new SolidColorBrush(Color.FromRgb(source.R, source.G, source.B));
        opaqueBrush.Freeze();
        foreach (Rectangle overlay in Children.OfType<Rectangle>())
        {
            overlay.Fill = opaqueBrush;
        }
    }

    private static Rectangle CreateOverlay(Point start, Point end, params (double Offset, byte Alpha)[] stops)
    {
        var gradientStops = new GradientStopCollection();
        foreach ((double offset, byte alpha) in stops)
        {
            gradientStops.Add(new GradientStop(Color.FromArgb(alpha, 255, 255, 255), offset));
        }

        return new Rectangle
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            OpacityMask = new LinearGradientBrush(gradientStops, start, end),
            IsHitTestVisible = false
        };
    }
}
