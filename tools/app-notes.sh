#!/usr/bin/env bash
# RELEASE_NOTES.md에서 한 버전의 짧은 노트를 꺼내 형식을 확인하고 출력
# 사용: tools/app-notes.sh 0.10.1
set -euo pipefail
export LC_ALL=C.UTF-8   # 글자 수를 바이트가 아닌 글자로 셈

VER="${1:?버전 필요 (예: 0.10.1)}"
FILE="${2:-$(dirname "$0")/../RELEASE_NOTES.md}"
MAX_LINES=3
MAX_CHARS=40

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
