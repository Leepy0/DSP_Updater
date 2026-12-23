/*
 * DSP Updater 공통 프로토콜 (docs/protocol.md)
 * C28x: char = 16비트. 통신 바이트는 Uint16의 하위 8비트에 담는다.
 */
#ifndef DSPU_PROTO_H
#define DSPU_PROTO_H

#include "DSP280x_Device.h"

#define CMD_PING    0x01
#define CMD_WRITE   0x02
#define CMD_GO      0x03
#define CMD_BAUD    0x04
#define CMD_ERASE   0x10
#define CMD_PROG    0x11
#define CMD_CRC     0x12
#define CMD_RESET   0x13
#define CMD_EEREAD  0x14    /* 커널: Microwire EEPROM 읽기 */
#define CMD_EEWRITE 0x15    /* 커널: Microwire EEPROM 쓰기 (0~127, 쓴 뒤 다시 읽어 비교) */

#define ST_OK        0
#define ST_BAD_LEN   1
#define ST_BAD_CMD   2
#define ST_BAD_ADDR  3
#define ST_FLASH_ERR 4
#define ST_VERIFY    5

#define ROLE_STAGE1  1
#define ROLE_KERNEL  2

#define MAX_DATA_WORDS   512
#define RESP_MAX         16                         /* handler 응답 바이트 상한 (status 포함) */
#define MAX_PAYLOAD      (4 + 2 * MAX_DATA_WORDS)   /* 바이트 */

/*
 * 커널 전용 (build.sh가 커널을 빌드할 때 정의): 수신 링 버퍼.
 * 플래시에 쓰는 동안 들어오는 다음 블록을 RX 인터럽트가 링에 모음. PC는 응답을 기다리지 않고 최대 4블록을 이어 보냄
 *   처리 중 1블록(g_frame) + 링에 3블록(3 x 1036바이트) < 링 크기
 */
#ifdef DSPU_RX_RING
#define RX_RING_SIZE     4096                       /* 2의 거듭제곱, 바이트당 1워드 (kernel.cmd rx_ring) */
#define RESP_KEEP        8                          /* 보관하는 최근 응답 수: 재전송된 seq를 다시 실행하지 않게, PC 창(4)보다 커야 함 */
#else
#define RESP_KEEP        1
#endif

/* 받은 프레임: payload는 2바이트씩 워드로 묶어 둠 (하위 바이트 먼저) */
typedef struct {
    Uint16 cmd;
    Uint16 seq;
    Uint16 len;                          /* payload 바이트 수 (짝수) */
    Uint16 w[MAX_PAYLOAD / 2];
} Frame;

/* 장치별 명령 처리. resp[0] = status, 이어서 응답 바이트(최대 RESP_MAX). 응답 바이트 수를 돌려줌.
 * *after = 응답을 다 보낸 뒤 할 일 (AFTER_*) */
#define AFTER_NONE  0
#define AFTER_GO    1
#define AFTER_BAUD  2
#define AFTER_RESET 3
typedef Uint16 (*Handler)(const Frame *f, Uint16 *resp, Uint16 *after);

/* SCI-A (폴링, FIFO) */
void   sci_init_fifo(void);
void   sci_put(Uint16 b);
void   sci_drain(void);
int    sci_get(Uint32 timeout_cycles);      /* -1 = 시간 초과 */
#ifdef DSPU_RX_RING
void   sci_pump(void);                      /* RX FIFO → 링. 인터럽트가 꺼진 상태(또는 ISR 안)에서만 부름 */
#endif
void   sci_set_brr(Uint16 brr);
Uint16 sci_get_brr(void);

/* CPU 타이머 0: SYSCLK 사이클 단위 자유 실행 카운터 */
void   timer_init(void);
Uint32 timer_now(void);                     /* 감소 카운터 → 경과 = start - now */

/* CRC */
Uint16 crc16_byte(Uint16 crc, Uint16 b);
Uint32 crc32_words(const Uint16 *p, Uint32 n, Uint32 crc);   /* crc 초기값 0xFFFFFFFF, 끝에 ~ */

/* 프레임 루프 (돌아오지 않음). go_addr는 AFTER_GO일 때 점프할 주소를 handler가 채움 */
extern Uint32 g_go_addr;
extern Uint16 g_new_brr;
void proto_loop(Handler h, Uint32 sysclk_hz);

#endif
