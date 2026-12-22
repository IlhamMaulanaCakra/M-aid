using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace MaidDesktop.Services;

public sealed record AudioClipResult(
    bool HasAudio,
    string? Base64Wav,
    double DurationSeconds,
    double RmsLevel,
    string? SkipReason = null
);

/// <summary>
/// Zero-dependency native Windows WASAPI audio engine:
/// 1) Background 6-second rolling ring buffer of Desktop System Audio (WASAPI Loopback, 16kHz mono PCM, ~192 KB RAM)
/// 2) On-demand Microphone recorder (WASAPI Capture, 16kHz mono PCM) for Push/Toggle-to-Talk
/// 3) Local RMS silence detection + Voice Call privacy guard so quota is never wasted on silence.
/// </summary>
public sealed class AudioCaptureService : IDisposable
{
    private const int TargetSampleRate = 16000;
    private const int RingSeconds = 10;
    private const int RingCapacitySamples = TargetSampleRate * RingSeconds;
    private const double SilenceRmsThreshold = 0.0065;

    private static readonly Regex PrivateCallRegex = new(
        @"(discord|zoom|microsoft teams|google meet|skype|whatsapp call|telegram.*call|webex|slack huddle)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled
    );

    // Desktop loopback rolling buffer
    private readonly short[] _ringBuffer = new short[RingCapacitySamples];
    private readonly object _ringLock = new();
    private int _ringWritePos;
    private int _ringFilledSamples;
    private DateTime _lastNonSilentUtc = DateTime.MinValue;
    private CancellationTokenSource? _loopbackCts;
    private Thread? _loopbackThread;

    // Microphone toggle-to-talk recorder
    private readonly List<short> _micSamples = [];
    private readonly object _micLock = new();
    private CancellationTokenSource? _micCts;
    private Thread? _micThread;
    public bool IsRecordingMic { get; private set; }
    public bool IsLoopbackRunning { get; private set; }

    public static bool IsPrivateCallWindow(ActiveWindowInfo active)
    {
        var combined = $"{active.ProcessName} {active.Title}";
        return PrivateCallRegex.IsMatch(combined);
    }

    public void StartDesktopLoopback()
    {
        if (IsLoopbackRunning) return;
        _loopbackCts = new CancellationTokenSource();
        var ct = _loopbackCts.Token;
        IsLoopbackRunning = true;

        _loopbackThread = new Thread(() => RunWasapiLoop(isLoopback: true, ct))
        {
            IsBackground = true,
            Name = "MaidWasapiLoopback"
        };
        _loopbackThread.SetApartmentState(ApartmentState.MTA);
        _loopbackThread.Start();
    }

    public void StopDesktopLoopback()
    {
        IsLoopbackRunning = false;
        try { _loopbackCts?.Cancel(); } catch { }
        _loopbackCts?.Dispose();
        _loopbackCts = null;
        lock (_ringLock)
        {
            _ringFilledSamples = 0;
            _ringWritePos = 0;
        }
    }

    /// <summary>
    /// Instantly snapshots up to maxSeconds (default 8s, max 10s) of recent desktop audio from the rolling ring buffer.
    /// Returns HasAudio=false if silent or during a private call.
    /// </summary>
    public AudioClipResult SnapshotRecentDesktopAudio(
        bool enforcePrivacyShield,
        ActiveWindowInfo activeWindow,
        int maxSeconds = 8)
    {
        if (enforcePrivacyShield && IsPrivateCallWindow(activeWindow))
        {
            return new AudioClipResult(false, null, 0, 0, "Privacy Shield muted desktop audio during a call.");
        }

        if ((DateTime.UtcNow - _lastNonSilentUtc).TotalSeconds > Math.Max(8.5, maxSeconds + 2))
        {
            return new AudioClipResult(false, null, 0, 0, "Desktop audio is silent.");
        }

        int wantedSamples = Math.Clamp(maxSeconds, 3, RingSeconds) * TargetSampleRate;
        short[] pcm;
        lock (_ringLock)
        {
            int count = Math.Min(_ringFilledSamples, wantedSamples);
            if (count < TargetSampleRate) // Less than 1 second captured
            {
                return new AudioClipResult(false, null, 0, 0, "Not enough audio buffered yet.");
            }

            pcm = new short[count];
            int start = (_ringWritePos - count + RingCapacitySamples) % RingCapacitySamples;
            int firstChunk = Math.Min(count, RingCapacitySamples - start);
            Array.Copy(_ringBuffer, start, pcm, 0, firstChunk);
            if (firstChunk < count)
            {
                Array.Copy(_ringBuffer, 0, pcm, firstChunk, count - firstChunk);
            }
        }

        double rms = ComputeRms(pcm);
        if (rms < SilenceRmsThreshold)
        {
            return new AudioClipResult(false, null, pcm.Length / (double)TargetSampleRate, rms, "Audio below silence threshold.");
        }

        var wavBytes = EncodePcm16Wav(pcm, TargetSampleRate);
        return new AudioClipResult(
            HasAudio: true,
            Base64Wav: Convert.ToBase64String(wavBytes),
            DurationSeconds: pcm.Length / (double)TargetSampleRate,
            RmsLevel: rms
        );
    }

    public bool StartMicRecording()
    {
        if (IsRecordingMic) return false;
        lock (_micLock)
        {
            _micSamples.Clear();
        }
        _micCts = new CancellationTokenSource();
        var ct = _micCts.Token;
        IsRecordingMic = true;

        _micThread = new Thread(() => RunWasapiLoop(isLoopback: false, ct))
        {
            IsBackground = true,
            Name = "MaidWasapiMic"
        };
        _micThread.SetApartmentState(ApartmentState.MTA);
        _micThread.Start();
        return true;
    }

    public AudioClipResult StopMicRecording()
    {
        if (!IsRecordingMic)
            return new AudioClipResult(false, null, 0, 0, "Microphone was not recording.");

        IsRecordingMic = false;
        try { _micCts?.Cancel(); } catch { }
        try { _micThread?.Join(500); } catch { }
        _micCts?.Dispose();
        _micCts = null;

        short[] pcm;
        lock (_micLock)
        {
            pcm = _micSamples.ToArray();
            _micSamples.Clear();
        }

        if (pcm.Length < TargetSampleRate / 3) // < 0.33s
        {
            return new AudioClipResult(false, null, 0, 0, "Voice clip was too short—try speaking for a second!");
        }

        double rms = ComputeRms(pcm);
        if (rms < 0.003)
        {
            return new AudioClipResult(false, null, pcm.Length / (double)TargetSampleRate, rms, "Didn't hear your mic clearly—check your input device.");
        }

        var wavBytes = EncodePcm16Wav(pcm, TargetSampleRate);
        return new AudioClipResult(
            HasAudio: true,
            Base64Wav: Convert.ToBase64String(wavBytes),
            DurationSeconds: pcm.Length / (double)TargetSampleRate,
            RmsLevel: rms
        );
    }

    private void RunWasapiLoop(bool isLoopback, CancellationToken ct)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioClient? audioClient = null;
        IAudioCaptureClient? captureClient = null;
        IntPtr pMixFormat = IntPtr.Zero;

        try
        {
            var enumType = Type.GetTypeFromCLSID(WasapiCom.CLSID_MMDeviceEnumerator);
            if (enumType is null) return;
            enumerator = (IMMDeviceEnumerator?)Activator.CreateInstance(enumType);
            if (enumerator is null) return;

            int dataFlow = isLoopback ? WasapiCom.eRender : WasapiCom.eCapture;
            int hr = enumerator.GetDefaultAudioEndpoint(dataFlow, WasapiCom.eMultimedia, out device);
            if (hr != 0 || device is null) return;

            var iidAudioClient = typeof(IAudioClient).GUID;
            hr = device.Activate(ref iidAudioClient, WasapiCom.CLSCTX_ALL, IntPtr.Zero, out var clientObj);
            if (hr != 0 || clientObj is not IAudioClient ac) return;
            audioClient = ac;

            hr = audioClient.GetMixFormat(out pMixFormat);
            if (hr != 0 || pMixFormat == IntPtr.Zero) return;

            var fmt = ParseWaveFormat(pMixFormat);
            if (fmt.SampleRate <= 0 || fmt.Channels <= 0) return;

            uint streamFlags = isLoopback ? WasapiCom.AUDCLNT_STREAMFLAGS_LOOPBACK : 0u;
            const long bufferDuration100ns = 10_000_000; // 1 second internal WASAPI buffer
            hr = audioClient.Initialize(
                WasapiCom.AUDCLNT_SHAREMODE_SHARED,
                streamFlags,
                bufferDuration100ns,
                0,
                pMixFormat,
                IntPtr.Zero
            );
            if (hr != 0) return;

            var iidCapture = typeof(IAudioCaptureClient).GUID;
            hr = audioClient.GetService(ref iidCapture, out var capObj);
            if (hr != 0 || capObj is not IAudioCaptureClient cc) return;
            captureClient = cc;

            hr = audioClient.Start();
            if (hr != 0) return;

            var maxMicSamples = TargetSampleRate * 16; // Auto-cap mic clip at 16s

            while (!ct.IsCancellationRequested)
            {
                Thread.Sleep(25);
                if (captureClient.GetNextPacketSize(out uint packetFrames) != 0) break;

                while (packetFrames > 0 && !ct.IsCancellationRequested)
                {
                    hr = captureClient.GetBuffer(out IntPtr dataPtr, out uint numFrames, out uint flags, out _, out _);
                    if (hr != 0) break;

                    try
                    {
                        bool isSilent = (flags & WasapiCom.AUDCLNT_BUFFERFLAGS_SILENT) != 0 || dataPtr == IntPtr.Zero;
                        if (numFrames > 0)
                        {
                            var resampled = ConvertAndResampleTo16kMono(dataPtr, (int)numFrames, fmt, isSilent);
                            if (isLoopback)
                            {
                                AppendToRingBuffer(resampled, isSilent);
                            }
                            else
                            {
                                lock (_micLock)
                                {
                                    if (_micSamples.Count < maxMicSamples)
                                    {
                                        _micSamples.AddRange(resampled);
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        _ = captureClient.ReleaseBuffer(numFrames);
                    }

                    if (captureClient.GetNextPacketSize(out packetFrames) != 0) break;
                }
            }

            _ = audioClient.Stop();
        }
        catch
        {
            // Device unplugged / no mic present — degrade gracefully without crashing UI
        }
        finally
        {
            if (pMixFormat != IntPtr.Zero) Marshal.FreeCoTaskMem(pMixFormat);
            if (captureClient is not null) Marshal.ReleaseComObject(captureClient);
            if (audioClient is not null) Marshal.ReleaseComObject(audioClient);
            if (device is not null) Marshal.ReleaseComObject(device);
            if (enumerator is not null) Marshal.ReleaseComObject(enumerator);
            if (isLoopback) IsLoopbackRunning = false;
        }
    }

    private void AppendToRingBuffer(short[] samples, bool isSilent)
    {
        if (!isSilent && ComputeRms(samples) >= SilenceRmsThreshold)
        {
            _lastNonSilentUtc = DateTime.UtcNow;
        }

        lock (_ringLock)
        {
            for (int i = 0; i < samples.Length; i++)
            {
                _ringBuffer[_ringWritePos] = samples[i];
                _ringWritePos = (_ringWritePos + 1) % RingCapacitySamples;
                if (_ringFilledSamples < RingCapacitySamples) _ringFilledSamples++;
            }
        }
    }

    private readonly record struct ParsedWaveFormat(int SampleRate, int Channels, int BitsPerSample, bool IsFloat);

    private static ParsedWaveFormat ParseWaveFormat(IntPtr ptr)
    {
        ushort formatTag = (ushort)Marshal.ReadInt16(ptr, 0);
        ushort channels = (ushort)Marshal.ReadInt16(ptr, 2);
        int sampleRate = Marshal.ReadInt32(ptr, 4);
        ushort bitsPerSample = (ushort)Marshal.ReadInt16(ptr, 14);
        bool isFloat = formatTag == 3; // WAVE_FORMAT_IEEE_FLOAT

        if (formatTag == 0xFFFE) // WAVE_FORMAT_EXTENSIBLE
        {
            var subFormatBytes = new byte[16];
            Marshal.Copy(IntPtr.Add(ptr, 24), subFormatBytes, 0, 16);
            var subGuid = new Guid(subFormatBytes);
            isFloat = subGuid == WasapiCom.KSDATAFORMAT_SUBTYPE_IEEE_FLOAT;
        }

        return new ParsedWaveFormat(sampleRate, channels, bitsPerSample, isFloat);
    }

    private static short[] ConvertAndResampleTo16kMono(IntPtr dataPtr, int numFrames, ParsedWaveFormat fmt, bool isSilent)
    {
        int outLen = Math.Max(1, (int)Math.Round(numFrames * (TargetSampleRate / (double)fmt.SampleRate)));
        var output = new short[outLen];
        if (isSilent) return output;

        var monoFloat = new float[numFrames];
        int ch = fmt.Channels;

        if (fmt.IsFloat && fmt.BitsPerSample == 32)
        {
            var raw = new float[numFrames * ch];
            Marshal.Copy(dataPtr, raw, 0, raw.Length);
            for (int f = 0; f < numFrames; f++)
            {
                float sum = 0;
                int offset = f * ch;
                for (int c = 0; c < ch; c++) sum += raw[offset + c];
                monoFloat[f] = sum / ch;
            }
        }
        else if (!fmt.IsFloat && fmt.BitsPerSample == 16)
        {
            var raw = new short[numFrames * ch];
            Marshal.Copy(dataPtr, raw, 0, raw.Length);
            for (int f = 0; f < numFrames; f++)
            {
                float sum = 0;
                int offset = f * ch;
                for (int c = 0; c < ch; c++) sum += raw[offset + c] / 32768f;
                monoFloat[f] = sum / ch;
            }
        }
        else
        {
            return output;
        }

        // Fast linear resampling to 16 kHz 16-bit PCM
        double ratio = (double)fmt.SampleRate / TargetSampleRate;
        for (int i = 0; i < outLen; i++)
        {
            double srcPos = i * ratio;
            int idx0 = Math.Min((int)srcPos, numFrames - 1);
            int idx1 = Math.Min(idx0 + 1, numFrames - 1);
            double frac = srcPos - idx0;
            float sample = (float)(monoFloat[idx0] * (1.0 - frac) + monoFloat[idx1] * frac);
            sample = Math.Clamp(sample, -1f, 1f);
            output[i] = (short)(sample * 32767f);
        }

        return output;
    }

    private static double ComputeRms(short[] samples)
    {
        if (samples.Length == 0) return 0;
        double sumSq = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            double norm = samples[i] / 32768.0;
            sumSq += norm * norm;
        }
        return Math.Sqrt(sumSq / samples.Length);
    }

    private static byte[] EncodePcm16Wav(short[] pcm, int sampleRate)
    {
        int dataBytes = pcm.Length * 2;
        using var ms = new MemoryStream(44 + dataBytes);
        using var bw = new BinaryWriter(ms);

        bw.Write("RIFF"u8.ToArray());
        bw.Write(36 + dataBytes);
        bw.Write("WAVE"u8.ToArray());
        bw.Write("fmt "u8.ToArray());
        bw.Write(16);                 // Subchunk1Size (PCM)
        bw.Write((short)1);           // AudioFormat = PCM
        bw.Write((short)1);           // NumChannels = Mono
        bw.Write(sampleRate);         // SampleRate = 16000
        bw.Write(sampleRate * 2);     // ByteRate
        bw.Write((short)2);           // BlockAlign
        bw.Write((short)16);          // BitsPerSample
        bw.Write("data"u8.ToArray());
        bw.Write(dataBytes);

        var rawBytes = new byte[dataBytes];
        Buffer.BlockCopy(pcm, 0, rawBytes, 0, dataBytes);
        bw.Write(rawBytes);

        return ms.ToArray();
    }

    public void Dispose()
    {
        StopDesktopLoopback();
        if (IsRecordingMic)
        {
            _ = StopMicRecording();
        }
    }
}

internal static class WasapiCom
{
    public static readonly Guid CLSID_MMDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    public static readonly Guid KSDATAFORMAT_SUBTYPE_IEEE_FLOAT = new("00000003-0000-0010-8000-00AA00389B71");

    public const int eRender = 0;
    public const int eCapture = 1;
    public const int eMultimedia = 1;
    public const uint CLSCTX_ALL = 23;
    public const int AUDCLNT_SHAREMODE_SHARED = 0;
    public const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
    public const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x2;
}

[ComImport]
[Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDeviceEnumerator
{
    [PreserveSig]
    int EnumAudioEndpoints(int dataFlow, uint dwStateMask, out IntPtr ppDevices);

    [PreserveSig]
    int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice ppEndpoint);
}

[ComImport]
[Guid("D666063F-1587-4E43-81F1-B948E807363F")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMMDevice
{
    [PreserveSig]
    int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
}

[ComImport]
[Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioClient
{
    [PreserveSig]
    int Initialize(int ShareMode, uint StreamFlags, long hnsBufferDuration, long hnsPeriodicity, IntPtr pFormat, IntPtr AudioSessionGuid);

    [PreserveSig]
    int GetBufferSize(out uint pNumBufferFrames);

    [PreserveSig]
    int GetStreamLatency(out long phnsLatency);

    [PreserveSig]
    int GetCurrentPadding(out uint pNumPaddingFrames);

    [PreserveSig]
    int IsFormatSupported(int ShareMode, IntPtr pFormat, out IntPtr ppClosestMatch);

    [PreserveSig]
    int GetMixFormat(out IntPtr ppDeviceFormat);

    [PreserveSig]
    int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);

    [PreserveSig]
    int Start();

    [PreserveSig]
    int Stop();

    [PreserveSig]
    int Reset();

    [PreserveSig]
    int SetEventHandle(IntPtr eventHandle);

    [PreserveSig]
    int GetService(ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object ppv);
}

[ComImport]
[Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IAudioCaptureClient
{
    [PreserveSig]
    int GetBuffer(out IntPtr ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);

    [PreserveSig]
    int ReleaseBuffer(uint NumFramesRead);

    [PreserveSig]
    int GetNextPacketSize(out uint pNumFramesInNextPacket);
}
