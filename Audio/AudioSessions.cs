using System.Runtime.InteropServices;
using NAudio.CoreAudioApi.Interfaces;

namespace AudioDesk.Audio;

/// <summary>
/// Reads apps' audio sessions through Windows' own COM interfaces and releases every COM object as soon as it has been
/// used. NAudio's session classes leave theirs for the garbage collector, which runs rarely in AudioDesk because it
/// allocates little managed memory, so the native memory behind them piled up to several GB over a few days (1.0.6).
/// Every call creates its own objects, so it's safe on any thread.
/// </summary>
internal static class AudioSessions
{
    private const int ClsctxAll = 23;
    private const int RenderFlow = 0;  // eRender
    private const int ActiveState = 1; // DEVICE_STATE_ACTIVE

    private static readonly Guid SessionManagerIid = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly Guid MeterIid = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");

    /// <summary>IDs of the active playback devices.</summary>
    public static List<string> ActiveOutputs()
    {
        var ids = new List<string>();
        object? enumerator = null, collection = null;
        try
        {
            enumerator = CreateEnumerator();
            Check(((IMMDeviceEnumerator)enumerator).EnumAudioEndpoints(RenderFlow, ActiveState, out collection));
            var list = (IMMDeviceCollection)collection;
            Check(list.GetCount(out int count));
            for (int i = 0; i < count; i++)
            {
                object? device = null;
                try
                {
                    if (list.Item(i, out device) == 0 && ((IMMDevice)device).GetId(out var id) == 0 && !string.IsNullOrEmpty(id))
                        ids.Add(id);
                }
                finally
                {
                    Release(device);
                }
            }
        }
        finally
        {
            Release(collection);
            Release(enumerator);
        }
        return ids;
    }

    /// <summary>How many channels the device's own meter reports (its speaker count).</summary>
    public static int MeterChannels(string deviceId) => WithDevice(deviceId, device =>
    {
        object meter = Activate(device, MeterIid);
        try
        {
            Check(((IAudioMeterInformation)meter).GetMeteringChannelCount(out int count));
            return count;
        }
        finally
        {
            Release(meter);
        }
    });

    /// <summary>The device's sessions. The caller owns them and must dispose each one.</summary>
    public static List<AudioSession> Read(string deviceId) => WithDevice(deviceId, device =>
    {
        var sessions = new List<AudioSession>();
        object? manager = null, enumerator = null;
        try
        {
            manager = Activate(device, SessionManagerIid);
            Check(((IAudioSessionManager2)manager).GetSessionEnumerator(out enumerator));
            var list = (IAudioSessionEnumerator)enumerator;
            Check(list.GetCount(out int count));
            for (int i = 0; i < count; i++)
            {
                if (list.GetSession(i, out var session) == 0 && session != null)
                    sessions.Add(new AudioSession(session));
            }
            return sessions;
        }
        catch
        {
            foreach (var session in sessions) session.Dispose();
            throw;
        }
        finally
        {
            Release(enumerator);
            Release(manager);
        }
    });

    /// <summary>Visits every session on the device. A session is only valid during the call.</summary>
    public static void ForEach(string deviceId, Action<AudioSession> visit)
    {
        var sessions = Read(deviceId);
        try
        {
            foreach (var session in sessions) visit(session);
        }
        finally
        {
            foreach (var session in sessions) session.Dispose();
        }
    }

    private static T WithDevice<T>(string deviceId, Func<IMMDevice, T> use)
    {
        object? enumerator = null, device = null;
        try
        {
            enumerator = CreateEnumerator();
            Check(((IMMDeviceEnumerator)enumerator).GetDevice(deviceId, out device));
            return use((IMMDevice)device);
        }
        finally
        {
            Release(device);
            Release(enumerator);
        }
    }

    // Windows' device enumerator is one shared object per process; when NAudio already wraps it, .NET hands back
    // NAudio's wrapper, so create it by CLSID and cast only to interfaces.
    private static readonly Type EnumeratorType = Type.GetTypeFromCLSID(new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E"), throwOnError: true)!;

    private static object CreateEnumerator() => Activator.CreateInstance(EnumeratorType)!;

    private static object Activate(IMMDevice device, Guid iid)
    {
        Check(device.Activate(ref iid, ClsctxAll, IntPtr.Zero, out var activated));
        return activated;
    }

    internal static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);

    internal static void Release(object? com)
    {
        if (com != null && Marshal.IsComObject(com)) Marshal.ReleaseComObject(com);
    }

    // Interfaces from mmdeviceapi.h and audiopolicy.h. Methods AudioDesk doesn't call are declared only to keep
    // the vtable layout; every interface is declared only up to the last method used.

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, [MarshalAs(UnmanagedType.IUnknown)] out object devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IntPtr device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, [MarshalAs(UnmanagedType.IUnknown)] out object device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, [MarshalAs(UnmanagedType.IUnknown)] out object device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object activated);
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr properties);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr sessionGuid, int flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr sessionGuid, int flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator([MarshalAs(UnmanagedType.IUnknown)] out object sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioSessionControl2
    {
        // IAudioSessionControl
        [PreserveSig] int GetState(out AudioSessionState state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr eventContext);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr eventContext);
        [PreserveSig] int GetGroupingParam(out Guid groupingId);
        [PreserveSig] int SetGroupingParam(IntPtr groupingId, IntPtr eventContext);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);

        // IAudioSessionControl2
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint processId);
        [PreserveSig] int IsSystemSoundsSession();
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float peak);
        [PreserveSig] int GetMeteringChannelCount(out int count);
        [PreserveSig] int GetChannelsPeakValues(int count, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] float[] peaks);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute(int muted, ref Guid eventContext);
    }
}

/// <summary>
/// One app audio session (an IAudioSessionControl2 that also answers for the session's meter and volume). Holds a
/// COM reference until disposed.
/// </summary>
internal sealed class AudioSession : IDisposable
{
    private object? _com;

    internal AudioSession(object com) => _com = com;

    private object Com => _com ?? throw new ObjectDisposedException(nameof(AudioSession));

    /// <summary>The process that owns the session, or 0 when Windows can't name one.</summary>
    public uint ProcessId => ((AudioSessions.IAudioSessionControl2)Com).GetProcessId(out uint pid) >= 0 ? pid : 0;

    public bool IsSystemSounds => ((AudioSessions.IAudioSessionControl2)Com).IsSystemSoundsSession() == 0;

    public AudioSessionState State
    {
        get
        {
            AudioSessions.Check(((AudioSessions.IAudioSessionControl2)Com).GetState(out var state));
            return state;
        }
    }

    /// <summary>The loudest sample of the session's last audio period (0–1), as Windows meters it.</summary>
    public float Peak
    {
        get
        {
            AudioSessions.Check(((AudioSessions.IAudioMeterInformation)Com).GetPeakValue(out float peak));
            return peak;
        }
    }

    /// <summary>Fills <paramref name="peaks"/> with each speaker's peak and returns how many were filled.</summary>
    public int ReadChannelPeaks(float[] peaks)
    {
        var meter = (AudioSessions.IAudioMeterInformation)Com;
        AudioSessions.Check(meter.GetMeteringChannelCount(out int count));
        count = Math.Min(count, peaks.Length);
        if (count > 0) AudioSessions.Check(meter.GetChannelsPeakValues(count, peaks));
        return count;
    }

    /// <summary>Sets the app's volume in the Windows volume mixer.</summary>
    public void SetVolume(float volume, bool muted)
    {
        var simple = (AudioSessions.ISimpleAudioVolume)Com;
        var context = Guid.Empty;
        AudioSessions.Check(simple.SetMasterVolume(volume, ref context));
        AudioSessions.Check(simple.SetMute(muted ? 1 : 0, ref context));
    }

    public void Dispose() => AudioSessions.Release(Interlocked.Exchange(ref _com, null));
}
