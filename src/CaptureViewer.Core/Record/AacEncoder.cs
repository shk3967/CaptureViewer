using System.Runtime.InteropServices;
using CaptureViewer.Core.Interop;

namespace CaptureViewer.Core.Record;

/// <summary>
/// 소리 인코더 — Windows 의 AAC 인코더 MFT (동기 · 소프트웨어 · 가볍다). 48kHz · 2ch · 16bit PCM → AAC-LC 192kbps.
/// 녹화기의 작업 스레드 하나에서만 부른다.
/// </summary>
internal sealed class AacEncoder : IDisposable
{
    private const int SampleRate = 48000, Channels = 2, BytesPerSecond = 24000;   // 192kbps

    private readonly IMFTransform _mft;
    private readonly IntPtr _streamType;
    private readonly uint _outputSize;

    private AacEncoder(IMFTransform mft)
    {
        _mft = mft;
        ConfigureTypes();
        Com.Check(_mft.GetOutputCurrentType(0, out var current), "AAC 출력 형식");
        try { _streamType = MfHelpers.Clone(current); }
        finally { Marshal.Release(current); }
        Com.Check(_mft.GetOutputStreamInfo(0, out var info), "AAC GetOutputStreamInfo");
        _outputSize = Math.Max(info.Size, 8192);
        _mft.ProcessMessage(MfEnc.MessageBeginStreaming, IntPtr.Zero);
        _mft.ProcessMessage(MfEnc.MessageStartOfStream, IntPtr.Zero);
    }

    public static AacEncoder Create()
    {
        var mft = MfHelpers.Activate(MfEnc.CategoryAudioEncoder, MfEnc.EnumSyncMft | MfEnc.EnumSortAndFilter,
            MfEnc.MediaTypeAudio, MfEnc.AudioFormatPcm, MfEnc.AudioFormatAac, out _)
            ?? throw new NotSupportedException("AAC 인코더가 없어요");
        try { return new AacEncoder(mft); }
        catch
        {
            Marshal.ReleaseComObject(mft);
            throw;
        }
    }

    /// <summary>입력 · 출력 형식. AAC 인코더는 순서를 가리는 경우가 있어 출력 → 입력이 안 되면 입력 → 출력으로 다시.</summary>
    private void ConfigureTypes()
    {
        var (outType, o) = MfEnc.NewMediaType();
        var (inType, i) = MfEnc.NewMediaType();
        try
        {
            MfEnc.Set(o, MfGuids.MtMajorType, MfEnc.MediaTypeAudio);
            MfEnc.Set(o, MfGuids.MtSubtype, MfEnc.AudioFormatAac);
            MfEnc.Set(o, MfEnc.MtAudioSamplesPerSecond, SampleRate);
            MfEnc.Set(o, MfEnc.MtAudioNumChannels, Channels);
            MfEnc.Set(o, MfEnc.MtAudioBitsPerSample, 16);
            MfEnc.Set(o, MfEnc.MtAudioAvgBytesPerSecond, BytesPerSecond);
            MfEnc.Set(o, MfEnc.MtAacPayloadType, 0);         // 날 AAC (MP4 에 그대로)
            MfEnc.Set(o, MfEnc.MtAacProfileLevel, 0x29);     // AAC LC

            MfEnc.Set(i, MfGuids.MtMajorType, MfEnc.MediaTypeAudio);
            MfEnc.Set(i, MfGuids.MtSubtype, MfEnc.AudioFormatPcm);
            MfEnc.Set(i, MfEnc.MtAudioSamplesPerSecond, SampleRate);
            MfEnc.Set(i, MfEnc.MtAudioNumChannels, Channels);
            MfEnc.Set(i, MfEnc.MtAudioBitsPerSample, 16);
            MfEnc.Set(i, MfEnc.MtAudioBlockAlignment, Channels * 2);
            MfEnc.Set(i, MfEnc.MtAudioAvgBytesPerSecond, SampleRate * Channels * 2);

            if (_mft.SetOutputType(0, outType, 0) == 0)
                Com.Check(_mft.SetInputType(0, inType, 0), "AAC 입력 형식");
            else
            {
                Com.Check(_mft.SetInputType(0, inType, 0), "AAC 입력 형식");
                Com.Check(_mft.SetOutputType(0, outType, 0), "AAC 출력 형식");
            }
        }
        finally
        {
            Marshal.ReleaseComObject(o);
            Marshal.ReleaseComObject(i);
            Marshal.Release(outType);
            Marshal.Release(inType);
        }
    }

    /// <summary>MP4 스트림 타입 (복사본 — 받은 쪽이 Marshal.Release).</summary>
    public IntPtr StreamType() => MfHelpers.Clone(_streamType);

    /// <summary>PCM(스테레오 16bit) 한 덩어리 → 나온 AAC 프레임들.</summary>
    public unsafe void Encode(short[] pcm, int frames, long time, Action<EncodedPacket> onPacket)
    {
        var bytes = frames * Channels * 2;
        var buffer = MfHelpers.NewBuffer(bytes, out var dst);
        fixed (short* src = pcm) Buffer.MemoryCopy(src, (void*)dst, bytes, bytes);
        var sample = MfHelpers.Wrap(buffer, bytes, time, frames * 10_000_000L / SampleRate, key: false);
        var p = MfHelpers.Pointer(sample);
        try { Com.Check(_mft.ProcessInput(0, p, 0), "AAC 입력"); }
        finally
        {
            Marshal.Release(p);
            Marshal.ReleaseComObject(sample);
        }
        Pull(onPacket);
    }

    private void Pull(Action<EncodedPacket> onPacket)
    {
        while (true)
        {
            var b = MfHelpers.NewBuffer((int)_outputSize, out _);
            var mine = MfHelpers.Wrap(b, 0, 0, 0, key: false);
            var buf = new MfEnc.OutputDataBuffer { StreamId = 0, Sample = MfHelpers.Pointer(mine) };
            try
            {
                var hr = _mft.ProcessOutput(0, 1, ref buf, out _);
                if (buf.Events != IntPtr.Zero) Marshal.Release(buf.Events);
                if (hr == MfEnc.ENeedMoreInput) return;
                Com.Check(hr, "AAC 출력");
                var (data, time, duration, _) = MfHelpers.Read(mine);
                if (data.Length > 0) onPacket(new EncodedPacket(false, time, duration, true, data));
            }
            finally
            {
                Marshal.Release(buf.Sample);
                Marshal.ReleaseComObject(mine);
            }
        }
    }

    public void Dispose()
    {
        _mft.ProcessMessage(MfEnc.MessageEndStreaming, IntPtr.Zero);
        Marshal.ReleaseComObject(_mft);
        Marshal.Release(_streamType);
    }
}
