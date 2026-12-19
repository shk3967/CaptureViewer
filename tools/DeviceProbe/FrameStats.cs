using System.Diagnostics;

namespace DeviceProbe;

/// <summary>프레임이 도착한 시각을 모아 FPS · 간격 · 끊김을 센다. 콜백 스레드에서 불려도 된다.</summary>
public sealed class FrameStats
{
    private readonly object _gate = new();
    private readonly List<long> _arrivals = new(4096);
    private readonly List<double> _sampleTimes = new(4096);
    private long _bytes;

    public long StartTicks { get; } = Stopwatch.GetTimestamp();

    /// <param name="sampleTime">장치가 붙인 시각(초). 모르면 NaN.</param>
    public void Add(double sampleTime, long bytes = 0)
    {
        var now = Stopwatch.GetTimestamp();
        lock (_gate)
        {
            _arrivals.Add(now);
            _sampleTimes.Add(sampleTime);
            _bytes += bytes;
        }
    }

    public int Count { get { lock (_gate) return _arrivals.Count; } }
    public long Bytes { get { lock (_gate) return _bytes; } }

    public string Report(double expectedFps)
    {
        long[] arr;
        double[] st;
        lock (_gate)
        {
            arr = _arrivals.ToArray();
            st = _sampleTimes.ToArray();
        }
        if (arr.Length == 0) return "프레임이 하나도 안 왔어요";

        var toMs = 1000.0 / Stopwatch.Frequency;
        var first = (arr[0] - StartTicks) * toMs;
        if (arr.Length < 2) return $"프레임 1개 (첫 프레임 {first:0} ms)";

        var span = (arr[^1] - arr[0]) * toMs;
        var fps = (arr.Length - 1) / (span / 1000.0);

        var intervals = new double[arr.Length - 1];
        for (var i = 1; i < arr.Length; i++) intervals[i - 1] = (arr[i] - arr[i - 1]) * toMs;
        Array.Sort(intervals);
        var p50 = intervals[intervals.Length / 2];
        var p99 = intervals[(int)(intervals.Length * 0.99)];
        var max = intervals[^1];

        var expectedMs = expectedFps > 0 ? 1000.0 / expectedFps : p50;
        var late = intervals.Count(x => x > expectedMs * 1.5);

        var lines = new List<string>
        {
            $"프레임 {arr.Length}개 · 첫 프레임까지 {first:0} ms",
            $"도착 FPS {fps:0.00} · 간격 중앙 {p50:0.00} ms · 99% {p99:0.00} ms · 최대 {max:0.00} ms",
            $"늦은 간격(> {expectedMs * 1.5:0.0} ms) {late}회",
        };

        var valid = st.Where(t => !double.IsNaN(t)).ToArray();
        if (valid.Length >= 2)
        {
            var srcSpan = valid[^1] - valid[0];
            if (srcSpan > 0) lines.Add($"장치 시각 기준 FPS {(valid.Length - 1) / srcSpan:0.00}");
        }
        return string.Join(Environment.NewLine, lines);
    }
}
