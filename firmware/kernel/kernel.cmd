/*
 * DSP Updater 플래시 커널 링커 명령 (COFF, 대형 메모리 모델, --rom_model)
 * 적재 영역 0x8000~0xA7FF. 0xA800~0xB7FF는 수신 링(적재하지 않음), 0xB800~은 1단 로더가 실행 중.
 * 빌드 후: hex2000 kernel.out -boot -sci8 -b -o kernel.bin
 */
-stack 0x300

MEMORY
{
PAGE 0:
    KCFG    : origin = 0x008000, length = 0x000010
    KPROG   : origin = 0x008010, length = 0x0027F0
PAGE 1:
    M0      : origin = 0x000040, length = 0x0003C0
    M1      : origin = 0x000400, length = 0x000400
    RXRING  : origin = 0x00A800, length = 0x001000
}

SECTIONS
{
    .reset      : > M1, PAGE = 1, TYPE = DSECT
    kcfg        : > KCFG,  PAGE = 0
    .text       : > KPROG, PAGE = 0
    Flash28_API : > KPROG, PAGE = 0
    .cinit      : > KPROG, PAGE = 0
    .pinit      : > KPROG, PAGE = 0
    .econst     : > KPROG, PAGE = 0
    .switch     : > KPROG, PAGE = 0
    dspu_buf    : > M0,    PAGE = 1
    rx_ring     : > RXRING, PAGE = 1
    .ebss       : > M0,    PAGE = 1
    .esysmem    : > M1,    PAGE = 1
    .stack      : > M1,    PAGE = 1
}
