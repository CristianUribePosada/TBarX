using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;

namespace TBarX.Core;

public sealed class KeyboardHookService : IDisposable
{
    private const int WhKeyboardLl = 13;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int WmKeyUp = 0x0101;
    private const int WmSysKeyUp = 0x0105;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const uint LlkhfInjected = 0x10;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    private readonly Action _onStandaloneWindowsKey;
    private readonly Func<bool> _captureWindowsKey;
    private readonly LowLevelKeyboardProc _hookCallback;
    private IntPtr _hook;
    private int _pendingWindowsKey;
    private bool _shortcutCommitted;
    private bool _hasAcceptedWindowsKey;
    private long _lastAcceptedWindowsKeyTick;

    public KeyboardHookService(Action onStandaloneWindowsKey, Func<bool> captureWindowsKey)
    {
        _onStandaloneWindowsKey = onStandaloneWindowsKey
            ?? throw new ArgumentNullException(nameof(onStandaloneWindowsKey));
        _captureWindowsKey = captureWindowsKey
            ?? throw new ArgumentNullException(nameof(captureWindowsKey));
        _hookCallback = HookCallback;
    }

    public void Install()
    {
        if (_hook != IntPtr.Zero)
        {
            return;
        }

        IntPtr module = GetModuleHandle(null);
        _hook = SetWindowsHookEx(WhKeyboardLl, _hookCallback, module, 0);
        if (_hook == IntPtr.Zero)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "No se pudo instalar el hook de teclado.");
        }
    }

    private IntPtr HookCallback(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (nCode < 0 || lParam == IntPtr.Zero)
            {
                return CallNextHookEx(_hook, nCode, wParam, lParam);
            }

            int message = wParam.ToInt32();
            int virtualKey = Marshal.ReadInt32(lParam);
            uint flags = unchecked((uint)Marshal.ReadInt32(lParam, 8));
            if ((flags & LlkhfInjected) != 0)
            {
                return CallNextHookEx(_hook, nCode, wParam, lParam);
            }

            bool isKeyDown = message is WmKeyDown or WmSysKeyDown;
            bool isKeyUp = message is WmKeyUp or WmSysKeyUp;
            bool isWindowsKey = virtualKey is VkLWin or VkRWin;

            if (isWindowsKey && !_captureWindowsKey())
            {
                if (isKeyUp && virtualKey == _pendingWindowsKey)
                {
                    if (!_shortcutCommitted)
                    {
                        InjectKey((ushort)_pendingWindowsKey, keyUp: false);
                    }

                    _pendingWindowsKey = 0;
                    _shortcutCommitted = false;
                }

                return CallNextHookEx(_hook, nCode, wParam, lParam);
            }

            if (isKeyDown && isWindowsKey)
            {
                App.LogDiagnostic($"KeyboardHookService received Win keydown (vk=0x{virtualKey:X2})");
            }

            if (isKeyDown && isWindowsKey && _pendingWindowsKey == 0)
            {
                if (IsOtherModifierDown())
                {
                    return CallNextHookEx(_hook, nCode, wParam, lParam);
                }

                _pendingWindowsKey = virtualKey;
                _shortcutCommitted = false;
                return new IntPtr(1);
            }

            if (isKeyDown && isWindowsKey && virtualKey == _pendingWindowsKey &&
                !_shortcutCommitted)
            {
                return new IntPtr(1);
            }

            if (_pendingWindowsKey != 0 && isKeyUp && virtualKey == _pendingWindowsKey)
            {
                bool standalone = !_shortcutCommitted;
                _pendingWindowsKey = 0;
                _shortcutCommitted = false;

                if (standalone)
                {
                    long currentTick = Environment.TickCount64;
                    if (!_hasAcceptedWindowsKey || currentTick - _lastAcceptedWindowsKeyTick >= 250)
                    {
                        _hasAcceptedWindowsKey = true;
                        _lastAcceptedWindowsKeyTick = currentTick;
                        Application.Current?.Dispatcher.BeginInvoke(
                            DispatcherPriority.Background,
                            new Action(_onStandaloneWindowsKey));
                    }

                    return new IntPtr(1);
                }

                return CallNextHookEx(_hook, nCode, wParam, lParam);
            }

            if (_pendingWindowsKey != 0 && isKeyDown && !isWindowsKey && !_shortcutCommitted)
            {
                InjectKey((ushort)_pendingWindowsKey, keyUp: false);
                _shortcutCommitted = true;
            }
            else if (_pendingWindowsKey != 0 && isKeyDown && isWindowsKey &&
                     virtualKey != _pendingWindowsKey && !_shortcutCommitted)
            {
                InjectKey((ushort)_pendingWindowsKey, keyUp: false);
                _shortcutCommitted = true;
            }

            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }
        catch (Exception exception)
        {
            Application.Current?.Dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() => App.LogException("WH_KEYBOARD_LL callback", exception)));
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }
    }

    private static bool IsOtherModifierDown()
        => IsKeyDown(VkShift) || IsKeyDown(VkControl) || IsKeyDown(VkMenu);

    private static bool IsKeyDown(int virtualKey)
        => (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

    private static void InjectKey(ushort virtualKey, bool keyUp)
    {
        var input = new Win32Native.INPUT
        {
            type = Win32Native.INPUT_KEYBOARD,
            u = new Win32Native.INPUTUNION
            {
                ki = new Win32Native.KEYBDINPUT
                {
                    wVk = virtualKey,
                    dwFlags = keyUp ? Win32Native.KEYEVENTF_KEYUP : 0
                }
            }
        };

        Win32Native.SendInput(1, [input], Marshal.SizeOf<Win32Native.INPUT>());
    }

    public void Dispose()
    {
        if (_hook == IntPtr.Zero)
        {
            return;
        }

        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        _pendingWindowsKey = 0;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(
        int idHook,
        LowLevelKeyboardProc callback,
        IntPtr module,
        uint threadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int virtualKey);
}
