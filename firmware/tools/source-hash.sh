#!/usr/bin/env bash
# 로더 · 커널 원본 지문: firmware/bin 결과가 어떤 원본으로 빌드됐는지 확인용.
# git blob 해시 목록의 SHA-256 (줄 끝 · 시각과 무관, CI · 로컬 동일)
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
git ls-files -s -- firmware/common firmware/kernel firmware/stage1 firmware/build.sh .github/workflows/firmware.yml \
  | awk '{print $2, $4}' | sha256sum | cut -d' ' -f1
