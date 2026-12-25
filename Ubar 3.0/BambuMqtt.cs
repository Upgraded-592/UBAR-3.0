using System.Net.Security;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Ubar3;

/// <summary>Snapshot of a Bambu printer's print state (fields from the "print" report).</summary>
public sealed record BambuStatus(
    bool Online, string State, int Percent, int RemainingMinutes,
    double Nozzle, double Bed, string Job, string? Error, FilamentSlot[]? Filament = null,
    int Stage = 0, int Layer = 0);

/// <summary>
/// Read-only client for a Bambu printer's LAN MQTT broker (TLS, port 8883, user "bblp",
/// password = the printer's access code). Implements the small MQTT 3.1.1 subset needed:
/// CONNECT, SUBSCRIBE, PUBLISH (receive), PINGREQ. The only message sent to the printer is
/// "pushall", which asks for a full status report; no print/control commands exist here.
/// shortcut: hand-rolled MQTT instead of MQTTnet to stay trim-safe; swap in MQTTnet if QoS>0 or TLS options grow.
/// </summary>
public sealed class BambuMqtt : IDisposable
{
    private readonly string _ip, _serial, _accessCode;
    private readonly CancellationTokenSource _cts = new();
    private readonly Dictionary<string, JsonElement> _print = new(); // merged: P1/P2 send partial diffs
    private readonly BambuFilament _filament = new();

    public event Action<BambuStatus>? StatusChanged;

    public BambuMqtt(string ip, string serial, string accessCode)
    {
        _ip = ip; _serial = serial; _accessCode = accessCode;
    }

    public void Start() => _ = Task.Run(() => RunAsync(_cts.Token));
    public void Dispose() => _cts.Cancel();

    private async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await SessionAsync(ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (CertificateChangedException)
            {
                Logger.Log($"[BambuMqtt] {_ip}: printer certificate differs from the pinned one; access code not sent");
                StatusChanged?.Invoke(new BambuStatus(false, "CERT_CHANGED", 0, 0, 0, 0, "", null));
                try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { return; }
                continue;
            }
            catch (Exception ex) { Logger.Log($"[BambuMqtt] {_ip}: {ex.GetType().Name}: {ex.Message}"); }

            StatusChanged?.Invoke(Offline);
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Pinned printer certificates; kept out of settings so exports and profiles never carry them.</summary>
    public static string PinFile => Path.Combine(UbarShared.Configuration.SettingsStore.GetLocalStatePath(), "printer_cert_pins.txt");

    private sealed class CertificateChangedException : Exception { }

    private BambuStatus Offline => new(false, "OFFLINE", 0, 0, 0, 0, "", null);

    private async Task SessionAsync(CancellationToken ct)
    {
        using var tcp = new TcpClient();
        using (var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            connectCts.CancelAfter(TimeSpan.FromSeconds(5));
            await tcp.ConnectAsync(_ip, 8883, connectCts.Token);
        }

        // Bambu printers present a certificate from Bambu's private CA, so the normal chain check
        // fails and a matching CN alone is forgeable (the serial is not secret). So: the CN must be
        // this printer's serial AND the certificate must match the one pinned on first connection.
        // A different certificate ends the handshake before the access code is sent.
        string? firstUseHash = null;
        bool changed = false;
        using var ssl = new SslStream(tcp.GetStream(), false, (_, cert, _, _) =>
        {
            switch (CertPins.CheckServerCert(cert, _serial, PinFile, _serial, out string hash))
            {
                case CertPins.Result.Match: return true;
                case CertPins.Result.FirstUse: firstUseHash = hash; return true;
                case CertPins.Result.Changed: changed = true; return false;
                default: return false; // CN is not this printer's serial
            }
        });
        try { await ssl.AuthenticateAsClientAsync(_serial); }
        catch (System.Security.Authentication.AuthenticationException) when (changed) { throw new CertificateChangedException(); }

        await ssl.WriteAsync(Connect($"ubar-{Environment.ProcessId}", "bblp", _accessCode), ct);
        var (type, body) = await ReadPacketAsync(ssl, ct);
        if (type != 2 || body.Length < 2 || body[1] != 0)
            throw new IOException(body.Length >= 2 && body[1] == 5 ? "access code rejected" : $"CONNACK failed (type {type})");
        if (firstUseHash != null)
        {
            CertPins.Save(PinFile, _serial, firstUseHash); // the printer accepted the access code: pin this certificate
            Logger.Log($"[BambuMqtt] {_ip}: pinned printer certificate");
        }

        await ssl.WriteAsync(Subscribe(1, $"device/{_serial}/report"), ct);
        await ssl.WriteAsync(Publish($"device/{_serial}/request", """{"pushing":{"sequence_id":"0","command":"pushall"}}"""), ct);

        var lastPing = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            if (DateTime.UtcNow - lastPing > TimeSpan.FromSeconds(30))
            {
                await ssl.WriteAsync(new byte[] { 0xC0, 0x00 }, ct); // PINGREQ (keep-alive is 60 s)
                lastPing = DateTime.UtcNow;
            }

            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readCts.CancelAfter(TimeSpan.FromSeconds(90)); // nothing for 90 s = dead link
            (type, body) = await ReadPacketAsync(ssl, readCts.Token);
            if (type == 3) OnPublish(body);
        }
    }

    private void OnPublish(byte[] body)
    {
        int topicLen = (body[0] << 8) | body[1];
        var json = Encoding.UTF8.GetString(body, 2 + topicLen, body.Length - 2 - topicLen); // QoS 0: no packet id
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("print", out var print)) return;
        foreach (var p in print.EnumerateObject()) _print[p.Name] = p.Value.Clone();
        if (print.TryGetProperty("ams", out var ams)) _filament.Merge(ams);

        StatusChanged?.Invoke(new BambuStatus(
            Online: true,
            State: Str("gcode_state") ?? "IDLE",
            Percent: (int)Num("mc_percent"),
            RemainingMinutes: (int)Num("mc_remaining_time"),
            Nozzle: Num("nozzle_temper"),
            Bed: Num("bed_temper"),
            Job: Str("subtask_name") ?? "",
            Error: Num("print_error") is var e && e != 0 ? $"error {e:0}" : null,
            Filament: _filament.Slots,
            Stage: (int)Num("stg_cur"),
            Layer: (int)Num("layer_num")));
    }

    private string? Str(string k) => _print.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
    private double Num(string k) => _print.TryGetValue(k, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;

    // ---------------- MQTT 3.1.1 encoding ----------------

    internal static byte[] Connect(string clientId, string user, string password)
    {
        var vh = new List<byte>();
        AddString(vh, "MQTT");
        vh.Add(4);        // protocol level 3.1.1
        vh.Add(0xC2);     // username + password + clean session
        vh.Add(0); vh.Add(60); // keep-alive 60 s
        AddString(vh, clientId);
        AddString(vh, user);
        AddString(vh, password);
        return Packet(0x10, vh);
    }

    internal static byte[] Subscribe(ushort packetId, string topic)
    {
        var b = new List<byte> { (byte)(packetId >> 8), (byte)packetId };
        AddString(b, topic);
        b.Add(0); // QoS 0
        return Packet(0x82, b);
    }

    internal static byte[] Publish(string topic, string payload)
    {
        var b = new List<byte>();
        AddString(b, topic);
        b.AddRange(Encoding.UTF8.GetBytes(payload));
        return Packet(0x30, b); // QoS 0, no retain
    }

    private static void AddString(List<byte> b, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        b.Add((byte)(bytes.Length >> 8)); b.Add((byte)bytes.Length);
        b.AddRange(bytes);
    }

    private static byte[] Packet(byte header, List<byte> body)
    {
        var p = new List<byte> { header };
        p.AddRange(EncodeLength(body.Count));
        p.AddRange(body);
        return p.ToArray();
    }

    internal static byte[] EncodeLength(int len)
    {
        var r = new List<byte>();
        do
        {
            byte d = (byte)(len % 128);
            len /= 128;
            if (len > 0) d |= 0x80;
            r.Add(d);
        } while (len > 0);
        return r.ToArray();
    }

    private static async Task<(int Type, byte[] Body)> ReadPacketAsync(Stream s, CancellationToken ct)
    {
        int header = await ReadByteAsync(s, ct);
        int len = 0, mult = 1;
        for (int i = 0; ; i++)
        {
            if (i == 4) throw new IOException("malformed MQTT length");
            int d = await ReadByteAsync(s, ct);
            len += (d & 0x7F) * mult;
            if ((d & 0x80) == 0) break;
            mult *= 128;
        }
        if (len > 4 * 1024 * 1024) throw new IOException($"MQTT packet too large ({len} bytes)");
        var body = new byte[len];
        await s.ReadExactlyAsync(body, ct);
        return (header >> 4, body);
    }

    private static async Task<int> ReadByteAsync(Stream s, CancellationToken ct)
    {
        var one = new byte[1];
        await s.ReadExactlyAsync(one, ct);
        return one[0];
    }

    // ---------------- Credential Manager ----------------

    /// <summary>Reads the password of a generic credential (cmdkey /generic:TARGET ...). Null if absent.</summary>
    public static string? ReadGenericCredential(string target)
    {
        if (!CredRead(target, 1 /* CRED_TYPE_GENERIC */, 0, out IntPtr p)) return null;
        try
        {
            var cred = Marshal.PtrToStructure<Credential>(p);
            return cred.CredentialBlobSize == 0 ? null : Marshal.PtrToStringUni(cred.CredentialBlob, (int)cred.CredentialBlobSize / 2);
        }
        finally { CredFree(p); }
    }

    [DllImport("advapi32.dll", EntryPoint = "CredReadW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CredRead(string target, int type, int flags, out IntPtr credential);

    [DllImport("advapi32.dll")] private static extern void CredFree(IntPtr buffer);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public int Flags, Type;
        public IntPtr TargetName, Comment;
        public long LastWritten;
        public uint CredentialBlobSize;
        public IntPtr CredentialBlob;
        public int Persist, AttributeCount;
        public IntPtr Attributes, TargetAlias, UserName;
    }
}
