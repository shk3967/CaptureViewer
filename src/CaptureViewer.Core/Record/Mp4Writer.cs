using System.Runtime.InteropServices;
using CaptureViewer.Core.Interop;

namespace CaptureViewer.Core.Record;

/// <summary>
/// 이미 인코딩된 덩어리를 MP4 로 쓴다 (Media Foundation 싱크 라이터 · 다시 인코딩하지 않음 = passthrough).
/// 녹화 · 리플레이 저장 둘 다 이것으로 쓴다. 시각은 baseTime 을 0 으로 맞춰 쓴다. 한 스레드에서만 부른다.
/// </summary>
internal sealed class Mp4Writer : IDisposable
{
    private readonly IMFSinkWriter _writer;
    private readonly uint _video;
    private readonly uint _audio = uint.MaxValue;
    private readonly long _baseTime;
    private bool _finished;

    public string Path { get; }
    public long Bytes { get; private set; }

    /// <param name="videoType">영상 스트림 타입 (이 객체가 놓는다)</param>
    /// <param name="audioType">소리 스트림 타입 · 없으면 IntPtr.Zero (이 객체가 놓는다)</param>
    public Mp4Writer(string path, IntPtr videoType, IntPtr audioType, long baseTime)
    {
        Path = path;
        _baseTime = baseTime;
        try
        {
            Com.Check(Mf.MFCreateAttributes(out var attrs, 4), "MFCreateAttributes");
            try
            {
                var container = MfEnc.TranscodeContainerType;
                var mp4 = MfEnc.ContainerTypeMpeg4;
                attrs.SetGUID(ref container, ref mp4);
                var throttle = MfEnc.SinkWriterDisableThrottling;
                attrs.SetUINT32(ref throttle, 1);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
                Com.Check(MfEnc.MFCreateSinkWriterFromURL(path, IntPtr.Zero, attrs, out _writer), "MP4 파일을 만들지 못했어요");
            }
            finally { Marshal.ReleaseComObject(attrs); }

            Com.Check(_writer.AddStream(videoType, out _video), "MP4 영상 스트림");
            Com.Check(_writer.SetInputMediaType(_video, videoType, null), "MP4 영상 입력");
            if (audioType != IntPtr.Zero)
            {
                Com.Check(_writer.AddStream(audioType, out _audio), "MP4 소리 스트림");
                Com.Check(_writer.SetInputMediaType(_audio, audioType, null), "MP4 소리 입력");
            }
            Com.Check(_writer.BeginWriting(), "MP4 쓰기 시작");
        }
        finally
        {
            Marshal.Release(videoType);
            if (audioType != IntPtr.Zero) Marshal.Release(audioType);
        }
    }

    /// <summary>덩어리 하나 (기준 시각보다 앞선 것 · 소리 스트림이 없는데 온 소리는 버린다).</summary>
    public void Write(EncodedPacket p)
    {
        var time = p.Time - _baseTime;
        if (time < 0 || _finished) return;
        var stream = p.Video ? _video : _audio;
        if (stream == uint.MaxValue) return;
        var sample = MfHelpers.SampleFrom(p.Data, time, p.Duration, p.Video && p.Key);
        try { Com.Check(_writer.WriteSample(stream, sample), "MP4 쓰기"); }
        finally { Marshal.ReleaseComObject(sample); }
        Bytes += p.Data.Length;
    }

    /// <summary>파일을 마무리한다 (MP4 목차를 쓴다 — 이게 없으면 재생이 안 된다).</summary>
    public void Finish()
    {
        if (_finished) return;
        _finished = true;
        Com.Check(_writer.Finalize(), "MP4 마무리");
    }

    public void Dispose()
    {
        try { Finish(); }
        catch (COMException) { }
        Marshal.ReleaseComObject(_writer);
    }
}
