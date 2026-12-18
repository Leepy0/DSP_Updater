"""부트 테이블(SCI8 바이너리) 확인: 진입점 · 블록 · 설정 블록 매직 (PC 툴이 패치하는 주소)"""
import sys

EXPECT = {"stage1.bin": (0xB800, 0x5331), "kernel.bin": (0x8000, 0x4B31)}

ok = True
for path in sys.argv[1:]:
    d = open(path, "rb").read()
    w = [d[i] | (d[i + 1] << 8) for i in range(0, len(d) - 1, 2)]
    assert w[0] == 0x08AA, f"{path}: key {w[0]:#x}"
    entry = (w[9] << 16) | w[10]
    i, words, blocks = 11, {}, []
    while w[i] != 0:
        n, addr = w[i], (w[i + 1] << 16) | w[i + 2]
        blocks.append(f"{addr:#07x}+{n}")
        for k in range(n):
            words[addr + k] = w[i + 3 + k]
        i += 3 + n
    name = path.split("/")[-1]
    cfg, magic = EXPECT.get(name, (None, None))
    good = cfg is None or words.get(cfg) == magic
    ok &= good
    print(f"{name}: entry {entry:#07x}, {len(words)} words, blocks {' '.join(blocks)}, config@{cfg:#x}={words.get(cfg, 0):#06x} {'OK' if good else 'BAD'}")
sys.exit(0 if ok else 1)
