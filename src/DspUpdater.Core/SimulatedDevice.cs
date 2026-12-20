namespace DspUpdater.Core;

/// <summary>
/// F2808 + ROM SCI 부트 + 1단 로더 + 플래시 커널을 흉내 내는 가상 장치 (펌웨어 C 코드와 같은 규칙).
/// 보율이 PC와 3% 넘게 다르면 바이트가 사라짐. 시험과 화면 시연(DSPU_DEMO=1의 DEMO 포트)에 씀
/// </summary>
public sealed class SimulatedDevice : ISerialLink
{
    private enum Mode { Rom, RomStream, Stage1, Kernel }

    private readonly double _oscMHz;
    private readonly int _romBaud;
    private readonly uint _stage1Entry, _kernelEntry;
    private readonly Queue<(byte B, double Baud)> _out = new();
    private readonly List<byte> _romStream = new();
    private readonly List<byte> _rx = new();
    private readonly Dictionary<uint, ushort> _ram = new();
    private Mode _mode = Mode.Rom;
    private double _devBaud;
    private double _prevBaud;
    private bool _baudProbation;
    private int _lastSeq = -1;
    private byte[]? _lastResponse;
    private int _pcBaud = 9600;

    public SimulatedDevice(uint stage1Entry, uint kernelEntry, double oscMHz = 20, int romBaud = 19200)
    {
        _stage1Entry = stage1Entry;
        _kernelEntry = kernelEntry;
        _oscMHz = oscMHz;
        _romBaud = romBaud;
        _devBaud = romBaud;
        var rnd = new Random(1);
        for (int i = 0; i < Flash.Length; i++) Flash[i] = (ushort)rnd.Next(0, 0x10000);   // 이전 펌웨어
    }

    public ushort[] Flash { get; } = new ushort[0x10000];

    public ushort Ram(uint addr) => _ram.TryGetValue(addr, out ushort v) ? v : (ushort)0;

    /// <summary>트랜시버 상한: 이보다 빠르면 바이트가 깨짐</summary>
    public int MaxBaud { get; set; } = 1_000_000;

    /// <summary>응답을 n번에 한 번 버림 (재전송 시험)</summary>
    public int DropEveryNthResponse { get; set; }

    /// <summary>Microwire EEPROM 내용 (null = 커널이 EEREAD 미지원인 옛 커널 흉내)</summary>
    public ushort[]? Eeprom { get; set; } = Enumerable.Repeat((ushort)0xFFFF, 256).ToArray();

    public int EraseCount { get; private set; }
    public int ProgramCount { get; private set; }
    private int _responses;

    public int BaudRate => _pcBaud;

    public void SetBaud(int baud) => _pcBaud = baud;

    public void DiscardInput() => _out.Clear();

    public void Drain() { }

    public void Dispose() { }

    private bool Match(double a, double b) => Math.Abs(a - b) / b < 0.03 && a <= MaxBaud;

    public int ReadByte(int timeoutMs)
    {
        while (_out.Count > 0)
        {
            var (b, baud) = _out.Dequeue();
            if (Match(baud, _pcBaud)) return b;
        }
        return -1;
    }

    private void Send(params byte[] bytes)
    {
        foreach (byte b in bytes) _out.Enqueue((b, _devBaud));
    }

    /// <summary>true면 보낸 바이트 수 ÷ 보율만큼 실제로 기다림 (시연용)</summary>
    public bool PaceWithBaud { get; set; }

    public void Write(ReadOnlySpan<byte> data)
    {
        if (PaceWithBaud && _pcBaud > 0) Thread.Sleep(Math.Max(1, data.Length * 10000 / _pcBaud));
        if (!Match(_pcBaud, _devBaud))
        {
            // 장치가 못 알아들음. BAUD 직후면 1초 뒤 이전 보율로 복귀하는 동작을 흉내
            if (_baudProbation)
            {
                _devBaud = _prevBaud;
                _baudProbation = false;
            }
            return;
        }
        foreach (byte b in data) Receive(b);
    }

    private void Receive(byte b)
    {
        switch (_mode)
        {
            case Mode.Rom:
                if (b == 'A')
                {
                    Send(b);
                    _mode = Mode.RomStream;
                }
                break;
            case Mode.RomStream:
                Send(b);
                _romStream.Add(b);
                TryFinishRomStream();
                break;
            default:
                _rx.Add(b);
                TryFrame();
                break;
        }
    }

    private void TryFinishRomStream()
    {
        if (_romStream.Count < 2 || _romStream.Count % 2 != 0) return;
        BootTable bt;
        try
        {
            bt = BootTable.Parse(_romStream.ToArray());
        }
        catch (InvalidDataException)
        {
            return;   // 아직 덜 받음
        }
        foreach (Block blk in bt.Blocks)
            for (int i = 0; i < blk.Words.Length; i++) _ram[blk.Address + (uint)i] = blk.Words[i];
        if (bt.Entry != _stage1Entry) throw new InvalidOperationException("1단 로더 진입점이 아님");

        // 1단 로더: 시작 신호(ROM 보율) → PLL → BRR
        Send(0xC3);
        if (_ram[F2808.Stage1ConfigAddr] != F2808.Stage1ConfigMagic) throw new InvalidOperationException("설정 매직 없음");
        int div = _ram[F2808.Stage1ConfigAddr + 1];
        int lospcp = _ram[F2808.Stage1ConfigAddr + 2];
        ushort brr = _ram[F2808.Stage1ConfigAddr + 3];
        _lspclk = _oscMHz * 1e6 * div / 2 / (lospcp == 0 ? 1 : 2 * lospcp);
        _devBaud = _lspclk / ((brr + 1) * 8.0);
        _mode = Mode.Stage1;
    }

    private double _lspclk;

    private void TryFrame()
    {
        while (true)
        {
            int start = -1;
            for (int i = 0; i + 1 < _rx.Count; i++)
                if (_rx[i] == 0xA5 && _rx[i + 1] == 0x5A) { start = i; break; }
            if (start < 0)
            {
                if (_rx.Count > 1) _rx.RemoveRange(0, _rx.Count - 1);
                return;
            }
            if (start > 0) _rx.RemoveRange(0, start);
            if (_rx.Count < 6) return;
            int len = _rx[4] | (_rx[5] << 8);
            if (len > Frame.MaxPayload)
            {
                _rx.RemoveRange(0, 2);
                continue;
            }
            if (_rx.Count < 8 + len) return;
            byte[] f = _rx.GetRange(0, 8 + len).ToArray();
            _rx.RemoveRange(0, 8 + len);
            ushort crc = (ushort)(f[6 + len] | (f[7 + len] << 8));
            if (Crc.Crc16(f.AsSpan(2, 4 + len)) != crc) continue;   // 무시
            Handle(f[2], f[3], f.AsSpan(6, len).ToArray());
        }
    }

    private void Handle(byte cmd, byte seq, byte[] p)
    {
        _baudProbation = false;
        // PING · BAUD는 다시 실행해도 같음 (BAUD 응답을 잃으면 장치가 복귀한 뒤 재전송이 다시 전환해야 함)
        if (seq == _lastSeq && _lastResponse != null && cmd is not (Cmd.Ping or Cmd.Baud))
        {
            Respond(_lastResponse);
            return;
        }
        var r = new List<byte>();
        Action? after = null;
        bool kernel = _mode == Mode.Kernel;
        switch (cmd)
        {
            case Cmd.Ping:
                r.AddRange(new byte[] { Status.Ok, (byte)(kernel ? 2 : 1), 1, 0 });
                break;
            case Cmd.Write when !kernel:
            {
                uint addr = Frame.U32(p, 0);
                for (int i = 4; i + 1 < p.Length; i += 2) _ram[addr + (uint)(i - 4) / 2] = Frame.U16(p, i);
                r.Add(Status.Ok);
                break;
            }
            case Cmd.Go when !kernel:
                r.Add(Status.Ok);
                after = () =>
                {
                    if (Frame.U32(p, 0) != _kernelEntry) throw new InvalidOperationException("커널 진입점이 아님");
                    _mode = Mode.Kernel;
                };
                break;
            case Cmd.Baud:
            {
                ushort brr = Frame.U16(p, 0);
                r.Add(Status.Ok);
                after = () =>
                {
                    _prevBaud = _devBaud;
                    _devBaud = _lspclk / ((brr + 1) * 8.0);
                    _baudProbation = true;
                };
                break;
            }
            case Cmd.Erase when kernel:
            {
                ushort mask = Frame.U16(p, 0);
                for (int s = 0; s < 4; s++)
                {
                    if ((mask & F2808.Sectors[s].Mask) == 0) continue;
                    Array.Fill(Flash, (ushort)0xFFFF, (int)(F2808.Sectors[s].Start - F2808.FlashStart), (int)F2808.SectorWords);
                }
                EraseCount++;
                r.AddRange(new byte[] { Status.Ok, 0, 0 });
                break;
            }
            case Cmd.Program when kernel:
            {
                uint addr = Frame.U32(p, 0);
                int n = (p.Length - 4) / 2;
                if (addr < F2808.FlashStart || addr + n - 1 > F2808.FlashEnd)
                {
                    r.Add(Status.BadAddress);
                    break;
                }
                byte st = Status.Ok;
                for (int i = 0; i < n; i++)
                {
                    int idx = (int)(addr - F2808.FlashStart) + i;
                    ushort want = Frame.U16(p, 4 + 2 * i);
                    Flash[idx] &= want;
                    if (Flash[idx] != want) st = Status.FlashError;
                }
                ProgramCount++;
                r.AddRange(new byte[] { st, 0, 0 });
                break;
            }
            case Cmd.Crc when kernel:
            {
                uint addr = Frame.U32(p, 0), count = Frame.U32(p, 4);
                uint crc = Crc.Crc32Words(Flash.AsSpan((int)(addr - F2808.FlashStart), (int)count));
                r.Add(Status.Ok);
                Frame.PutU32(r, crc);
                break;
            }
            case Cmd.EeRead when kernel && Eeprom != null:
            {
                int addr = Frame.U16(p, 0), n = Frame.U16(p, 2);
                if (n == 0 || n > 7 || addr + n > 256) { r.Add(Status.BadAddress); break; }
                r.Add(Status.Ok);
                for (int i = 0; i < n; i++) Frame.PutU16(r, Eeprom[addr + i]);
                break;
            }
            default:
                r.Add(Status.BadCommand);
                break;
        }
        byte[] resp = Frame.Build((byte)(cmd | 0x80), seq, r.ToArray(), response: true);
        _lastSeq = seq;
        _lastResponse = resp;
        Respond(resp);
        after?.Invoke();
    }

    private void Respond(byte[] resp)
    {
        _responses++;
        if (DropEveryNthResponse > 0 && _responses % DropEveryNthResponse == 0) return;
        Send(resp);
    }
}
