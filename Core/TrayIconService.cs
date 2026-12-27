using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TBarX.Core;

/// <summary>
/// Icono nativo en la bandeja del sistema (Shell_NotifyIconW) con ventana de mensajes oculta
/// y menú contextual Win32 (Abrir configuración / Salir), sin depender de WinForms ni NuGet.
/// </summary>
public sealed class TrayIconService : IDisposable
{
    private const uint WmTrayCallback = 0x8000 + 0x101; // WM_APP + 0x101
    private const uint TrayIconId = 1;
    private const nuint MenuIdOpenSettings = 1001;
    private const nuint MenuIdExit = 1002;

    private readonly Action _onOpenSettings;
    private readonly Action _onExit;
    private readonly uint _taskbarCreatedMessage;

    private HwndSource? _hwndSource;
    private IntPtr _hIcon;
    private bool _iconAdded;
    private bool _disposed;

    public TrayIconService(Action onOpenSettings, Action onExit)
    {
        _onOpenSettings = onOpenSettings ?? throw new ArgumentNullException(nameof(onOpenSettings));
        _onExit = onExit ?? throw new ArgumentNullException(nameof(onExit));
        _taskbarCreatedMessage = Win32Native.RegisterWindowMessage("TaskbarCreated");

        CreateMessageWindow();
        _hIcon = CreateAppIcon();
        AddOrUpdateIcon(Win32Native.NIM_ADD);
    }

    private void CreateMessageWindow()
    {
        // Ventana de nivel superior oculta (no HWND_MESSAGE) para recibir también TaskbarCreated
        var parameters = new HwndSourceParameters("TBarX_TrayMessageWindow")
        {
            Width = 0,
            Height = 0,
            WindowStyle = 0,
            ExtendedWindowStyle = 0,
            ParentWindow = IntPtr.Zero
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
    }

    private void AddOrUpdateIcon(uint message)
    {
        if (_hwndSource is null || _hwndSource.Handle == IntPtr.Zero)
        {
            return;
        }

        var data = new Win32Native.NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<Win32Native.NOTIFYICONDATA>(),
            hWnd = _hwndSource.Handle,
            uID = TrayIconId,
            uFlags = Win32Native.NIF_MESSAGE | Win32Native.NIF_ICON | Win32Native.NIF_TIP,
            uCallbackMessage = WmTrayCallback,
            hIcon = _hIcon,
            szTip = "TBarX — Barra y Dock flotante"
        };

        _iconAdded = Win32Native.Shell_NotifyIcon(message, ref data);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        uint uMsg = (uint)msg;

        if (uMsg == WmTrayCallback)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            switch (mouseMsg)
            {
                case Win32Native.WM_LBUTTONUP:
                case Win32Native.WM_LBUTTONDBLCLK:
                    _onOpenSettings.Invoke();
                    handled = true;
                    break;

                case Win32Native.WM_RBUTTONUP:
                case Win32Native.WM_CONTEXTMENU:
                    ShowContextMenu(hwnd);
                    handled = true;
                    break;
            }
        }
        else if (_taskbarCreatedMessage != 0 && uMsg == _taskbarCreatedMessage)
        {
            // Explorer se reinició: re-registrar el icono en la bandeja
            AddOrUpdateIcon(Win32Native.NIM_ADD);
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu(IntPtr hwnd)
    {
        IntPtr hMenu = Win32Native.CreatePopupMenu();
        if (hMenu == IntPtr.Zero)
        {
            return;
        }

        try
        {
            Win32Native.AppendMenu(hMenu, Win32Native.MF_STRING, MenuIdOpenSettings, "Abrir configuración");
            Win32Native.AppendMenu(hMenu, Win32Native.MF_SEPARATOR, 0, null);
            Win32Native.AppendMenu(hMenu, Win32Native.MF_STRING, MenuIdExit, "Salir");

            Win32Native.GetCursorPos(out Win32Native.POINT pt);
            Win32Native.SetForegroundWindow(hwnd);

            uint cmd = Win32Native.TrackPopupMenuEx(
                hMenu,
                Win32Native.TPM_LEFTALIGN | Win32Native.TPM_BOTTOMALIGN | Win32Native.TPM_RIGHTBUTTON | Win32Native.TPM_RETURNCMD | Win32Native.TPM_NONOTIFY,
                pt.X,
                pt.Y,
                hwnd,
                IntPtr.Zero);

            Win32Native.PostMessage(hwnd, Win32Native.WM_NULL, IntPtr.Zero, IntPtr.Zero);

            if (cmd == MenuIdOpenSettings)
            {
                _onOpenSettings.Invoke();
            }
            else if (cmd == MenuIdExit)
            {
                _onExit.Invoke();
            }
        }
        finally
        {
            Win32Native.DestroyMenu(hMenu);
        }
    }

    private static IntPtr CreateAppIcon()
    {
        const int size = 32;
        var resource = Application.GetResourceStream(new Uri("pack://application:,,,/img/TBarX_Icon.png"))
            ?? throw new InvalidOperationException("No se pudo cargar el recurso img/TBarX_Icon.png.");

        BitmapSource source;
        using (resource.Stream)
        {
            var frame = BitmapFrame.Create(resource.Stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            var scaled = new TransformedBitmap(
                converted,
                new ScaleTransform((double)size / converted.PixelWidth, (double)size / converted.PixelHeight));
            scaled.Freeze();
            source = scaled;
        }

        var bmi = new Win32Native.BITMAPINFO
        {
            bmiHeader = new Win32Native.BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<Win32Native.BITMAPINFOHEADER>(),
                biWidth = size,
                biHeight = -size, // Top-down
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            }
        };

        IntPtr hColor = Win32Native.CreateDIBSection(IntPtr.Zero, ref bmi, 0, out IntPtr bitsPtr, IntPtr.Zero, 0);
        if (hColor == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        if (bitsPtr == IntPtr.Zero)
        {
            Win32Native.DeleteObject(hColor);
            return IntPtr.Zero;
        }

        IntPtr hMask = Win32Native.CreateBitmap(size, size, 1, 1, IntPtr.Zero);
        try
        {
            byte[] pixels = new byte[size * size * 4];
            source.CopyPixels(pixels, size * 4, 0);
            Marshal.Copy(pixels, 0, bitsPtr, pixels.Length);

            var iconInfo = new Win32Native.ICONINFO
            {
                fIcon = true,
                hbmColor = hColor,
                hbmMask = hMask
            };

            return Win32Native.CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            Win32Native.DeleteObject(hColor);
            if (hMask != IntPtr.Zero)
            {
                Win32Native.DeleteObject(hMask);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        if (_iconAdded && _hwndSource != null && _hwndSource.Handle != IntPtr.Zero)
        {
            var data = new Win32Native.NOTIFYICONDATA
            {
                cbSize = (uint)Marshal.SizeOf<Win32Native.NOTIFYICONDATA>(),
                hWnd = _hwndSource.Handle,
                uID = TrayIconId
            };
            Win32Native.Shell_NotifyIcon(Win32Native.NIM_DELETE, ref data);
            _iconAdded = false;
        }

        if (_hIcon != IntPtr.Zero)
        {
            Win32Native.DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }

        if (_hwndSource != null)
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
            _hwndSource = null;
        }
    }
}
