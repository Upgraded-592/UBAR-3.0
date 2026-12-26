using System.Runtime.InteropServices;

namespace Ubar3;

/// <summary>
/// Minimal Core Audio (MMDevice API) wrapper: default endpoint volume/mute,
/// listing active outputs, and switching the default output.
/// Works without admin. Same [ComImport] style as DxgiInterop.
/// </summary>
internal static class AudioDevices
{
    public enum Flow { Render = 0, Capture = 1 }

    public sealed record Endpoint(string Id, string Name);

    public static IAudioEndpointVolume? GetVolume(Flow flow)
    {
        var dev = GetDefault(flow);
        if (dev == null) return null;
        var iid = typeof(IAudioEndpointVolume).GUID;
        return dev.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object o) == 0 ? o as IAudioEndpointVolume : null;
    }

    /// <summary>Peak meter of the default output: what is playing right now, any app.</summary>
    public static IAudioMeterInformation? GetMeter(Flow flow)
    {
        var dev = GetDefault(flow);
        if (dev == null) return null;
        var iid = typeof(IAudioMeterInformation).GUID;
        return dev.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object o) == 0 ? o as IAudioMeterInformation : null;
    }

    /// <summary>Audio stream of the default output, not started yet.</summary>
    public static IAudioClient? GetClient(Flow flow)
    {
        var dev = GetDefault(flow);
        if (dev == null) return null;
        var iid = typeof(IAudioClient).GUID;
        return dev.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out object o) == 0 ? o as IAudioClient : null;
    }

    public static string? GetDefaultId(Flow flow) =>
        GetDefault(flow) is { } d && d.GetId(out string id) == 0 ? id : null;

    public static List<Endpoint> ListActive(Flow flow)
    {
        var list = new List<Endpoint>();
        var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        if (en.EnumAudioEndpoints((int)flow, 1 /* DEVICE_STATE_ACTIVE */, out var coll) != 0) return list;
        coll.GetCount(out uint n);
        for (uint i = 0; i < n; i++)
        {
            if (coll.Item(i, out var dev) != 0 || dev.GetId(out string id) != 0) continue;
            list.Add(new Endpoint(id, FriendlyName(dev) ?? id));
        }
        return list;
    }

    /// <summary>
    /// Makes the endpoint the default for all roles. Uses the undocumented IPolicyConfig
    /// interface (stable since Windows 7; what the Settings app and every switcher use).
    /// shortcut: undocumented API, re-test after major Windows updates.
    /// </summary>
    public static bool SetDefault(string endpointId)
    {
        try
        {
            var pc = (IPolicyConfig)new PolicyConfigComObject();
            for (int role = 0; role < 3; role++) // console, multimedia, communications
                if (pc.SetDefaultEndpoint(endpointId, role) != 0) return false;
            return true;
        }
        catch (COMException ex)
        {
            Logger.Log($"[AudioDevices] SetDefault failed: {ex.Message}");
            return false;
        }
    }

    private static IMMDevice? GetDefault(Flow flow)
    {
        try
        {
            var en = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
            // Role 0 = eConsole, the endpoint the volume flyout controls.
            return en.GetDefaultAudioEndpoint((int)flow, 0, out var dev) == 0 ? dev : null;
        }
        catch (COMException) { return null; } // no device of this kind (e.g. no microphone)
    }

    private static string? FriendlyName(IMMDevice dev)
    {
        if (dev.OpenPropertyStore(0 /* STGM_READ */, out var store) != 0) return null;
        var key = new PropertyKey { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 14 }; // PKEY_Device_FriendlyName
        if (store.GetValue(ref key, out var pv) != 0) return null;
        try { return pv.vt == 31 /* VT_LPWSTR */ ? Marshal.PtrToStringUni(pv.p) : null; }
        finally { PropVariantClear(ref pv); }
    }

    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant pv);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid fmtid; public int pid; }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr p;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] private class MMDeviceEnumeratorComObject { }
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")] private class PolicyConfigComObject { }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        // Slots before SetDefaultEndpoint are unused; they only keep the vtable order.
        [PreserveSig] int GetMixFormat(); [PreserveSig] int GetDeviceFormat(); [PreserveSig] int ResetDeviceFormat();
        [PreserveSig] int SetDeviceFormat(); [PreserveSig] int GetProcessingPeriod(); [PreserveSig] int SetProcessingPeriod();
        [PreserveSig] int GetShareMode(); [PreserveSig] int SetShareMode(); [PreserveSig] int GetPropertyValue();
        [PreserveSig] int SetPropertyValue();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);
    }
}

[ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioMeterInformation
{
    [PreserveSig] int GetPeakValue(out float peak); // 0..1, linear
}

[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioEndpointVolume
{
    // Unused slots keep the vtable order.
    [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
    [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
    [PreserveSig] int GetChannelCount(out uint count);
    [PreserveSig] int SetMasterVolumeLevel(float levelDb, ref Guid context);
    [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
    [PreserveSig] int GetMasterVolumeLevel(out float levelDb);
    [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
    [PreserveSig] int SetChannelVolumeLevel(uint channel, float levelDb, ref Guid context);
    [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
    [PreserveSig] int GetChannelVolumeLevel(uint channel, out float levelDb);
    [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
    [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
    [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
}
