namespace DspUpdater.Core;

/// <summary>
/// F2808 + ROM SCI 부트 + 1단 로더 + 플래시 커널을 흉내 내는 가상 장치.
/// 규칙은 firmware/common/proto.c · stage1.c · kernel.c와 같게 유지함 (범위 검사, 같은 seq 재전송, 홀수 길이 거부,
/// BAUD 뒤 1초 유예). 시간은 가상 시계: 바이트를 보내면 보율만큼, 읽을 것이 없으면 대기 시간만큼 흐름.
/// 보율이 PC와 3% 넘게 다르면 바이트가 사라짐. 시험과 화면 시연(DSPU_DEMO=1의 DEMO 포트)에 씀
/// </summary>
public sealed class SimulatedDevice : ISerialLink
{
    private enum Mode { Rom, RomStream, Stage1, Kernel }

    public const ushort FlashApiVersion = 0x0302;

    private readonly double _oscMHz;
    private readonly uint _stage1Entry, _kernelEntry;
    private readonly Queue<(byte B, double Baud, double ReadyMs)> _out = new();
    private readonly List<byte> _romStream = new();
    private readonly List<byte> _rx = new();
    private readonly Dictionary<uint, ushort> _ram = new();
    private Mode _mode = Mode.Rom;
    private double _devBaud;
    private readonly int _romBaud;
    private double _prevBaud;
    private bool _baudProbation;
    private double _probationStartMs;
    private readonly List<(byte Seq, byte[] Resp)> _kept = new();     // proto.c RESP_KEEP: 커널 8개, 1단 로더 1개
    private double _busyUntilMs;
    private int _frames;
    private int _pcBaud = 9600;
    private double _lspclk;
    private int _responses;
    private int _commands;

    public SimulatedDevice(uint stage1Entry, uint kernelEntry, double oscMHz = 20, int romBaud = 19200)
    {
        _stage1Entry = stage1Entry;
        _kernelEntry = kernelEntry;
        _oscMHz = oscMHz;
        _devBaud = _romBaud = romBaud;
        var rnd = new Random(1);
        for (int i = 0; i < Flash.Length; i++) Flash[i] = (ushort)rnd.Next(0, 0x10000);   // 이전 펌웨어
    }

    public ushort[] Flash { get; } = new ushort[0x10000];

    public ushort Ram(uint addr) => _ram.TryGetValue(addr, out ushort v) ? v : (ushort)0;

    /// <summary>가상 시계 (ms)</summary>
    public double NowMs { get; private set; }

    /// <summary>트랜시버 상한: 이보다 빠르면 양방향 바이트가 깨짐</summary>
    public int MaxBaud { get; set; } = 1_000_000;

    /// <summary>장치 → PC 방향만의 상한 (PC → 장치는 되는데 응답만 깨지는 링크)</summary>
    public int MaxBaudDeviceToPc { get; set; } = int.MaxValue;

    /// <summary>응답을 n번에 한 번 버림 (재전송 시험)</summary>
    public int DropEveryNthResponse { get; set; }

    /// <summary>이 명령의 응답을 처음 n번 버림 (명령별 손실 시험). 같은 seq 재전송에 대한 응답도 셈</summary>
    public Dictionary<byte, int> DropResponses { get; } = new();

    /// <summary>응답 앞에 잡음 · 깨진 프레임을 n번에 한 번 끼움</summary>
    public int GarbageBeforeEveryNthResponse { get; set; }

    /// <summary>프레임 명령을 n개 처리한 뒤 케이블이 빠짐 (이후 쓰기 · 읽기에서 IOException)</summary>
    public int UnplugAfterCommands { get; set; }

    public bool Unplugged { get; private set; }

    /// <summary>Microwire EEPROM 내용 (null = 커널이 EEREAD 미지원인 옛 커널 흉내)</summary>
    public ushort[]? Eeprom { get; set; } = Enumerable.Repeat((ushort)0xFFFF, 256).ToArray();

    /// <summary>이 주소는 쓰기가 안 먹음 (EEPROM 쓰기 실패 흉내)</summary>
    public int EepromStuckAddress { get; set; } = -1;

    /// <summary>실제로 쓴 EEPROM 워드 주소 순서 (같은 값이면 쓰지 않음)</summary>
    public List<int> EepromWrites { get; } = new();

    /// <summary>CSM 잠김 흉내 (ERASE · PROG가 Flash 오류 0xC5)</summary>
    public bool CsmLocked { get; set; }

    /// <summary>커널 부 버전. 1이면 쓰는 동안 받지 못하는 옛 커널 (그 사이 온 프레임은 사라짐)</summary>
    public byte KernelMinor { get; set; } = 3;

    /// <summary>v1.2 커널인데도 쓰는 동안 온 프레임을 잃음 (실보드에서 RX FIFO가 넘치는 경우 흉내)</summary>
    public bool LoseFramesWhileBusy { get; set; }

    /// <summary>워드당 쓰기 시간 (가상 µs, 데이터시트 일반값 50)</summary>
    public double ProgramUsPerWord { get; set; }

    /// <summary>PROG 요청을 n번에 한 번 버림 (블록 유실 시험)</summary>
    public int DropEveryNthProgram { get; set; }

    /// <summary>ROM이 한 번에 받을 수 있는 바이트 수. 넘는 바이트는 잃음 (0 = 제한 없음)</summary>
    public int RomMaxBurst { get; set; }

    /// <summary>지금까지 가장 많이 겹친 블록 수 (쓰는 중 + 대기)</summary>
    public int MaxQueuedPrograms { get; private set; }

    private readonly Queue<double> _programEnds = new();

    /// <summary>섹터당 지우기 시간 (가상 ms)</summary>
    public double EraseMs { get; set; } = 0;

    public int EraseCount { get; private set; }
    public int ProgramCount { get; private set; }
    public int CrcCount { get; private set; }

    /// <summary>지운 섹터 이름 순서</summary>
    public List<char> ErasedSectors { get; } = new();

    public int BaudRate => _pcBaud;

    /// <summary>이 보율을 넘으면 긴 프레임(64바이트 초과)만 깨짐 (PING은 되는 불안정한 링크)</summary>
    public int MaxBaudLongFrames { get; set; } = int.MaxValue;

    /// <summary>전원이 꺼진 장치 흉내</summary>
    public bool NoResponse { get; set; }

    /// <summary>PC 포트가 받아들이는 최고 보율 (메인보드 COM 흉내). 넘으면 SerialPort처럼 예외</summary>
    public int PortMaxBaud { get; set; } = int.MaxValue;

    public void SetBaud(int baud)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(baud, PortMaxBaud);
        _pcBaud = baud;
    }

    public void DiscardInput()
    {
        CheckPlug();
        _out.Clear();
    }

    public void Drain() { }

    public void Dispose() { }

    private bool Match(double a, double b) => Math.Abs(a - b) / b < 0.03 && a <= MaxBaud;

    private void CheckPlug()
    {
        if (Unplugged) throw new IOException("가상 장치: 케이블 빠짐");
    }

    /// <summary>proto.c: BAUD 뒤 1초 안에 새 보율로 정상 프레임이 없으면 이전 보율로 복귀</summary>
    private void Tick()
    {
        if (_baudProbation && NowMs - _probationStartMs > 1000)
        {
            _devBaud = _prevBaud;
            _baudProbation = false;
        }
    }

    public int ReadByte(int timeoutMs)
    {
        CheckPlug();
        Tick();
        while (_out.Count > 0)
        {
            var (b, baud, ready) = _out.Peek();
            if (ready > NowMs + Math.Max(1, timeoutMs)) break;      // 장치가 아직 쓰는 중
            _out.Dequeue();
            NowMs = Math.Max(NowMs, ready);
            NowMs += 10000.0 / Math.Max(1, baud);
            if (Match(baud, _pcBaud) && baud <= MaxBaudDeviceToPc) return b;
        }
        NowMs += Math.Max(1, timeoutMs);
        Tick();
        return -1;
    }

    private void Send(params byte[] bytes)
    {
        foreach (byte b in bytes) _out.Enqueue((b, _devBaud, _busyUntilMs));
    }

    /// <summary>true면 보낸 바이트 수 ÷ 보율만큼 실제로 기다림 (시연용)</summary>
    public bool PaceWithBaud { get; set; }

    public void Write(ReadOnlySpan<byte> data)
    {
        CheckPlug();
        if (PaceWithBaud && _pcBaud > 0) Thread.Sleep(Math.Max(1, data.Length * 10000 / _pcBaud));
        NowMs += data.Length * 10000.0 / Math.Max(1, _pcBaud);
        Tick();
        if (data.Length > 64 && _pcBaud > MaxBaudLongFrames) return;
        if (NoResponse || !Match(_pcBaud, _devBaud)) return;    // 장치가 못 알아들음 (잡음으로 버려짐)
        if (_mode == Mode.RomStream && RomMaxBurst > 0 && data.Length > RomMaxBurst) data = data[..RomMaxBurst];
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
            if (len > Frame.MaxPayload || (len & 1) != 0)     // proto.c rx_frame: 길이 초과 · 홀수 길이는 버림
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

    private static byte[] FlashResult(byte st, ushort code) => [st, (byte)code, (byte)(code >> 8)];

    private void Handle(byte cmd, byte seq, byte[] p)
    {
        _baudProbation = false;
        if (UnplugAfterCommands > 0 && ++_commands > UnplugAfterCommands)
        {
            Unplugged = true;
            return;
        }
        if (_busyUntilMs > NowMs && (KernelMinor < 2 || LoseFramesWhileBusy)) return;
        if (cmd == Cmd.Program && DropEveryNthProgram > 0 && ++_frames % DropEveryNthProgram == 0) return;
        // PING · BAUD는 다시 실행해도 같음 (BAUD 응답을 잃으면 장치가 복귀한 뒤 재전송이 다시 전환해야 함)
        int kept = _kept.FindIndex(k => k.Seq == seq);
        if (kept >= 0 && cmd is not (Cmd.Ping or Cmd.Baud))
        {
            Respond(cmd, _kept[kept].Resp);
            return;
        }
        var r = new List<byte>();
        Action? after = null;
        bool kernel = _mode == Mode.Kernel;
        switch (cmd)
        {
            case Cmd.Ping:
                // stage1 v1.1 / kernel v1.3 + Flash API 버전
                r.AddRange(new byte[] { Status.Ok, (byte)(kernel ? 2 : 1), 1, kernel ? KernelMinor : (byte)1 });
                if (kernel) Frame.PutU16(r, FlashApiVersion);
                break;
            case Cmd.Write when !kernel:
            {
                // stage1.c: 0x8000~0xB7FF만 (1단 로더 자신 · M0/M1 보호)
                if (p.Length < 4) { r.Add(Status.BadLength); break; }
                uint addr = Frame.U32(p, 0);
                int n = (p.Length - 4) / 2;
                if (n == 0 || addr < 0x8000 || addr + n - 1 > 0xB7FF) { r.Add(Status.BadAddress); break; }
                for (int i = 0; i < n; i++) _ram[addr + (uint)i] = Frame.U16(p, 4 + 2 * i);
                r.Add(Status.Ok);
                break;
            }
            case Cmd.Go when !kernel:
                if (p.Length < 4) { r.Add(Status.BadLength); break; }
                r.Add(Status.Ok);
                after = () =>
                {
                    if (Frame.U32(p, 0) != _kernelEntry) throw new InvalidOperationException("커널 진입점이 아님");
                    _mode = Mode.Kernel;
                    _kept.Clear();
                };
                break;
            case Cmd.Baud:
            {
                if (p.Length < 2) { r.Add(Status.BadLength); break; }
                ushort brr = Frame.U16(p, 0);
                r.Add(Status.Ok);
                after = () =>
                {
                    _prevBaud = _devBaud;
                    _devBaud = _lspclk / ((brr + 1) * 8.0);
                    _baudProbation = true;
                    _probationStartMs = NowMs;
                };
                break;
            }
            case Cmd.Erase when kernel:
            {
                if (p.Length < 2) { r.Add(Status.BadLength); break; }
                ushort mask = (ushort)(Frame.U16(p, 0) & 0x000F);
                if (mask == 0) { r.Add(Status.BadAddress); break; }
                if (CsmLocked) { r.AddRange(FlashResult(Status.FlashError, Status.CsmLocked)); break; }
                for (int s = 0; s < 4; s++)
                {
                    if ((mask & F2808.Sectors[s].Mask) == 0) continue;
                    Array.Fill(Flash, (ushort)0xFFFF, (int)(F2808.Sectors[s].Start - F2808.FlashStart), (int)F2808.SectorWords);
                    ErasedSectors.Add(F2808.Sectors[s].Name);
                    NowMs += EraseMs;
                }
                EraseCount++;
                r.AddRange(FlashResult(Status.Ok, 0));
                break;
            }
            case Cmd.Program when kernel:
            {
                if (p.Length < 6) { r.Add(Status.BadLength); break; }
                uint addr = Frame.U32(p, 0);
                int n = (p.Length - 4) / 2;
                if (addr < F2808.FlashStart || addr + n - 1 > F2808.FlashEnd) { r.Add(Status.BadAddress); break; }
                bool csm = false;
                for (int i = 0; i < n; i++)
                    if (addr + i >= F2808.CsmPwlStart && Frame.U16(p, 4 + 2 * i) != 0xFFFF) csm = true;
                if (csm) { r.Add(Status.BadAddress); break; }
                if (CsmLocked) { r.AddRange(FlashResult(Status.FlashError, Status.CsmLocked)); break; }
                byte st = Status.Ok;
                for (int i = 0; i < n; i++)
                {
                    int idx = (int)(addr - F2808.FlashStart) + i;
                    ushort want = Frame.U16(p, 4 + 2 * i);
                    Flash[idx] &= want;
                    if (Flash[idx] != want) st = Status.VerifyError;
                }
                ProgramCount++;
                while (_programEnds.TryPeek(out double end) && end <= NowMs) _programEnds.Dequeue();
                _busyUntilMs = Math.Max(NowMs, _busyUntilMs) + n * ProgramUsPerWord / 1000;
                _programEnds.Enqueue(_busyUntilMs);
                MaxQueuedPrograms = Math.Max(MaxQueuedPrograms, _programEnds.Count);
                r.AddRange(FlashResult(st, 0));
                break;
            }
            case Cmd.Crc when kernel:
            {
                if (p.Length < 8) { r.Add(Status.BadLength); break; }
                uint addr = Frame.U32(p, 0), count = Frame.U32(p, 4);
                if (count == 0 || addr < F2808.FlashStart || addr > F2808.FlashEnd || count > F2808.FlashEnd - addr + 1)
                {
                    r.Add(Status.BadAddress);
                    break;
                }
                uint crc = Crc.Crc32Words(Flash.AsSpan((int)(addr - F2808.FlashStart), (int)count));
                CrcCount++;
                r.Add(Status.Ok);
                Frame.PutU32(r, crc);
                break;
            }
            case Cmd.EeRead when kernel && Eeprom != null:
            {
                if (p.Length < 4) { r.Add(Status.BadLength); break; }
                int addr = Frame.U16(p, 0), n = Frame.U16(p, 2);
                if (n == 0 || n > 7 || addr + n > 256) { r.Add(Status.BadAddress); break; }
                r.Add(Status.Ok);
                for (int i = 0; i < n; i++) Frame.PutU16(r, Eeprom[addr + i]);
                break;
            }
            case Cmd.EeWrite when kernel && Eeprom != null && KernelMinor >= 3:
            {
                if (p.Length < 6) { r.Add(Status.BadLength); break; }
                int addr = Frame.U16(p, 0), n = Frame.U16(p, 2);
                if (n == 0 || n > 7 || addr + n > 128) { r.Add(Status.BadAddress); break; }
                if (p.Length < 4 + 2 * n) { r.Add(Status.BadLength); break; }
                byte st = Status.Ok;
                int i = 0;
                for (; i < n; i++)
                {
                    ushort v = Frame.U16(p, 4 + 2 * i);
                    if (Eeprom[addr + i] == v) continue;
                    if (addr + i == EepromStuckAddress) { st = Status.VerifyError; break; }
                    Eeprom[addr + i] = v;
                    EepromWrites.Add(addr + i);
                }
                if (st == Status.Ok) r.Add(st);
                else r.AddRange(FlashResult(st, (ushort)(addr + i)));
                break;
            }
            case Cmd.Reset when kernel:
                r.Add(Status.Ok);
                after = () => { _mode = Mode.Rom; _devBaud = _romBaud; _romStream.Clear(); _kept.Clear(); };
                break;
            default:
                r.Add(Status.BadCommand);
                break;
        }
        byte[] resp = Frame.Build((byte)(cmd | 0x80), seq, r.ToArray(), response: true);
        if (kept >= 0) _kept.RemoveAt(kept);
        _kept.Add((seq, resp));
        if (_kept.Count > (kernel && KernelMinor >= 2 ? 8 : 1)) _kept.RemoveAt(0);
        Respond(cmd, resp);
        after?.Invoke();
    }

    private void Respond(byte cmd, byte[] resp)
    {
        _responses++;
        if (DropEveryNthResponse > 0 && _responses % DropEveryNthResponse == 0) return;
        if (DropResponses.TryGetValue(cmd, out int left) && left > 0)
        {
            DropResponses[cmd] = left - 1;
            return;
        }
        if (GarbageBeforeEveryNthResponse > 0 && _responses % GarbageBeforeEveryNthResponse == 0)
        {
            // 잡음 + 시작 표시는 맞지만 CRC가 틀린 프레임
            var bad = (byte[])resp.Clone();
            bad[^1] ^= 0xFF;
            Send(0x00, 0x5A, 0x13);
            Send(bad);
        }
        Send(resp);
    }
}
