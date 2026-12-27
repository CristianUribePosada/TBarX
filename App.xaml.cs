using System.IO;
using System.Windows;
using System.Windows.Threading;
using TBarX.Core;

namespace TBarX;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : Application
{
    private static readonly object CrashLogLock = new();
    private Action? _shutdownCleanup;

    public App()
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => LogDiagnostic("AppDomain.ProcessExit");
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
    }

    internal void RegisterCleanup(Action cleanup)
    {
        _shutdownCleanup = cleanup;
    }

    internal static void LogException(string source, Exception exception)
    {
        try
        {
            string logDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "TBarX");
            Directory.CreateDirectory(logDirectory);

            string entry = $"[{DateTimeOffset.Now:O}] {source}{Environment.NewLine}" +
                           $"{exception}{Environment.NewLine}{Environment.NewLine}";
            lock (CrashLogLock)
            {
                File.AppendAllText(Path.Combine(logDirectory, "crash.log"), entry);
            }
        }
        catch
        {
            // Crash logging must not raise a second exception while handling the first one.
        }
    }

    internal static void LogDiagnostic(string message)
    {
        try
        {
            string logDirectory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "TBarX");
            Directory.CreateDirectory(logDirectory);

            string entry = $"[{DateTimeOffset.Now:O}] {message}{Environment.NewLine}";
            lock (CrashLogLock)
            {
                File.AppendAllText(Path.Combine(logDirectory, "crash.log"), entry);
            }
        }
        catch
        {
            // Diagnostics must not raise an exception during shutdown or hook processing.
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        LogException("DispatcherUnhandledException", e.Exception);
        // No es posible asumir que un estado de UI arbitrario sea recuperable.
        e.Handled = false;
    }

    private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
        {
            LogException($"AppDomain.UnhandledException (terminating: {e.IsTerminating})", exception);
        }
        else
        {
            LogException(
                $"AppDomain.UnhandledException (terminating: {e.IsTerminating})",
                new Exception(e.ExceptionObject?.ToString() ?? "Unknown non-Exception error."));
        }

        RestoreNativeTaskbar();
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogException("TaskScheduler.UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        LogDiagnostic($"Application.OnExit entered (normal shutdown, exitCode={e.ApplicationExitCode})");
        try
        {
            _shutdownCleanup?.Invoke();
        }
        catch (Exception exception)
        {
            LogException("Application.OnExit cleanup", exception);
        }
        finally
        {
            RestoreNativeTaskbar();
        }

        base.OnExit(e);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        try
        {
            _shutdownCleanup?.Invoke();
        }
        catch (Exception exception)
        {
            LogException("Application.OnSessionEnding cleanup", exception);
        }
        finally
        {
            RestoreNativeTaskbar();
        }

        base.OnSessionEnding(e);
    }

    private static void RestoreNativeTaskbar()
    {
        try
        {
            Win32Native.SetNativeTaskbarVisible(true);
            IntPtr taskbar = Win32Native.FindWindow("Shell_TrayWnd", null);
            if (taskbar != IntPtr.Zero)
            {
                Win32Native.ShowWindow(taskbar, Win32Native.SW_SHOW);
            }
        }
        catch (Exception exception)
        {
            LogException("Restoring Shell_TrayWnd visibility", exception);
        }
    }
}
