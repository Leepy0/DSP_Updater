/*
 * 커널의 EEPROM 함수(kernel.c의 ee_*)를 PC에서 가상 93C66(x16)에 연결해 실행하는 시험.
 * 칩은 SK 상승 에지에서 DI를 받고, 쓰기 허용(EWEN) 전의 WRITE와 쓰는 중(5 ms)의 명령은 무시함
 */
#include <stdio.h>
#include "DSP280x_Device.h"

static Uint32 t = 0xFFFFFFFFu;                          /* 감소 카운터, 100 MHz */
static Uint16 mem[256];
static int cs, sk, di, dout = 1, nbits, wen, ignored, writes;
static uint32_t sh, op;
static uint64_t cyc, busy_until;

Uint32 timer_now(void) { t -= 20; cyc += 20; return t; }

static void pin(int n, int v)
{
    if (n == 32) { di = v; return; }
    if (n == 31)
    {
        if (cs && !v && nbits == 27 && (op >> 8) == 5)      /* WRITE: CS 하강에서 시작 */
        {
            if (wen) { mem[op & 0xFF] = (Uint16)sh; writes++; busy_until = cyc + 500000; } else ignored++;
        }
        if (!cs && v) { nbits = 0; sh = op = 0; }
        cs = v;
        return;
    }
    if (v && !sk && cs)
    {
        if (cyc < busy_until) ignored++;
        else if (nbits == 0 && !di) { }                     /* 시작 비트 전의 0은 무시 */
        else
        {
            sh = (sh << 1) | (uint32_t)di;
            nbits++;
            if (nbits == 11)
            {
                op = sh; sh = 0;
                if ((op & 0x7C0) == 0x4C0) wen = 1; else if ((op & 0x7C0) == 0x400) wen = 0;    /* 뒤에 더 오는 클록은 무시 */
            }
            else if (nbits > 11 && (op >> 8) == 6) dout = nbits <= 27 ? (mem[op & 0xFF] >> (27 - nbits)) & 1 : 1;
        }
    }
    sk = v;
}
#include "ee_part.h"

int main(void)
{
    int i, bad = 0;
    g_khz = 100000;
    for (i = 0; i < 256; i++) mem[i] = (Uint16)(i * 257 + 3);
    for (i = 0; i < 256; i++) if (ee_read((Uint16)i) != mem[i]) bad++;
    if (writes) bad++;
    for (i = 0; i < 128; i++)
    {
        Uint16 v = (Uint16)(i * 40503u + 7);
        if (!ee_write((Uint16)i, v) || mem[i] != v) bad++;
        if (wen) bad++;                                     /* 쓰고 나면 쓰기 금지로 돌아감 */
    }
    for (i = 128; i < 256; i++) if (mem[i] != (Uint16)(i * 257 + 3)) bad++;     /* 다른 칸은 그대로 */
    i = writes;
    if (!ee_write(5, mem[5]) || writes != i) bad++;         /* 같은 값은 쓰지 않음 */
    if (ignored) bad++;                                     /* 쓰는 중에 보낸 명령 없음 */
    printf("EEPROM: 읽기 256, 쓰기 %d, 오류 %d\n", writes, bad);
    return bad != 0;
}
