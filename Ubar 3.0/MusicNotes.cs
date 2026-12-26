using System.Runtime.InteropServices;

namespace Ubar3;

/// <summary>
/// How strongly each of the 12 notes (C to B) sounds in what the PC is playing, for the lyrics backgrounds.
/// Listens to the default output (WASAPI loopback, not the microphone). The sound stays in memory:
/// only the last quarter second is kept, and only the 12 numbers leave this class.
/// Use from one thread.
/// </summary>
internal sealed class MusicNotes : IDisposable
{
    private const int Rate = 16000;
    private const int Window = 4096; // 256 ms: long enough to tell C3 from C#3

    private readonly IAudioClient _client;
    private readonly IAudioCaptureClient _capture;
    private readonly float[] _ring = new float[Window];
    private int _at;

    /// <summary>Throws a COMException when the output can't be listened to, e.g. an app uses it exclusively.</summary>
    public MusicNotes()
    {
        _client = AudioDevices.GetClient(AudioDevices.Flow.Render) ?? throw new COMException("No default output");
        try
        {
            // Mono 32-bit float; Windows converts from whatever the device uses.
            var format = new WaveFormat { Tag = 3, Channels = 1, Rate = Rate, BytesPerSecond = Rate * 4, BlockAlign = 4, Bits = 32 };
            const uint flags = 0x00020000 /* LOOPBACK */ | 0x80000000 /* AUTOCONVERTPCM */ | 0x08000000 /* SRC_DEFAULT_QUALITY */;
            Marshal.ThrowExceptionForHR(_client.Initialize(0 /* shared */, flags, 5_000_000 /* 0.5 s */, 0, ref format, IntPtr.Zero));
            var iid = typeof(IAudioCaptureClient).GUID;
            Marshal.ThrowExceptionForHR(_client.GetService(ref iid, out object capture));
            _capture = (IAudioCaptureClient)capture;
            Marshal.ThrowExceptionForHR(_client.Start());
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>The 12 notes right now, the strongest at 1; null when the output stopped, e.g. unplugged.</summary>
    public double[]? Read()
    {
        int hr;
        while ((hr = _capture.GetNextPacketSize(out uint waiting)) == 0 && waiting > 0)
        {
            if ((hr = _capture.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _)) != 0)
                break;
            for (int i = 0; i < frames; i++)
            {
                _ring[_at] = (flags & 2 /* SILENT */) != 0 ? 0 : BitConverter.Int32BitsToSingle(Marshal.ReadInt32(data, i * 4));
                _at = (_at + 1) % Window;
            }
            _capture.ReleaseBuffer(frames);
        }
        if (hr < 0)
            return null;
        var samples = new float[Window];
        Array.Copy(_ring, _at, samples, 0, Window - _at);
        Array.Copy(_ring, 0, samples, Window - _at, _at);
        return Of(samples, Rate);
    }

    /// <summary>Goertzel filters on C3 to B6, added up per note over the octaves.</summary>
    internal static double[] Of(float[] samples, int rate)
    {
        var notes = new double[12];
        var faded = new double[samples.Length];
        for (int i = 0; i < samples.Length; i++)
            faded[i] = samples[i] * (0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (samples.Length - 1)));
        for (int key = 48; key < 96; key++) // MIDI numbers
        {
            double turn = 2 * Math.Cos(2 * Math.PI * 440 * Math.Pow(2, (key - 69) / 12.0) / rate);
            double s1 = 0, s2 = 0;
            foreach (double sample in faded)
                (s1, s2) = (sample + turn * s1 - s2, s1);
            notes[key % 12] += Math.Sqrt(Math.Max(0, s1 * s1 + s2 * s2 - turn * s1 * s2));
        }
        double most = notes.Max();
        return most < 1e-3 ? new double[12] : Array.ConvertAll(notes, n => n / most);
    }

    public void Dispose()
    {
        _client.Stop();
        if (_capture != null) Marshal.ReleaseComObject(_capture);
        Marshal.ReleaseComObject(_client);
    }
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct WaveFormat
{
    public ushort Tag, Channels;
    public uint Rate, BytesPerSecond;
    public ushort BlockAlign, Bits, ExtraSize;
}

[ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    // Unused slots keep the vtable order.
    [PreserveSig] int Initialize(int shareMode, uint flags, long bufferDuration, long periodicity, ref WaveFormat format, IntPtr session);
    [PreserveSig] int GetBufferSize(out uint frames);
    [PreserveSig] int GetStreamLatency(out long latency);
    [PreserveSig] int GetCurrentPadding(out uint frames);
    [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, IntPtr closest);
    [PreserveSig] int GetMixFormat(out IntPtr format);
    [PreserveSig] int GetDevicePeriod(out long normal, out long minimum);
    [PreserveSig] int Start();
    [PreserveSig] int Stop();
    [PreserveSig] int Reset();
    [PreserveSig] int SetEventHandle(IntPtr handle);
    [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
}

[ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong devicePosition, out ulong qpcPosition);
    [PreserveSig] int ReleaseBuffer(uint frames);
    [PreserveSig] int GetNextPacketSize(out uint frames);
}
