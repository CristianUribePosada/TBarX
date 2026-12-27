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

    public static void ApplyBorder(Border border, TaskbarSettings settings, Color normalBorderColor)
    {
        ArgumentNullException.ThrowIfNull(border);
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.EnableBorderGlow)
        {
            border.BorderBrush = new SolidColorBrush(normalBorderColor);
            border.BorderThickness = new Thickness(1);
        }
        else
        {
            border.BorderThickness = new Thickness(Math.Clamp(settings.BorderThicknessPx, 1, 4));
            border.BorderBrush = settings.BorderRgbMode
                ? CreateRgbBrush(settings.RgbSpeed)
                : new SolidColorBrush(ParseHexColor(settings.BorderStaticColorHex));
        }

    }

    public static void ApplyAura(Border border, TaskbarSettings settings)
    {
        ArgumentNullException.ThrowIfNull(border);
        ArgumentNullException.ThrowIfNull(settings);

        if (!settings.EnableAuraShadow)
        {
            border.Effect = null;
            return;
        }

        double intensity = Math.Clamp(settings.AuraIntensity, 8, 40);
        border.Effect = new BlurEffect
        {
            Radius = intensity,
            KernelType = KernelType.Gaussian,
            RenderingBias = RenderingBias.Performance
        };
    }

    public static SolidColorBrush CreateAuraBrush(TaskbarSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        bool followsRgb = settings.BorderRgbMode && settings.AuraFollowsRgb;
        var brush = new SolidColorBrush(followsRgb
            ? RgbColors[0]
            : ParseHexColor(settings.AuraColorHex));

        if (followsRgb)
        {
            brush.BeginAnimation(SolidColorBrush.ColorProperty, CreateRgbColorAnimation(settings.RgbSpeed));
        }

        return brush;
    }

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

    private static LinearGradientBrush CreateRgbBrush(double speed)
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

        var animation = new DoubleAnimation(0, 360, GetCycleDuration(speed))
        {
            RepeatBehavior = RepeatBehavior.Forever
        };
        ((RotateTransform)brush.RelativeTransform).BeginAnimation(RotateTransform.AngleProperty, animation);
        return brush;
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
