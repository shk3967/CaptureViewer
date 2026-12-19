# CaptureViewer

캡처보드 화면을 **지연 적게 창에 띄워 그대로 게임을 하기 위한 Windows 앱**입니다.
AVerMedia RECentral 4 를 대신하려고 만든 개인용 도구로, AVerMedia GC573 에 맞춰 만들고 시험했습니다. 방송할 때는 OBS 와 같은 캡처보드를 동시에 쓸 수 있습니다.

> 개인용으로 만든 것이라 다른 장치 · 환경에서의 동작은 보장하지 않습니다. AVerMedia · NVIDIA 와 관계없는 비공식 프로그램입니다.

## 주요 기능

- **저지연 미리보기** — 캡처 스레드에서 받은 프레임을 바로 그립니다(대기열 없음 · 1440p 120Hz 에서 프레임당 처리 약 0.5ms)
- **겹친 장면 거르기** — 60fps 게임이 120Hz 신호로 올 때 같은 장면을 두 번 그리지 않습니다. 설정에서 끌 수 있습니다
- **입력 FPS 자동 맞추기** — 신호가 60Hz 면 60 으로, 다시 120Hz 가 오면 120 으로 바꿉니다
- **녹화 · 인스턴트 리플레이** — Windows Media Foundation 인코더(NVENC 우선)로 H.264 · HEVC + AAC MP4. 리플레이는 마지막 N초를 언제든 저장
- **스크린샷** — 원본 해상도 PNG 로 저장하고 클립보드에도 복사
- **소리** — 캡처보드 소리를 WASAPI 로 재생(여유 약 30ms) · 앱 볼륨 · 음소거 · 출력 장치 고르기
- **전역 단축키** — 다른 앱을 보고 있어도 스크린샷 · 리플레이 · 녹화 (설정에서 바꾸기)
- **테두리 없는 창** — 어디든 끌어서 이동 · 비율 고정 크기 조절 · 전체 화면 · 상태 패널(OSD)
- **다른 캡처보드** — NV12 · YUY2 · UYVY 를 그리고, 고른 해상도 · FPS 가 없으면 가장 가까운 것으로 엽니다 (GC570 에서도 사용 확인)

## 요구 사항

- Windows 11 (x64) · Direct3D 11
- 실행: .NET 10 데스크톱 런타임 · 빌드: .NET 10 SDK 이상
- DirectShow 로 잡히는 캡처보드

## 단축키

| 키 | 동작 |
|---|---|
| `S` · 우클릭 | 설정 · 메뉴 |
| `F7` / `F8` / `F9` | 스크린샷 / 리플레이 저장 / 녹화 시작 · 멈춤 (전역 · 바꿀 수 있음) |
| `F11` · `Alt + Enter` · 더블클릭 | 전체 화면 (`Esc` 로 나가기) |
| `1` / `2` / `3` | 창 크기 원본 / 75% / 50% |
| `Tab` | 상태 패널 |
| `M` · `←` `→` | 음소거 · 볼륨 |
| `C` / `R` | 색 공식 BT.709 ↔ 601 / 범위 제한 ↔ 전체 |
| `G` | 프레임 생성 (실험 · 아래 참고) |

## 빌드

```powershell
dotnet build CaptureViewer.slnx

# exe 하나로 만들기
dotnet publish src\CaptureViewer.App\CaptureViewer.App.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -o publish
```

- 실행 중인 `CaptureViewer.exe` 가 있으면 같은 폴더로의 빌드가 막힙니다
- 설정은 `%AppData%\CaptureViewer\settings.json`, 녹화 · 스크린샷은 기본으로 `동영상\CaptureViewer` 에 저장됩니다

**프레임 생성(G)** 은 NVIDIA Optical Flow SDK 의 FRUC 를 쓰는 실험 기능입니다. 라이선스 때문에 SDK 파일은 이 리포에 **없고**, 없으면 이 기능만 꺼진 채 나머지는 그대로 동작합니다.
써 보려면 SDK 를 NVIDIA 에서 직접 받아 `NvOFFRUC.dll` · `cudart64_110.dll` 을 `external/OpticalFlowSDK/` 에 두면 됩니다.

## 기술 스택

- .NET 10 / C# · Win32 창 + Direct3D 11 · Direct2D (Vortice.Windows) · 설정 창은 WPF
- 캡처 DirectShow · 소리 WASAPI · 인코딩 Media Foundation — COM 선언은 필요한 것만 직접 작성 · FFmpeg 등은 쓰지 않음

## 폴더 구조

```
CaptureViewer/
├── CaptureViewer.slnx
├── src/
│   ├── CaptureViewer.Core/   # 엔진 — 캡처 · 렌더 · 소리 · 녹화 (UI 의존성 없음)
│   └── CaptureViewer.App/    # CaptureViewer.exe — 영상 창 · 설정 창
├── tools/
│   ├── DeviceProbe/          # 장치 확인 · 측정 · 녹화 시험 콘솔
│   └── make_icon.ps1         # 앱 아이콘 그리기
├── CLAUDE.md                 # 설계 결정 · 실측값 · 함정 · 남은 일
├── History.md                # 날짜별 작업 기록 — 무엇을 왜 (최신이 위)
└── THIRD-PARTY-NOTICES.txt
```

## 서드파티 / 저작권

- 글꼴: **나눔바른고딕** — © NAVER Corp., SIL Open Font License 1.1
- **Vortice.Windows** · **SharpGen.Runtime** — MIT License
- 그 밖의 코드 · 앱 아이콘은 이 프로젝트에서 직접 작성했습니다. 자세한 내용은 `THIRD-PARTY-NOTICES.txt`
