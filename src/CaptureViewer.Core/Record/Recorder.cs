using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using CaptureViewer.Core.Interop;
using CaptureViewer.Core.Render;

namespace CaptureViewer.Core.Record;

/// <summary>
/// 녹화 · 인스턴트 리플레이 (12-14). 캡처 원본(OSD 없음)을 하드웨어 인코더로 H.264 · HEVC + AAC 로 만들어 MP4 로 쓴다.
///
/// 흐름: 캡처 스레드가 Present 뒤에 <see cref="OnVideo"/> → 영상 인코더(전용 스레드) → 덩어리.
///       소리는 출력 링에 넣기 전 스테레오 16bit 를 <see cref="OnAudio"/> → 작업 스레드가 AAC 로.
///       덩어리는 모두 메모리 링에 쌓는다(리플레이 길이 + 여유 3초). 녹화 중이면 작업 스레드가 MP4 에도 쓴다.
/// - 녹화 시작은 링의 마지막 키 프레임부터(최대 1초 앞) — 키 프레임을 기다리지 않고 바로 시작된다.
/// - 리플레이 저장은 링을 통째로 떠서 다른 스레드가 MP4 로 쓴다(녹화와 따로 · 동시에 가능).
/// - 리플레이를 끄고 녹화도 안 하면 인코더를 내려놓는다(GPU 인코더 · 메모리를 쓰지 않게).
/// - 해상도가 바뀌면 인코더를 새로 만든다 — 녹화 중이었으면 그 파일은 마무리하고 알린다.
/// 시각은 캡처 도착 시각(QPC) 기준 100ns · 소리는 이어지게 맞추고 30ms 넘게 어긋나면 도착 시각으로 다시 맞춘다.
/// </summary>
public sealed class Recorder : IDisposable
{
    private const long Second = 10_000_000;

    private readonly long _origin = Stopwatch.GetTimestamp();
    private readonly object _gate = new();
    private readonly Queue<EncodedPacket> _ring = new();
    private long _ringBytes;
    private long _lastVideoTime;

    private readonly BlockingCollection<Action> _work = new();
    private readonly Thread _worker;

    private RecordOptions _options;
    private RecordOptions? _pendingOptions;   // 녹화 중에 바꾼 화질 등 — 끝나면 적용

    private volatile VideoEncoder? _video;
    private AacEncoder? _aac;                 // 작업 스레드만
    private int _buildRequested;              // 1 = 작업 스레드가 인코더를 만들고 있다
    private (int W, int H) _buildSize;
    private double _signalFps = 60;
    private long _nextFrameTime;              // FPS 를 줄일 때 다음에 받을 시각(100ns)

    private long _audioNext = long.MinValue;  // 다음 소리 덩어리가 이어질 시각

    private enum State { Off, Pending, Recording }
    private State _state;
    private Mp4Writer? _writer;               // 작업 스레드만
    private long _recordBase;
    private string? _recordPath;
    private long _recordStartTicks;
    private long _recordBytes;

    private int _replaySaving;

    /// <summary>알릴 것 (아무 스레드에서나 · 받는 쪽이 UI 스레드로 넘긴다).</summary>
    public event Action<string>? Notice;

    public Recorder(RecordOptions options)
    {
        _options = options;
        Com.Check(Mf.MFStartup(Mf.Version, 0), "MFStartup");
        _worker = new Thread(WorkLoop) { IsBackground = true, Name = "녹화 작업" };
        _worker.Start();
    }

    public RecordOptions Options => _pendingOptions ?? _options;

    /// <summary>인코더 · 링이 돌고 있어야 하나 (리플레이 켬 또는 녹화 중).</summary>
    private bool Active => _options.ReplaySeconds > 0 || _state != State.Off;

    public bool IsRecording => _state != State.Off;
    public TimeSpan Elapsed => _state == State.Recording ? Stopwatch.GetElapsedTime(_recordStartTicks) : TimeSpan.Zero;
    public long RecordedBytes => Interlocked.Read(ref _recordBytes);
    public string? RecordingPath => _recordPath;

    /// <summary>지금 인코더 이름 · 하드웨어 여부 (없으면 null).</summary>
    public string? EncoderName => _video is { } v ? $"{v.Name.Replace(" Encoder MFT", "").Replace(" MFT", "")}{(v.Hardware ? "" : " (소프트웨어)")}" : null;

    /// <summary>인코더를 못 만든 이유 등 (괜찮으면 null).</summary>
    public string? Error { get; private set; }

    /// <summary>리플레이로 저장할 수 있는 길이(초).</summary>
    public double ReplayAvailableSeconds
    {
        get
        {
            lock (_gate)
            {
                var firstKey = _ring.FirstOrDefault(p => p.Video && p.Key);
                return firstKey is null ? 0 : Math.Min(_options.ReplaySeconds, (_lastVideoTime - firstKey.Time) / (double)Second);
            }
        }
    }

    /// <summary>리플레이 링이 쓰는 메모리(바이트).</summary>
    public long ReplayBytes => Interlocked.Read(ref _ringBytes);

    private long Now => (long)((Stopwatch.GetTimestamp() - _origin) * (double)Second / Stopwatch.Frequency);

    // ══════════════════ 설정 (UI 스레드) ══════════════════

    /// <summary>설정을 바꾼다. 코덱 · 화질 · FPS 는 인코더를 새로 만든다 — 녹화 중이면 끝난 뒤에.</summary>
    public void Configure(RecordOptions options)
    {
        lock (_gate)
        {
            var encoderChanged = options.Codec != _options.Codec || options.Quality != _options.Quality || options.Fps != _options.Fps
                || options.Height != _options.Height;
            if (_state != State.Off && encoderChanged)
            {
                _pendingOptions = options;
                _options = _options with { ReplaySeconds = options.ReplaySeconds, Folder = options.Folder };
                return;
            }
            _options = options;
            _pendingOptions = null;
            if (encoderChanged || !Active) Post(ReleaseEncoders);
        }
    }

    // ══════════════════ 입력 ══════════════════

    /// <summary>캡처 스레드 — 화면에 그린 뒤에 부른다. 겹친 장면도 그대로 받는다(신호 FPS 그대로 녹화할 때 필요).</summary>
    public void OnVideo(IntPtr data, int length, int width, int height, YuvLayout layout, double signalFps)
    {
        if (!Active) return;
        _signalFps = signalFps;
        var enc = _video;
        if (enc is null || enc.SourceWidth != width || enc.SourceHeight != height)
        {
            RequestBuild(width, height);
            return;
        }
        var now = Now;
        var interval = (long)(Second / _options.EffectiveFps(signalFps));
        // FPS 를 줄여 녹화 (예: 120 신호 → 60) — 도착 간격이 조금 흔들려도 되게 칸의 1/4 만큼 일찍 와도 받는다
        if (now < _nextFrameTime - interval / 4) return;
        _nextFrameTime = now - _nextFrameTime > interval ? now + interval : _nextFrameTime + interval;
        enc.Submit(data, length, layout, now);
    }

    /// <summary>소리 (스테레오 16bit · 48kHz) — 출력 링에 넣는 스레드에서.</summary>
    public void OnAudio(ReadOnlySpan<short> stereo)
    {
        if (!Active || _video is null || stereo.Length < 2) return;
        var frames = stereo.Length / 2;
        var copy = stereo.ToArray();
        var duration = frames * Second / 48000;
        var arrival = Now - duration;
        Post(() =>
        {
            if (_aac is null) return;
            var time = _audioNext != long.MinValue && Math.Abs(arrival - _audioNext) < 30 * Second / 1000 ? _audioNext : arrival;
            _audioNext = time + duration;
            try { _aac.Encode(copy, frames, time, OnPacket); }
            catch (Exception ex) { Report($"소리 인코딩 실패: {ex.Message}"); }
        });
    }

    private void RequestBuild(int width, int height)
    {
        if (Interlocked.Exchange(ref _buildRequested, 1) == 1) return;
        _buildSize = (width, height);
        Post(Build);
    }

    // ══════════════════ 작업 스레드 ══════════════════

    private void Post(Action a)
    {
        try { _work.Add(a); }
        catch (InvalidOperationException) { }   // 닫는 중 (늦게 온 소리 등)
    }

    private void WorkLoop()
    {
        foreach (var action in _work.GetConsumingEnumerable())
        {
            try { action(); }
            catch (Exception ex) { Report(ex.Message); }
        }
    }

    private void Build()
    {
        try
        {
            if (!Active) return;
            var (w, h) = _buildSize;
            if (_video is { } old && (old.SourceWidth != w || old.SourceHeight != h))
            {
                if (_state != State.Off)
                {
                    var path = FinishRecording();
                    Report($"해상도가 바뀌어 녹화를 끝냈어요{(path is null ? "" : $" — {System.IO.Path.GetFileName(path)}")}");
                }
                ReleaseEncoders();
            }
            if (_video is not null) return;
            var fps = _options.EffectiveFps(_signalFps);
            var (ow, oh) = _options.OutputSize(w, h);
            try
            {
                _video = VideoEncoder.Create(w, h, ow, oh, fps, _options.Codec, _options.Mbps(ow, oh, fps), OnPacket);
                Error = null;
            }
            catch (Exception ex) when (_options.Codec == RecordCodec.Hevc)
            {
                // HEVC 인코더가 없으면 H.264 로 (알리고)
                _video = VideoEncoder.Create(w, h, ow, oh, fps, RecordCodec.H264, (_options with { Codec = RecordCodec.H264 }).Mbps(ow, oh, fps), OnPacket);
                Report($"HEVC 로 녹화할 수 없어 H.264 로 해요 ({ex.Message})");
            }
            try { _aac ??= AacEncoder.Create(); }
            catch (Exception ex) { Report($"소리는 녹화하지 못해요: {ex.Message}"); }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            Report($"녹화 인코더를 만들지 못했어요: {ex.Message}");
            lock (_gate) _state = State.Off;
        }
        finally
        {
            Volatile.Write(ref _buildRequested, 0);
        }
    }

    private void ReleaseEncoders()
    {
        var v = _video;
        _video = null;
        v?.Dispose();
        _aac?.Dispose();
        _aac = null;
        _audioNext = long.MinValue;
        lock (_gate)
        {
            _ring.Clear();
            Interlocked.Exchange(ref _ringBytes, 0);
        }
    }

    /// <summary>인코더가 낸 덩어리 (영상 인코더 스레드 · 작업 스레드).</summary>
    private void OnPacket(EncodedPacket p)
    {
        lock (_gate)
        {
            _ring.Enqueue(p);
            Interlocked.Add(ref _ringBytes, p.Data.Length);
            if (p.Video) _lastVideoTime = p.Time;
            Trim();
            if (_state == State.Pending && p.Video && p.Key) BeginRecordingLocked();
            else if (_state == State.Recording && p.Time >= _recordBase) Post(() => WritePacket(p));
        }
    }

    private void Trim()
    {
        var keep = (Math.Max(_options.ReplaySeconds, 0) + 3) * Second;
        while (_ring.Count > 0 && _ring.Peek().Time < _lastVideoTime - keep)
            Interlocked.Add(ref _ringBytes, -_ring.Dequeue().Data.Length);
    }

    // ══════════════════ 녹화 ══════════════════

    /// <summary>녹화를 시작한다 (UI 스레드). 링에 키 프레임이 있으면 그것부터, 없으면 다음 키 프레임부터.</summary>
    public string StartRecording()
    {
        lock (_gate)
        {
            if (_state != State.Off) return _recordPath!;
            _recordPath = NewPath(RecordFolder.RecordPrefix);
            Interlocked.Exchange(ref _recordBytes, 0);
            _state = State.Pending;
            if (_ring.Any(p => p.Video && p.Key)) BeginRecordingLocked();
            return _recordPath;
        }
    }

    /// <summary>_gate 안 — 링의 마지막 키 프레임부터 녹화 파일을 연다(작업 스레드에서).</summary>
    private void BeginRecordingLocked()
    {
        var packets = _ring.ToArray();
        var keyIndex = Array.FindLastIndex(packets, p => p.Video && p.Key);
        if (keyIndex < 0) return;
        _recordBase = packets[keyIndex].Time;
        _state = State.Recording;
        _recordStartTicks = Stopwatch.GetTimestamp();
        var path = _recordPath!;
        var first = packets.Where((p, i) => p.Video ? i >= keyIndex : p.Time >= _recordBase).ToArray();
        var recordBase = _recordBase;
        Post(() =>
        {
            try
            {
                _writer = new Mp4Writer(path, VideoType(), AudioType(), recordBase);
                foreach (var p in first) WritePacket(p);
            }
            catch (Exception ex)
            {
                _writer = null;
                lock (_gate) _state = State.Off;
                Report($"녹화를 시작하지 못했어요: {ex.Message}");
            }
        });
    }

    private IntPtr VideoType() => _video?.StreamType() is { } t && t != IntPtr.Zero ? t : throw new InvalidOperationException("영상 형식을 아직 몰라요");
    private IntPtr AudioType() => _aac?.StreamType() ?? IntPtr.Zero;

    private void WritePacket(EncodedPacket p)
    {
        if (_writer is null) return;
        _writer.Write(p);
        Interlocked.Exchange(ref _recordBytes, _writer.Bytes);
    }

    /// <summary>녹화를 끝낸다 (UI 스레드). 파일 마무리는 작업 스레드가 — 끝나면 <see cref="Notice"/>.</summary>
    public void StopRecording()
    {
        lock (_gate)
        {
            if (_state == State.Off) return;
            _state = State.Off;
        }
        Post(() =>
        {
            var path = FinishRecording();
            if (path is not null) Report($"녹화 저장: {System.IO.Path.GetFileName(path)}");
            ApplyPendingOptions();
        });
    }

    /// <summary>작업 스레드 — 지금 녹화 파일을 마무리하고 경로를 돌려준다.</summary>
    private string? FinishRecording()
    {
        lock (_gate) _state = State.Off;
        var w = _writer;
        _writer = null;
        if (w is null) return null;
        try
        {
            w.Finish();
            return w.Path;
        }
        catch (Exception ex)
        {
            Report($"녹화 파일을 마무리하지 못했어요: {ex.Message}");
            return null;
        }
        finally { w.Dispose(); }
    }

    private void ApplyPendingOptions()
    {
        RecordOptions? pending;
        lock (_gate)
        {
            pending = _pendingOptions;
            _pendingOptions = null;
            if (pending is not null) _options = pending;
        }
        if (pending is not null || !Active) ReleaseEncoders();
    }

    // ══════════════════ 리플레이 ══════════════════

    /// <summary>
    /// 마지막 N 초를 파일로 (UI 스레드에서 부르고 바로 돌아온다). 저장이 끝나면 <see cref="Notice"/>.
    /// 링의 키 프레임 중 "끝 - N 초" 이후 첫 것부터 쓴다.
    /// </summary>
    public bool SaveReplay()
    {
        if (_options.ReplaySeconds <= 0 || _video is null) return false;
        if (Interlocked.Exchange(ref _replaySaving, 1) == 1) return false;
        EncodedPacket[] packets;
        lock (_gate) packets = _ring.ToArray();
        var video = _video;
        var aac = _aac;
        var seconds = _options.ReplaySeconds;
        var path = NewPath(RecordFolder.ReplayPrefix);
        Task.Run(() =>
        {
            IntPtr vt = IntPtr.Zero, at = IntPtr.Zero;
            try
            {
                vt = video.StreamType();   // 미디어 타입 복사는 이 스레드에서 (UI 스레드는 STA)
                if (vt == IntPtr.Zero) throw new InvalidOperationException("아직 저장할 장면이 없어요");
                at = aac?.StreamType() ?? IntPtr.Zero;
                var last = packets.LastOrDefault(p => p.Video)?.Time ?? 0;
                var cutoff = last - seconds * Second;
                var keyIndex = Array.FindIndex(packets, p => p.Video && p.Key && p.Time >= cutoff);
                if (keyIndex < 0) keyIndex = Array.FindIndex(packets, p => p.Video && p.Key);
                if (keyIndex < 0) throw new InvalidOperationException("아직 저장할 장면이 없어요");
                var start = packets[keyIndex].Time;
                using (var w = new Mp4Writer(path, vt, at, start))
                {
                    vt = at = IntPtr.Zero;
                    for (var i = 0; i < packets.Length; i++)
                    {
                        var p = packets[i];
                        if (p.Video ? i >= keyIndex : p.Time >= start) w.Write(p);
                    }
                    w.Finish();
                }
                Report($"리플레이 저장: {System.IO.Path.GetFileName(path)} ({(last - start) / (double)Second:0}초)");
                CleanupReplays(path);
            }
            catch (Exception ex)
            {
                Report($"리플레이를 저장하지 못했어요: {ex.Message}");
            }
            finally
            {
                if (vt != IntPtr.Zero) Marshal.Release(vt);
                if (at != IntPtr.Zero) Marshal.Release(at);
                Volatile.Write(ref _replaySaving, 0);
            }
        });
        return true;
    }

    private string NewPath(string kind) => RecordFolder.NewPath(_options.FolderOrDefault, kind, ".mp4");

    /// <summary>리플레이 합계가 한도를 넘으면 오래된 것부터 휴지통으로 (방금 저장한 것은 남긴다).</summary>
    private void CleanupReplays(string justSaved)
    {
        var limit = _options.ReplayLimitGB;
        if (limit <= 0) return;
        try
        {
            var n = RecordFolder.CleanupReplays(_options.FolderOrDefault, limit * 1_000_000_000L, justSaved);
            if (n > 0) Report($"리플레이가 {limit}GB 를 넘어 오래된 {n}개를 휴지통으로 옮겼어요");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private void Report(string message) => Notice?.Invoke(message);

    /// <summary>녹화 중이면 파일을 마무리하고 인코더를 내려놓는다 (앱을 닫을 때 — 마무리가 없으면 MP4 가 재생되지 않는다).</summary>
    public void Dispose()
    {
        lock (_gate) _state = State.Off;
        Post(() =>
        {
            FinishRecording();
            ReleaseEncoders();
        });
        _work.CompleteAdding();
        _worker.Join(5000);
        Mf.MFShutdown();
    }
}
