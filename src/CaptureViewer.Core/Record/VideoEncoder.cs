using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using CaptureViewer.Core.Interop;
using CaptureViewer.Core.Render;

namespace CaptureViewer.Core.Record;

/// <summary>
/// 영상 인코더 — Media Foundation 의 H.264 · HEVC 인코더 MFT (먼저 하드웨어 = NVENC 등, 없으면 Windows 소프트웨어 H.264).
/// 캡처 스레드는 <see cref="Submit"/> 에서 버퍼를 복사만 해 큐에 넣고 바로 돌아간다 — 화면에 그리는 길(Present)이 끝난 뒤에 불러
/// 지연에 끼지 않는다. NV12 로 바꾸기(4:2:2) · 줄이기(녹화 해상도)는 인코더 스레드가 한다. 하드웨어 MFT 는 비동기라 "입력 줘 · 출력 있어" 이벤트를 받아 처리한다.
///
/// 키 프레임은 1초마다(리플레이를 자를 수 있는 단위) · B 프레임 없음(저장할 때 순서를 다시 맞출 일이 없게).
/// 출력은 <see cref="EncodedPacket"/> 으로 넘긴다. MP4 에 쓸 스트림 타입(SPS · PPS 포함)은 첫 키 프레임 뒤에 <see cref="StreamType"/>.
/// </summary>
internal sealed class VideoEncoder : IDisposable
{
    private const int MaxQueued = 6;   // 인코더가 밀리면 더 받지 않고 버린다(캡처 스레드를 붙잡지 않는다)

    private readonly IMFTransform _mft;
    private readonly IMFMediaEventGenerator? _events;   // 비동기 MFT 만
    private readonly Action<EncodedPacket> _onPacket;
    private readonly Thread _thread;
    private readonly ConcurrentQueue<RawFrame> _input = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly long _frameDuration;
    private volatile bool _stop;
    private volatile IntPtr _streamType;   // MP4 용 (첫 키 프레임 뒤)
    private long _dropped;

    /// <summary>캡처 크기 (들어오는 프레임).</summary>
    public int SourceWidth { get; }
    public int SourceHeight { get; }

    /// <summary>녹화 크기 (줄이면 캡처보다 작다).</summary>
    public int Width { get; }
    public int Height { get; }
    public double Fps { get; }
    public RecordCodec Codec { get; }
    public string Name { get; }
    public bool Hardware { get; }
    public long Dropped => Interlocked.Read(ref _dropped);

    /// <summary>실패 이유 (인코더 스레드가 멈췄다).</summary>
    public string? Error { get; private set; }

    private VideoEncoder(IMFTransform mft, string name, bool hardware, int sourceWidth, int sourceHeight, int width, int height, double fps, RecordCodec codec,
        Action<EncodedPacket> onPacket)
    {
        _mft = mft;
        _events = mft as IMFMediaEventGenerator;
        Name = name;
        Hardware = hardware;
        SourceWidth = sourceWidth;
        SourceHeight = sourceHeight;
        Width = width;
        Height = height;
        Fps = fps;
        Codec = codec;
        _onPacket = onPacket;
        _frameDuration = (long)Math.Round(10_000_000 / fps);
        _thread = new Thread(Run) { IsBackground = true, Name = "녹화 인코더" };
    }

    /// <summary>인코더를 찾아 설정한다. 하드웨어 → (H.264 만) 소프트웨어. 못 찾으면 예외.</summary>
    public static VideoEncoder Create(int sourceWidth, int sourceHeight, int width, int height, double fps, RecordCodec codec, double mbps, Action<EncodedPacket> onPacket)
    {
        var subtype = codec == RecordCodec.Hevc ? MfEnc.VideoFormatHevc : MfEnc.VideoFormatH264;
        var video = MfGuids.MediaTypeVideo;
        var hw = MfHelpers.Activate(MfEnc.CategoryVideoEncoder, MfEnc.EnumHardware | MfEnc.EnumSortAndFilter, video, MfEnc.VideoFormatNv12, subtype, out var name);
        var hardware = hw is not null;
        var mft = hw ?? MfHelpers.Activate(MfEnc.CategoryVideoEncoder, MfEnc.EnumSyncMft | MfEnc.EnumSortAndFilter, video, MfEnc.VideoFormatNv12, subtype, out name)
            ?? throw new NotSupportedException(codec == RecordCodec.Hevc ? "HEVC 인코더가 없어요 — H.264 로 바꿔 주세요" : "H.264 인코더가 없어요");
        try
        {
            var enc = new VideoEncoder(mft, name, hardware, sourceWidth, sourceHeight, width, height, fps, codec, onPacket);
            enc.Configure(subtype, mbps);
            enc._thread.Start();
            return enc;
        }
        catch
        {
            Marshal.ReleaseComObject(mft);
            throw;
        }
    }

    private void Configure(Guid subtype, double mbps)
    {
        // 비동기 MFT 는 풀어 줘야 쓸 수 있다
        if (_events is not null && _mft.GetAttributes(out var attrs) == 0)
        {
            var unlock = MfEnc.TransformAsyncUnlock;
            attrs.SetUINT32(ref unlock, 1);
            Marshal.ReleaseComObject(attrs);
        }

        var gop = (uint)Math.Max(1, Math.Round(Fps));   // 1초마다 키 프레임
        if (_mft is ICodecAPI codec)
        {
            // 지원하지 않으면 그냥 넘어간다 — 인코더마다 다르다
            Try(codec, MfEnc.CodecRateControlMode, MfEnc.Variant.UI4(2));   // 제한 없는 VBR(평균 비트레이트)
            Try(codec, MfEnc.CodecMeanBitRate, MfEnc.Variant.UI4((uint)(mbps * 1_000_000)));
            Try(codec, MfEnc.CodecGopSize, MfEnc.Variant.UI4(gop));
            Try(codec, MfEnc.CodecBPictureCount, MfEnc.Variant.UI4(0));
        }

        var (num, den) = FrameRate(Fps);
        var (outType, o) = MfEnc.NewMediaType();
        try
        {
            MfEnc.Set(o, MfGuids.MtMajorType, MfGuids.MediaTypeVideo);
            MfEnc.Set(o, MfGuids.MtSubtype, subtype);
            MfEnc.Set(o, MfEnc.MtAvgBitrate, (uint)(mbps * 1_000_000));
            MfEnc.Set(o, MfGuids.MtFrameSize, (uint)Width, (uint)Height);
            MfEnc.Set(o, MfGuids.MtFrameRate, num, den);
            MfEnc.Set(o, MfEnc.MtPixelAspectRatio, 1, 1);
            MfEnc.Set(o, MfEnc.MtInterlaceMode, 2);   // 순차 주사
            MfEnc.Set(o, MfEnc.MtMaxKeyframeSpacing, gop);
            Com.Check(_mft.SetOutputType(0, outType, 0), "인코더 출력 형식");
        }
        finally
        {
            Marshal.ReleaseComObject(o);
            Marshal.Release(outType);
        }

        var (inType, i) = MfEnc.NewMediaType();
        try
        {
            MfEnc.Set(i, MfGuids.MtMajorType, MfGuids.MediaTypeVideo);
            MfEnc.Set(i, MfGuids.MtSubtype, MfEnc.VideoFormatNv12);
            MfEnc.Set(i, MfGuids.MtFrameSize, (uint)Width, (uint)Height);
            MfEnc.Set(i, MfGuids.MtFrameRate, num, den);
            MfEnc.Set(i, MfEnc.MtPixelAspectRatio, 1, 1);
            MfEnc.Set(i, MfEnc.MtInterlaceMode, 2);
            Com.Check(_mft.SetInputType(0, inType, 0), "인코더 입력 형식 (NV12)");
        }
        finally
        {
            Marshal.ReleaseComObject(i);
            Marshal.Release(inType);
        }
    }

    private static void Try(ICodecAPI codec, Guid api, MfEnc.Variant value)
    {
        try { codec.SetValue(ref api, ref value); }
        catch (COMException) { }
    }

    private static (uint Num, uint Den) FrameRate(double fps)
    {
        var round = Math.Round(fps);
        return Math.Abs(fps - round) < 0.01 ? ((uint)round, 1u) : ((uint)Math.Round(fps * 1000), 1000u);
    }

    /// <summary>MP4 스트림 타입 (복사본 — 받은 쪽이 Marshal.Release). 첫 키 프레임 전이면 IntPtr.Zero.</summary>
    public IntPtr StreamType()
    {
        var t = _streamType;
        return t == IntPtr.Zero ? IntPtr.Zero : MfHelpers.Clone(t);
    }

    // ══════════════════ 입력 (캡처 스레드) ══════════════════

    /// <summary>캡처 버퍼 사본 — 바꾸기 · 줄이기는 인코더 스레드가 한다(캡처 스레드는 복사만 · 12-14).</summary>
    private readonly record struct RawFrame(IntPtr Data, int Length, int Stride, YuvLayout Layout, long Time);

    /// <summary>프레임 하나를 복사해 넣는다 (0.3ms 쯤 · 화면에 그린 뒤). 인코더가 밀려 있으면 버리고 false.</summary>
    public unsafe bool Submit(IntPtr data, int length, YuvLayout layout, long time)
    {
        if (_stop || Error is not null) return false;
        if (_input.Count >= MaxQueued)
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }
        var stride = YuvLayouts.Stride(layout, length, SourceWidth, SourceHeight);
        if (stride == 0) return false;
        var copy = (IntPtr)NativeMemory.Alloc((nuint)length);
        Buffer.MemoryCopy((void*)data, (void*)copy, length, length);
        _input.Enqueue(new RawFrame(copy, length, stride, layout, time));
        _wake.Set();
        return true;
    }

    /// <summary>인코더 스레드 — 사본을 인코더 크기의 NV12 샘플로 (4:2:2 는 NV12 로 · 줄일 때는 쌍선형).</summary>
    private unsafe IMFSample ToSample(RawFrame f)
    {
        try
        {
            var size = Width * Height * 3 / 2;
            var buffer = MfHelpers.NewBuffer(size, out var dst);
            var src = (byte*)f.Data;
            var scaling = Width != SourceWidth || Height != SourceHeight;
            if (f.Layout == YuvLayout.Nv12 && !scaling) CopyNv12(src, f.Stride, (byte*)dst, Width, Height);
            else
            {
                // 4:2:2 → NV12 (원본 크기) → 필요하면 줄인다
                byte* nv12 = src;
                var nv12Stride = f.Stride;
                var temp = IntPtr.Zero;
                if (f.Layout != YuvLayout.Nv12)
                {
                    temp = (IntPtr)NativeMemory.Alloc((nuint)(SourceWidth * SourceHeight * 3 / 2));
                    PackedToNv12(src, f.Stride, (byte*)temp, SourceWidth, SourceHeight, f.Layout == YuvLayout.Uyvy);
                    nv12 = (byte*)temp;
                    nv12Stride = SourceWidth;
                }
                try
                {
                    if (scaling) Scaler.Nv12((IntPtr)nv12, SourceWidth, SourceHeight, nv12Stride, dst, Width, Height);
                    else CopyNv12(nv12, nv12Stride, (byte*)dst, Width, Height);
                }
                finally { if (temp != IntPtr.Zero) NativeMemory.Free((void*)temp); }
            }
            return MfHelpers.Wrap(buffer, size, f.Time, _frameDuration, key: false);
        }
        finally { NativeMemory.Free((void*)f.Data); }
    }

    private static unsafe void CopyNv12(byte* src, int stride, byte* dst, int w, int h)
    {
        if (stride == w)
        {
            Buffer.MemoryCopy(src, dst, w * h * 3 / 2, w * h * 3 / 2);
            return;
        }
        for (var y = 0; y < h * 3 / 2; y++) Buffer.MemoryCopy(src + (long)y * stride, dst + (long)y * w, w, w);
    }

    /// <summary>YUY2 · UYVY(4:2:2) → NV12(4:2:0). 색차는 짝수 줄 것을 쓴다(두 줄 평균보다 싸고 녹화 화질엔 차이가 작다).</summary>
    private static unsafe void PackedToNv12(byte* src, int stride, byte* dst, int w, int h, bool uyvy)
    {
        int y0 = uyvy ? 1 : 0, u0 = uyvy ? 0 : 1, v0 = uyvy ? 2 : 3;
        var uv = dst + (long)w * h;
        for (var y = 0; y < h; y++)
        {
            var row = src + (long)y * stride;
            var luma = dst + (long)y * w;
            for (var x = 0; x < w; x++) luma[x] = row[x * 2 + y0];
            if ((y & 1) != 0) continue;
            var c = uv + (long)(y / 2) * w;
            for (var x = 0; x < w; x += 2)
            {
                c[x] = row[x * 2 + u0];
                c[x + 1] = row[x * 2 + v0];
            }
        }
    }

    // ══════════════════ 인코더 스레드 ══════════════════

    private void Run()
    {
        try
        {
            _mft.ProcessMessage(MfEnc.MessageBeginStreaming, IntPtr.Zero);
            _mft.ProcessMessage(MfEnc.MessageStartOfStream, IntPtr.Zero);
            if (_events is not null) RunAsync();
            else RunSync();
            _mft.ProcessMessage(MfEnc.MessageEndStreaming, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            while (_input.TryDequeue(out var f)) unsafe { NativeMemory.Free((void*)f.Data); }
        }
    }

    /// <summary>비동기(하드웨어) MFT — 이벤트를 짧게 기다리며 돈다. 멈출 때는 남은 입력을 넣고 비운 뒤(drain) 끝낸다.</summary>
    private void RunAsync()
    {
        var needInput = 0;
        var draining = false;
        var drainUntil = 0L;
        while (true)
        {
            while (_events!.GetEvent(MfEnc.EventFlagNoWait, out var ev) == 0)
            {
                try
                {
                    ev.GetEventType(out var type);
                    ev.GetStatus(out var status);
                    Com.Check(status, "인코더 이벤트");
                    if (type == MfEnc.EventNeedInput) needInput++;
                    else if (type == MfEnc.EventHaveOutput) PullOutput(once: true);
                    else if (type == MfEnc.EventDrainComplete) return;
                }
                finally { Marshal.ReleaseComObject(ev); }
            }
            if (draining)
            {
                if (Environment.TickCount64 > drainUntil) return;   // 비우기가 끝나지 않으면 2초 뒤 그냥 끝낸다
                _wake.WaitOne(2);
                continue;
            }
            while (needInput > 0 && _input.TryDequeue(out var sample))
            {
                Feed(sample);
                needInput--;
            }
            if (_stop && _input.IsEmpty)
            {
                _mft.ProcessMessage(MfEnc.MessageEndOfStream, IntPtr.Zero);
                _mft.ProcessMessage(MfEnc.MessageCommandDrain, IntPtr.Zero);
                draining = true;
                drainUntil = Environment.TickCount64 + 2000;
                continue;
            }
            _wake.WaitOne(2);
        }
    }

    /// <summary>동기(소프트웨어) MFT — 넣고 나올 만큼 꺼낸다.</summary>
    private void RunSync()
    {
        while (!_stop || !_input.IsEmpty)
        {
            if (!_input.TryDequeue(out var sample))
            {
                _wake.WaitOne(5);
                continue;
            }
            Feed(sample);
            PullOutput(once: false);
        }
        _mft.ProcessMessage(MfEnc.MessageCommandDrain, IntPtr.Zero);
        PullOutput(once: false);
    }

    private void Feed(RawFrame frame)
    {
        var sample = ToSample(frame);
        var p = MfHelpers.Pointer(sample);
        try { Com.Check(_mft.ProcessInput(0, p, 0), "인코더 입력"); }
        finally
        {
            Marshal.Release(p);
            Marshal.ReleaseComObject(sample);
        }
    }

    private void PullOutput(bool once)
    {
        while (true)
        {
            Com.Check(_mft.GetOutputStreamInfo(0, out var info), "GetOutputStreamInfo");
            var provides = (info.Flags & (MfEnc.OutputProvidesSamples | MfEnc.OutputCanProvideSamples)) != 0;
            IMFSample? mine = null;
            var buf = new MfEnc.OutputDataBuffer { StreamId = 0 };
            if (!provides)
            {
                var size = (int)Math.Max(info.Size, (uint)(Width * Height * 3 / 2));
                var b = MfHelpers.NewBuffer(size, out _);
                mine = MfHelpers.Wrap(b, 0, 0, 0, key: false);
                buf.Sample = MfHelpers.Pointer(mine);
            }
            var hr = _mft.ProcessOutput(0, 1, ref buf, out _);
            if (buf.Events != IntPtr.Zero) Marshal.Release(buf.Events);
            try
            {
                if (hr == MfEnc.ENeedMoreInput) return;
                if (hr == MfEnc.EStreamChange)
                {
                    // 출력 형식이 바뀌었다(시퀀스 헤더 등) — 새 형식으로 맞추고 다시
                    Com.Check(_mft.GetOutputAvailableType(0, 0, out var t), "GetOutputAvailableType");
                    try { Com.Check(_mft.SetOutputType(0, t, 0), "SetOutputType"); }
                    finally { Marshal.Release(t); }
                    continue;
                }
                Com.Check(hr, "인코더 출력");
                if (buf.Sample != IntPtr.Zero)
                {
                    var sample = (IMFSample)Marshal.GetObjectForIUnknown(buf.Sample);
                    try { Emit(sample); }
                    finally { Marshal.ReleaseComObject(sample); }
                }
            }
            finally
            {
                if (buf.Sample != IntPtr.Zero) Marshal.Release(buf.Sample);
                if (mine is not null) Marshal.ReleaseComObject(mine);
            }
            if (once) return;
        }
    }

    private void Emit(IMFSample sample)
    {
        var (data, time, duration, key) = MfHelpers.Read(sample);
        if (data.Length == 0) return;
        var isKey = key ?? NalUnits.IsKeyFrame(data, Codec);
        if (isKey && _streamType == IntPtr.Zero) BuildStreamType(data);
        _onPacket(new EncodedPacket(true, time, duration > 0 ? duration : _frameDuration, isKey, data));
    }

    /// <summary>MP4 용 스트림 타입 — 지금 출력 형식에 시퀀스 헤더(SPS · PPS)가 없으면 첫 키 프레임에서 뽑아 넣는다.</summary>
    private void BuildStreamType(byte[] keyFrame)
    {
        Com.Check(_mft.GetOutputCurrentType(0, out var current), "GetOutputCurrentType");
        try
        {
            var copy = MfHelpers.Clone(current);
            if (MfHelpers.GetBlob(copy, MfEnc.MtMpegSequenceHeader) is null && NalUnits.ParameterSets(keyFrame, Codec) is { } header)
                MfHelpers.SetBlob(copy, MfEnc.MtMpegSequenceHeader, header);
            _streamType = copy;
        }
        finally { Marshal.Release(current); }
    }

    public void Dispose()
    {
        _stop = true;
        _wake.Set();
        if (_thread.IsAlive) _thread.Join(3000);
        if (_mft is IMFShutdown shutdown) shutdown.Shutdown();
        Marshal.ReleaseComObject(_mft);
        var t = _streamType;
        _streamType = IntPtr.Zero;
        if (t != IntPtr.Zero) Marshal.Release(t);
        _wake.Dispose();
    }
}

/// <summary>비동기 MFT 는 놓기 전에 Shutdown 을 부르라고 한다.</summary>
[ComImport, Guid("97EC2EA4-0E42-4937-97AC-9D6D328824E1"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IMFShutdown
{
    [PreserveSig] int Shutdown();
    [PreserveSig] int GetShutdownStatus(out int status);
}

/// <summary>Annex-B 바이트열에서 NAL 단위 찾기 — 키 프레임 판정 · 시퀀스 헤더(SPS · PPS · VPS) 뽑기.</summary>
internal static class NalUnits
{
    private static IEnumerable<(int Start, int End)> Units(byte[] d)
    {
        var starts = new List<int>();
        for (var i = 0; i + 3 <= d.Length; i++)
        {
            if (d[i] == 0 && d[i + 1] == 0 && d[i + 2] == 1)
            {
                starts.Add(i + 3);
                i += 2;
            }
        }
        for (var k = 0; k < starts.Count; k++)
        {
            var end = k + 1 < starts.Count ? starts[k + 1] - 3 : d.Length;
            while (end > starts[k] && d[end - 1] == 0) end--;   // 다음 시작 코드의 앞 0 (4바이트 시작 코드)
            yield return (starts[k], end);
        }
    }

    private static int Type(byte[] d, int start, RecordCodec codec) =>
        codec == RecordCodec.Hevc ? (d[start] >> 1) & 0x3F : d[start] & 0x1F;

    public static bool IsKeyFrame(byte[] d, RecordCodec codec) =>
        Units(d).Any(u => u.End > u.Start && Type(d, u.Start, codec) is var t &&
            (codec == RecordCodec.Hevc ? t is >= 16 and <= 21 : t == 5));

    public static byte[]? ParameterSets(byte[] d, RecordCodec codec)
    {
        using var ms = new MemoryStream();
        foreach (var (s, e) in Units(d))
        {
            if (e <= s) continue;
            var t = Type(d, s, codec);
            var keep = codec == RecordCodec.Hevc ? t is 32 or 33 or 34 : t is 7 or 8;
            if (!keep) continue;
            ms.Write([0, 0, 0, 1]);
            ms.Write(d, s, e - s);
        }
        return ms.Length > 0 ? ms.ToArray() : null;
    }
}
