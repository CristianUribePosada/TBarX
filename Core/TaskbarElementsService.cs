namespace TBarX.Core;

/// <summary>
/// Servicio para mostrar u ocultar elementos nativos de la barra de tareas de Windows 10.
/// </summary>
public sealed class TaskbarElementsService
{
    private const string TaskbarClassName = "Shell_TrayWnd";
    private const string StartButtonClassName = "Start";
    private const string TrayNotifyClassName = "TrayNotifyWnd";

    public bool SetStartButtonVisible(bool visible)
    {
        return SetElementVisible(StartButtonClassName, visible);
    }

    public bool SetTrayAndClockVisible(bool visible)
    {
        return SetElementVisible(TrayNotifyClassName, visible);
    }

    private static bool SetElementVisible(string className, bool visible)
    {
        IntPtr taskbarHandle = Win32Native.FindWindow(TaskbarClassName, null);
        if (taskbarHandle == IntPtr.Zero)
        {
            return false;
        }

        IntPtr elementHandle = Win32Native.FindWindowEx(taskbarHandle, IntPtr.Zero, className, null);
        if (elementHandle == IntPtr.Zero)
        {
            return false;
        }

        int command = visible ? Win32Native.SW_SHOW : Win32Native.SW_HIDE;
        Win32Native.ShowWindow(elementHandle, command);
        return true;
    }
}
