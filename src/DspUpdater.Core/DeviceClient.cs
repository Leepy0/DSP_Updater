namespace DspUpdater.Core;

/// <summary>1단 로더 · 커널과 요청/응답 (재시도, seq 관리)</summary>
public sealed class DeviceClient(ISerialLink link)
{
    private byte _seq;

    public ISerialLink Link { get; } = link;

    /// <summary>응답 payload (status 다음부터). 통신 실패는 retries만큼 같은 seq로 재전송</summary>
    public byte[] Transact(byte cmd, ReadOnlySpan<byte> payload, int timeoutMs, int retries = 3, CancellationToken ct = default)
    {
        byte seq = ++_seq;
        byte[] frame = Frame.Build(cmd, seq, payload);
        for (int attempt = 0; attempt <= retries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            Link.DiscardInput();
            Link.Write(frame);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                var r = Frame.Read(Link, Math.Max(1, timeoutMs - (int)sw.ElapsedMilliseconds));
                if (r == null) break;
                var (rc, rs, rp) = r.Value;
                if (rc != (cmd | 0x80) || rs != seq) continue;   // 이전 요청의 늦은 응답
                if (rp.Length < 1) break;
                if (rp[0] != Status.Ok)
                    throw new DeviceException(cmd, rp[0], rp.Length >= 3 ? Frame.U16(rp, 1) : (ushort)0);
                return rp[1..];
            }
            Retries++;
        }
        throw new LinkException($"장치 응답이 없습니다 (명령 0x{cmd:X2}, {Link.BaudRate} bps).");
    }

    /// <summary>누적 재전송 횟수 (통신 품질 표시용)</summary>
    public int Retries { get; private set; }

    public (byte Role, byte Major, byte Minor) Ping(int timeoutMs = 300, int retries = 3, CancellationToken ct = default)
    {
        byte[] p = Transact(Cmd.Ping, ReadOnlySpan<byte>.Empty, timeoutMs, retries, ct);
        return (p.Length > 0 ? p[0] : (byte)0, p.Length > 1 ? p[1] : (byte)0, p.Length > 2 ? p[2] : (byte)0);
    }

    public void WriteRam(uint addr, ReadOnlySpan<ushort> words, CancellationToken ct)
    {
        Transact(Cmd.Write, AddrWords(addr, words), 1000, 3, ct);
    }

    public void Go(uint addr, CancellationToken ct)
    {
        var p = new List<byte>();
        Frame.PutU32(p, addr);
        Transact(Cmd.Go, p.ToArray(), 1000, 3, ct);
    }

    public void SetBaud(ushort brr, CancellationToken ct)
    {
        var p = new List<byte>();
        Frame.PutU16(p, brr);
        Frame.PutU16(p, 0);
        Transact(Cmd.Baud, p.ToArray(), 500, 3, ct);
    }

    public void Erase(ushort mask, int timeoutMs, CancellationToken ct)
    {
        var p = new List<byte>();
        Frame.PutU16(p, mask);
        Frame.PutU16(p, 0);
        // erase는 다시 보내도 장치가 seq로 걸러 한 번만 실행
        Transact(Cmd.Erase, p.ToArray(), timeoutMs, 1, ct);
    }

    public void Program(uint addr, ReadOnlySpan<ushort> words, int timeoutMs, CancellationToken ct)
    {
        Transact(Cmd.Program, AddrWords(addr, words), timeoutMs, 3, ct);
    }

    public uint Crc32(uint addr, uint count, int timeoutMs, CancellationToken ct)
    {
        var p = new List<byte>();
        Frame.PutU32(p, addr);
        Frame.PutU32(p, count);
        byte[] r = Transact(Cmd.Crc, p.ToArray(), timeoutMs, 3, ct);
        if (r.Length < 4) throw new LinkException("CRC 응답 길이가 짧습니다.");
        return Frame.U32(r, 0);
    }

    public void Reset(CancellationToken ct) => Transact(Cmd.Reset, ReadOnlySpan<byte>.Empty, 500, 1, ct);

    private static byte[] AddrWords(uint addr, ReadOnlySpan<ushort> words)
    {
        if (words.Length > Frame.MaxDataWords) throw new ArgumentException("블록이 512워드를 넘습니다.");
        var p = new List<byte>(4 + 2 * words.Length);
        Frame.PutU32(p, addr);
        foreach (ushort w in words) Frame.PutU16(p, w);
        return p.ToArray();
    }
}
