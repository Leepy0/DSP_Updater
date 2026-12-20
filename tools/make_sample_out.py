"""화면 캡처용 가짜 .out (COFF2, C2800): 플래시 .text 몇 KB + codestart. 장치에 쓰면 안 됨"""
import struct, sys

def coff(sections, entry):
    hdr = 22 + 28
    data_start = hdr + len(sections) * 48
    out = bytearray()
    out += struct.pack("<HHiiiHHH", 0x00C2, len(sections), 0, 0, 0, 28, 0x0102, 0x009D)
    out += struct.pack("<HHiiiIii", 0x0108, 0, 0, 0, 0, entry, 0, 0)
    raw = data_start
    for name, addr, words, flags in sections:
        out += name.encode().ljust(8, b"\0")[:8]
        out += struct.pack("<IIIIIIIIIHH", addr, addr, len(words), raw, 0, 0, 0, 0, flags, 0, 0)
        raw += len(words) * 2
    for _, _, words, _ in sections:
        out += struct.pack(f"<{len(words)}H", *words)
    return bytes(out)

seed = int(sys.argv[2]) if len(sys.argv) > 2 else 0          # 다른 펌웨어 흉내 (CRC가 달라짐)
text = [((i + seed) * 2654435761 >> 7) & 0xFFFF for i in range(0x9C00)]   # 약 78 KB
open(sys.argv[1], "wb").write(coff([(".text", 0x3E8000, text, 0x20), ("codestart", 0x3F7FF6, [0x007E, 0x8000], 0x20)], 0x3F7FF6))
