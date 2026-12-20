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
gcc -std=c99 -Wall -Wno-unused-function -Wno-unused-variable -O1 -I"$work" -o "$work/harness" "$work/harness.c" "$work/proto.c"

fail=0
crc="$("$work/harness" crc)"
for want in "crc16 29B1" "crc32 9AE0DAAF" "crc32big D1DF7A76"; do
  grep -qx "$want" <<<"$crc" || { echo "CRC 불일치: 기대 '$want', 실제:"; echo "$crc"; fail=1; }
done

n=0
while IFS='|' read -r name _cmd _seq _payload req resp; do
  [[ -z "${name// }" || "$name" == \#* ]] && continue
  req="${req// /}"; resp="${resp// /}"
  got="$(python3 -c "import sys,binascii; sys.stdout.buffer.write(binascii.unhexlify(sys.argv[1]))" "$req" | "$work/harness" | tr -d "\n")"
  if [[ "$got" != "$resp" ]]; then
    echo "FAIL ${name// }: 기대 $resp"
    echo "               실제 $got"
    fail=1
  fi
  n=$((n + 1))
done < "$here/vectors.txt"
echo "벡터 $n개 · CRC 3개 확인"
exit $fail
