using TBarX.Models;

namespace TBarX.Core;

/// <summary>
/// Servicio encargado de aplicar recortes de geometría (márgenes y bordes redondeados)
/// a la barra de tareas nativa (Shell_TrayWnd) usando regiones GDI sin fugas de memoria.
/// </summary>
public sealed class TaskbarGeometryService
{
    private const string TaskbarClassName = "Shell_TrayWnd";

    private readonly record struct GeometrySignature(
        IntPtr Handle,
        int WindowWidth,
        int WindowHeight,
        int Left,
        int Top,
        int Right,
        int Bottom,
        int CornerRadius);

    private GeometrySignature? _lastApplied;

    public IntPtr GetTaskbarHandle()
    {
        return Win32Native.FindWindow(TaskbarClassName, null);
    }

    /// <summary>
    /// Aplica los márgenes y radio de esquinas configurados en <paramref name="settings"/>.
    /// Evita recrear la región GDI si la geometría efectiva no ha cambiado (salvo que <paramref name="force"/> sea true).
    /// </summary>
    public bool ApplyGeometry(TaskbarSettings settings, bool force = false)
    {
        ArgumentNullException.ThrowIfNull(settings);

        return ApplyGeometry(
            settings.MarginLeft,
            settings.MarginTop,
            settings.MarginRight,
            settings.MarginBottom,
            settings.CornerRadius,
            force);
    }

    /// <summary>
    /// Aplica márgenes laterales/verticales y radio de esquinas redondeadas a Shell_TrayWnd.
    /// Si todos los valores son 0, restaura la región rectangular completa.
    /// </summary>
    public bool ApplyGeometry(
        int marginLeft,
        int marginTop,
        int marginRight,
        int marginBottom,
        int cornerRadius,
        bool force = false)
    {
        IntPtr taskbarHandle = GetTaskbarHandle();
        if (taskbarHandle == IntPtr.Zero)
        {
            _lastApplied = null;
            return false;
        }

        int safeMarginLeft = Math.Max(0, marginLeft);
        int safeMarginTop = Math.Max(0, marginTop);
        int safeMarginRight = Math.Max(0, marginRight);
        int safeMarginBottom = Math.Max(0, marginBottom);
        int safeCornerRadiusInput = Math.Max(0, cornerRadius);

        if (safeMarginLeft == 0 &&
            safeMarginTop == 0 &&
            safeMarginRight == 0 &&
            safeMarginBottom == 0 &&
            safeCornerRadiusInput == 0)
        {
            if (!force && _lastApplied is null)
            {
                return true;
            }

            return ResetGeometry();
        }

        if (!Win32Native.GetWindowRect(taskbarHandle, out Win32Native.RECT rect))
        {
            return false;
        }

        int width = rect.Right - rect.Left;
        int height = rect.Bottom - rect.Top;
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        int left = Math.Clamp(safeMarginLeft, 0, Math.Max(0, width - 1));
        int top = Math.Clamp(safeMarginTop, 0, Math.Max(0, height - 1));
        int right = Math.Clamp(width - safeMarginRight, left + 1, width);
        int bottom = Math.Clamp(height - safeMarginBottom, top + 1, height);

        int maxRadius = Math.Min(right - left, bottom - top) / 2;
        int safeRadius = Math.Clamp(safeCornerRadiusInput, 0, maxRadius);
        int ellipseDiameter = safeRadius * 2;

        var signature = new GeometrySignature(taskbarHandle, width, height, left, top, right, bottom, safeRadius);
        if (!force && _lastApplied == signature)
        {
            return true;
        }

        IntPtr hRgn = Win32Native.CreateRoundRectRgn(left, top, right, bottom, ellipseDiameter, ellipseDiameter);
        if (hRgn == IntPtr.Zero)
        {
            return false;
        }

        bool ownershipTransferred = false;
        try
        {
            // SetWindowRgn toma posesión del handle GDI solo si retorna un valor distinto de 0.
            int result = Win32Native.SetWindowRgn(taskbarHandle, hRgn, true);
            if (result != 0)
            {
                ownershipTransferred = true;
                _lastApplied = signature;
                return true;
            }

            return false;
        }
        finally
        {
            if (!ownershipTransferred)
            {
                Win32Native.DeleteObject(hRgn);
            }
        }
    }

    /// <summary>
    /// Restaura la barra de tareas a su región rectangular completa.
    /// </summary>
    public bool ResetGeometry()
    {
        _lastApplied = null;

        IntPtr taskbarHandle = GetTaskbarHandle();
        if (taskbarHandle == IntPtr.Zero)
        {
            return false;
        }

        return Win32Native.SetWindowRgn(taskbarHandle, IntPtr.Zero, true) != 0;
    }
}
