/*
 * DSP Updater 플래시 커널 (RAM 0x8000~0xB7FF, 1단 로더가 적재)
 *
 * PING / BAUD / ERASE / PROG / CRC / RESET (docs/protocol.md).
 * TI F280x Flash API (SPRC193, Flash2808 라이브러리)를 RAM에서 실행한다.
 */
#include "proto.h"
#include "Flash280x_API_Library.h"

/* PC가 패치하는 설정 블록 (0x8000): 매직 'K1', 실제 SYSCLK kHz (Flash API 스케일 계수용) */
#pragma DATA_SECTION(kcfg, "kcfg")
volatile const Uint16 kcfg[3] = { 0x4B31, 0x86A0, 0x0001 };   /* 100000 kHz */

#define FLASH_START  0x3E8000UL
#define FLASH_END    0x3F7FFFUL
#define CSM_PWL      0x3F7FF8UL

#define ST_CSM_LOCKED 0xC5      /* ERASE/PROG 응답의 Flash 상태 자리에 넣는 값 */

/* Flash API가 참조하는 전역 (라이브러리는 extern으로만 선언) */
Uint32 Flash_CPUScaleFactor;
void (*Flash_CallbackPtr)(void);

static FLASH_ST g_fst;
static Uint16 g_csm_ok;

static void disable_dog(void)
{
    EALLOW;
    SysCtrlRegs.WDCR = 0x0068;
    EDIS;
}

/* CSM 암호가 0xFFFF면 PWL 더미 읽기 + KEY 0xFFFF로 해제됨. 이 장비는 CSM을 쓰지 않음 */
static Uint16 csm_unlock(void)
{
    volatile Uint16 tmp;
    Uint16 i;
    for (i = 0; i < 8; i++) tmp = *(volatile Uint16 *)(CSM_PWL + i);
    (void)tmp;
    EALLOW;
    CsmRegs.KEY0 = 0xFFFF; CsmRegs.KEY1 = 0xFFFF; CsmRegs.KEY2 = 0xFFFF; CsmRegs.KEY3 = 0xFFFF;
    CsmRegs.KEY4 = 0xFFFF; CsmRegs.KEY5 = 0xFFFF; CsmRegs.KEY6 = 0xFFFF; CsmRegs.KEY7 = 0xFFFF;
    EDIS;
    return CsmRegs.CSMSCR.bit.SECURE == 0;
}

static Uint32 rd32(const Uint16 *w)
{
    return (Uint32)w[0] | ((Uint32)w[1] << 16);
}

static Uint16 flash_result(Uint16 *resp, Uint16 st, Uint16 code)
{
    resp[0] = st;
    resp[1] = code & 0xFF;
    resp[2] = code >> 8;
    return 3;
}

static Uint16 handle(const Frame *f, Uint16 *resp, Uint16 *after)
{
    Uint32 addr, count, crc;
    Uint16 i, n, mask, st;
    Uint16 *data;

    switch (f->cmd)
    {
    case CMD_PING:
        resp[0] = ST_OK;
        resp[1] = ROLE_KERNEL;
        resp[2] = 1;
        resp[3] = 0;
        return 4;

    case CMD_ERASE:
        if (f->len < 2) { resp[0] = ST_BAD_LEN; return 1; }
        mask = f->w[0] & 0x000F;
        if (mask == 0) { resp[0] = ST_BAD_ADDR; return 1; }
        if (!g_csm_ok && !(g_csm_ok = csm_unlock())) return flash_result(resp, ST_FLASH_ERR, ST_CSM_LOCKED);
        st = Flash_Erase(mask, &g_fst);
        return flash_result(resp, st == STATUS_SUCCESS ? ST_OK : ST_FLASH_ERR, st);

    case CMD_PROG:
        if (f->len < 6) { resp[0] = ST_BAD_LEN; return 1; }
        addr = rd32(&f->w[0]);
        n = (f->len - 4) / 2;
        data = (Uint16 *)&f->w[2];
        if (addr < FLASH_START || addr + n - 1 > FLASH_END) { resp[0] = ST_BAD_ADDR; return 1; }
        /* CSM 암호 영역에 0x0000 금지 (영구 잠금) */
        for (i = 0; i < n; i++)
            if (addr + i >= CSM_PWL && data[i] != 0xFFFF) { resp[0] = ST_BAD_ADDR; return 1; }
        if (!g_csm_ok && !(g_csm_ok = csm_unlock())) return flash_result(resp, ST_FLASH_ERR, ST_CSM_LOCKED);
        st = Flash_Program((Uint16 *)addr, data, n, &g_fst);
        if (st != STATUS_SUCCESS) return flash_result(resp, ST_FLASH_ERR, st);
        for (i = 0; i < n; i++)
            if (*(volatile Uint16 *)(addr + i) != data[i]) return flash_result(resp, ST_VERIFY, 0);
        return flash_result(resp, ST_OK, 0);

    case CMD_CRC:
        if (f->len < 8) { resp[0] = ST_BAD_LEN; return 1; }
        addr = rd32(&f->w[0]);
        count = rd32(&f->w[2]);
        if (count == 0 || addr < FLASH_START || addr + count - 1 > FLASH_END) { resp[0] = ST_BAD_ADDR; return 1; }
        crc = ~crc32_words((const Uint16 *)addr, count, 0xFFFFFFFFUL);
        resp[0] = ST_OK;
        resp[1] = crc & 0xFF;
        resp[2] = (crc >> 8) & 0xFF;
        resp[3] = (crc >> 16) & 0xFF;
        resp[4] = (crc >> 24) & 0xFF;
        return 5;

    case CMD_RESET:
        *after = AFTER_RESET;
        resp[0] = ST_OK;
        return 1;

    default:
        resp[0] = ST_BAD_CMD;
        return 1;
    }
}

void main(void)
{
    Uint32 khz = 100000UL;

    DINT;
    disable_dog();
    if (kcfg[0] == 0x4B31) khz = (Uint32)kcfg[1] | ((Uint32)kcfg[2] << 16);

    /* Flash API 스케일 계수 = 1048576 × 200 / CPU_RATE(ns) = 1048576 × MHz / 5 */
    Flash_CPUScaleFactor = (Uint32)(((unsigned long long)1048576UL * khz) / 5000UL);
    Flash_CallbackPtr = 0;

    g_csm_ok = 0;
    timer_init();
    sci_init_fifo();        /* 보율은 1단 로더가 맞춘 그대로 */
    proto_loop(handle, khz * 1000UL);
}
