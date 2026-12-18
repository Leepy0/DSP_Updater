/*
 * DSP Updater 1단 로더 링커 명령 (COFF, 대형 메모리 모델)
 * 0xB800 설정 블록 → 진입점 → 코드. 전역은 M0, 스택은 M1(0x400~).
 * 빌드 후: hex2000 stage1.out -boot -sci8 -b -o stage1.bin
 */
-e _s1_entry
-stack 0x200

MEMORY
{
PAGE 0:
    S1CFG   : origin = 0x00B800, length = 0x000010
    S1PROG  : origin = 0x00B810, length = 0x0007F0
PAGE 1:
    M0      : origin = 0x000040, length = 0x0003C0
    M1      : origin = 0x000400, length = 0x000400
}

SECTIONS
{
    .reset      : > M1, PAGE = 1, TYPE = DSECT
    s1cfg     : > S1CFG,  PAGE = 0
    s1entry   : > S1PROG, PAGE = 0
    .text     : > S1PROG, PAGE = 0
    .econst   : > S1PROG, PAGE = 0
    .switch   : > S1PROG, PAGE = 0
    .ebss     : > M0,     PAGE = 1
    dspu_buf  : > M0,     PAGE = 1
    .stack    : > M1,     PAGE = 1
    .cinit    : > S1PROG, PAGE = 0
    .pinit    : > S1PROG, PAGE = 0
}
