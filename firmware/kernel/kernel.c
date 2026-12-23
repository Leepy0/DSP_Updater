/*
 * DSP Updater 플래시 커널 (RAM 0x8000~0xA7FF, 수신 링 0xA800~0xB7FF, 1단 로더가 적재)
 *
 * PING / BAUD / ERASE / PROG / CRC / RESET / EEREAD / EEWRITE (docs/protocol.md).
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
static Uint32 g_khz;

/*
 * Microwire EEPROM (93C56/66 x16). 핀·순서는 AGV DSP 앱(AGV_Backup.c)과 같음
 * CS=GPIO31(고 활성) SK=GPIO30 DI=GPIO32(DSP→EEPROM) DO=GPIO33(EEPROM→DSP)
 * READ = 1 10 a7..a0 (11비트, MSB 먼저, SK 상승 에지 래치) → SK 16번, 상승 뒤 DO 샘플
 * WRITE = 1 01 a7..a0 + 16비트, CS를 내리면 칩이 쓰기 시작. 앞뒤로 EWEN(쓰기 허용)·EWDS(쓰기 금지)
 * EEWRITE 명령이 올 때만 쓰고, 그 밖에는 EEPROM 내용을 바꾸지 않음
 */
#define EE_MAX_WORDS 7
#define EE_WR_END    128        /* 쓰기는 0~127만: 앱이 쓰는 범위, 128워드 칩에서 주소가 겹치지 않게 */
#define EE_OP_EWEN   0x4C0
#define EE_OP_EWDS   0x400
#define EE_OP_WRITE  0x500
#define EE_OP_READ   0x600
#if (1 + 2 * EE_MAX_WORDS) > RESP_MAX
#error "EEREAD 응답이 RESP_MAX를 넘음 (PC DeviceClient.EeMaxWords와 함께 바꿀 것)"
#endif

static void ee_delay(void)                  /* 약 2 µs */
{
    Uint32 start = timer_now();
    Uint32 n = g_khz / 500UL;
    while ((Uint32)(start - timer_now()) < n) { }
}

static void ee_cs(Uint16 v) { if (v) GpioDataRegs.GPASET.bit.GPIO31 = 1; else GpioDataRegs.GPACLEAR.bit.GPIO31 = 1; }
static void ee_sk(Uint16 v) { if (v) GpioDataRegs.GPASET.bit.GPIO30 = 1; else GpioDataRegs.GPACLEAR.bit.GPIO30 = 1; }
static void ee_di(Uint16 v) { if (v) GpioDataRegs.GPBSET.bit.GPIO32 = 1; else GpioDataRegs.GPBCLEAR.bit.GPIO32 = 1; }

static void ee_init(void)
{
    EALLOW;
    GpioCtrlRegs.GPAMUX2.bit.GPIO30 = 0;
    GpioCtrlRegs.GPAMUX2.bit.GPIO31 = 0;
    GpioCtrlRegs.GPBMUX1.bit.GPIO32 = 0;
    GpioCtrlRegs.GPBMUX1.bit.GPIO33 = 0;
    EDIS;
    GpioDataRegs.GPACLEAR.bit.GPIO31 = 1;   /* 출력으로 바꾸기 전에 래치를 저로 */
    GpioDataRegs.GPACLEAR.bit.GPIO30 = 1;
    GpioDataRegs.GPBCLEAR.bit.GPIO32 = 1;
    EALLOW;
    GpioCtrlRegs.GPADIR.bit.GPIO30 = 1;
    GpioCtrlRegs.GPADIR.bit.GPIO31 = 1;
    GpioCtrlRegs.GPBDIR.bit.GPIO32 = 1;
    GpioCtrlRegs.GPBDIR.bit.GPIO33 = 0;
    EDIS;
}

static void ee_begin(void)                  /* 앞 더미 클록 (앱과 같음) */
{
    ee_cs(1); ee_delay(); ee_sk(1); ee_delay(); ee_sk(0); ee_delay();
}

static void ee_shift(Uint16 v, Uint16 bits)
{
    Uint16 i;
    for (i = 0; i < bits; i++)
    {
        ee_di((v >> (bits - 1 - i)) & 1);
        ee_sk(0); ee_delay(); ee_sk(1); ee_delay();
    }
    ee_di(0); ee_sk(0); ee_delay();
}

static Uint16 ee_read(Uint16 addr)
{
    Uint16 i, d = 0;

    ee_begin();
    ee_shift(EE_OP_READ | (addr & 0xFF), 11);
    for (i = 0; i < 16; i++)
    {
        ee_sk(1); ee_delay();
        d = (d << 1) | GpioDataRegs.GPBDAT.bit.GPIO33;
        ee_sk(0); ee_delay();
    }
    ee_sk(1); ee_delay(); ee_sk(0); ee_delay();
    ee_cs(0); ee_delay(); ee_sk(1); ee_delay(); ee_sk(0); ee_delay();
    return d;
}

static void ee_op(Uint16 op)                /* EWEN · EWDS */
{
    ee_begin();
    ee_shift(op, 11);
    ee_sk(1); ee_delay(); ee_sk(0); ee_delay();
    ee_cs(0); ee_delay();
}

/* 한 워드 쓰기. 같은 값이면 쓰지 않음(수명). 1 = 다시 읽은 값이 같음 */
static Uint16 ee_write(Uint16 addr, Uint16 v)
{
    Uint32 start;

    if (ee_read(addr) == v) return 1;
    ee_op(EE_OP_EWEN);
    ee_begin();
    ee_shift(EE_OP_WRITE | (addr & 0xFF), 11);
    ee_shift(v, 16);
    ee_cs(0);
    start = timer_now();                    /* 칩 쓰기 시간: 앱은 5 ms, 여기서는 10 ms */
    while ((Uint32)(start - timer_now()) < g_khz * 10UL) { }
    ee_op(EE_OP_EWDS);
    return ee_read(addr) == v;
}

/*
 * 쓰는 동안 다음 블록 받기: Flash_Program을 부르는 동안에만 SCI-A RX 인터럽트를 켬.
 * Flash API는 펄스 동안 인터럽트를 막았다가 펄스 사이에 다시 켜므로, 그 사이 들어온 바이트는 RX FIFO(16바이트)가 잡아 둠.
 * 지우기(펄스마다 3~4 ms 차단)에는 쓰지 않음. ISR · 링 · 벡터는 모두 RAM (쓰는 중 플래시를 읽을 수 없음)
 */
#define PIE_GROUP9   0x0100     /* SCIRXINTA = INT9.1 */

interrupt void rx_isr(void)
{
    sci_pump();
    SciaRegs.SCIFFRX.bit.RXFFINTCLR = 1;
    PieCtrlRegs.PIEACK.all = PIE_GROUP9;
}

static void rx_irq_init(void)
{
    DINT;
    IER = 0x0000;
    IFR = 0x0000;
    EALLOW;
    PieVectTable.SCIRXINTA = &rx_isr;
    EDIS;
    PieCtrlRegs.PIECTRL.bit.ENPIE = 1;      /* 벡터를 RAM(PieVectTable)에서 읽음 */
    PieCtrlRegs.PIEIER9.all = 0x0001;       /* 이 그룹에서 INT9.1만 */
    SciaRegs.SCIFFRX.all = 0x2064;          /* FIFO 동작, 플래그 지움, 인터럽트 켬, 4바이트마다 */
    IER = PIE_GROUP9;
}

static Uint16 program_rx(Uint16 *dst, Uint16 *src, Uint32 n)
{
    Uint16 st;
    sci_pump();                             /* FIFO를 비운 뒤 플래그를 지워야 다음 4바이트에서 다시 걸림 */
    SciaRegs.SCIFFRX.bit.RXFFINTCLR = 1;
    PieCtrlRegs.PIEACK.all = PIE_GROUP9;
    EINT;
    st = Flash_Program(dst, src, n, &g_fst);
    DINT;
    return st;
}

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
        resp[2] = 1;            /* 커널 v1.3: 1.2부터 쓰는 동안 수신 (PC가 여러 블록을 이어 보냄), 1.3부터 EEWRITE */
        resp[3] = 3;
        st = Flash_APIVersionHex();     /* 0x0302: 기록용 */
        resp[4] = st & 0xFF;
        resp[5] = st >> 8;
        return 6;

    case CMD_ERASE:
        if (f->len < 2) { resp[0] = ST_BAD_LEN; return 1; }
        mask = f->w[0] & 0x000F;
        if (mask == 0) { resp[0] = ST_BAD_ADDR; return 1; }
        if (!g_csm_ok && !(g_csm_ok = csm_unlock())) return flash_result(resp, ST_FLASH_ERR, ST_CSM_LOCKED);
        st = Flash_Erase(mask, &g_fst);
        if (st != STATUS_SUCCESS)
        {
            /* 지우기 실패(과소거 · compaction 실패 등): 소거 복구 후 한 번 더 */
            Flash_DepRecover();
            st = Flash_Erase(mask, &g_fst);
        }
        return flash_result(resp, st == STATUS_SUCCESS ? ST_OK : ST_FLASH_ERR, st);

    case CMD_PROG:
        if (f->len < 6) { resp[0] = ST_BAD_LEN; return 1; }
        addr = rd32(&f->w[0]);
        n = (f->len - 4) / 2;
        data = (Uint16 *)&f->w[2];
        if (n == 0 || addr < FLASH_START || addr > FLASH_END || n - 1 > FLASH_END - addr) { resp[0] = ST_BAD_ADDR; return 1; }
        /* CSM 암호 영역에 0x0000 금지 (영구 잠금) */
        for (i = 0; i < n; i++)
            if (addr + i >= CSM_PWL && data[i] != 0xFFFF) { resp[0] = ST_BAD_ADDR; return 1; }
        if (!g_csm_ok && !(g_csm_ok = csm_unlock())) return flash_result(resp, ST_FLASH_ERR, ST_CSM_LOCKED);
        st = program_rx((Uint16 *)addr, data, n);
        if (st != STATUS_SUCCESS) return flash_result(resp, ST_FLASH_ERR, st);
        for (i = 0; i < n; i++)
            if (*(volatile Uint16 *)(addr + i) != data[i]) return flash_result(resp, ST_VERIFY, 0);
        return flash_result(resp, ST_OK, 0);

    case CMD_CRC:
        if (f->len < 8) { resp[0] = ST_BAD_LEN; return 1; }
        addr = rd32(&f->w[0]);
        count = rd32(&f->w[2]);
        /* addr + count 덧셈 넘침이 없게 남은 길이와 비교 */
        if (count == 0 || addr < FLASH_START || addr > FLASH_END || count > FLASH_END - addr + 1) { resp[0] = ST_BAD_ADDR; return 1; }
        /* 지우기 전 비교에도 쓰므로 먼저 CSM 해제 (잠겨 있으면 읽은 값이 0이라 CRC가 달라지고, 이어지는 ERASE가 잠김을 알림) */
        if (!g_csm_ok) g_csm_ok = csm_unlock();
        crc = ~crc32_words((const Uint16 *)addr, count, 0xFFFFFFFFUL);
        resp[0] = ST_OK;
        resp[1] = crc & 0xFF;
        resp[2] = (crc >> 8) & 0xFF;
        resp[3] = (crc >> 16) & 0xFF;
        resp[4] = (crc >> 24) & 0xFF;
        return 5;

    case CMD_EEREAD:
        if (f->len < 4) { resp[0] = ST_BAD_LEN; return 1; }
        addr = f->w[0];
        n = f->w[1];
        if (n == 0 || n > EE_MAX_WORDS || addr + n > 256) { resp[0] = ST_BAD_ADDR; return 1; }
        ee_init();
        resp[0] = ST_OK;
        for (i = 0; i < n; i++)
        {
            st = ee_read((Uint16)addr + i);
            resp[1 + 2 * i] = st & 0xFF;
            resp[2 + 2 * i] = st >> 8;
        }
        return 1 + 2 * n;

    case CMD_EEWRITE:
        if (f->len < 6) { resp[0] = ST_BAD_LEN; return 1; }
        addr = f->w[0];
        n = f->w[1];
        if (n == 0 || n > EE_MAX_WORDS || addr >= EE_WR_END || addr + n > EE_WR_END) { resp[0] = ST_BAD_ADDR; return 1; }
        if (f->len < 4 + 2 * n) { resp[0] = ST_BAD_LEN; return 1; }
        ee_init();
        for (i = 0; i < n; i++)
            if (!ee_write((Uint16)addr + i, f->w[2 + i])) return flash_result(resp, ST_VERIFY, (Uint16)addr + i);
        resp[0] = ST_OK;
        return 1;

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
    g_khz = khz;

    /* Flash API 스케일 계수 = 1048576 × 200 / CPU_RATE(ns) = 1048576 × MHz / 5 */
    Flash_CPUScaleFactor = (Uint32)(((unsigned long long)1048576UL * khz) / 5000UL);
    Flash_CallbackPtr = 0;

    g_csm_ok = 0;
    timer_init();
    sci_init_fifo();        /* 보율은 1단 로더가 맞춘 그대로 */
    rx_irq_init();
    proto_loop(handle, khz * 1000UL);
}
