using System.Runtime.InteropServices;

namespace TBarX.Core;

public sealed class AudioVolumeService : IDisposable
{
    private const uint ClsctxAll = 23;
    private static readonly Guid ClassIdMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid InterfaceIdAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");

    private IMMDeviceEnumerator? _enumerator;
    private IMMDevice? _device;
    private IAudioEndpointVolume? _endpointVolume;

    public AudioVolumeService()
    {
        Type enumeratorType = Type.GetTypeFromCLSID(ClassIdMmDeviceEnumerator, throwOnError: true)!;
        object enumeratorObject = Activator.CreateInstance(enumeratorType)
            ?? throw new COMException("No se pudo crear MMDeviceEnumerator.");
        _enumerator = (IMMDeviceEnumerator)enumeratorObject;

        object? endpointObject = null;
        try
        {
            _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, AudioRole.Multimedia, out IMMDevice device);
            _device = device;
            Guid interfaceId = InterfaceIdAudioEndpointVolume;
            _device.Activate(ref interfaceId, ClsctxAll, IntPtr.Zero, out object activatedObject);
            endpointObject = activatedObject;
            _endpointVolume = (IAudioEndpointVolume)activatedObject;
        }
        catch
        {
            if (endpointObject != null && Marshal.IsComObject(endpointObject))
            {
                Marshal.ReleaseComObject(endpointObject);
            }

            Dispose();
            throw;
        }
    }

    public float GetMasterVolume()
    {
        IAudioEndpointVolume endpoint = _endpointVolume
            ?? throw new ObjectDisposedException(nameof(AudioVolumeService));
        endpoint.GetMasterVolumeLevelScalar(out float volume);
        return Math.Clamp(volume, 0f, 1f);
    }

    public void SetMasterVolume(float volume)
    {
        IAudioEndpointVolume endpoint = _endpointVolume
            ?? throw new ObjectDisposedException(nameof(AudioVolumeService));
        Guid eventContext = Guid.Empty;
        endpoint.SetMasterVolumeLevelScalar(Math.Clamp(volume, 0f, 1f), ref eventContext);
    }

    public void Dispose()
    {
        ReleaseComObject(ref _endpointVolume);
        ReleaseComObject(ref _device);
        ReleaseComObject(ref _enumerator);
    }

    private static void ReleaseComObject<T>(ref T? comObject) where T : class
    {
        if (comObject != null)
        {
            Marshal.ReleaseComObject(comObject);
            comObject = null;
        }
    }

    private enum DataFlow
    {
        Render,
        Capture,
        All
    }

    private enum AudioRole
    {
        Console,
        Multimedia,
        Communications
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        void EnumAudioEndpoints(DataFlow dataFlow, uint stateMask, out IntPtr devices);
        void GetDefaultAudioEndpoint(DataFlow dataFlow, AudioRole role, out IMMDevice endpoint);
        void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
        void RegisterEndpointNotificationCallback(IntPtr client);
        void UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        void Activate(
            ref Guid interfaceId,
            uint classContext,
            IntPtr activationParameters,
            [MarshalAs(UnmanagedType.IUnknown)] out object interfacePointer);
        void OpenPropertyStore(uint access, out IntPtr properties);
        void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        void GetState(out uint state);
    }

    [ComImport]
    [Guid("5CDF2C82-841E-4546-9722-0CF74078229A")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        void RegisterControlChangeNotify(IntPtr notify);
        void UnregisterControlChangeNotify(IntPtr notify);
        void GetChannelCount(out uint channelCount);
        void SetMasterVolumeLevel(float level, ref Guid eventContext);
        void SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        void GetMasterVolumeLevel(out float level);
        void GetMasterVolumeLevelScalar(out float level);
        void SetChannelVolumeLevel(uint channel, float level, ref Guid eventContext);
        void SetChannelVolumeLevelScalar(uint channel, float level, ref Guid eventContext);
        void GetChannelVolumeLevel(uint channel, out float level);
        void GetChannelVolumeLevelScalar(uint channel, out float level);
        void SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid eventContext);
        void GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
        void GetVolumeStepInfo(out uint step, out uint stepCount);
        void VolumeStepUp(ref Guid eventContext);
        void VolumeStepDown(ref Guid eventContext);
        void QueryHardwareSupport(out uint hardwareSupportMask);
        void GetVolumeRange(out float minimum, out float maximum, out float increment);
    }
}
