using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using TBarX.Core;
using TBarX.Models;

namespace TBarX.Views;

public partial class WindowPreviewPopup : Window
{
    private const uint DwmTnpRectDestination = 0x00000001;
    private const uint DwmTnpOpacity = 0x00000004;
    private const uint DwmTnpVisible = 0x00000008;
    private const double MaxPreviewHeight = 210;
    private const int ShowAnimationDurationMs = 165;
    private const int HideAnimationDurationMs = 155;

    private readonly IntPtr _sourceWindow;
    private readonly Action<IntPtr> _activateWindow;
    private readonly Action _refreshRunningApps;
    private readonly TranslateTransform _previewTranslation = new();
    private IntPtr _thumbnail;
    private Win32Native.SIZE _sourceSize;
    private double _maxPreviewWidth;
    private bool _isClosing;

    public WindowPreviewPopup(
        IntPtr sourceWindow,
        string title,
        ImageSource? icon,
        double maxPreviewWidth,
        Action<IntPtr> activateWindow,
        Action refreshRunningApps)
    {
        InitializeComponent();
        _sourceWindow = sourceWindow;
        _activateWindow = activateWindow ?? throw new ArgumentNullException(nameof(activateWindow));
        _refreshRunningApps = refreshRunningApps ?? throw new ArgumentNullException(nameof(refreshRunningApps));
        _maxPreviewWidth = ClampPreviewWidth(maxPreviewWidth);
        PreviewRoot.RenderTransform = _previewTranslation;
        WindowTitle.Text = string.IsNullOrWhiteSpace(title) ? "Ventana abierta" : title;
        WindowIcon.Source = icon;
        Closed += (_, _) => UnregisterThumbnail();
    }

    public void ApplyBorderSettings(TaskbarSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        BorderLightingService.ApplyModalBorder(
            PreviewRoot,
            settings,
            TryFindResource("SurfaceBorderBrush") as Brush
                ?? new SolidColorBrush(Color.FromRgb(0x32, 0x32, 0x38)),
            Color.FromRgb(0x32, 0x32, 0x38));
    }

    public bool ShowPreview()
    {
        if (_sourceWindow == IntPtr.Zero || !Win32Native.IsWindow(_sourceWindow))
        {
            return false;
        }

        IntPtr destinationWindow = new WindowInteropHelper(this).EnsureHandle();
        if (destinationWindow == IntPtr.Zero ||
            Win32Native.DwmRegisterThumbnail(destinationWindow, _sourceWindow, out _thumbnail) != 0)
        {
            _thumbnail = IntPtr.Zero;
            return false;
        }

        if (Win32Native.DwmQueryThumbnailSourceSize(_thumbnail, out _sourceSize) != 0 ||
            _sourceSize.Width <= 0 ||
            _sourceSize.Height <= 0)
        {
            UnregisterThumbnail();
            return false;
        }

        UpdatePreviewLayout();
        Opacity = 0;
        _previewTranslation.Y = 8;
        UpdateLayout();

        Show();
        UpdateLayout();
        if (!UpdateThumbnailProperties())
        {
            Close();
            return false;
        }

        AnimateTo(1, 0, ShowAnimationDurationMs, () =>
        {
            if (_isClosing)
            {
                return;
            }

            StopAnimation();
            Opacity = 1;
            _previewTranslation.Y = 0;
            UpdateThumbnailProperties();
        });
        return true;
    }

    public void SetMaxPreviewWidth(double maxPreviewWidth)
    {
        _maxPreviewWidth = ClampPreviewWidth(maxPreviewWidth);
        if (_sourceSize.Width <= 0 || _sourceSize.Height <= 0)
        {
            return;
        }

        UpdatePreviewLayout();
        UpdateLayout();
        UpdateThumbnailProperties();
    }

    public void HidePreview()
    {
        if (!IsVisible || _isClosing)
        {
            return;
        }

        _isClosing = true;
        AnimateTo(0, 6, HideAnimationDurationMs, FinishHideAnimation);
    }

    public void CancelHideAnimation()
    {
        if (!_isClosing)
        {
            return;
        }

        _isClosing = false;
        AnimateTo(1, 0, ShowAnimationDurationMs, () =>
        {
            if (_isClosing)
            {
                return;
            }

            StopAnimation();
            Opacity = 1;
            _previewTranslation.Y = 0;
            UpdateThumbnailProperties();
        });
    }

    private static double ClampPreviewWidth(double width)
        => double.IsFinite(width) ? Math.Clamp(width, 180, 380) : 240;

    private void UpdatePreviewLayout()
    {
        double scale = Math.Min(
            _maxPreviewWidth / _sourceSize.Width,
            MaxPreviewHeight / _sourceSize.Height);
        PreviewArea.Width = _sourceSize.Width * scale;
        PreviewArea.Height = _sourceSize.Height * scale;
        PreviewRoot.Width = PreviewArea.Width + 26;
    }

    private void AnimateTo(double opacity, double translationY, int durationMs, Action completed)
    {
        CompositionTarget.Rendering -= UpdateThumbnailDuringAnimation;
        CompositionTarget.Rendering += UpdateThumbnailDuringAnimation;

        var easing = new CubicEase { EasingMode = EasingMode.EaseOut };
        var opacityAnimation = new DoubleAnimation
        {
            From = Opacity,
            To = opacity,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = easing,
            FillBehavior = FillBehavior.HoldEnd
        };
        opacityAnimation.Completed += (_, _) => completed();

        var translationAnimation = new DoubleAnimation
        {
            From = _previewTranslation.Y,
            To = translationY,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = easing,
            FillBehavior = FillBehavior.HoldEnd
        };

        BeginAnimation(OpacityProperty, opacityAnimation, HandoffBehavior.SnapshotAndReplace);
        _previewTranslation.BeginAnimation(
            TranslateTransform.YProperty,
            translationAnimation,
            HandoffBehavior.SnapshotAndReplace);
    }

    private void UpdateThumbnailDuringAnimation(object? sender, EventArgs e)
    {
        UpdateThumbnailProperties();
    }

    private void FinishHideAnimation()
    {
        if (!_isClosing)
        {
            return;
        }

        StopAnimation();
        Opacity = 0;
        _previewTranslation.Y = 6;
        Hide();
        UnregisterThumbnail();
        Close();
    }

    private void StopAnimation()
    {
        CompositionTarget.Rendering -= UpdateThumbnailDuringAnimation;
        BeginAnimation(OpacityProperty, null);
        _previewTranslation.BeginAnimation(TranslateTransform.YProperty, null);
    }

    private bool UpdateThumbnailProperties()
    {
        if (_thumbnail == IntPtr.Zero ||
            PresentationSource.FromVisual(this) is not HwndSource source ||
            source.CompositionTarget is null)
        {
            return false;
        }

        Point origin = PreviewArea.TransformToAncestor(this).Transform(new Point(0, 0));
        Matrix toDevice = source.CompositionTarget.TransformToDevice;
        Thickness border = PreviewArea.BorderThickness;
        var properties = new Win32Native.DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = DwmTnpRectDestination | DwmTnpOpacity | DwmTnpVisible,
            rcDestination = new Win32Native.RECT
            {
                Left = (int)Math.Round((origin.X + border.Left) * toDevice.M11),
                Top = (int)Math.Round((origin.Y + border.Top) * toDevice.M22),
                Right = (int)Math.Round((origin.X + PreviewArea.ActualWidth - border.Right) * toDevice.M11),
                Bottom = (int)Math.Round((origin.Y + PreviewArea.ActualHeight - border.Bottom) * toDevice.M22)
            },
            opacity = (byte)Math.Round(Math.Clamp(Opacity, 0, 1) * byte.MaxValue),
            fVisible = true
        };

        return Win32Native.DwmUpdateThumbnailProperties(_thumbnail, ref properties) == 0;
    }

    private void UnregisterThumbnail()
    {
        if (_thumbnail == IntPtr.Zero)
        {
            return;
        }

        Win32Native.DwmUnregisterThumbnail(_thumbnail);
        _thumbnail = IntPtr.Zero;
    }

    private void PreviewArea_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
        {
            return;
        }

        _activateWindow(_sourceWindow);
        HidePreview();
        e.Handled = true;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        _ = Win32Native.PostMessage(_sourceWindow, Win32Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        Close();
        _refreshRunningApps();
    }
}
