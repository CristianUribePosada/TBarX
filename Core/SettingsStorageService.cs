using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;
using TBarX.Models;

namespace TBarX.Core;

/// <summary>
/// Persiste y carga automáticamente <see cref="TaskbarSettings"/> en %AppData%\TBarX\settings.json
/// con escritura atómica y debounce ligero para evitar accesos excesivos a disco.
/// </summary>
public sealed class SettingsStorageService : IDisposable
{
    private static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(300);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _settingsFilePath;
    private readonly DispatcherTimer _debounceTimer;
    private TaskbarSettings? _pendingSettings;
    private bool _disposed;

    public SettingsStorageService()
    {
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        _settingsFilePath = Path.Combine(appData, "TBarX", "settings.json");

        _debounceTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = DefaultDebounce
        };
        _debounceTimer.Tick += OnDebounceTick;
    }

    public string SettingsFilePath => _settingsFilePath;

    public TaskbarSettings Load()
    {
        try
        {
            if (!File.Exists(_settingsFilePath))
            {
                return TaskbarSettings.CreateDefaults();
            }

            string json = File.ReadAllText(_settingsFilePath);
            TaskbarSettings? loaded = JsonSerializer.Deserialize<TaskbarSettings>(json, JsonOptions);
            if (loaded is null)
            {
                return TaskbarSettings.CreateDefaults();
            }

            return Sanitize(loaded);
        }
        catch
        {
            return TaskbarSettings.CreateDefaults();
        }
    }

    public void ScheduleSave(TaskbarSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        if (_disposed)
        {
            return;
        }

        _pendingSettings = settings;
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    public void FlushPendingSave()
    {
        _debounceTimer.Stop();
        if (_pendingSettings is { } pending)
        {
            _pendingSettings = null;
            SaveNow(pending);
        }
    }

    public bool SaveNow(TaskbarSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        try
        {
            string? directory = Path.GetDirectoryName(_settingsFilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(settings, JsonOptions);
            string tempPath = _settingsFilePath + ".tmp";
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _settingsFilePath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        FlushPendingSave();
        _debounceTimer.Tick -= OnDebounceTick;
        _disposed = true;
    }

    private void OnDebounceTick(object? sender, EventArgs e)
    {
        FlushPendingSave();
    }

    public static TaskbarSettings Sanitize(TaskbarSettings s)
    {
        ArgumentNullException.ThrowIfNull(s);

        s.CornerRadius = Math.Clamp(s.CornerRadius, 0, 24);
        s.MarginLeft = Math.Clamp(s.MarginLeft, 0, 16);
        s.MarginRight = Math.Clamp(s.MarginRight, 0, 16);
        s.MarginTop = Math.Clamp(s.MarginTop, 0, 8);
        s.MarginBottom = Math.Clamp(s.MarginBottom, 0, 8);
        s.StartMenuHeight = Math.Clamp(s.StartMenuHeight, 420, 680);
        s.StatusAreaBackgroundPath = string.IsNullOrWhiteSpace(s.StatusAreaBackgroundPath)
            ? string.Empty
            : s.StatusAreaBackgroundPath.Trim();
        s.StatusAreaBackgroundDimOpacity = double.IsFinite(s.StatusAreaBackgroundDimOpacity)
            ? Math.Clamp(s.StatusAreaBackgroundDimOpacity, 0, 0.9)
            : 0.45;
        s.StatusAreaBackgroundShadowOpacity = double.IsFinite(s.StatusAreaBackgroundShadowOpacity)
            ? Math.Clamp(s.StatusAreaBackgroundShadowOpacity, 0, 0.8)
            : 0.35;
        s.StatusAreaBackgroundScale = double.IsFinite(s.StatusAreaBackgroundScale)
            ? Math.Clamp(s.StatusAreaBackgroundScale, 1, 2.5)
            : 1.0;
        s.StatusAreaBackgroundOffsetX = double.IsFinite(s.StatusAreaBackgroundOffsetX)
            ? Math.Clamp(s.StatusAreaBackgroundOffsetX, -1, 1)
            : 0;
        s.StatusAreaBackgroundOffsetY = double.IsFinite(s.StatusAreaBackgroundOffsetY)
            ? Math.Clamp(s.StatusAreaBackgroundOffsetY, -1, 1)
            : 0;
        s.BorderThicknessPx = Math.Clamp(s.BorderThicknessPx, 1, 4);
        s.RgbSpeed = Math.Clamp(s.RgbSpeed, 0.3, 3.0);
        s.AuraIntensity = Math.Clamp(s.AuraIntensity, 8, 40);
        if (!BorderLightingService.TryParseHexColor(s.BorderStaticColorHex, out _))
        {
            s.BorderStaticColorHex = "#3B82F6";
        }
        if (!BorderLightingService.TryParseHexColor(s.AuraColorHex, out _))
        {
            s.AuraColorHex = "#3B82F6";
        }
        s.FontFamilyName = string.IsNullOrWhiteSpace(s.FontFamilyName)
            ? "Plus Jakarta Sans"
            : s.FontFamilyName.Trim();
        if (!Enum.IsDefined(s.StyleMode))
        {
            s.StyleMode = TaskbarStyleMode.Normal;
        }
        if (!Enum.IsDefined(s.AnimationType))
        {
            s.AnimationType = TaskbarAnimationType.Fade;
        }
        s.DockAppOrder = (s.DockAppOrder ?? [])
            .Where(key => !string.IsNullOrWhiteSpace(key))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return s;
    }
}
