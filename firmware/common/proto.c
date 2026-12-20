/*
 * DSP Updater 공통: SCI-A 폴링, 타이머, CRC, 프레임 루프 (docs/protocol.md)
 * 1단 로더와 플래시 커널이 함께 쓴다. 인터럽트는 쓰지 않는다.
 */
#include "proto.h"

#pragma DATA_SECTION(g_frame, "dspu_buf")
static Frame g_frame;
Uint32 g_go_addr;
Uint16 g_new_brr;

/* ───────────── 타이머 ───────────── */

void timer_init(void)
{
    CpuTimer0Regs.TCR.bit.TSS = 1;
    CpuTimer0Regs.PRD.all = 0xFFFFFFFFUL;
    CpuTimer0Regs.TPR.all = 0;
    CpuTimer0Regs.TPRH.all = 0;
    CpuTimer0Regs.TCR.bit.TRB = 1;
    CpuTimer0Regs.TCR.bit.TIE = 0;
    CpuTimer0Regs.TCR.bit.TSS = 0;
}

Uint32 timer_now(void)
{
    return CpuTimer0Regs.TIM.all;
}

/* ───────────── SCI-A ───────────── */

void sci_init_fifo(void)
{
    /* ROM이 설정한 8N1 · 핀 · BRR은 그대로 두고 FIFO만 켠다. 자동 보율(CDC)은 끔 */
    SciaRegs.SCIFFCT.all = 0x0000;
    SciaRegs.SCIFFTX.all = 0xE040;          /* SCIRST, FIFO 사용, TX FIFO 리셋 해제 */
    SciaRegs.SCIFFRX.all = 0x0041;          /* RX FIFO 리셋 */
    SciaRegs.SCIFFRX.all = 0x6041;          /* 리셋 해제, 오버플로 플래그 지움 */
}

void sci_put(Uint16 b)
{
    while (SciaRegs.SCIFFTX.bit.TXFFST >= 15) { }
    SciaRegs.SCITXBUF = b & 0xFF;
}

void sci_drain(void)
{
    while (SciaRegs.SCIFFTX.bit.TXFFST != 0) { }
    while (SciaRegs.SCICTL2.bit.TXEMPTY == 0) { }
}

static void sci_recover(void)
{
    /* 프레이밍 · 오버런 오류: SCI 소프트 리셋, RX FIFO 비움 */
    SciaRegs.SCICTL1.bit.SWRESET = 0;
    SciaRegs.SCICTL1.bit.SWRESET = 1;
    SciaRegs.SCIFFRX.bit.RXFIFORESET = 0;
    SciaRegs.SCIFFRX.bit.RXFIFORESET = 1;
    SciaRegs.SCIFFRX.bit.RXFFOVRCLR = 1;
}

int sci_get(Uint32 timeout_cycles)
{
    Uint32 start = timer_now();
    for (;;)
    {
        if (SciaRegs.SCIRXST.bit.RXERROR || SciaRegs.SCIFFRX.bit.RXFFOVF)
            sci_recover();
        if (SciaRegs.SCIFFRX.bit.RXFFST != 0)
            return (int)(SciaRegs.SCIRXBUF.all & 0xFF);
        if (timeout_cycles != 0 && (Uint32)(start - timer_now()) > timeout_cycles)
            return -1;
    }
}

void sci_set_brr(Uint16 brr)
{
    SciaRegs.SCIHBAUD = (brr >> 8) & 0xFF;
    SciaRegs.SCILBAUD = brr & 0xFF;
}

Uint16 sci_get_brr(void)
{
    return ((SciaRegs.SCIHBAUD & 0xFF) << 8) | (SciaRegs.SCILBAUD & 0xFF);
}

/* ───────────── CRC ───────────── */

Uint16 crc16_byte(Uint16 crc, Uint16 b)
{
    Uint16 i;
    crc ^= (b & 0xFF) << 8;
    for (i = 0; i < 8; i++)
        crc = (crc & 0x8000) ? (Uint16)((crc << 1) ^ 0x1021) : (Uint16)(crc << 1);
    return crc;
}

static Uint32 crc32_byte(Uint32 c, Uint16 b)
{
    Uint16 k;
    c ^= (b & 0xFF);
    for (k = 0; k < 8; k++)
        c = (c & 1) ? (0xEDB88320UL ^ (c >> 1)) : (c >> 1);
    return c;
}

Uint32 crc32_words(const Uint16 *p, Uint32 n, Uint32 crc)
{
    Uint32 i;
    for (i = 0; i < n; i++)
    {
        Uint16 w = p[i];
        crc = crc32_byte(crc, w & 0xFF);
        crc = crc32_byte(crc, w >> 8);
    }
    return crc;
}

/* ───────────── 프레임 ───────────── */

/* 1 = 정상 프레임, 0 = 시간 초과 · 깨진 프레임 */
static int rx_frame(Frame *f, Uint32 first_timeout, Uint32 byte_timeout)
{
    int b, prev = -1;
    Uint16 i, crc, lo = 0;
    Uint16 h[4];
    Uint32 start = timer_now();

    for (;;)
    {
        b = sci_get(first_timeout);
        if (b < 0) return 0;
        /* 다른 보율의 잡음이 계속 들어와도 제한 시간에는 돌아감 */
        if (first_timeout != 0 && (Uint32)(start - timer_now()) > first_timeout) return 0;
        if (prev == 0xA5 && b == 0x5A) break;
        prev = b;
    }
    crc = 0xFFFF;
    for (i = 0; i < 4; i++)
    {
        b = sci_get(byte_timeout);
        if (b < 0) return 0;
        h[i] = (Uint16)b;
        crc = crc16_byte(crc, h[i]);
    }
    f->cmd = h[0];
    f->seq = h[1];
    f->len = h[2] | (h[3] << 8);
    if (f->len > MAX_PAYLOAD || (f->len & 1)) return 0;
    for (i = 0; i < f->len; i++)
    {
        b = sci_get(byte_timeout);
        if (b < 0) return 0;
        crc = crc16_byte(crc, (Uint16)b);
        if ((i & 1) == 0) lo = (Uint16)b;
        else f->w[i >> 1] = lo | ((Uint16)b << 8);
    }
    b = sci_get(byte_timeout);
    if (b < 0) return 0;
    lo = (Uint16)b;
    b = sci_get(byte_timeout);
    if (b < 0) return 0;
    return crc == (lo | ((Uint16)b << 8));
}

static void tx_response(const Uint16 *bytes, Uint16 n)
{
    Uint16 i;
    for (i = 0; i < n; i++) sci_put(bytes[i]);
}

/* 응답 프레임 바이트를 out에 만든다 (재전송용으로 보관) */
static Uint16 build_response(Uint16 cmd, Uint16 seq, const Uint16 *payload, Uint16 n, Uint16 *out)
{
    Uint16 i, k = 0, crc = 0xFFFF;
    out[k++] = 0x5A;
    out[k++] = 0xA5;
    out[k++] = (cmd | 0x80) & 0xFF;
    out[k++] = seq & 0xFF;
    out[k++] = n & 0xFF;
    out[k++] = (n >> 8) & 0xFF;
    for (i = 0; i < n; i++) out[k++] = payload[i] & 0xFF;
    for (i = 2; i < k; i++) crc = crc16_byte(crc, out[i]);
    out[k++] = crc & 0xFF;
    out[k++] = crc >> 8;
    return k;
}

static void watchdog_reset(void)
{
    EALLOW;
    SysCtrlRegs.WDCR = 0x0028;      /* 워치독 켬 */
    SysCtrlRegs.WDCR = 0x0000;      /* WDCHK ≠ 101 → 즉시 리셋 */
    EDIS;
    for (;;) { }
}

void proto_loop(Handler h, Uint32 sysclk_hz)
{
    Uint16 resp[RESP_MAX], out[RESP_MAX + 8], out_len = 0;
    Uint16 n, after, last_seq = 0xFFFF, probation = 0, old_brr = 0;
    Uint32 prob_start = 0;
    Uint32 byte_timeout = sysclk_hz / 20;       /* 50 ms */

    for (;;)
    {
        int ok = rx_frame(&g_frame, probation ? sysclk_hz / 10 : 0, byte_timeout);

        /* BAUD 뒤 1초 안에 새 보율로 정상 프레임이 없으면 이전 보율로 복귀 */
        if (probation && (Uint32)(prob_start - timer_now()) > sysclk_hz)
        {
            sci_set_brr(old_brr);
            probation = 0;
        }
        if (!ok) continue;
        probation = 0;

        /* 같은 seq 재전송: 실행하지 않고 보관한 응답만 (PING · BAUD는 다시 실행) */
        if (g_frame.seq == last_seq && g_frame.cmd != CMD_PING && g_frame.cmd != CMD_BAUD && out_len != 0)
        {
            tx_response(out, out_len);
            continue;
        }

        after = AFTER_NONE;
        if (g_frame.cmd == CMD_BAUD)
        {
            if (g_frame.len < 2) { resp[0] = ST_BAD_LEN; n = 1; }
            else
            {
                g_new_brr = g_frame.w[0];
                resp[0] = ST_OK;
                n = 1;
                after = AFTER_BAUD;
            }
        }
        else
        {
            n = h(&g_frame, resp, &after);
        }

        out_len = build_response(g_frame.cmd, g_frame.seq, resp, n, out);
        last_seq = g_frame.seq;
        tx_response(out, out_len);

        switch (after)
        {
        case AFTER_GO:
            sci_drain();
            ((void (*)(void))g_go_addr)();
            break;
        case AFTER_BAUD:
            sci_drain();
            old_brr = sci_get_brr();
            sci_set_brr(g_new_brr);
            probation = 1;
            prob_start = timer_now();
            break;
        case AFTER_RESET:
            sci_drain();
            watchdog_reset();
            break;
        default:
            break;
        }
    }
}
