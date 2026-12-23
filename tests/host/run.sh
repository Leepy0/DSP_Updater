#!/usr/bin/env bash
# 펌웨어 proto.c를 호스트 gcc로 빌드해 vectors.txt(요청 → 기대 응답)와 CRC 기준값을 확인한다.
# C# 쪽(tests/DspUpdater.Tests VectorTests)도 같은 vectors.txt로 Frame.Build · Frame.Read를 확인하므로
# 두 구현의 프레임 형식이 어긋나면 어느 한쪽에서 실패한다.
set -euo pipefail
here="$(cd "$(dirname "$0")" && pwd)"
root="$here/../.."
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT
cp "$root/firmware/common/proto.h" "$here/DSP280x_Device.h" "$here/harness.c" "$work/"
# 레지스터 입출력 → mock 함수 (그 밖의 줄은 펌웨어 그대로)
sed -e 's/^#pragma DATA_SECTION.*$//' \
    -e 's/return CpuTimer0Regs.TIM.all;/return mock_timer();/' \
    -e 's/SciaRegs.SCITXBUF = b \& 0xFF;/mock_tx(b \& 0xFF);/' \
    -e 's/if (SciaRegs.SCIFFRX.bit.RXFFST != 0)/if (mock_rx_avail() != 0)/' \
    -e 's/return (int)(SciaRegs.SCIRXBUF.all \& 0xFF);/return (int)(mock_rx_pop() \& 0xFF);/' \
    -e 's/((void (\*)(void))g_go_addr)();/mock_go();/' \
    -e 's/^\( *\)watchdog_reset();/\1mock_reset();/' \
    -e 's/while (SciaRegs.SCICTL2.bit.TXEMPTY == 0)/while (0)/' \
    "$root/firmware/common/proto.c" > "$work/proto.c"
for f in mock_timer mock_tx mock_rx_avail mock_rx_pop mock_go mock_reset "while (0)"; do
  grep -q "$f" "$work/proto.c" || { echo "proto.c 변환 실패: $f (proto.c의 레지스터 접근이 바뀌었으면 run.sh sed 갱신)"; exit 1; }
done
CC=(gcc -std=c99 -Wall -Wno-unused-function -Wno-unused-variable -Wno-unknown-pragmas -O1 -I"$work")
"${CC[@]}" -o "$work/harness" "$work/harness.c" "$work/proto.c"
# 커널 빌드(수신 링): FIFO를 비우는 while 조건만 추가로 바꿈
sed -e 's/while (SciaRegs.SCIFFRX.bit.RXFFST != 0)/while (mock_fifo() != 0)/' \
    -e 's/b = SciaRegs.SCIRXBUF.all \& 0xFF;/b = mock_rx_pop() \& 0xFF;/' "$work/proto.c" > "$work/proto_ring.c"
[ "$(grep -c "mock_fifo\|b = mock_rx_pop" "$work/proto_ring.c")" = 2 ] || { echo "proto.c 변환 실패: 수신 링 (run.sh sed 갱신)"; exit 1; }
"${CC[@]}" -DDSPU_RX_RING=1 -o "$work/harness_ring" "$work/harness.c" "$work/proto_ring.c"

fail=0
crc="$("$work/harness" crc)"
for want in "crc16 29B1" "crc32 9AE0DAAF" "crc32big D1DF7A76"; do
  grep -qx "$want" <<<"$crc" || { echo "CRC 불일치: 기대 '$want', 실제:"; echo "$crc"; fail=1; }
done

n=0
while IFS='|' read -r name _cmd _seq _payload req resp; do
  [[ -z "${name// }" || "$name" == \#* ]] && continue
  req="${req// /}"; resp="${resp// /}"
  for h in harness harness_ring; do
    got="$(python3 -c "import sys,binascii; sys.stdout.buffer.write(binascii.unhexlify(sys.argv[1]))" "$req" | "$work/$h" | tr -d "\n")"
    if [[ "$got" != "$resp" ]]; then
      echo "FAIL $h ${name// }: 기대 $resp"
      echo "               실제 $got"
      fail=1
    fi
  done
  n=$((n + 1))
done < "$here/vectors.txt"
python3 "$here/pipeline.py" "$work/harness_ring" || fail=1
# 커널 EEPROM 읽기 · 쓰기: kernel.c의 ee_delay ~ ee_write를 가상 93C66에 연결
{ echo 'static Uint32 g_khz;'; grep '^#define EE_OP' "$root/firmware/kernel/kernel.c"
  sed -n '/^static void ee_delay/,/^ \* 쓰는 동안 다음 블록 받기/p' "$root/firmware/kernel/kernel.c" | sed '$d' | sed '$d' |
    sed -E -e 's/GpioDataRegs\.GP[AB]SET\.bit\.GPIO([0-9]+) = 1/pin(\1, 1)/g' -e 's/GpioDataRegs\.GP[AB]CLEAR\.bit\.GPIO([0-9]+) = 1/pin(\1, 0)/g' \
        -e 's/GpioDataRegs\.GPBDAT\.bit\.GPIO33/dout/' -e '/^static void ee_init/,/^}/d'; } > "$work/ee_part.h"
cp "$here/eeprom.c" "$work/"
"${CC[@]}" -o "$work/eeprom" "$work/eeprom.c" && "$work/eeprom" || fail=1
echo "벡터 $n개 · CRC 3개 확인"
exit $fail
