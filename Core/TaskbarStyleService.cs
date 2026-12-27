using System.Runtime.InteropServices;
using TBarX.Models;

namespace TBarX.Core;

/// <summary>
/// Servicio encargado de aplicar estilos visuales a la barra de tareas nativa (Shell_TrayWnd).
/// </summary>
public sealed class TaskbarStyleService
{
    private const string TaskbarClassName = "Shell_TrayWnd";

    public IntPtr GetTaskbarHandle()
    {
        return Win32Native.FindWindow(TaskbarClassName, null);
    }

    public bool ApplyStyle(TaskbarStyleMode mode, uint gradientColorAbgr = 0x80000000)
    {
        IntPtr taskbarHandle = GetTaskbarHandle();
        if (taskbarHandle == IntPtr.Zero)
        {
            return false;
        }

        var accentState = mode switch
        {
            TaskbarStyleMode.Normal => Win32Native.AccentState.ACCENT_DISABLED,
            TaskbarStyleMode.Transparent => Win32Native.AccentState.ACCENT_ENABLE_TRANSPARENTGRADIENT,
            TaskbarStyleMode.Blur => Win32Native.AccentState.ACCENT_ENABLE_BLURBEHIND,
            TaskbarStyleMode.Acrylic => Win32Native.AccentState.ACCENT_ENABLE_ACRYLICBLURBEHIND,
            _ => Win32Native.AccentState.ACCENT_DISABLED
        };

        var accent = new Win32Native.AccentPolicy
        {
            AccentState = accentState,
            AccentFlags = mode == TaskbarStyleMode.Normal ? 0u : 2u,
            GradientColor = mode == TaskbarStyleMode.Normal ? 0u : gradientColorAbgr,
            AnimationId = 0
        };

        int accentStructSize = Marshal.SizeOf(accent);
        IntPtr accentPtr = Marshal.AllocHGlobal(accentStructSize);

        try
        {
            Marshal.StructureToPtr(accent, accentPtr, false);

            var data = new Win32Native.WindowCompositionAttributeData
            {
                Attribute = Win32Native.WCA_ACCENT_POLICY,
                SizeOfData = accentStructSize,
                Data = accentPtr
            };

            return Win32Native.SetWindowCompositionAttribute(taskbarHandle, ref data) != 0;
        }
        finally
        {
            Marshal.FreeHGlobal(accentPtr);
        }
    }
}
