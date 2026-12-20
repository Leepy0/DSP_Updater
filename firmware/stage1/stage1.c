/*
 * DSP Updater 1단 로더 (RAM 0xB800~0xBFFF, ROM SCI 부트로 적재)
 *
 * 1) 워치독 끄기, 출력 안전화
 * 2) ROM 보율로 시작 신호 0xC3
 * 3) PLL(SYSCLK = OSCCLK × DIV / 2), LSPCLK, BRR = 설정 블록 값 (PC가 전송 전에 패치)
 * 4) PING / WRITE / GO / BAUD 처리 → 커널로 점프
 *
 * 초기값 있는 전역 변수를 쓰지 않는다 (c_int00 · cinit 없이 실행).
 */
#include "proto.h"

/* PC가 패치하는 설정 블록. 링커로 0xB800에 고정 (docs/protocol.md) */
#pragma DATA_SECTION(s1cfg, "s1cfg")
volatile const Uint16 s1cfg[5] = {
    0x5331,     /* 매직 'S1' */
    10,         /* PLLCR.DIV: 20 MHz × 10 / 2 = 100 MHz */
    0,          /* LOSPCP: LSPCLK = SYSCLK / 1 */
    108,        /* BRR: 100 MHz / (8 × 115200) − 1 */
    100,        /* SYSCLK MHz (PC가 크리스탈 설정으로 계산): 타이머 기준 (1초 보율 복귀 · 50 ms 바이트 제한) */
};

/* 커널 적재 영역 L0/L1/H0 하단. M0/M1(1단 로더 변수 · 스택)과 1단 로더 자신(0xB800~)은 보호 */
#define RAM_LO   0x008000UL
#define RAM_HI   0x00B7FFUL

static void disable_dog(void)
{
    EALLOW;
    SysCtrlRegs.WDCR = 0x0068;
    EDIS;
}

/* 보드 출력 안전화: 리셋 직후 GPIO는 입력이므로 기본은 그대로 둔다.
 * 리셋 상태에서 위험한 출력이 있으면 여기서 안전 레벨로 고정. */
static void board_safe_outputs(void)
{
}

static void set_pll(Uint16 div)
{
    if (div == 0 || div > 10) return;
    if (SysCtrlRegs.PLLSTS.bit.MCLKSTS == 1) return;    /* 클럭 상실 상태: PLL 건드리지 않음 */
    if (SysCtrlRegs.PLLCR.bit.DIV == div) return;
    EALLOW;
    SysCtrlRegs.PLLSTS.bit.MCLKOFF = 1;
    SysCtrlRegs.PLLCR.bit.DIV = div;
    EDIS;
    while (SysCtrlRegs.PLLSTS.bit.PLLLOCKS != 1) { }
    EALLOW;
    SysCtrlRegs.PLLSTS.bit.MCLKOFF = 0;
    EDIS;
}

static Uint32 rd32(const Uint16 *w)
{
    return (Uint32)w[0] | ((Uint32)w[1] << 16);
}

static Uint16 handle(const Frame *f, Uint16 *resp, Uint16 *after)
{
    Uint32 addr;
    Uint16 i, n;

    switch (f->cmd)
    {
    case CMD_PING:
        resp[0] = ST_OK;
        resp[1] = ROLE_STAGE1;
        resp[2] = 1;    /* 버전 1.1 */
        resp[3] = 1;
        return 4;

    case CMD_WRITE:
        if (f->len < 4) { resp[0] = ST_BAD_LEN; return 1; }
        addr = rd32(&f->w[0]);
        n = (f->len - 4) / 2;
        if (n == 0 || addr < RAM_LO || addr + n - 1 > RAM_HI)
        {
            resp[0] = ST_BAD_ADDR;
            return 1;
        }
        for (i = 0; i < n; i++)
            *(volatile Uint16 *)(addr + i) = f->w[2 + i];
        resp[0] = ST_OK;
        return 1;

    case CMD_GO:
        if (f->len < 4) { resp[0] = ST_BAD_LEN; return 1; }
        g_go_addr = rd32(&f->w[0]);
        *after = AFTER_GO;
        resp[0] = ST_OK;
        return 1;

    default:
        resp[0] = ST_BAD_CMD;
        return 1;
    }
}

void stage1_main(void)
{
    Uint16 div = s1cfg[1], lospcp = s1cfg[2], brr = s1cfg[3], mhz = s1cfg[4];

    DINT;
    disable_dog();
    board_safe_outputs();

    g_go_addr = 0;
    g_new_brr = 0;
    sci_init_fifo();
    timer_init();

    /* 시작 신호 (ROM 보율). 다 나간 뒤 클럭 · 보율 변경 */
    sci_put(0xC3);
    sci_drain();

    set_pll(div);
    EALLOW;
    SysCtrlRegs.LOSPCP.all = lospcp;
    EDIS;
    sci_set_brr(brr);
    sci_init_fifo();

    /* SYSCLK(Hz): PC가 크리스탈 설정으로 계산해 넣은 값. 값이 이상하면 100 MHz로 가정 */
    if (mhz < 5 || mhz > 150) mhz = 100;
    proto_loop(handle, (Uint32)mhz * 1000000UL);
}
