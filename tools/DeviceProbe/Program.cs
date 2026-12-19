using System.Text;
using CaptureViewer.Core.Capture;
using DeviceProbe;

Console.OutputEncoding = Encoding.UTF8;

var command = args.Length > 0 ? args[0].ToLowerInvariant() : "list";
var options = Options.Parse(args.Skip(1).ToArray());

try
{
    switch (command)
    {
        case "list":
            ListCommand.Run(options);
            break;
        case "mf":
            MfStreamCommand.Run(options);
            break;
        case "ds":
            DsStreamCommand.Run(options);
            break;
        case "fruc":
            FrucCommand.Run(options);
            break;
        case "latency":
            LatencyCommand.Run(options);
            break;
        case "audioin":
            AudioInCommand.Run(options);
            break;
        case "record":
            RecordCommand.Run(options);
            break;
        default:
            Console.WriteLine("""
                사용법: DeviceProbe <명령> [옵션]
                  list                       DirectShow · Media Foundation 장치와 포맷 목록
                  mf                         Media Foundation 으로 영상 스트림을 받아 FPS · 간격을 잰다
                  ds                         DirectShow 로 영상 + 오디오 스트림을 받아 FPS · 간격을 잰다
                  latency                    두 창(--a · --b) 에 같은 장면이 뜨는 시각 차이 (앱 사이 지연 비교 · 데스크톱 복제)
                  fruc                       NVIDIA FRUC 로 캡처 프레임을 보간해 처리 시간을 잰다 (--snap 이면 앞 · 보간 · 뒤 BMP)
                  audioin                    녹음 장치 목록 · 캡처보드 녹음 장치 찾기 · 받아서 속도 · 닫는 시간 (--audio-pin 에 장치 이름 일부)
                  record                     녹화 시험 (앱과 같이 열어도 된다 · 소리는 시험 음) — --seconds 녹화 길이 · --codec h264|hevc · --record-fps 0|30|60 · --out 폴더
                옵션:
                  --device <이름 일부>       기본 "AVerMedia"
                  --size <폭x높이>           기본 2560x1440
                  --fps <숫자>               기본 120
                  --format <FOURCC>          예: NV12 · YUY2 · P010 (기본: 아무거나, NV12 우선)
                  --seconds <숫자>           기본 5
                  --no-audio                 ds 에서 오디오 핀을 붙이지 않는다
                  --audio-pin <이름>         ds 오디오 핀 고르기 (예: "Audio" · "Audio Mixer")
                  --video-bytes              ds 영상도 버퍼 복사로 받아 실제 프레임 크기를 잰다
                  --snap <경로.bmp>          ds 60번째 프레임을 절반 크기 BMP 로 저장 (NV12)
                  --dedup                    fruc 앞 장면과 똑같은 프레임(60fps 게임의 120Hz 신호)은 FRUC 에 넣지 않는다
                  --a · --b <x,y,w,h>        latency 비교할 두 영상 영역 (화면 좌표 · 같은 모니터)
                  --snaps <개수>             fruc 스냅샷 여러 장 (40 장면 간격 · 앞 · 보간 · HUD 고정 보정 · 마스크 · 뒤)
                  --mult <2|3|4>             fruc 배수 — 실제 장면 사이에 (배수 - 1)장. FRUC 하나가 한 시각을 맡는다
                """);
            return 1;
    }
    return 0;
}
catch (Exception ex)
{
    Console.WriteLine($"오류: {ex.GetType().Name}: {ex.Message}");
    return 2;
}

namespace DeviceProbe
{
    public sealed record Options(string Device, int Width, int Height, double Fps, string? Format, double Seconds, bool NoAudio,
        bool VideoBytes = false, string? AudioPin = null, string? SnapPath = null, string FrucFormat = "rgba", int Mult = 2, bool Dedup = false, int SnapCount = 1,
        (int X, int Y, int W, int H)? RectA = null, (int X, int Y, int W, int H)? RectB = null,
        string Codec = "h264", int RecordFps = 60, string? Out = null, int RecordHeight = 0)
    {
        public static Options Parse(string[] args)
        {
            var o = new Options("AVerMedia", 2560, 1440, 120, null, 5, false);
            for (var i = 0; i < args.Length; i++)
            {
                string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"{args[i]} 뒤에 값이 없다");
                switch (args[i].ToLowerInvariant())
                {
                    case "--device": o = o with { Device = Next() }; break;
                    case "--size":
                        var parts = Next().ToLowerInvariant().Split('x');
                        o = o with { Width = int.Parse(parts[0]), Height = int.Parse(parts[1]) };
                        break;
                    case "--fps": o = o with { Fps = double.Parse(Next()) }; break;
                    case "--format": o = o with { Format = Next().ToUpperInvariant() }; break;
                    case "--seconds": o = o with { Seconds = double.Parse(Next()) }; break;
                    case "--no-audio": o = o with { NoAudio = true }; break;
                    case "--video-bytes": o = o with { VideoBytes = true }; break;
                    case "--audio-pin": o = o with { AudioPin = Next() }; break;
                    case "--snap": o = o with { SnapPath = Next() }; break;
                    case "--fruc-format": o = o with { FrucFormat = Next() }; break;
                    case "--mult": o = o with { Mult = int.Parse(Next()) }; break;
                    case "--dedup": o = o with { Dedup = true }; break;
                    case "--snaps": o = o with { SnapCount = int.Parse(Next()) }; break;
                    case "--a": o = o with { RectA = ParseRect(Next()) }; break;
                    case "--b": o = o with { RectB = ParseRect(Next()) }; break;
                    case "--codec": o = o with { Codec = Next().ToLowerInvariant() }; break;
                    case "--record-fps": o = o with { RecordFps = int.Parse(Next()) }; break;
                    case "--out": o = o with { Out = Next() }; break;
                    case "--record-height": o = o with { RecordHeight = int.Parse(Next()) }; break;
                    default: throw new ArgumentException($"모르는 옵션: {args[i]}");
                }
            }
            return o;
        }

        private static (int, int, int, int) ParseRect(string s)
        {
            var p = s.Split(',').Select(int.Parse).ToArray();
            return (p[0], p[1], p[2], p[3]);
        }

        public string Target => $"{Width}x{Height} @ {Fps:0.##}{(Format is null ? "" : $" {Format}")}";
    }

    public static class FormatPicker
    {
        public static VideoFormat? Pick(IEnumerable<VideoFormat> formats, Options o) =>
            VideoFormatPicker.Pick(formats, o.Width, o.Height, o.Fps, o.Format);
    }
}
