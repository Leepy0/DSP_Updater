/*
 * 펌웨어 프레임 계층(firmware/common/proto.c)을 PC에서 실행하는 시험 하니스.
 * 표준 입력 = PC가 보낸 바이트, 표준 출력 = 장치가 보낸 바이트(16진수). 입력이 끝나면 멈춤.
 * 핸들러: PING = 커널과 같은 6바이트 응답, 그 밖 = status 0 + payload 첫 바이트 + 핸들러 호출 횟수
 */
#include <stdio.h>
#include <string.h>
#include <setjmp.h>
#include "proto.h"

static unsigned char in[65536];
static int nin, pin, calls;
static jmp_buf jb;
static Uint32 t = 0xFFFFFFFFu;

int mock_rx_avail(void) { if (pin >= nin) longjmp(jb, 1); return 1; }
int mock_rx_pop(void) { return in[pin++]; }
void mock_tx(int b) { printf("%02X", b & 0xFF); }
Uint32 mock_timer(void) { return t -= 10; }
void mock_go(void) {}
void mock_reset(void) {}

static Uint16 h(const Frame *f, Uint16 *resp, Uint16 *after)
{
    (void)after;
    calls++;
    resp[0] = 0;
    if (f->cmd == CMD_PING) { resp[1] = ROLE_KERNEL; resp[2] = 1; resp[3] = 1; resp[4] = 0x02; resp[5] = 0x03; return 6; }
    resp[1] = f->len ? (f->w[0] & 0xFF) : 0;
    resp[2] = (Uint16)calls;
    return 3;
}

int main(int argc, char **argv)
{
    if (argc > 1 && strcmp(argv[1], "crc") == 0)
    {
        Uint16 c = 0xFFFF, w[4], big[1000];
        const char *s = "123456789", *q = "12345678";
        int i;
        for (i = 0; s[i]; i++) c = crc16_byte(c, (Uint16)s[i]);
        printf("crc16 %04X\n", c);
        for (i = 0; i < 4; i++) w[i] = (Uint16)(q[2 * i] | (q[2 * i + 1] << 8));
        printf("crc32 %08X\n", (unsigned)~crc32_words(w, 4, 0xFFFFFFFFu));
        for (i = 0; i < 1000; i++) big[i] = (Uint16)(i * 40503u);
        printf("crc32big %08X\n", (unsigned)~crc32_words(big, 1000, 0xFFFFFFFFu));
        return 0;
    }
    nin = (int)fread(in, 1, sizeof in, stdin);
    if (!setjmp(jb)) proto_loop(h, 100000000UL);
    printf("\n");
    return 0;
}
