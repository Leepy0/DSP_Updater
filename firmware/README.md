# 장치 쪽 코드 (1단 로더 · 플래시 커널)

두 프로그램 모두 **RAM에서만 실행**되고 플래시에는 아무것도 남기지 않습니다. PC 툴이 매번 ROM SCI 부트로 내려보냅니다.

| 폴더 | 위치 | 하는 일 |
|---|---|---|
| `stage1/` | 0xB800~0xBFFF | ROM이 받는 작은 로더. 워치독 끄기 → `0xC3` → PLL · LSPCLK · BRR 변경 → 커널 받기 → 점프 |
| `kernel/` | 0x8000~0xA7FF, 수신 링 0xA800~0xB7FF | TI Flash API로 erase · program · CRC. 쓰는 동안 다음 블록 수신. 1단 로더가 맞춘 보율 그대로 |
| `common/` | - | SCI-A 폴링, 타이머, CRC, 프레임 루프 (둘이 함께 씀) |

> CI에서 TI 컴파일러로 빌드됩니다. 실제 장비 시험은 아직입니다. PC 쪽 절차는 가상 장치 테스트(tests/)로 검증했습니다.

## 자동 빌드 (권장)

`firmware/` 아래를 바꿔 main에 올리면 GitHub Actions(`.github/workflows/firmware.yml`)가 TI 도구를 ti.com에서 받아 빌드하고,
결과 `stage1.bin` · `kernel.bin`(과 맵 파일)을 `firmware/bin`에 커밋합니다. 다음 exe 빌드부터 그 로더가 들어갑니다.

- 컴파일러: TI C2000 CGT 22.6.1.LTS (Linux), COFF ABI(`--abi=coffabi`, Flash API가 COFF 라이브러리라서)
- 헤더: SPRC191 (DSP280x v1.70), Flash API: SPRC193 (Flash2808 API V3.02), 설치 프로그램은 innoextract로 풂
- 같은 절차: `firmware/build.sh` (환경 변수 `CGT`, `HDR`, `FAPI`)
- 확인: `firmware/tools/check_boot.py`가 진입점 · 블록 · 설정 블록 매직(0xB800 'S1', 0x8000 'K1')을 검사

## 직접 빌드할 때 준비물

- CCS + C2000 코드 생성 도구 (COFF 출력, 대형 메모리 모델 `-ml`)
- C2000Ware의 DSP280x 헤더: `DSP280x_Device.h`, `DSP280x_GlobalVariableDefs.c`, `DSP280x_Headers_nonBIOS.cmd`
- TI F280x Flash API (SPRC193): `Flash280x_API_Library.h`, `Flash280x_API_Config.h`, `Flash2808_API_V302.lib`
  - `Flash280x_API_Config.h`에서 `#define FLASH_F2808 1`
  - 스케일 계수는 커널이 실행 중에 계산하므로 `CPU_RATE`는 그대로 둬도 됩니다.

## 빌드

CCS에서 프로젝트 두 개를 만듭니다 (장치 TMS320F2808).

**stage1**
- 소스: `stage1/stage1.c`, `stage1/entry.asm`, `common/proto.c`, `DSP280x_GlobalVariableDefs.c`
- 링커 cmd: `stage1/stage1.cmd`, `DSP280x_Headers_nonBIOS.cmd`
- 옵션: `--rom_model` 쓰지 않음(진입점 `_s1_entry`), 최적화 `-O2`
- 출력 변환:
  ```
  hex2000 stage1.out -boot -sci8 -b -o stage1.bin
  ```

**kernel**
- 소스: `kernel/kernel.c`, `common/proto.c`, `DSP280x_GlobalVariableDefs.c`
- 라이브러리: `Flash2808_API_V302.lib`, `rts2800_ml.lib`
- 링커 cmd: `kernel/kernel.cmd`, `DSP280x_Headers_nonBIOS.cmd`
- 옵션: `--rom_model`, `-O2`, `--define=DSPU_RX_RING=1`
- 출력 변환:
  ```
  hex2000 kernel.out -boot -sci8 -b -o kernel.bin
  ```

`-b`(바이너리) 대신 `-a`(ASCII)로 만들어도 PC 툴이 읽습니다.

## PC 툴에 넣기

- 두 파일을 `firmware/bin/stage1.bin`, `firmware/bin/kernel.bin`으로 커밋하면 다음 빌드부터 exe 안에 들어갑니다.
- 시험 중에는 exe 옆 `loaders\` 폴더에 두면 그쪽을 먼저 씁니다.

## 확인할 것

- `stage1.cmd`, `kernel.cmd` 맵 파일에서 `s1cfg`가 0xB800, `kcfg`가 0x8000에 있는지 (PC가 이 주소를 패치합니다).
- 커널 크기가 0xA7FF를 넘지 않는지 (Flash API 포함 약 3.3K 워드).
- `rx_ring`이 0xA800, 길이 0x1000인지.
- 링크 때 `Flash_CPUScaleFactor` · `Flash_CallbackPtr`가 정의되지 않았다고 나오면 `kernel.c`에 `Uint32 Flash_CPUScaleFactor; void (*Flash_CallbackPtr)(void);`를 추가합니다.
- 리셋 · 부트 중 장비 출력이 위험하면 `stage1.c`의 `board_safe_outputs()`에서 안전 레벨로 고정합니다.

## 앱 펌웨어 이미지 만들기

PC 툴은 다음 중 하나를 받습니다.

```
hex2000 app.out -boot -sci8 -b -o app.bin           # 권장 (형식이 분명함)
hex2000 app.out -i -romwidth 16 -memwidth 16 -o app.hex
```

검사 항목: 모든 주소가 플래시(0x3E8000~0x3F7FFF) 안, CSM 암호 영역이 0xFFFF. 어긋나면 쓰지 않습니다. 진입점(0x3F7FF6)이 분기 명령이 아니면 경고만 하고 파일 그대로 씁니다. 진입점이 없으면 부트로더와 함께 쓰는 앱으로 보고 파일이 쓰는 섹터만 지우며, 섹터 A를 쓰면 막습니다.
