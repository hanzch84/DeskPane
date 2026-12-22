# DeskPane

**Lightweight, ad-free, 100% offline Windows desktop organizer with macOS Liquid Glass styling.**

**가볍고 광고 없는 Windows 바탕화면 정리 앱 (macOS Liquid Glass 스타일)**

Stardock Fences의 완성도 높은 워크플로우(Quick-Hide, Roll-Up, Peek, 자동 분류)와 Portals의 안전한 실제 폴더 포털 방식을 결합하고, 실제 배경화면을 실시간으로 굴절·블러하는 **볼록 리퀴드 글래스(Liquid Glass)** 디자인을 구현한 오픈소스 Windows 데스크톱 오거나이저입니다.

---

## 주요 기능

* **볼록 리퀴드 글래스 UI (1:1 네이티브 해상도)**
  * 실제 바탕화면(울트라와이드·멀티 모니터 포함)을 1:1 캡처해 SDF 기반 **가장자리 볼록 렌즈 굴절 + 색수차 + Fresnel 유리 테두리 + 프로스트 블러**를 렌더링합니다.
  * 단일/그룹 드래그 시 `UpdateLayeredWindow` 원자적 합성으로 떨림과 화질 저하 없이 부드럽게 이동합니다.
  * **프로스트 / 다크 / 라이트 글래스 / 시스템 연동** 테마, 불투명도, 흐림 강도, 굴절 강도, 모서리 둥글기(6~28px), 아이콘 크기(28~80px)를 실시간 조절할 수 있습니다.
* **라이브 월페이퍼 실시간 대응 (Lively Wallpaper / Wallpaper Engine)**
  * `WorkerW` 아래 붙은 라이브 월페이퍼(WebView2 HTML/WebGL, mpv 등)를 자동 감지해 실시간으로 유리 굴절/블러를 반영합니다(15 / 30 / 60 FPS 선택 가능).
  * 최대화 창이나 전체화면 게임이 패널을 가리면 자동으로 절전(0% CPU) 상태로 전환됩니다.
* **실제 폴더 포털 & Windows 셸 완벽 통합**
  * 실제 로컬 폴더와 실시간 동기화(`FileSystemWatcher`), 네이티브 우클릭 메뉴(`IContextMenu`), 양방향 드래그 앤 드롭, `Ctrl+C/X/V`, `F2`, `Del` 지원.
  * **NTFS `FileId` 자동 추적**: 같은 드라이브 내에서 연결된 폴더를 이동하거나 이름을 바꿔도 패널 연결이 끊기지 않고 자동으로 새 경로를 복구합니다.
  * **보관 폴더로 이동 (`Documents\DeskPane`) & 드래그 재연결**: 바탕화면 원본 폴더를 보관함으로 안전 이동해 바탕화면을 정리할 수 있으며, 다른 드라이브로 이동해 끊긴 경우 원클릭 버튼이나 폴더 드래그 앤 드롭으로 즉시 재연결합니다.
  * Windows 탐색기에서 폴더 우클릭 → **"DeskPane 바탕화면 패널로 추가"** 지원(관리자 권한 불필요, `HKCU`).
  * 구형 작은 아이콘(16~48px)과 Windows 빈 회색 Jumbo 테두리를 자동 감지해 **Lanczos-3 + CAS(Contrast Adaptive Sharpening)**로 선명하게 확대합니다.
* **생산성 제스처 & 그룹 정리**
  * **Quick-Hide**: 바탕화면 빈 공간 더블클릭, `Ctrl + Alt + H`, 또는 트레이 아이콘 좌클릭으로 전체 숨김/표시.
  * **Roll-Up**: 박스 헤더 더블클릭으로 제목 줄만 남기고 접기(마우스 호버·파일 드래그 시 자동 펼침).
  * **Fit-to-Content**: 박스 내부 빈 공간 또는 테두리 더블클릭 시 스크롤바가 사라지는 최소 크기로 자동 맞춤.
  * **Peek 오버레이**: `Ctrl + Alt + P`(설정에서 변경 가능)로 작업 창 위로 패널을 띄워 파일 열기/드래그 앤 드롭(외부 클릭 또는 `Esc`로 즉시 복귀).
  * **패널 다중 선택 & 그룹 이동**: `Ctrl + 헤더 클릭`으로 여러 패널을 묶어 함께 이동(그룹 자석 스냅) 및 일괄 정렬·접기·잠금.
  * **아이콘 고무줄(Marquee) 선택**: 패널 내부 빈 공간 드래그로 여러 파일 한꺼번에 선택.
  * **자동 분류 규칙 엔진 (Auto-Sort)**: 확장자·파일명 키워드 규칙으로 바탕화면 새 파일을 지정 폴더로 자동 정리.

---

## 설치 및 실행

[GitHub Releases](https://github.com/hanzch84/DeskPane/releases/latest)에서 환경에 맞는 버전을 내려받아 바로 실행하세요.

| 패키지 | 크기 | .NET 별도 설치 | 추천 대상 |
| :--- | :---: | :---: | :--- |
| **`DeskPane-Standalone-win-x64.zip`** *(추천)* | ~35MB (압축) | **불필요** | 처음 사용하거나 `.NET 10`이 설치되지 않은 PC (압축 해제 후 `DeskPane.exe` 바로 실행) |
| **`DeskPane.exe`** (경량 단일 파일) | ~355KB | [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) 필요 | 이미 .NET 10 런타임이 설치된 PC |

> **참고 (SmartScreen 안내)**: 코드 서명 인증서 적용 전까지는 처음 실행 시 Windows Defender SmartScreen 안내 창이 뜰 수 있습니다. `추가 정보 → 실행`으로 실행할 수 있으며, 모든 릴리즈 바이너리는 GitHub Actions에서 공개 소스로부터 자동 빌드됩니다(`SHA256SUMS.txt` 검증 가능).

---

## 보안 및 배포 정책 (Security & Distribution)

* All official release binaries are built exclusively via public [GitHub Actions](https://github.com/hanzch84/DeskPane/actions) from this repository with SHA-256 checksums (`SHA256SUMS.txt`).
* DeskPane is 100% open-source (MIT) and operates completely offline with zero ads, zero telemetry, and no outbound network connections. ([SECURITY.md](SECURITY.md), [PRIVACY.md](PRIVACY.md))
* Microsoft Store (MSIX) submission is in progress to provide Microsoft-signed installation with automatic updates.

---

## 직접 빌드하기

요구 사항: Windows 10/11 (x64), [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)

```powershell
# 단위 테스트 실행
dotnet test tests/DeskPane.Tests/DeskPane.Tests.csproj

# 단일 실행 파일 배포 (dist/DeskPane.exe)
dotnet publish src/DeskPane/DeskPane.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o dist
```

---

## 프로젝트 구조

```text
DeskPane/
├── src/DeskPane/
│   ├── Core/         # 설정(AppConfig), 자석 스냅/그룹 정렬/Fit 수식, 폴더 스캐너, 단축키 파서
│   ├── Interop/      # Win32/COM (WorkerW 부착, 셸 아이콘+CAS 업스케일러, 컨텍스트 메뉴, 탐색기 등록)
│   ├── Services/     # LiquidGlassRenderer, PaneManager, AutoSortEngine, TrayIcon
│   └── Views/        # PaneWindow, SettingsWindow, PromptDialog
└── tests/DeskPane.Tests/  # xUnit 단위 테스트 (32개)
```

## 라이선스

[MIT License](LICENSE)
