using System.Diagnostics;
using System.Windows.Threading;
using TBarX.Models;

namespace TBarX.Core;

/// <summary>
/// Servicio en segundo plano basado en DispatcherTimer que mantiene persistente el estilo
/// y la geometría de la barra de tareas, además de interpolar animaciones suaves de color/opacidad ABGR.
/// </summary>
public sealed class TaskbarWatcherService
{
    private static readonly TimeSpan DefaultPersistenceInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan AnimationFrameInterval = TimeSpan.FromMilliseconds(16);
    private static readonly TimeSpan DefaultAnimationDuration = TimeSpan.FromMilliseconds(250);

    private readonly TaskbarStyleService _styleService;
    private readonly TaskbarGeometryService _geometryService;
    private readonly TaskbarSettings _settings;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _animationStopwatch = new();

    private TimeSpan _persistenceInterval;
    private TimeSpan _animationDuration = DefaultAnimationDuration;

    private IntPtr _lastTaskbarHandle;
    private bool _hasAppliedAnyStyle;

    private TaskbarStyleMode _activeRenderMode;
    private TaskbarStyleMode _targetMode;
    private uint _currentColorAbgr;
    private uint _targetColorAbgr;
    private uint _animStartColorAbgr;
    private uint _animTargetColorAbgr;
    private bool _isAnimating;
    private bool _isRefreshing;

    public TaskbarWatcherService(
        TaskbarStyleService styleService,
        TaskbarGeometryService geometryService,
        TaskbarSettings settings,
        TimeSpan? interval = null)
    {
        _styleService = styleService ?? throw new ArgumentNullException(nameof(styleService));
        _geometryService = geometryService ?? throw new ArgumentNullException(nameof(geometryService));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        _persistenceInterval = interval is { TotalMilliseconds: > 0 } validInterval
            ? validInterval
            : DefaultPersistenceInterval;

        _activeRenderMode = _settings.StyleMode;
        _targetMode = _settings.StyleMode;
        _currentColorAbgr = _settings.GradientColorAbgr;
        _targetColorAbgr = _settings.GradientColorAbgr;
        _animStartColorAbgr = _settings.GradientColorAbgr;
        _animTargetColorAbgr = _settings.GradientColorAbgr;

        _timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = _persistenceInterval
        };
        _timer.Tick += OnTick;
    }

    public bool IsRunning => _timer.IsEnabled;

    public TimeSpan PersistenceInterval
    {
        get => _persistenceInterval;
        set
        {
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "El intervalo debe ser mayor que cero.");
            }

            _persistenceInterval = value;
            if (!_isAnimating)
            {
                _timer.Interval = _persistenceInterval;
            }
        }
    }

    public TimeSpan AnimationDuration
    {
        get => _animationDuration;
        set
        {
            if (value <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "La duración debe ser mayor que cero.");
            }

            _animationDuration = value;
        }
    }

    public void Start()
    {
        if (_timer.IsEnabled)
        {
            return;
        }

        _timer.Interval = _isAnimating ? AnimationFrameInterval : _persistenceInterval;
        _timer.Start();
    }

    public void Stop()
    {
        if (_timer.IsEnabled)
        {
            _timer.Stop();
        }

        _isAnimating = false;
        _animationStopwatch.Stop();
        _timer.Interval = _persistenceInterval;
    }

    /// <summary>
    /// Solicita un cambio de estilo y color ABGR, aplicando transición suave si está habilitada.
    /// </summary>
    public bool RequestStyleUpdate(TaskbarStyleMode targetMode, uint targetColorAbgr)
    {
        _settings.StyleMode = targetMode;
        _settings.GradientColorAbgr = targetColorAbgr;

        uint previousColor = _currentColorAbgr;
        TaskbarStyleMode previousMode = _activeRenderMode;

        _hasAppliedAnyStyle = true;
        _targetMode = targetMode;
        _targetColorAbgr = targetColorAbgr;

        bool shouldAnimate = _settings.AnimationType == TaskbarAnimationType.Fade
                             && (previousMode != TaskbarStyleMode.Normal || targetMode != TaskbarStyleMode.Normal)
                             && (previousMode != targetMode || previousColor != targetColorAbgr)
                             && !(previousMode == TaskbarStyleMode.Normal && (targetColorAbgr & 0xFF000000u) == 0);

        if (!shouldAnimate)
        {
            _isAnimating = false;
            _animationStopwatch.Stop();
            _timer.Interval = _persistenceInterval;

            _activeRenderMode = targetMode;
            _currentColorAbgr = targetMode == TaskbarStyleMode.Normal ? 0u : targetColorAbgr;
            _animStartColorAbgr = _currentColorAbgr;
            _animTargetColorAbgr = _currentColorAbgr;

            return _styleService.ApplyStyle(_activeRenderMode, _currentColorAbgr);
        }

        if (targetMode == TaskbarStyleMode.Normal)
        {
            // Mantener el modo anterior mientras se desvanece el alpha hasta 0 y luego desactivar.
            _activeRenderMode = previousMode;
            _animStartColorAbgr = previousColor;
            _animTargetColorAbgr = previousColor & 0x00FFFFFFu;
        }
        else if (previousMode == TaskbarStyleMode.Normal)
        {
            // Iniciar desde alpha 0 con el mismo RGB destino para evitar destellos de color.
            _activeRenderMode = targetMode;
            _animStartColorAbgr = targetColorAbgr & 0x00FFFFFFu;
            _animTargetColorAbgr = targetColorAbgr;
            _currentColorAbgr = _animStartColorAbgr;
        }
        else
        {
            _activeRenderMode = targetMode;
            _animStartColorAbgr = previousColor;
            _animTargetColorAbgr = targetColorAbgr;
        }

        _isAnimating = true;
        _animationStopwatch.Restart();
        _timer.Interval = AnimationFrameInterval;

        return _styleService.ApplyStyle(_activeRenderMode, _currentColorAbgr);
    }

    /// <summary>
    /// Interpola linealmente dos colores en formato ABGR (0xAABBGGRR).
    /// </summary>
    public static uint InterpolateAbgr(uint fromAbgr, uint toAbgr, double progress)
    {
        double t = Math.Clamp(progress, 0.0, 1.0);

        byte fromA = (byte)((fromAbgr >> 24) & 0xFF);
        byte fromB = (byte)((fromAbgr >> 16) & 0xFF);
        byte fromG = (byte)((fromAbgr >> 8) & 0xFF);
        byte fromR = (byte)(fromAbgr & 0xFF);

        byte toA = (byte)((toAbgr >> 24) & 0xFF);
        byte toB = (byte)((toAbgr >> 16) & 0xFF);
        byte toG = (byte)((toAbgr >> 8) & 0xFF);
        byte toR = (byte)(toAbgr & 0xFF);

        byte a = LerpByte(fromA, toA, t);
        byte b = LerpByte(fromB, toB, t);
        byte g = LerpByte(fromG, toG, t);
        byte r = LerpByte(fromR, toR, t);

        return ((uint)a << 24) | ((uint)b << 16) | ((uint)g << 8) | r;
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_isRefreshing)
        {
            return;
        }

        _isRefreshing = true;
        try
        {
            IntPtr taskbarHandle = _styleService.GetTaskbarHandle();
            if (taskbarHandle == IntPtr.Zero || !Win32Native.IsWindow(taskbarHandle))
            {
                _lastTaskbarHandle = IntPtr.Zero;
                return;
            }

            bool handleChanged = taskbarHandle != _lastTaskbarHandle;
            _lastTaskbarHandle = taskbarHandle;

            // Detectar cambios realizados directamente sobre TaskbarSettings sin pasar por RequestStyleUpdate.
            if (_settings.StyleMode != _targetMode ||
                (_settings.StyleMode != TaskbarStyleMode.Normal && _settings.GradientColorAbgr != _targetColorAbgr))
            {
                RequestStyleUpdate(_settings.StyleMode, _settings.GradientColorAbgr);
            }

            if (_isAnimating)
            {
                double rawProgress = _animationStopwatch.Elapsed.TotalMilliseconds / _animationDuration.TotalMilliseconds;
                if (rawProgress >= 1.0)
                {
                    _isAnimating = false;
                    _animationStopwatch.Stop();
                    _timer.Interval = _persistenceInterval;

                    _activeRenderMode = _targetMode;
                    _currentColorAbgr = _targetMode == TaskbarStyleMode.Normal ? 0u : _targetColorAbgr;
                    _animStartColorAbgr = _currentColorAbgr;
                    _animTargetColorAbgr = _currentColorAbgr;

                    _styleService.ApplyStyle(_activeRenderMode, _currentColorAbgr);
                }
                else
                {
                    // Curva ease-out cúbica para una transición suave.
                    double eased = 1.0 - Math.Pow(1.0 - rawProgress, 3.0);
                    _currentColorAbgr = InterpolateAbgr(_animStartColorAbgr, _animTargetColorAbgr, eased);
                    _styleService.ApplyStyle(_activeRenderMode, _currentColorAbgr);
                }
            }
            else if (_hasAppliedAnyStyle && _activeRenderMode != TaskbarStyleMode.Normal)
            {
                _styleService.ApplyStyle(_activeRenderMode, _currentColorAbgr);
            }
            else if (handleChanged && _hasAppliedAnyStyle)
            {
                _styleService.ApplyStyle(_activeRenderMode, _currentColorAbgr);
            }

            if (HasCustomGeometry(_settings))
            {
                _geometryService.ApplyGeometry(_settings, force: handleChanged);
            }
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private static bool HasCustomGeometry(TaskbarSettings settings)
    {
        return settings.CornerRadius > 0
               || settings.MarginLeft > 0
               || settings.MarginTop > 0
               || settings.MarginRight > 0
               || settings.MarginBottom > 0;
    }

    private static byte LerpByte(byte from, byte to, double t)
    {
        return (byte)Math.Clamp(Math.Round(from + ((to - from) * t)), byte.MinValue, byte.MaxValue);
    }
}
