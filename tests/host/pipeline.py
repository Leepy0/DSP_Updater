"""커널 수신 링 시험: PC가 응답을 기다리지 않고 이어 보낸 PROG 블록(최대 크기)을 하나도 잃지 않고, 재전송은 다시 실행하지 않는지"""
import subprocess
import sys


def crc16(d):
    c = 0xFFFF
    for b in d:
        c ^= b << 8
        for _ in range(8):
            c = ((c << 1) ^ 0x1021 if c & 0x8000 else c << 1) & 0xFFFF
    return c


def frame(seq, tag, words=512):
    p = bytes([tag, 0, 0x3E, 0]) + bytes((tag * 7 + i) & 0xFF for i in range(2 * words))
    body = bytes([0x11, seq, len(p) & 0xFF, len(p) >> 8]) + p
    c = crc16(body)
    return b"\xA5\x5A" + body + bytes([c & 0xFF, c >> 8])


def run(data):
    """응답 목록 [(seq, payload 첫 바이트, 핸들러 호출 횟수)]"""
    out = subprocess.run([sys.argv[1]], input=data, capture_output=True, check=True).stdout
    r = bytes.fromhex(out.decode().strip())
    res, i = [], 0
    while i < len(r):
        assert r[i:i + 2] == b"\x5A\xA5" and r[i + 2] == 0x91, r[i:i + 12].hex()
        n = r[i + 4] | r[i + 5] << 8
        assert crc16(r[i + 2:i + 6 + n]) == r[i + 6 + n] | r[i + 7 + n] << 8
        res.append((r[i + 3], r[i + 7], r[i + 8]))
        i += 8 + n
    return res


def check(name, got, want):
    if got != want:
        print(f"FAIL {name}\n  기대 {want}\n  실제 {got}")
        sys.exit(1)


f = [frame(s, s + 1) for s in range(12)]
# 1) 항상 뒤 3블록이 먼저 도착해 있음 (PC 창 4): 순서대로 모두 실행. 링(4096)이 세 바퀴 돎
check("window4", run(b"".join(f)), [(s, s + 1, s + 1) for s in range(12)])
# 2) 응답을 잃은 블록 재전송: 뒤 블록이 이미 실행됐어도 다시 실행하지 않고 보관한 응답
g = [frame(s, s + 1, 64) for s in range(5)]
check("resend_old_seq", run(b"".join(g[:4]) + g[0] + g[2] + g[4]),
      [(0, 1, 1), (1, 2, 2), (2, 3, 3), (3, 4, 4), (0, 1, 1), (2, 3, 3), (4, 5, 5)])
# 3) 가운데 블록이 깨짐: 그 블록만 빠지고 나머지는 실행, 다시 보내면 실행
bad = bytearray(f[1])
bad[500] ^= 0x10
check("corrupt_middle", run(f[0] + bytes(bad) + f[2] + f[3] + f[1]), [(0, 1, 1), (2, 3, 2), (3, 4, 3), (1, 2, 4)])
print("수신 링: 연속 4블록 · 재전송 · 깨진 블록 확인")
