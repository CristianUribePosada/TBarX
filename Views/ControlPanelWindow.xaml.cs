using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TBarX.Core;
using TBarX.Models;

namespace TBarX.Views;

public partial class ControlPanelWindow : Window
{
    private readonly Action _openSettingsAction;
    private readonly DockWindow _dockWindow;
    private AudioVolumeService? _audioVolumeService;
    private bool _initializingVolume;

    public ControlPanelWindow(Action openSettingsAction, DockWindow dockWindow, TaskbarSettings settings)
    {
        InitializeComponent();
        _openSettingsAction = openSettingsAction ?? throw new ArgumentNullException(nameof(openSettingsAction));
        _dockWindow = dockWindow ?? throw new ArgumentNullException(nameof(dockWindow));
        ApplySettings(settings);

        Owner = dockWindow;
        Loaded += (_, _) =>
        {
            PositionAboveDock();
            InitializeVolume();
        };
        Closed += (_, _) => _audioVolumeService?.Dispose();
    }

    public void ApplySettings(TaskbarSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        BorderLightingService.ApplyModalBorder(
            ControlPanelBorder,
            settings,
            TryFindResource("SurfaceBorderBrush") as Brush
                ?? new SolidColorBrush(Color.FromRgb(0x32, 0x32, 0x38)),
            Color.FromRgb(0x32, 0x32, 0x38));
    }

    private void PositionAboveDock()
    {
        Rect workArea = SystemParameters.WorkArea;
        Left = Math.Clamp(
            _dockWindow.GetControlPanelRight() - ActualWidth,
            workArea.Left + 8,
            workArea.Right - ActualWidth - 8);
        Top = Math.Max(workArea.Top + 8, _dockWindow.GetVisibleDockCapsuleTop() - ActualHeight - 6);
    }

    private void InitializeVolume()
    {
        try
        {
            _audioVolumeService = new AudioVolumeService();
            _initializingVolume = true;
            VolumeSlider.Value = _audioVolumeService.GetMasterVolume() * 100;
            VolumeSlider.IsEnabled = true;
            AudioStatusText.Text = "Volumen maestro del sistema";
        }
        catch (COMException)
        {
            _audioVolumeService?.Dispose();
            _audioVolumeService = null;
            VolumeSlider.IsEnabled = false;
            AudioStatusText.Text = "El control directo no está disponible.";
        }
        catch (InvalidCastException)
        {
            _audioVolumeService?.Dispose();
            _audioVolumeService = null;
            VolumeSlider.IsEnabled = false;
            AudioStatusText.Text = "El control directo no está disponible.";
        }
        finally
        {
            _initializingVolume = false;
        }
    }

    private void VolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        int percent = (int)Math.Round(e.NewValue);
        VolumePercentText.Text = $"{percent}%";
        if (_initializingVolume || _audioVolumeService == null)
        {
            return;
        }

        try
        {
            _audioVolumeService.SetMasterVolume((float)(e.NewValue / 100));
        }
        catch (COMException)
        {
            VolumeSlider.IsEnabled = false;
            AudioStatusText.Text = "No se pudo cambiar el volumen.";
        }
    }

    private void SoundSettingsButton_Click(object sender, RoutedEventArgs e)
        => OpenUri("ms-settings:sound");

    private void NotificationsButton_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-actioncenter:")
            {
                UseShellExecute = true
            });
        }
        catch (Win32Exception)
        {
            Win32Native.SendWinShortcut(0x41);
        }
    }

    private void TBarXSettingsButton_Click(object sender, RoutedEventArgs e)
        => _openSettingsAction.Invoke();

    private void WindowsSettingsButton_Click(object sender, RoutedEventArgs e)
        => OpenUri("ms-settings:");

    private void OpenUri(string uri)
    {
        try
        {
            Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
        }
        catch (Win32Exception ex)
        {
            MessageBox.Show(this, $"No se pudo abrir el destino solicitado.\n{ex.Message}",
                "TBarX", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Window_Deactivated(object? sender, EventArgs e) => Close();
}
