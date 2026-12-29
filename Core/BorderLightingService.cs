using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using TBarX.Models;

namespace TBarX.Core;

public static class BorderLightingService
{
    private static readonly Color[] RgbColors =
    [
        Color.FromRgb(0x3B, 0x82, 0xF6),
        Color.FromRgb(0x06, 0xB6, 0xD4),
        Color.FromRgb(0x22, 0xC5, 0x5E),
        Color.FromRgb(0xF5, 0x9E, 0x0B),
        Color.FromRgb(0xEF, 0x44, 0x44),
        Color.FromRgb(0x8B, 0x5C, 0xF6),
        Color.FromRgb(0x3B, 0x82, 0xF6)
    ];

    private static LinearGradientBrush? _rgbBorderBrush;
    private static RotateTransform? _rgbBorderTransform;
    private static ClockController? _rgbBorderAnimationController;
    private static SolidColorBrush? _rgbAuraBrush;
    private static ClockController? _rgbAuraAnimationController;
    private static SolidColorBrush? _staticBorderBrush;
    private static SolidColorBrush? _staticAuraBrush;
    private static double _rgbBorderSpeed = double.NaN;
    private static double _rgbAuraSpeed = double.NaN;
    private static string? _staticBorderColor;
    private static string? _staticAuraColor;
    private static bool _animationsEnabled = true;

    public static Brush CurrentBorderBrush { get; private set; } = Brushes.Transparent;
    public static Brush CurrentAuraBrush { get; private set; } = Brushes.Transparent;
    public static double AuraIntensity { get; private set; } = 18;

    public static void ApplyBorder(
        Border border,
        TaskbarSettings settings,
        Color normalBorderColor,
        bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(border);
        ArgumentNullException.ThrowIfNull(settings);

        if (!enabled || !settings.EnableBorderGlow)
        {
            border.BorderBrush = new SolidColorBrush(normalBorderColor);
            border.BorderThickness = new Thickness(1);
            return;
        }

        border.BorderThickness = new Thickness(Math.Clamp(settings.BorderThicknessPx, 1, 4));
        border.BorderBrush = GetBorderBrush(settings);
    }

    public static void ApplyModalBorder(
        Border border,
        TaskbarSettings settings,
        Brush neutralBorderBrush,
        Color neutralBorderColor)
    {
        ArgumentNullException.ThrowIfNull(border);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(neutralBorderBrush);

        if (settings.SyncLightingToModals && settings.EnableBorderGlow)
        {
            ApplyBorder(border, settings, neutralBorderColor);
        }
        else
        {
            border.BorderBrush = neutralBorderBrush;
            border.BorderThickness = new Thickness(1);
        }
        border.Margin = new Thickness(0);
    }

    public static void ApplyAura(Border border, TaskbarSettings settings, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(border);
        ArgumentNullException.ThrowIfNull(settings);

        AuraIntensity = Math.Clamp(settings.AuraIntensity, 8, 40);
        if (!enabled || !settings.EnableAuraShadow)
        {
            border.Effect = null;
            return;
        }

        if (border.Effect is not BlurEffect blurEffect)
        {
            blurEffect = new BlurEffect
            {
                Radius = AuraIntensity,
                KernelType = KernelType.Gaussian,
                RenderingBias = RenderingBias.Performance
            };
            border.Effect = blurEffect;
        }
        else if (blurEffect.Radius != AuraIntensity)
        {
            blurEffect.Radius = AuraIntensity;
        }
    }

    public static void SetAnimationsEnabled(bool enabled)
    {
        if (_animationsEnabled == enabled)
        {
            return;
        }

        _animationsEnabled = enabled;
        SetAnimationState(_rgbBorderAnimationController, enabled);
        SetAnimationState(_rgbAuraAnimationController, enabled);
    }

    public static Brush GetBorderBrush(TaskbarSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.BorderRgbMode)
        {
            if (_rgbBorderBrush is null)
            {
                _rgbBorderBrush = CreateRgbBrush();
                _rgbBorderTransform = (RotateTransform)_rgbBorderBrush.RelativeTransform;
            }

            if (_rgbBorderSpeed != settings.RgbSpeed)
            {
                _rgbBorderSpeed = settings.RgbSpeed;
                ApplyRgbBorderAnimation(settings.RgbSpeed);
            }

            return CurrentBorderBrush = _rgbBorderBrush;
        }

        if (_staticBorderBrush is null ||
            !string.Equals(_staticBorderColor, settings.BorderStaticColorHex, StringComparison.OrdinalIgnoreCase))
        {
            _staticBorderColor = settings.BorderStaticColorHex;
            _staticBorderBrush = new SolidColorBrush(ParseHexColor(settings.BorderStaticColorHex));
        }

        return CurrentBorderBrush = _staticBorderBrush;
    }

    public static Brush GetAuraBrush(TaskbarSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        bool followsRgb = settings.BorderRgbMode && settings.AuraFollowsRgb;
        if (followsRgb)
        {
            if (_rgbAuraBrush is null)
            {
                _rgbAuraBrush = new SolidColorBrush(RgbColors[0]);
            }

            if (_rgbAuraSpeed != settings.RgbSpeed)
            {
                _rgbAuraSpeed = settings.RgbSpeed;
                ApplyRgbAuraAnimation(settings.RgbSpeed);
            }

            return CurrentAuraBrush = _rgbAuraBrush;
        }

        if (_staticAuraBrush is null ||
            !string.Equals(_staticAuraColor, settings.AuraColorHex, StringComparison.OrdinalIgnoreCase))
        {
            _staticAuraColor = settings.AuraColorHex;
            _staticAuraBrush = new SolidColorBrush(ParseHexColor(settings.AuraColorHex));
        }

        return CurrentAuraBrush = _staticAuraBrush;
    }

    public static SolidColorBrush CreateAuraBrush(TaskbarSettings settings)
        => GetAuraBrush(settings) as SolidColorBrush
           ?? throw new InvalidOperationException("El pincel del aura debe ser un SolidColorBrush.");

    public static bool TryParseHexColor(string? value, out Color color)
    {
        color = Colors.Transparent;
        if (value is null || value.Length != 7 || value[0] != '#' ||
            !uint.TryParse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
        {
            return false;
        }

        color = Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
        return true;
    }

    public static Color ParseHexColor(string? value)
        => TryParseHexColor(value, out Color color) ? color : Color.FromRgb(0x3B, 0x82, 0xF6);

    private static LinearGradientBrush CreateRgbBrush()
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(1, 1),
            RelativeTransform = new RotateTransform(0, 0.5, 0.5)
        };

        for (int i = 0; i < RgbColors.Length; i++)
        {
            brush.GradientStops.Add(new GradientStop(RgbColors[i], i / (double)(RgbColors.Length - 1)));
        }

        return brush;
    }

    private static void ApplyRgbBorderAnimation(double speed)
    {
        _rgbBorderTransform!.ApplyAnimationClock(RotateTransform.AngleProperty, null);
        var animation = new DoubleAnimation(0, 360, GetCycleDuration(speed))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        AnimationClock clock = (AnimationClock)animation.CreateClock(true);
        _rgbBorderTransform.ApplyAnimationClock(RotateTransform.AngleProperty, clock);
        _rgbBorderAnimationController = clock.Controller;
        SetAnimationState(_rgbBorderAnimationController, _animationsEnabled);
    }

    private static void ApplyRgbAuraAnimation(double speed)
    {
        _rgbAuraBrush!.ApplyAnimationClock(SolidColorBrush.ColorProperty, null);
        AnimationClock clock = (AnimationClock)CreateRgbColorAnimation(speed).CreateClock(true);
        _rgbAuraBrush.ApplyAnimationClock(SolidColorBrush.ColorProperty, clock);
        _rgbAuraAnimationController = clock.Controller;
        SetAnimationState(_rgbAuraAnimationController, _animationsEnabled);
    }

    private static void SetAnimationState(ClockController? controller, bool enabled)
    {
        if (controller is null)
        {
            return;
        }

        if (enabled)
        {
            controller.Resume();
        }
        else
        {
            controller.Pause();
        }
    }

    private static ColorAnimationUsingKeyFrames CreateRgbColorAnimation(double speed)
    {
        var animation = new ColorAnimationUsingKeyFrames
        {
            Duration = GetCycleDuration(speed),
            RepeatBehavior = RepeatBehavior.Forever
        };

        for (int i = 0; i < RgbColors.Length; i++)
        {
            animation.KeyFrames.Add(new LinearColorKeyFrame(
                RgbColors[i],
                KeyTime.FromPercent(i / (double)(RgbColors.Length - 1))));
        }

        return animation;
    }

    private static Duration GetCycleDuration(double speed)
        => TimeSpan.FromSeconds(6 / Math.Clamp(speed, 0.3, 3.0));
}
