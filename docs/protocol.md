# DSP Updater 통신 프로토콜

TMS320F2808을 RS232(SCI-A)로 갱신하는 3단계 절차와 프레임 형식입니다. 장치 플래시에는 아무것도 상주시키지 않습니다.

## 전체 흐름

| 단계 | 장치 쪽 | 보율 | PC 쪽 |
|---|---|---|---|
| 0. 대기 | 케이블 연결 → 부트 핀이 SCI 부트로 잡힘, 전원 투입 | - | `'A'`(0x41)를 반복 전송, echo가 오면 다음 |
| 1. 1단 로더 | ROM SCI 부트로더가 부트 테이블을 받아 RAM(H0 상단)에 적재 | 롬 보율 (기본 19200) | 1단 로더 부트 테이블을 바이트마다 echo 확인하며 전송. 설정 블록(PLL·BRR)은 보내기 전에 패치 |
| 2. 클럭·보율 | 1단 로더가 `0xC3` 송신 → PLL 100 MHz, LSPCLK /1, BRR = 안전 보율 | 115200 | `0xC3` 수신 후 PC 포트를 115200으로 바꾸고 PING |
| 3. 고속 전환 | `BAUD` 명령: 응답 후 BRR 변경, 1초 안에 PING이 없으면 이전 BRR로 복귀 | 목표 (230400/460800) | 바꾼 뒤 PING. 실패하면 이전 보율로 돌아가 1.2초 뒤 PING |
| 4. 커널 적재 | 1단 로더가 `WRITE`로 커널을 L0/L1/H0에 쓰고 `GO`로 실행 | 목표 | 커널 부트 테이블을 블록으로 나눠 전송 |
| 5. 지우기 | 커널이 Flash API로 섹터별 erase | 목표 | 섹터마다 `ERASE` (섹터당 제한 20초) |
| 6. 쓰기 | `PROG` 블록(최대 512워드) program, 진입점(0x3F7FF6~7)은 제외 | 목표 | 전부 0xFFFF인 블록은 건너뜀 |
| 7. 검증 | `CRC` 명령으로 구간별 CRC32 | 목표 | PC 계산값과 비교 |
| 8. 진입점 | 진입점 2워드를 마지막에 program, CRC 확인 | 목표 | 성공 후 "케이블을 빼고 전원 재투입" 안내 |

진입점을 마지막에 쓰므로 중간에 끊기면 장치는 앱을 실행하지 않고(빈 진입점), 케이블을 다시 꽂고 처음부터 하면 복구됩니다.

## 프레임

모든 다중 바이트 값은 little-endian. 16비트 워드는 하위 바이트 먼저.

```
요청  A5 5A | cmd | seq | lenL lenH | payload(len, 짝수) | crcL crcH
응답  5A A5 | cmd|0x80 | seq | lenL lenH | status, payload... | crcL crcH
```

- CRC: CRC-16/CCITT-FALSE (다항식 0x1021, 초기값 0xFFFF), `cmd`부터 payload 끝까지.
- 요청 payload는 최대 1028바이트(주소 4 + 데이터 512워드), 항상 짝수.
- 장치는 CRC가 틀린 프레임을 무시합니다. PC는 시간 초과 후 같은 `seq`로 재전송합니다.
- 장치는 마지막 `seq`의 응답을 보관했다가 같은 `seq`가 다시 오면 실행하지 않고 응답만 다시 보냅니다(플래시 이중 기록 방지).

| cmd | 이름 | 요청 payload | 응답 payload (status 뒤) | 1단 로더 | 커널 |
|---|---|---|---|---|---|
| 0x01 | PING | 없음 | role(1=1단 로더, 2=커널), 버전(major, minor) | O | O |
| 0x02 | WRITE | addr u32, 워드들 | 없음 | O | - |
| 0x03 | GO | addr u32 | 없음 (응답 후 점프) | O | - |
| 0x04 | BAUD | brr u16, 0 | 없음 (응답 후 전환, 1초 안에 PING 없으면 복귀) | O | O |
| 0x10 | ERASE | 섹터 마스크 u16, 0 | Flash API 상태 u16 | - | O |
| 0x11 | PROG | addr u32, 워드들 | Flash API 상태 u16 | - | O |
| 0x12 | CRC | addr u32, 워드 수 u32 | CRC32 u32 | - | O |
| 0x13 | RESET | 없음 | 없음 (응답 후 워치독 리셋) | - | O |
| 0x14 | EEREAD | 시작 주소 u16, 워드 수 u16 (1~7) | EEPROM 워드들 u16 | - | O |

status: 0 OK, 1 길이 오류, 2 명령 오류, 3 주소 오류, 4 플래시 오류(상태 코드 포함), 5 비교 오류.

CRC32는 IEEE(반사형, 0xEDB88320, 초기값·최종 XOR 0xFFFFFFFF)이며, 각 워드를 하위 바이트, 상위 바이트 순서로 넣어 계산합니다.

## 1단 로더 설정 블록

1단 로더의 첫 워드들(주소 0x00B800)은 PC가 부트 테이블을 보내기 전에 덮어씁니다.

| 오프셋 | 값 |
|---|---|
| 0 | 매직 0x5331 ('S1') |
| 1 | PLLCR.DIV (SYSCLK = OSCCLK × DIV / 2) |
| 2 | LOSPCP (0 = LSPCLK /1) |
| 3 | 안전 보율 BRR (LSPCLK / (8 × 보율) − 1) |

## 메모리 배치 (F2808)

| 영역 | 주소 | 용도 |
|---|---|---|
| M1 | 0x000400~0x0007FF | 스택 (ROM이 SP=0x400으로 설정) |
| L0/L1/H0 하단 | 0x008000~0x00B7FF | 플래시 커널 (Flash API 포함) |
| H0 상단 | 0x00B800~0x00BFFF | 1단 로더 |
| L0 시작 | 0x008000~0x008002 | 커널 설정 블록: 매직 0x4B31, SYSCLK kHz (u32) — PC가 패치 |
| 플래시 | 0x3E8000~0x3F7FFF | 섹터 D, C, B, A (각 0x4000워드) |
| 진입점 | 0x3F7FF6~0x3F7FF7 | 마지막에 기록 |
| CSM 암호 | 0x3F7FF8~0x3F7FFF | 0xFFFF가 아니면 PC가 거부 (영구 잠금 방지) |

## EEPROM의 AGV TYPE·ID (EEREAD)

- 목적: 업데이트 로그·history.csv에 장치의 AGV TYPE·ID 기록
- 시점: 커널 시작 직후, 플래시 지우기 전 (주소 0~45, 7워드씩 7회)
- 칩: Microwire 93C56/66 x16 (AGV DSP 앱 AGV_Backup.c와 같은 핀·순서)
  - CS=GPIO31 (고 활성), SK=GPIO30, DI=GPIO32 (DSP→EEPROM), DO=GPIO33 (EEPROM→DSP)
  - READ = `1 10 a7..a0` (11비트, MSB 먼저) → SK 16번, 상승 뒤 DO 샘플, 반주기 약 2 µs
  - EWEN·WRITE는 보내지 않음 → EEPROM 내용 변경 없음
- 주소 배치 (DSP 앱 파라미터)
  - 0: 체크섬 = (int16) Σ 주소 1~45
  - 25: AGV_ID (0~99)
  - 26: AGV_TYPE (0~999)
- 판정: 전부 0xFFFF = 빈 EEPROM, 체크섬 불일치·범위 밖 값 = 주의 표시, 업데이트는 계속
- 옛 커널(EEREAD 없음): 상태 2(지원하지 않는 명령) → "AGV TYPE·ID 미확인" 경고 후 계속
