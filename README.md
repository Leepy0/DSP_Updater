# DSP Updater

TMS320F2808 장비를 **지금의 RS232 케이블 그대로** 30초 안에 펌웨어 업데이트하는 Windows 프로그램입니다.
SDFlash 직렬(19200 bps, 약 5분)을 대체합니다.

## 받기

최신 버전: **[DspUpdater.exe](https://github.com/Leepy0/DSP_Updater/releases/latest/download/DspUpdater.exe)** (Windows x64, 설치 없이 실행)

프로그램은 시작할 때 새 버전을 확인하고, 받아 두면 닫을 때 바뀝니다. 도움말 › 프로그램 정보(F1)에서 직접 확인 · 되돌리기를 할 수 있습니다.

영상과 그림으로 보는 사용법: **https://leepy0.github.io/DSP_Updater/**

## 쓰는 법

1. 펌웨어 `.out`(CCS 링커 출력, COFF 또는 EABI ELF)을 고릅니다. 창에 `.out`이나 CCS 프로젝트 폴더를 끌어다 놓아도 됩니다(폴더면 가장 최근 `.out`). **폴더 선택…**으로 폴더를 한 번 정해 두면 프로그램을 켤 때마다 그 폴더의 `.out` 목록이 수정시간 내림차순으로 나오고, 거기서 눌러 고릅니다(하위 폴더 제외).
2. COM 포트를 고릅니다. USB-시리얼 변환기를 꽂으면 자동으로 찾아 고릅니다. 통신 속도는 설정 메뉴에서 바꿉니다: 115,200 bps는 어떤 보드에서도 동작하고, 230,400 · 460,800 bps는 RS232 트랜시버가 지원해야 합니다(안 되면 자동으로 내려감).
3. 장치 전원을 끈 채 케이블을 꽂고(부트 점퍼는 케이블에 포함) 장치 전원을 켠 뒤 **업데이트 시작**(F5)을 누릅니다. 전원이 켜진 뒤에 케이블을 꽂으면 업데이트 모드로 들어가지 않습니다.
4. 완료되면 케이블을 빼고 전원을 다시 켭니다.

여러 대를 연달아 할 때는 시작 버튼 옆 **연속 작업**을 켭니다(성공 후 3초 뒤 다음 장치를 자동으로 기다림, 대기 시간 제한 없음, Esc로 멈춤). 펌웨어 파일을 처음 쓰는 장치에서는 TYPE이 맞는지 한 번 묻습니다. 모든 결과는 `%LOCALAPPDATA%\DspUpdater\logs`에 날짜별 기록과 `history.csv`로 남습니다(도구 › 기록 폴더 열기).

- 중간에 끊겨도 케이블을 꽂고 장치 전원을 다시 넣은 뒤 다시 하면 대부분 복구됩니다 (ROM 부트는 지워지지 않고, 진입점을 마지막에 씀)
- 예외: 지우기 도중 전원 차단, 섹터 A 지우기 중 끊김 → [docs/protocol.md](docs/protocol.md) 참고
- 같은 펌웨어 섹터는 지우지 않고 건너뜀 · 쓰기 전 EEPROM의 AGV TYPE·ID 확인

## 동작 방식

ROM SCI 부트 → 1단 로더(PLL 100 MHz, 보율 전환) → RAM 플래시 커널 → erase · program · CRC32 검증 → 진입점 기록.
장치 플래시를 한 워드도 더 쓰지 않습니다. 자세한 절차와 프레임 형식은 [docs/protocol.md](docs/protocol.md).

| 통신 속도 | 예상 시간 (128 KB 전체) |
|---|---|
| 115,200 bps | 약 23초 |
| 230,400 bps | 약 17초 |
| 460,800 bps | 약 14초 |

지우기(섹터당 일반 2초, 최대 15초)가 공통 변수입니다. 표는 섹터당 2초로 계산한 값이며 실보드 측정값이 아닙니다. 플래시에 쓰는 동안 다음 블록을 받으므로 쓰기 단계는 전송과 쓰기 중 느린 쪽이 시간을 정합니다. 지우는 동안에는 Flash API가 인터럽트를 3~4 ms씩 막아(수신 FIFO는 16바이트) 미리 받지 않습니다.

FTDI 변환기는 지연 시간(Latency Timer) 기본값이 16 ms라 1단 로더 전송이 약 1초 더 걸릴 수 있습니다. 장치 관리자 › 포트 › 고급에서 1 ms로 낮추면 줄어듭니다.

## 구성

| 경로 | 내용 |
|---|---|
| `src/DspUpdater.Core` | 이미지 변환 · 검사, 프레임, 업데이트 절차 (플랫폼 무관) |
| `src/DspUpdater` | WPF 프로그램, 자동 업데이트 |
| `tests/DspUpdater.Tests` | 가상 장치(ROM + 1단 로더 + 커널)로 전체 업데이트 시험 |
| `firmware/` | 1단 로더 · 플래시 커널 C 소스 ([빌드 방법](firmware/README.md)) |
| `docs/mockups/` | UI 목업 |

## 개발 · 배포

- `main`에 push하면 테스트 후 `dev` 테스트 빌드(prerelease)를 갱신합니다. 자동 업데이트 대상이 아닙니다.
- 정식 배포: `DspUpdater.csproj`의 `<Version>`을 올리고 Actions › Build EXE › Run workflow에서 **정식 배포**를 체크합니다. `DspUpdater.exe`, `.sha256`, `DspUpdater.json`(업데이트 매니페스트)이 Latest 릴리스로 올라갑니다.
- 자동 업데이트는 `github.com/.../releases/latest/download/DspUpdater.json`을 먼저 확인하므로 api.github.com이 막힌 사내망에서도 동작합니다.
- 0.5.0부터 매니페스트 서명(`DspUpdater.json.sig`, ECDSA P-256)을 확인합니다. 저장소 비밀 `UPDATE_SIGNING_KEY`(개인 키 PEM)가 있어야 CI가 서명합니다. 서명 없는 릴리스는 자동 업데이트로 받지 않습니다.
- 정식 배포는 `firmware/bin/SOURCE.sha256`이 현재 펌웨어 원본과 같아야 진행됩니다 (firmware 워크플로가 빌드 · 커밋).
- 이미 있는 버전 태그 · 릴리스는 다시 만들지 않습니다.
