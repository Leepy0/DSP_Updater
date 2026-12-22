/* 호스트(gcc) 시험용 가짜 DSP280x 헤더: proto.c가 쓰는 레지스터 이름만 둔다. 실제 입출력은 run.sh가 mock_* 호출로 바꿈 */
#include <stdint.h>
typedef uint16_t Uint16; typedef uint32_t Uint32; typedef int16_t int16;
struct bits { unsigned TSS, TRB, TIE, TXFFST, TXEMPTY, SWRESET, RXFIFORESET, RXFFOVRCLR, RXERROR, RXFFOVF, RXFFST; };
struct reg { struct bits bit; uint32_t all; };
static struct { struct reg TCR, PRD, TPR, TPRH, TIM; } CpuTimer0Regs;
static struct { struct reg SCIFFCT, SCIFFTX, SCIFFRX, SCICTL1, SCICTL2, SCIRXST, SCIRXBUF; Uint16 SCITXBUF, SCIHBAUD, SCILBAUD; } SciaRegs;
static struct { Uint16 WDCR; } SysCtrlRegs;
#define EALLOW
#define EDIS
int mock_rx_avail(void); int mock_fifo(void); int mock_rx_pop(void); void mock_tx(int); Uint32 mock_timer(void); void mock_go(void); void mock_reset(void);
