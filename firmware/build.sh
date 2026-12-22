#!/usr/bin/env bash
# 1단 로더 · 플래시 커널 빌드 (Linux, CI에서 사용)
#   CGT  : TI C2000 코드 생성 도구 설치 폴더 (bin/cl2000, lib/rts2800_ml.lib)
#   HDR  : DSP280x 헤더 (SPRC191) 의 DSP280x_headers 폴더
#   FAPI : Flash2808 API V3.02 (SPRC193) 의 Flash2808_API_V302 폴더
# 결과: bin/stage1.bin, bin/kernel.bin (+ build/*.map)
set -euo pipefail
cd "$(dirname "$0")"
: "${CGT:?}" "${HDR:?}" "${FAPI:?}"
CL="$CGT/bin/cl2000"
HEX="$CGT/bin/hex2000"
OUT=build
rm -rf "$OUT" && mkdir -p "$OUT" bin

COMMON=(-v28 -ml -mt -O2 --abi=coffabi --diag_warning=225 --display_error_number
        -I"$CGT/include" -I"$HDR/include" -Icommon -I"$FAPI/include")

compile() {   # compile <out-dir> <sources...>
  local d="$1"; shift
  mkdir -p "$d"
  "$CL" "${COMMON[@]}" --obj_directory="$d" --asm_directory="$d" -c "$@"
}

# ── 1단 로더 (c_int00 없이 _s1_entry에서 시작)
compile "$OUT/stage1" stage1/stage1.c stage1/entry.asm common/proto.c "$HDR/source/DSP280x_GlobalVariableDefs.c"
"$CL" "${COMMON[@]}" -z -m"$OUT/stage1.map" -o "$OUT/stage1.out" --warn_sections --reread_libs \
  -i"$CGT/lib" "$OUT"/stage1/*.obj stage1/stage1.cmd "$HDR/cmd/DSP280x_Headers_nonBIOS.cmd" -lrts2800_ml.lib

# ── 플래시 커널 (Flash API, c_int00 · --rom_model, 쓰는 동안 수신하는 링 버퍼)
compile "$OUT/kernel" --define=DSPU_RX_RING=1 kernel/kernel.c common/proto.c "$HDR/source/DSP280x_GlobalVariableDefs.c"
"$CL" "${COMMON[@]}" -z --rom_model -m"$OUT/kernel.map" -o "$OUT/kernel.out" --warn_sections --reread_libs \
  -i"$CGT/lib" -i"$FAPI/lib" "$OUT"/kernel/*.obj kernel/kernel.cmd "$HDR/cmd/DSP280x_Headers_nonBIOS.cmd" \
  -lFlash2808_API_V302.lib -lrts2800_ml.lib

# ── SCI8 부트 테이블 (바이너리)
"$HEX" "$OUT/stage1.out" -boot -sci8 -b -o bin/stage1.bin
"$HEX" "$OUT/kernel.out" -boot -sci8 -b -o bin/kernel.bin
ls -la bin
