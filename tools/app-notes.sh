#!/usr/bin/env bash
# RELEASE_NOTES.md에서 프로그램에 표시할 짧은 노트를 꺼내 형식을 확인하고 출력
# 사용: tools/app-notes.sh 0.10.1                     그 버전의 노트
#       tools/app-notes.sh --required-before 0.10.1   이전 버전들의 '필수:' 줄 (버전<탭>줄, 최신 버전부터)
set -euo pipefail
export LC_ALL=C.UTF-8   # 글자 수를 바이트가 아닌 글자로 셈

REQUIRED=0
if [ "${1:-}" = "--required-before" ]; then REQUIRED=1; shift; fi
VER="${1:?버전 필요 (예: 0.10.1)}"
FILE="${2:-$(dirname "$0")/../RELEASE_NOTES.md}"
MAX_LINES=3
MAX_CHARS=40

if [ "$REQUIRED" = 1 ]; then
  tr -d '\r' < "$FILE" | awk -v ver="$VER" '
    function num(v, p) { split(v, p, "."); return p[1] * 1000000 + p[2] * 1000 + p[3] }
    /^## / { v = $2; next }
    v != "" && num(v) < num(ver) && /^- 필수:/ { print v "\t" $0 }' | sort -s -t $'\t' -k1,1Vr
  exit 0
fi

fail() { echo "RELEASE_NOTES.md $VER: $1" >&2; exit 1; }

mapfile -t LINES < <(tr -d '\r' < "$FILE" | awk -v h="## $VER" '/^## /{on = ($0 == h); next} on && NF')

[ "${#LINES[@]}" -gt 0 ] || fail "노트 없음"
[ "${#LINES[@]}" -le "$MAX_LINES" ] || fail "${#LINES[@]}줄, 최대 ${MAX_LINES}줄"
for i in "${!LINES[@]}"; do
  L="${LINES[$i]}"
  [[ "$L" == "- "* ]] || fail "'- '로 시작하지 않는 줄: $L"
  T="${L#- }"
  [ "${#T}" -le "$MAX_CHARS" ] || fail "${#T}자, 한 줄 최대 ${MAX_CHARS}자: $T"
  if [[ "$T" == "필수:"* && "$i" -gt 0 && "${LINES[$((i - 1))]}" != "- 필수:"* ]]; then
    fail "'필수:' 줄은 맨 앞에: $T"
  fi
done
printf '%s\n' "${LINES[@]}"
