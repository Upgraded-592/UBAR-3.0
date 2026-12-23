using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace UbarFlyout;

/// <summary>One visible Wi-Fi network as reported by the Native WiFi API.</summary>
public sealed record WifiNetworkInfo(
    string Ssid,
    string ProfileName,
    uint SignalQuality,
    bool SecurityEnabled,
    bool IsConnected,
    bool HasProfile,
    string AuthName,
    string CipherName,
    string ProfileAuth,
    string ProfileEncryption,
    bool IsPersonal);

/// <summary>The network the machine is currently associated with, if any.</summary>
public sealed record ConnectedWifiInfo(string Ssid, string ProfileName);

/// <summary>
/// Thin wrapper over wlanapi.dll (Native WiFi). The WinRT WiFiAdapter APIs need
/// package identity, which this flyout host does not have, so scanning, connecting,
/// disconnecting and forgetting networks all go through the Native WiFi API.
/// </summary>
public sealed class NativeWifi : IDisposable
{
    private const string WlanDll = "wlanapi.dll";
    private const uint ClientVersion = 2;

    // WLAN_CONNECTION_MODE
    private const uint ConnectionModeProfile = 0;
    // DOT11_BSS_TYPE
    private const uint BssTypeInfrastructure = 1;
    // WLAN_INTF_OPCODE
    private const uint OpcodeInterfaceState = 1;
    // WLAN_INTERFACE_STATE
    private const uint InterfaceStateConnected = 1;
    private const uint InterfaceStateAdHocFormed = 2;
    // WlanGetAvailableNetworkList input flags
    private const uint ListFlagsIncludeAllAdhocProfiles = 0x00000004;
    private const uint ListFlagsIncludeHidden = 0x00000008;
    // WLAN_AVAILABLE_NETWORK dwFlags
    private const uint NetworkFlagsConnected = 0x00000001;
    private const uint NetworkFlagsHasProfile = 0x00000002;
    // WlanSetProfile dwFlags (per-user profile: no admin rights required)
    private const uint ProfileFlagsPerUser = 0x00000002;

    private IntPtr _handle;
    private readonly object _gate = new();

    #region P/Invoke

    [DllImport(WlanDll)]
    private static extern uint WlanOpenHandle(uint clientVersion, IntPtr reserved, out uint negotiatedVersion, out IntPtr clientHandle);

    [DllImport(WlanDll)]
    private static extern uint WlanCloseHandle(IntPtr clientHandle, IntPtr reserved);

    [DllImport(WlanDll)]
    private static extern uint WlanEnumInterfaces(IntPtr clientHandle, IntPtr reserved, out IntPtr interfaceList);

    [DllImport(WlanDll)]
    private static extern void WlanFreeMemory(IntPtr memory);

    [DllImport(WlanDll)]
    private static extern uint WlanScan(IntPtr clientHandle, ref Guid interfaceGuid, IntPtr dot11Ssid, IntPtr rawData, IntPtr reserved);

    [DllImport(WlanDll)]
    private static extern uint WlanGetAvailableNetworkList(IntPtr clientHandle, ref Guid interfaceGuid, uint flags, IntPtr reserved, out IntPtr availableNetworkList);

    [DllImport(WlanDll)]
    private static extern uint WlanConnect(IntPtr clientHandle, ref Guid interfaceGuid, ref NativeConnectionParameters parameters, IntPtr reserved);

    [DllImport(WlanDll)]
    private static extern uint WlanDisconnect(IntPtr clientHandle, ref Guid interfaceGuid, IntPtr reserved);

    [DllImport(WlanDll)]
    private static extern uint WlanDeleteProfile(IntPtr clientHandle, ref Guid interfaceGuid, [MarshalAs(UnmanagedType.LPWStr)] string profileName, IntPtr reserved);

    [DllImport(WlanDll)]
    private static extern uint WlanSetProfile(IntPtr clientHandle, ref Guid interfaceGuid, uint flags, [MarshalAs(UnmanagedType.LPWStr)] string profileXml, IntPtr allUserProfileSecurity, [MarshalAs(UnmanagedType.Bool)] bool overwrite, IntPtr reserved, out uint reasonCode);

    [DllImport(WlanDll)]
    private static extern uint WlanQueryInterface(IntPtr clientHandle, ref Guid interfaceGuid, uint opcode, IntPtr reserved, out uint dataSize, out IntPtr data, IntPtr opcodeValueType);

    [DllImport(WlanDll, CharSet = CharSet.Unicode)]
    private static extern uint WlanReasonCodeToString(uint reasonCode, uint bufferSize, StringBuilder buffer, IntPtr reserved);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeInterfaceInfo
    {
        public Guid InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Description;
        public uint State;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSsid
    {
        public uint SSIDLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] SSID;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeAvailableNetwork
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string ProfileName;
        public NativeSsid Ssid;
        public uint BssType;
        public uint NumberOfBssids;
        [MarshalAs(UnmanagedType.Bool)]
        public bool NetworkAccessible;
        public uint SignalQuality;
        [MarshalAs(UnmanagedType.Bool)]
        public bool SecurityEnabled;
        public uint DefaultAuthAlgorithm;
        public uint DefaultCipherAlgorithm;
        public uint Flags;
        public uint Reserved;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeConnectionParameters
    {
        public uint ConnectionMode;              // WLAN_CONNECTION_MODE
        [MarshalAs(UnmanagedType.LPWStr)]
        public string Profile;                   // profile name (or XML for temporary profiles)
        public IntPtr SsidPointer;               // DOT11_SSID*
        public IntPtr DesiredBssidList;          // DOT11_BSSID_LIST*
        public uint BssType;                     // DOT11_BSS_TYPE
        public uint Flags;
    }

    #endregion

    /// <summary>Asks every Wi-Fi adapter to rescan. Results show up in the next refresh.</summary>
    public void Scan()
    {
        lock (_gate)
        {
            IntPtr handle = Handle;
            foreach (Guid interfaceGuid in GetInterfaces())
            {
                Guid guid = interfaceGuid;
                try { WlanScan(handle, ref guid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero); }
                catch { /* a busy adapter simply skips this scan */ }
            }
        }
    }

    /// <summary>Lists every visible network (deduplication happens in the UI layer).</summary>
    public List<WifiNetworkInfo> GetNetworks(bool includeHidden = false)
    {
        var networks = new List<WifiNetworkInfo>();
        lock (_gate)
        {
            IntPtr handle = Handle;
            foreach (Guid interfaceGuid in GetInterfaces())
            {
                Guid guid = interfaceGuid;
                uint flags = ListFlagsIncludeAllAdhocProfiles | (includeHidden ? ListFlagsIncludeHidden : 0u);
                uint result = WlanGetAvailableNetworkList(handle, ref guid, flags, IntPtr.Zero, out IntPtr listPtr);
                if (result != 0) continue;
                try
                {
                    int count = Marshal.ReadInt32(listPtr, 0);
                    int stride = Marshal.SizeOf<NativeAvailableNetwork>();
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr item = (IntPtr)(listPtr.ToInt64() + 8 + ((long)i * stride));
                        var network = Marshal.PtrToStructure<NativeAvailableNetwork>(item);
                        if (network.Ssid.SSID is null) continue;

                        int length = (int)Math.Min(network.Ssid.SSIDLength, 32u);
                        string ssid = length > 0 ? Encoding.UTF8.GetString(network.Ssid.SSID, 0, length) : string.Empty;
                        bool connected = (network.Flags & NetworkFlagsConnected) != 0;
                        // Skip ghost entries: hidden, not connected and no profile to show.
                        if (ssid.Length == 0 && !connected && string.IsNullOrEmpty(network.ProfileName)) continue;

                        var (authName, profileAuth, profileEncryption, cipherName, personal) =
                            DescribeAuth(network.DefaultAuthAlgorithm, network.DefaultCipherAlgorithm);

                        networks.Add(new WifiNetworkInfo(
                            ssid,
                            network.ProfileName ?? string.Empty,
                            network.SignalQuality,
                            network.SecurityEnabled,
                            connected,
                            (network.Flags & NetworkFlagsHasProfile) != 0,
                            authName,
                            cipherName,
                            profileAuth,
                            profileEncryption,
                            personal));
                    }
                }
                finally { WlanFreeMemory(listPtr); }
            }
        }
        return networks;
    }

    /// <summary>The currently associated network, if any.</summary>
    public ConnectedWifiInfo? GetConnectedNetwork()
    {
        foreach (WifiNetworkInfo network in GetNetworks(includeHidden: true))
        {
            if (network.IsConnected)
                return new ConnectedWifiInfo(network.Ssid, network.ProfileName);
        }
        return null;
    }

    /// <summary>Connects using an existing Windows profile.</summary>
    public void Connect(string ssid, string profileName)
    {
        if (string.IsNullOrWhiteSpace(profileName))
            throw new InvalidOperationException("No profile is available for this network.");

        lock (_gate)
        {
            IntPtr handle = Handle;
            Guid guid = PrimaryInterface();
            IntPtr ssidPointer = AllocSsid(ssid);
            try
            {
                var parameters = new NativeConnectionParameters
                {
                    ConnectionMode = ConnectionModeProfile,
                    Profile = profileName,
                    SsidPointer = ssidPointer,
                    DesiredBssidList = IntPtr.Zero,
                    BssType = BssTypeInfrastructure,
                    Flags = 0
                };
                ThrowOnError(WlanConnect(handle, ref guid, ref parameters, IntPtr.Zero), "Connecting");
            }
            finally { Marshal.FreeHGlobal(ssidPointer); }
        }
    }

    /// <summary>
    /// Saves a per-user profile (no admin rights needed). <paramref name="fallbackProfileXml"/>
    /// is tried when the primary XML is rejected, e.g. WPA3SAE on older Windows builds.
    /// </summary>
    public void SetProfile(string profileXml, string fallbackProfileXml = "")
    {
        lock (_gate)
        {
            IntPtr handle = Handle;
            Guid guid = PrimaryInterface();

            uint result = WlanSetProfile(handle, ref guid, ProfileFlagsPerUser, profileXml, IntPtr.Zero, true, IntPtr.Zero, out uint reason);
            if (result != 0 && fallbackProfileXml.Length > 0)
                result = WlanSetProfile(handle, ref guid, ProfileFlagsPerUser, fallbackProfileXml, IntPtr.Zero, true, IntPtr.Zero, out reason);

            if (result != 0)
                throw new InvalidOperationException($"Could not save the network profile: {ReasonToString(reason)}");
        }
    }

    /// <summary>Deletes the saved profile from every interface that has it.</summary>
    public void DeleteProfile(string profileName)
    {
        lock (_gate)
        {
            IntPtr handle = Handle;
            bool deleted = false;
            foreach (Guid interfaceGuid in GetInterfaces())
            {
                Guid guid = interfaceGuid;
                if (WlanDeleteProfile(handle, ref guid, profileName, IntPtr.Zero) == 0)
                    deleted = true;
            }
            if (!deleted)
                throw new InvalidOperationException("Windows could not find a saved profile for this network.");
        }
    }

    /// <summary>Disconnects every connected Wi-Fi interface.</summary>
    public void Disconnect()
    {
        lock (_gate)
        {
            IntPtr handle = Handle;
            bool disconnected = false;
            foreach (Guid interfaceGuid in GetInterfaces())
            {
                Guid guid = interfaceGuid;
                uint state = QueryInterfaceState(handle, guid);
                if (state is InterfaceStateConnected or InterfaceStateAdHocFormed)
                {
                    WlanDisconnect(handle, ref guid, IntPtr.Zero);
                    disconnected = true;
                }
            }
            if (!disconnected)
                throw new InvalidOperationException("No Wi-Fi network is currently connected.");
        }
    }

    /// <summary>Builds WLANProfile XML the way WlanSetProfile expects it.</summary>
    public static string BuildProfileXml(string ssid, string authentication, string encryption, string? password, bool hidden = false, bool autoConnect = true)
    {
        string escaped = System.Security.SecurityElement.Escape(ssid) ?? ssid;
        var xml = new StringBuilder();
        xml.Append("<?xml version=\"1.0\"?>");
        xml.Append("<WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">");
        xml.Append("<name>").Append(escaped).Append("</name>");
        xml.Append("<SSIDConfig><SSID><name>").Append(escaped).Append("</name></SSID>");
        if (hidden) xml.Append("<nonBroadcast>true</nonBroadcast>");
        xml.Append("</SSIDConfig>");
        xml.Append("<connectionType>ESS</connectionType>");
        xml.Append(autoConnect ? "<connectionMode>auto</connectionMode>" : "<connectionMode>manual</connectionMode>");
        xml.Append("<MSM><security><authEncryption>");
        xml.Append("<authentication>").Append(authentication).Append("</authentication>");
        xml.Append("<encryption>").Append(encryption).Append("</encryption>");
        xml.Append("<useOneX>false</useOneX>");
        xml.Append("</authEncryption>");
        if (!string.IsNullOrEmpty(password))
        {
            xml.Append("<sharedKey><keyType>")
               .Append(encryption == "WEP" ? "networkKey" : "passPhrase")
               .Append("</keyType><protected>false</protected><keyMaterial>")
               .Append(System.Security.SecurityElement.Escape(password))
               .Append("</keyMaterial></sharedKey>");
        }
        xml.Append("</security></MSM></WLANProfile>");
        return xml.ToString();
    }

    #region Internals

    private IntPtr Handle
    {
        get
        {
            if (_handle == IntPtr.Zero)
            {
                uint result = WlanOpenHandle(ClientVersion, IntPtr.Zero, out _, out IntPtr handle);
                if (result != 0)
                    throw new InvalidOperationException($"Could not open the Native WiFi API: {Win32Message(result)}");
                _handle = handle;
            }
            return _handle;
        }
    }

    private List<Guid> GetInterfaces()
    {
        IntPtr handle = Handle;
        ThrowOnError(WlanEnumInterfaces(handle, IntPtr.Zero, out IntPtr listPtr), "Enumerating Wi-Fi adapters");
        try
        {
            int count = Marshal.ReadInt32(listPtr, 0);
            int stride = Marshal.SizeOf<NativeInterfaceInfo>();
            var interfaces = new List<Guid>(count);
            for (int i = 0; i < count; i++)
            {
                IntPtr item = (IntPtr)(listPtr.ToInt64() + 8 + ((long)i * stride));
                interfaces.Add(Marshal.PtrToStructure<NativeInterfaceInfo>(item).InterfaceGuid);
            }
            return interfaces;
        }
        finally { WlanFreeMemory(listPtr); }
    }

    private Guid PrimaryInterface()
    {
        List<Guid> interfaces = GetInterfaces();
        return interfaces.Count > 0
            ? interfaces[0]
            : throw new InvalidOperationException("No Wi-Fi adapter is present.");
    }

    private uint QueryInterfaceState(IntPtr handle, Guid guid)
    {
        uint result = WlanQueryInterface(handle, ref guid, OpcodeInterfaceState, IntPtr.Zero, out uint dataSize, out IntPtr data, IntPtr.Zero);
        if (result != 0 || data == IntPtr.Zero || dataSize < 4) return uint.MaxValue;
        try { return (uint)Marshal.ReadInt32(data); }
        finally { WlanFreeMemory(data); }
    }

    private static IntPtr AllocSsid(string ssid)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(ssid);
        if (bytes.Length > 32) Array.Resize(ref bytes, 32);
        IntPtr pointer = Marshal.AllocHGlobal(36);
        Marshal.WriteInt32(pointer, bytes.Length);
        Marshal.Copy(bytes, 0, (IntPtr)(pointer.ToInt64() + 4), bytes.Length);
        for (int i = 4 + bytes.Length; i < 36; i++) Marshal.WriteByte(pointer, i, 0);
        return pointer;
    }

    private static void ThrowOnError(uint result, string operation)
    {
        if (result != 0)
            throw new InvalidOperationException($"{operation} failed: {Win32Message(result)}");
    }

    private string ReasonToString(uint reasonCode)
    {
        if (reasonCode == 0) return "success";
        var buffer = new StringBuilder(1024);
        string text = WlanReasonCodeToString(reasonCode, 1024, buffer, IntPtr.Zero) == 0 ? buffer.ToString().Trim() : string.Empty;
        return string.IsNullOrWhiteSpace(text) ? Win32Message(reasonCode) : text;
    }

    private static string Win32Message(uint error)
    {
        try { return new Win32Exception((int)error).Message; }
        catch { return $"error {error}"; }
    }

    /// <summary>Maps DOT11 auth/cipher constants to friendly and profile-XML names.</summary>
    private static (string AuthName, string ProfileAuth, string ProfileEncryption, string CipherName, bool Personal) DescribeAuth(uint auth, uint cipher)
    {
        return auth switch
        {
            1 => ("Open", "open", cipher == 0 ? "none" : CipherXml(cipher), CipherName(cipher), true),
            2 => ("WEP", "shared", "WEP", "WEP", true),
            3 => ("WPA Enterprise", "WPA", CipherXml(cipher), CipherName(cipher), false),
            4 => ("WPA", "WPAPSK", CipherXml(cipher), CipherName(cipher), true),
            5 => ("Open", "open", "none", "None", true),
            6 => ("WPA2 Enterprise", "WPA2", CipherXml(cipher), CipherName(cipher), false),
            7 => ("WPA2", "WPA2PSK", CipherXml(cipher), CipherName(cipher), true),
            8 or 9 => ("WPA3", "WPA3SAE", "AES", "AES", true),
            _ => ("Secured", "WPA2PSK", CipherXml(cipher), CipherName(cipher), true),
        };
    }

    private static string CipherXml(uint cipher) => cipher switch
    {
        0 => "none",
        1 or 5 or 0x101 => "WEP",
        2 => "TKIP",
        _ => "AES",
    };

    private static string CipherName(uint cipher) => cipher switch
    {
        0 => "None",
        1 or 5 or 0x101 => "WEP",
        2 => "TKIP",
        4 => "AES",
        7 => "GCMP",
        11 => "GCMP-256",
        12 => "CCMP-256",
        _ => "AES",
    };

    #endregion

    public void Dispose()
    {
        lock (_gate)
        {
            if (_handle != IntPtr.Zero)
            {
                try { WlanCloseHandle(_handle, IntPtr.Zero); } catch { }
                _handle = IntPtr.Zero;
            }
        }
    }
}
