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
                var r = Frame.Read(Link, Math.Max(1, timeoutMs - (int)sw.ElapsedMilliseconds), out bool timedOut);
                if (r == null)
                {
                    if (timedOut) break;
                    continue;       // 잡음 · CRC 오류: 남은 시간 동안 진짜 응답을 계속 기다림 (바로 재전송하지 않음)
                }
                var (rc, rs, rp) = r.Value;
                if (rc != (cmd | 0x80) || rs != seq) continue;   // 이전 요청의 늦은 응답
                if (rp.Length < 1) break;
                if (rp[0] != Status.Ok)
                    throw new DeviceException(cmd, rp[0], rp.Length >= 3 ? Frame.U16(rp, 1) : (ushort)0);
                return rp[1..];
            }
            Retries++;
        }
        throw new LinkException($"장치 응답 없음 (명령 0x{cmd:X2}, {Link.BaudRate} bps)");
    }

    /// <summary>누적 재전송 횟수 (통신 품질 표시용)</summary>
    public int Retries { get; private set; }

    public (byte Role, byte Major, byte Minor) Ping(int timeoutMs = 300, int retries = 3, CancellationToken ct = default)
    {
        byte[] p = Transact(Cmd.Ping, ReadOnlySpan<byte>.Empty, timeoutMs, retries, ct);
        LastPingExtra = p.Length >= 5 ? Frame.U16(p, 3) : null;
        return (p.Length > 0 ? p[0] : (byte)0, p.Length > 1 ? p[1] : (byte)0, p.Length > 2 ? p[2] : (byte)0);
    }

    /// <summary>
    /// 이미 돌고 있는 커널에 새로 붙을 때 한 번. 커널은 최근 응답 8개를 seq로 보관했다가 같은 seq가 오면 실행하지 않고
    /// 보관한 응답을 보내므로, 앞 연결의 응답이 남아 있으면 새 명령이 실행되지 않은 채 성공으로 보일 수 있음.
    /// 서로 다른 seq의 PING 16개면 보관한 것이 모두 PING 응답으로 바뀜 (겹치는 seq가 있어도 8 + 8)
    /// </summary>
    public void Resync(CancellationToken ct)
    {
        for (int i = 0; i < 2 * KeptResponses; i++) Ping(300, 3, ct);
    }

    /// <summary>커널이 보관하는 응답 수 (firmware proto.h RESP_KEEP)</summary>
    private const int KeptResponses = 8;

    /// <summary>마지막 PING 응답의 추가 워드 (커널: Flash API 버전 0x0302). 옛 로더는 null</summary>
    public ushort? LastPingExtra { get; private set; }

    public void WriteRam(uint addr, ReadOnlySpan<ushort> words, CancellationToken ct, int timeoutMs = 1000, int retries = 3)
    {
        Transact(Cmd.Write, AddrWords(addr, words), timeoutMs, retries, ct);
    }

    public void Go(uint addr, CancellationToken ct)
    {
        var p = new List<byte>();
        Frame.PutU32(p, addr);
        Transact(Cmd.Go, p.ToArray(), 1000, 3, ct);
    }

    public void SetBaud(ushort brr, CancellationToken ct, int timeoutMs = 500, int retries = 3)
    {
        var p = new List<byte>();
        Frame.PutU16(p, brr);
        Frame.PutU16(p, 0);
        Transact(Cmd.Baud, p.ToArray(), timeoutMs, retries, ct);
    }

    public void Erase(ushort mask, int timeoutMs, CancellationToken ct)
    {
        var p = new List<byte>();
        Frame.PutU16(p, mask);
        Frame.PutU16(p, 0);
        // erase는 다시 보내도 장치가 seq로 걸러 한 번만 실행 (재전송은 보관한 응답만 받음)
        Transact(Cmd.Erase, p.ToArray(), timeoutMs, 3, ct);
    }

    public void Program(uint addr, ReadOnlySpan<ushort> words, int timeoutMs, CancellationToken ct)
    {
        Transact(Cmd.Program, AddrWords(addr, words), timeoutMs, 3, ct);
    }

    /// <summary>한꺼번에 보내 두는 블록 수: 쓰는 중 1 + 커널 수신 링에 3 (firmware proto.h RX_RING_SIZE)</summary>
    public const int ProgramWindow = 4;

    /// <summary>블록이 이만큼 유실되면 한 블록씩 응답을 기다리는 방식으로 바꿈</summary>
    private const int MaxLossesBeforeStepwise = 3;

    private const int MaxAttempts = 4;

    private sealed class Pending(Block block, byte seq, byte[] frame)
    {
        public Block Block { get; } = block;
        public byte Seq { get; } = seq;
        public byte[] Frame { get; } = frame;
        public int Attempts { get; set; }
    }

    /// <summary>
    /// 여러 블록 쓰기. 장치가 앞 블록을 쓰는 동안 다음 블록을 보내 둠(window개까지, 옛 커널은 1).
    /// 응답은 보낸 순서로 오므로 뒤 블록 응답이 먼저 오면 앞 블록은 유실 → 그 블록만 같은 seq로 재전송.
    /// 블록마다 주소가 있어 쓰는 순서는 상관없고, 이미 쓴 블록은 장치가 seq로 걸러 보관한 응답만 보냄
    /// </summary>
    public void ProgramAll(IReadOnlyList<Block> blocks, int window, Action<Block> done, Action stepwise, CancellationToken ct)
    {
        var waiting = new LinkedList<Pending>();
        foreach (Block b in blocks)
        {
            byte seq = ++_seq;
            waiting.AddLast(new Pending(b, seq, Frame.Build(Cmd.Program, seq, AddrWords(b.Address, b.Words))));
        }
        var sent = new List<Pending>();     // 응답을 기다리는 블록 (보낸 순서)
        int losses = 0;
        double frameMs = (Frame.MaxPayload + 8) * 10_000.0 / Link.BaudRate;
        Link.DiscardInput();
        while (waiting.Count > 0 || sent.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            while (sent.Count < window && waiting.First is { } next)
            {
                waiting.RemoveFirst();
                if (++next.Value.Attempts > MaxAttempts)
                    throw new LinkException($"장치 응답 없음 (명령 0x{Cmd.Program:X2}, {Link.BaudRate} bps)");
                Link.Write(next.Value.Frame);
                sent.Add(next.Value);
            }

            int lost;
            int at = ReadProgramResponse(sent, (int)(frameMs * (window + 1)) + (window > 1 ? 500 : 1500));
            if (at < 0)
            {
                lost = sent.Count;
            }
            else
            {
                done(sent[at].Block);
                sent.RemoveAt(at);
                lost = at;
            }
            if (lost == 0) continue;
            for (int i = lost - 1; i >= 0; i--) waiting.AddFirst(sent[i]);
            sent.RemoveRange(0, lost);
            Retries += lost;
            if (window > 1 && ++losses >= MaxLossesBeforeStepwise)
            {
                window = 1;
                foreach (Pending p in waiting) p.Attempts = 0;
                stepwise();
            }
        }
    }

    /// <summary>기다리는 블록 중 응답이 온 것의 위치. 시간 초과면 -1. 잡음 · 깨진 프레임 · 이미 처리한 응답은 건너뜀</summary>
    private int ReadProgramResponse(List<Pending> sent, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            var r = Frame.Read(Link, Math.Max(1, timeoutMs - (int)sw.ElapsedMilliseconds), out bool timedOut);
            if (r == null)
            {
                if (timedOut) return -1;
                continue;
            }
            var (rc, rs, rp) = r.Value;
            if (rc != (Cmd.Program | 0x80) || rp.Length < 1) continue;
            int at = sent.FindIndex(p => p.Seq == rs);
            if (at < 0) continue;
            if (rp[0] != Status.Ok)
                throw new DeviceException(Cmd.Program, rp[0], rp.Length >= 3 ? Frame.U16(rp, 1) : (ushort)0);
            return at;
        }
        return -1;
    }

    public uint Crc32(uint addr, uint count, int timeoutMs, CancellationToken ct)
    {
        var p = new List<byte>();
        Frame.PutU32(p, addr);
        Frame.PutU32(p, count);
        byte[] r = Transact(Cmd.Crc, p.ToArray(), timeoutMs, 3, ct);
        if (r.Length < 4) throw new LinkException("CRC 응답 길이 부족");
        return Frame.U32(r, 0);
    }

    /// <summary>커널: Microwire EEPROM 읽기 (한 번에 최대 7워드)</summary>
    public ushort[] EeRead(ushort addr, int count, CancellationToken ct)
    {
        var result = new ushort[count];
        for (int done = 0; done < count; done += EeMaxWords)
        {
            int n = Math.Min(EeMaxWords, count - done);
            var p = new List<byte>();
            Frame.PutU16(p, (ushort)(addr + done));
            Frame.PutU16(p, (ushort)n);
            byte[] r = Transact(Cmd.EeRead, p.ToArray(), 300, 3, ct);
            if (r.Length < 2 * n) throw new LinkException("EEPROM 응답 길이 부족");
            for (int i = 0; i < n; i++) result[done + i] = Frame.U16(r, 2 * i);
        }
        return result;
    }

    /// <summary>
    /// 커널 v1.3+: Microwire EEPROM 쓰기 (주소 0~127). 장치가 워드마다 다시 읽어 비교하고, 다르면 VerifyError(FlashStatus = 주소).
    /// 워드당 약 10 ms. 재전송은 장치가 seq로 걸러 다시 쓰지 않음
    /// </summary>
    public void EeWrite(ushort addr, ReadOnlySpan<ushort> words)
    {
        for (int done = 0; done < words.Length; done += EeMaxWords)
        {
            int n = Math.Min(EeMaxWords, words.Length - done);
            var p = new List<byte>();
            Frame.PutU16(p, (ushort)(addr + done));
            Frame.PutU16(p, (ushort)n);
            for (int i = 0; i < n; i++) Frame.PutU16(p, words[done + i]);
            Transact(Cmd.EeWrite, p.ToArray(), 1000);
        }
    }

    public const int EeMaxWords = 7;

    public void Reset(CancellationToken ct) => Transact(Cmd.Reset, ReadOnlySpan<byte>.Empty, 500, 1, ct);

    private static byte[] AddrWords(uint addr, ReadOnlySpan<ushort> words)
    {
        if (words.Length > Frame.MaxDataWords) throw new ArgumentException("블록 512워드 초과");
        var p = new List<byte>(4 + 2 * words.Length);
        Frame.PutU32(p, addr);
        foreach (ushort w in words) Frame.PutU16(p, w);
        return p.ToArray();
    }
}
