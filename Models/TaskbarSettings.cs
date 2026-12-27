namespace TBarX.Models;

public enum TaskbarStyleMode
{
    Normal,
    Transparent,
    Blur,
    Acrylic
}

public enum TaskbarAnimationType
{
    None,
    Fade,
    Slide
}

/// <summary>
/// Modelo con la configuración actual de apariencia y visibilidad de la barra de tareas.
/// </summary>
public sealed class TaskbarSettings
{
    public string FontFamilyName { get; set; } = "Plus Jakarta Sans";

    public TaskbarStyleMode StyleMode { get; set; } = TaskbarStyleMode.Normal;

    /// <summary>
    /// Color y opacidad en formato hexadecimal ABGR (0xAABBGGRR).
    /// </summary>
    public uint GradientColorAbgr { get; set; } = 0x00000000;

    public int CornerRadius { get; set; } = 14;

    public bool SyncThemeAcrossWindows { get; set; } = true;

    public uint PanelTintColorAbgr { get; set; } = 0xE6161414;

    public int Height { get; set; } = 40;

    public int MarginLeft { get; set; } = 0;
    public int MarginTop { get; set; } = 0;
    public int MarginRight { get; set; } = 0;
    public int MarginBottom { get; set; } = 0;

    public TaskbarAnimationType AnimationType { get; set; } = TaskbarAnimationType.Fade;

    public bool ShowStartButton { get; set; } = true;
    public bool ShowTrayAndClock { get; set; } = true;
    public bool ShowSeparators { get; set; } = true;
    public bool ShowWifiStatus { get; set; } = true;
    public bool ShowBatteryStatus { get; set; } = true;
    public bool ShowNotifications { get; set; } = true;
    public bool Use24HourClock { get; set; } = true;
    public bool StatusAreaBackgroundEnabled { get; set; } = false;
    public bool StatusAreaBackgroundEdgeFadeEnabled { get; set; } = true;
    public string StatusAreaBackgroundPath { get; set; } = string.Empty;
    public double StatusAreaBackgroundDimOpacity { get; set; } = 0.45;
    public double StatusAreaBackgroundShadowOpacity { get; set; } = 0.35;
    public double StatusAreaBackgroundScale { get; set; } = 1.0;
    public double StatusAreaBackgroundOffsetX { get; set; } = 0.0;
    public double StatusAreaBackgroundOffsetY { get; set; } = 0.0;
    public bool IsDockModeEnabled { get; set; } = true;
    public bool AutoHideDock { get; set; }
    public bool EnableWindowPreviews { get; set; } = true;
    private double _windowPreviewWidth = 240;

    public double WindowPreviewWidth
    {
        get => _windowPreviewWidth;
        set => _windowPreviewWidth = double.IsFinite(value)
            ? Math.Clamp(value, 180, 380)
            : 240;
    }

    public bool FullWidthDock { get; set; }
    public bool AlignAppsLeftInFullWidth { get; set; }
    public bool LockDock { get; set; }
    public List<string> DockAppOrder { get; set; } = [];

    public bool CaptureWinKey { get; set; } = true;
    public bool AutoFocusSearchOnOpen { get; set; } = true;
    public bool ShowPinnedAppsInStart { get; set; } = true;
    public bool ShowRecentAppsInStart { get; set; } = true;
    public bool ShowPowerButtonsInStart { get; set; } = true;
    public int StartMenuHeight { get; set; } = 540;

    public bool EnableBorderGlow { get; set; } = false;
    public bool SyncLightingToModals { get; set; }
    public bool BorderRgbMode { get; set; } = true;
    public string BorderStaticColorHex { get; set; } = "#3B82F6";
    public double BorderThicknessPx { get; set; } = 1.5;
    public double RgbSpeed { get; set; } = 1.0;
    public bool EnableAuraShadow { get; set; } = false;
    public bool AuraFollowsRgb { get; set; } = true;
    public string AuraColorHex { get; set; } = "#3B82F6";
    public double AuraIntensity { get; set; } = 18;

    public static TaskbarSettings CreateDefaults() => new();
}
