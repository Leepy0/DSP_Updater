using System.Diagnostics;

namespace DspUpdater.Core;

public enum UpdateStage { WaitDevice, LoadStage1, SwitchBaud, LoadKernel, Erase, Program, Verify, Finalize, Done }

public enum LogLevel { Info, Warn, Error }

public sealed record UpdateOptions
{
    /// <summary>ROM SCI 부트 단계 보율 (자동 보율 맞춤, TI 권장 저속)</summary>
    public int RomBaud { get; init; } = 19200;

    /// <summary>PLL을 올린 직후 쓰는 보율 (어떤 RS232 트랜시버로도 동작)</summary>
    public int SafeBaud { get; init; } = 115200;

    /// <summary>목표 보율. 실패하면 SafeBaud로 내려감</summary>
    public int TargetBaud { get; init; } = 115200;

    public double OscMHz { get; init; } = 20;
    public double SysclkMHz { get; init; } = 100;

    /// <summary>false면 이미지가 쓰는 섹터만 지움</summary>
    public bool EraseAll { get; init; } = true;

    /// <summary>장치 전원을 켜기를 기다리는 시간</summary>
    public int WaitDeviceSeconds { get; init; } = 60;

    public int EraseTimeoutMs { get; init; } = 20000;
}

public sealed record UpdateProgress(UpdateStage Stage, double Overall, double StageFraction, string Message, int Baud,
                                    TimeSpan Elapsed, TimeSpan? Remaining);

public sealed record UpdateResult(TimeSpan Elapsed, int Baud, int Retries, uint Crc32, int WordsProgrammed,
                                  IReadOnlyDictionary<UpdateStage, TimeSpan> StageTimes, int RequestedBaud = 0,
                                  AgvIdentity? Agv = null)
{
    /// <summary>목표 보율을 못 쓰고 안전 보율로 내려갔는지</summary>
    public bool BaudFellBack => RequestedBaud > Baud;
}

/// <summary>1단 로더 · 플래시 커널 부트 테이블 묶음</summary>
public sealed record LoaderSet(BootTable Stage1, BootTable Kernel, string Source)
{
    public static LoaderSet FromBytes(byte[] stage1, byte[] kernel, string source) =>
        new(BootTable.TryRead(stage1) ?? throw new InvalidDataException("1단 로더 파일이 부트 테이블 형식 아님"),
            BootTable.TryRead(kernel) ?? throw new InvalidDataException("플래시 커널 파일이 부트 테이블 형식 아님"),
            source);
}

/// <summary>
/// 업데이트 전체 절차 (docs/protocol.md). 동기 실행이므로 Task.Run으로 호출.
/// ROM SCI 부트 → 1단 로더(PLL · 보율) → 커널 → erase → program → CRC 검증 → 진입점 기록
/// </summary>
public sealed class UpdateSession
{
    private readonly ISerialLink _link;
    private readonly LoaderSet _loaders;
    private readonly FirmwareImage _image;
    private readonly UpdateOptions _opt;
    private readonly IProgress<UpdateProgress>? _progress;
    private readonly Action<LogLevel, string>? _log;
    private readonly DeviceClient _dev;
    private readonly Stopwatch _sw = new();
    private readonly Dictionary<UpdateStage, double> _weights = new();
    private readonly Dictionary<UpdateStage, TimeSpan> _stageTimes = new();
    private UpdateStage _stage;
    private TimeSpan _stageStart;

    public UpdateSession(ISerialLink link, LoaderSet loaders, FirmwareImage image, UpdateOptions opt,
                         IProgress<UpdateProgress>? progress = null, Action<LogLevel, string>? log = null)
    {
        _link = link;
        _loaders = loaders;
        _image = image;
        _opt = opt;
        _progress = progress;
        _log = log;
        _dev = new DeviceClient(link);
    }

    /// <summary>erase를 시작했는지 (이후 중단하면 장치에 앱이 없음)</summary>
    public bool FlashTouched { get; private set; }

    public int CurrentBaud => _link.BaudRate;

    /// <summary>지금(또는 실패한) 단계</summary>
    public UpdateStage Stage => _stage;

    /// <summary>EEPROM에서 읽은 AGV TYPE·ID (읽기 전이거나 실패하면 null)</summary>
    public AgvIdentity? Agv { get; private set; }

    /// <summary>AGV TYPE·ID를 읽었을 때 (작업 스레드에서 호출)</summary>
    public event Action<AgvIdentity>? AgvRead;

    public UpdateResult Run(CancellationToken ct)
    {
        _sw.Restart();
        double lspclk = F2808.SysclkMHz(_opt.OscMHz, F2808.PllDiv(_opt.OscMHz, _opt.SysclkMHz)) * 1e6;
        var chunks = PlanChunks();
        int[] sectors = (_opt.EraseAll ? Enumerable.Range(0, 4) : _image.UsedSectors).ToArray();
        Estimate(chunks.Sum(c => c.Words.Length), sectors.Length);

        WaitDevice(ct);
        LoadStage1(lspclk, ct);
        SwitchBaud(lspclk, ct);
        LoadKernel(ct);
        ReadAgv(ct);
        Erase(sectors, ct);
        int programmed = Program(chunks, ct);
        Verify(ct);
        Finalize(ct);

        Begin(UpdateStage.Done, "완료");
        Report(1, "업데이트 완료");
        Log(LogLevel.Info, $"완료: {_sw.Elapsed.TotalSeconds:0.0}초, {_link.BaudRate} bps, 재전송 {_dev.Retries}회, CRC32 0x{_image.Crc32:X8}");
        return new UpdateResult(_sw.Elapsed, _link.BaudRate, _dev.Retries, _image.Crc32, programmed, _stageTimes, _opt.TargetBaud, Agv);
    }

    // ───────────── 0. 장치 대기 (자동 보율 맞춤) ─────────────

    private void WaitDevice(CancellationToken ct)
    {
        Begin(UpdateStage.WaitDevice, "부트 점퍼 꽂은 상태로 장치 전원 켜기");
        _link.SetBaud(_opt.RomBaud);
        var sw = Stopwatch.StartNew();
        int noise = 0;              // 'A'가 아닌 응답 바이트 수: 장치는 켜졌지만 SCI 부트가 아님
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            double t = sw.Elapsed.TotalSeconds;
            if (t > _opt.WaitDeviceSeconds)
            {
                if (noise > 0)
                    throw new LinkException("장치 응답 있으나 SCI 부트 모드 아님",
                        "부트 점퍼 꽂고 장치 전원 재투입 후 다시 시도 · 앱 펌웨어가 이 포트로 데이터 송신 중일 수 있음");
                throw new LinkException($"{_opt.WaitDeviceSeconds}초 동안 장치 응답 없음",
                    "COM 포트 · 케이블 연결 · 장치 전원 확인 후 다시 시도");
            }
            _link.DiscardInput();
            _link.Write(new[] { (byte)'A' });
            int b = _link.ReadByte(150);
            if (b == 'A') break;
            if (b >= 0) noise++;
            int left = (int)Math.Ceiling(_opt.WaitDeviceSeconds - t);
            string hint = noise >= 3
                ? "장치 응답 있으나 부트 모드 아님 · 부트 점퍼 확인 후 전원 재투입"
                : t >= 10
                    ? "응답 없음 · COM 포트 · 케이블 · 전원 확인"
                    : "케이블 연결 · 부트 점퍼 확인 후 장치 전원 켜기";
            Report(0, $"{hint} (남은 {left}초)");
        }
        Thread.Sleep(5);
        _link.DiscardInput();
        Log(LogLevel.Info, $"ROM 부트로더 응답 ({_opt.RomBaud} bps)");
    }

    // ───────────── 1. 1단 로더 (ROM, 바이트별 echo) ─────────────

    private void LoadStage1(double lspclkHz, CancellationToken ct)
    {
        Begin(UpdateStage.LoadStage1, "1단 로더 보내는 중");
        int div = F2808.PllDiv(_opt.OscMHz, _opt.SysclkMHz);
        var (brr, actual, err) = F2808.Brr(lspclkHz, _opt.SafeBaud);
        if (Math.Abs(err) > 2.5)
            throw new InvalidOperationException($"{_opt.SafeBaud} bps 설정 불가 (오차 {err:0.0}%) · 크리스탈 설정 확인");

        // 1단 로더 설정 블록 패치 (원본은 그대로 두고 복사본에)
        var stage1 = BootTable.Parse(_loaders.Stage1.ToStream());
        if (stage1.WordAt(F2808.Stage1ConfigAddr) != F2808.Stage1ConfigMagic ||
            !stage1.TryPatch(F2808.Stage1ConfigAddr + 1, new[] { (ushort)div, (ushort)0, brr }))
            throw new InvalidDataException("1단 로더에 설정 블록(0xB800, 매직 0x5331) 없음 · firmware/stage1 재빌드 필요");
        Log(LogLevel.Info, $"PLL DIV={div} (SYSCLK {F2808.SysclkMHz(_opt.OscMHz, div):0.#} MHz), 안전 보율 BRR={brr} ({actual:0} bps)");

        byte[] stream = stage1.ToStream();
        for (int i = 0; i < stream.Length; i++)
        {
            if ((i & 31) == 0)
            {
                ct.ThrowIfCancellationRequested();
                Report((double)i / stream.Length, $"1단 로더 보내는 중 {i}/{stream.Length} 바이트");
            }
            _link.Write(stream.AsSpan(i, 1));
            int echo = _link.ReadByte(500);
            if (echo != stream[i])
                throw new LinkException(echo < 0
                    ? $"ROM 부트로더 echo 없음 ({i}번째 바이트) · 장치 전원 재투입 후 다시 시도"
                    : $"ROM 부트로더 echo 불일치 ({i}번째 바이트) · ROM 보율 낮추기");
        }

        // 1단 로더 시작 신호 (ROM 보율)
        int ready = -1;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 2000 && ready != 0xC3) ready = _link.ReadByte(200);
        if (ready != 0xC3) throw new LinkException("1단 로더 시작 신호 없음");
        Log(LogLevel.Info, $"1단 로더 실행 ({stream.Length} 바이트, {Elapsed(UpdateStage.LoadStage1):0.0}초)");
    }

    // ───────────── 2. 보율 전환 ─────────────

    private void SwitchBaud(double lspclkHz, CancellationToken ct)
    {
        Begin(UpdateStage.SwitchBaud, "고속 통신으로 전환 중");
        Thread.Sleep(30);   // PLL 잠금 · BRR 변경 대기
        _link.SetBaud(_opt.SafeBaud);
        _link.DiscardInput();
        var (role, _, _) = _dev.Ping(300, 6, ct);
        if (role != 1) throw new LinkException($"1단 로더가 아닌 장치 응답 (role {role})");
        Report(0.5, $"{_opt.SafeBaud} bps 연결");

        if (_opt.TargetBaud > _opt.SafeBaud)
        {
            var (brr, _, err) = F2808.Brr(lspclkHz, _opt.TargetBaud);
            if (Math.Abs(err) > 2.5)
            {
                Log(LogLevel.Warn, $"{_opt.TargetBaud} bps 오차 큼 ({err:0.0}%) → {_opt.SafeBaud} bps 사용");
            }
            else if (!TryBaud(_opt.TargetBaud, brr, _opt.SafeBaud, ct))
            {
                Log(LogLevel.Warn, $"{_opt.TargetBaud} bps 통신 실패 → {_opt.SafeBaud} bps로 진행 · 트랜시버 상한 확인 필요");
            }
        }
        Log(LogLevel.Info, $"통신 속도 {_link.BaudRate} bps");
    }

    /// <summary>BAUD 명령 → PC도 전환 → PING. 실패하면 이전 보율로 복귀 (장치는 1초 뒤 스스로 복귀)</summary>
    private bool TryBaud(int baud, ushort brr, int fallback, CancellationToken ct)
    {
        _dev.SetBaud(brr, ct);
        _link.SetBaud(baud);
        Thread.Sleep(10);
        try
        {
            _dev.Ping(150, 3, ct);
            return true;
        }
        catch (LinkException)
        {
            _link.SetBaud(fallback);
            Thread.Sleep(1300);
            _dev.Ping(300, 3, ct);
            return false;
        }
    }

    // ───────────── 3. 커널 ─────────────

    private void LoadKernel(CancellationToken ct)
    {
        Begin(UpdateStage.LoadKernel, "플래시 커널 보내는 중");
        // 커널 설정 블록: 실제 SYSCLK(kHz) → Flash API 스케일 계수. 틀리면 플래시 타이밍이 어긋나므로 필수
        BootTable k = BootTable.Parse(_loaders.Kernel.ToStream());
        uint khz = (uint)Math.Round(F2808.SysclkMHz(_opt.OscMHz, F2808.PllDiv(_opt.OscMHz, _opt.SysclkMHz)) * 1000);
        if (k.WordAt(F2808.KernelConfigAddr) != F2808.KernelConfigMagic ||
            !k.TryPatch(F2808.KernelConfigAddr + 1, new[] { (ushort)khz, (ushort)(khz >> 16) }))
            throw new InvalidDataException("플래시 커널에 설정 블록(0x8000, 매직 0x4B31) 없음 · firmware/kernel 재빌드 필요");
        int total = k.TotalWords, done = 0;
        foreach (Block b in k.Blocks)
        {
            for (int off = 0; off < b.Words.Length; off += Frame.MaxDataWords)
            {
                int n = Math.Min(Frame.MaxDataWords, b.Words.Length - off);
                _dev.WriteRam(b.Address + (uint)off, b.Words.AsSpan(off, n), ct);
                done += n;
                Report((double)done / total, $"플래시 커널 보내는 중 {done * 2 / 1024.0:0.0}/{total * 2 / 1024.0:0.0} KB");
            }
        }
        try
        {
            _dev.Go(k.Entry, ct);
        }
        catch (Exception ex) when (ex is LinkException or DeviceException)
        {
            // GO 응답을 잃으면 재전송은 이미 실행 중인 커널이 받음 → PING으로 확인
            Log(LogLevel.Warn, "GO 응답 없음, 커널 실행 여부 확인");
        }
        Thread.Sleep(50);
        var (role, major, minor) = _dev.Ping(300, 6, ct);
        if (role != 2) throw new LinkException($"플래시 커널 시작 실패 (role {role})");
        Log(LogLevel.Info, $"플래시 커널 v{major}.{minor} 실행 ({total} 워드, {Elapsed(UpdateStage.LoadKernel):0.0}초)");
    }

    // ───────────── 3-1. EEPROM의 AGV TYPE·ID (기록용, 실패해도 업데이트 계속) ─────────────

    private void ReadAgv(CancellationToken ct)
    {
        try
        {
            Agv = AgvIdentity.Parse(_dev.EeRead(0, AgvIdentity.ParamWords, ct));
            Log(Agv.ChecksumOk && Agv.InRange ? LogLevel.Info : LogLevel.Warn, Agv.Text);
            AgvRead?.Invoke(Agv);
        }
        catch (DeviceException de) when (de.StatusCode == Status.BadCommand)
        {
            Log(LogLevel.Warn, "AGV TYPE·ID 미확인 · 커널이 EEPROM 읽기 미지원 (로더 갱신 필요)");
        }
        catch (DeviceException de)
        {
            Log(LogLevel.Warn, $"AGV TYPE·ID 미확인 · EEPROM 읽기 오류 ({de.Message})");
        }
    }

    // ───────────── 4. 지우기 ─────────────

    private void Erase(int[] sectors, CancellationToken ct)
    {
        Begin(UpdateStage.Erase, "플래시 지우는 중");
        for (int i = 0; i < sectors.Length; i++)
        {
            var (name, _, mask) = F2808.Sectors[sectors[i]];
            Report((double)i / sectors.Length, $"섹터 {name} 지우는 중 ({i + 1}/{sectors.Length})");
            FlashTouched = true;
            var t = Stopwatch.StartNew();
            _dev.Erase(mask, _opt.EraseTimeoutMs, ct);
            Log(LogLevel.Info, $"섹터 {name} 지움 {t.Elapsed.TotalSeconds:0.00}초");
        }
    }

    // ───────────── 5. 쓰기 ─────────────

    private int Program(List<Block> chunks, CancellationToken ct)
    {
        Begin(UpdateStage.Program, "펌웨어 쓰는 중");
        int total = Math.Max(1, chunks.Sum(c => c.Words.Length)), done = 0;
        foreach (Block c in chunks)
        {
            ct.ThrowIfCancellationRequested();
            double frameMs = (c.Words.Length * 2 + 12) * 10_000.0 / _link.BaudRate;
            _dev.Program(c.Address, c.Words, (int)(frameMs * 2) + 1500, ct);
            done += c.Words.Length;
            Report((double)done / total, $"펌웨어 쓰는 중 {done * 2 / 1024.0:0.0}/{total * 2 / 1024.0:0.0} KB");
        }
        Log(LogLevel.Info, $"{done} 워드 기록 ({Elapsed(UpdateStage.Program):0.0}초, 빈 블록 건너뜀)");
        return done;
    }

    // ───────────── 6. 검증 ─────────────

    private void Verify(CancellationToken ct)
    {
        Begin(UpdateStage.Verify, "CRC 검증 중");
        var regions = SplitAroundEntry(_image.Segments).ToList();
        for (int i = 0; i < regions.Count; i++)
        {
            Block r = regions[i];
            uint expected = Crc.Crc32Words(r.Words);
            uint actual = _dev.Crc32(r.Address, (uint)r.Words.Length, 15000, ct);
            if (actual != expected)
                throw new InvalidOperationException(
                    $"검증 실패: 0x{r.Address:X6}부터 {r.Words.Length} 워드 CRC 불일치 (기대 0x{expected:X8}, 장치 0x{actual:X8}) · 다시 업데이트 필요");
            Report((double)(i + 1) / regions.Count, $"CRC 검증 {i + 1}/{regions.Count}");
        }
        Log(LogLevel.Info, $"CRC 검증 통과 ({regions.Count}개 구간)");
    }

    // ───────────── 7. 진입점 ─────────────

    private void Finalize(CancellationToken ct)
    {
        Begin(UpdateStage.Finalize, "진입점 기록 중");
        ushort[] entry = { _image.WordAt(F2808.EntryPoint)!.Value, _image.WordAt(F2808.EntryPoint + 1)!.Value };
        _dev.Program(F2808.EntryPoint, entry, 2000, ct);
        uint crc = _dev.Crc32(F2808.EntryPoint, 2, 2000, ct);
        if (crc != Crc.Crc32Words(entry)) throw new InvalidOperationException("진입점 검증 실패 · 다시 업데이트 필요");
        Report(1, "진입점 기록 완료");
    }

    // ───────────── 계획 ─────────────

    /// <summary>쓸 블록: 진입점 제외, 섹터 경계 · 512워드로 자르고, 전부 0xFFFF인 블록은 건너뜀</summary>
    internal List<Block> PlanChunks()
    {
        var list = new List<Block>();
        foreach (Block seg in SplitAroundEntry(_image.Segments))
        {
            int off = 0;
            while (off < seg.Words.Length)
            {
                uint addr = seg.Address + (uint)off;
                uint sectorEnd = F2808.FlashStart + ((addr - F2808.FlashStart) / F2808.SectorWords + 1) * F2808.SectorWords;
                int n = (int)Math.Min(Math.Min(Frame.MaxDataWords, seg.Words.Length - off), sectorEnd - addr);
                ushort[] words = seg.Words.AsSpan(off, n).ToArray();
                if (words.Any(w => w != 0xFFFF)) list.Add(new Block(addr, words));
                off += n;
            }
        }
        return list;
    }

    /// <summary>진입점 2워드를 뺀 구간들</summary>
    private static IEnumerable<Block> SplitAroundEntry(IEnumerable<Block> segments)
    {
        uint e0 = F2808.EntryPoint, e1 = F2808.EntryPoint + 1;
        foreach (Block s in segments)
        {
            if (s.End < e0 || s.Address > e1)
            {
                yield return s;
                continue;
            }
            if (s.Address < e0) yield return new Block(s.Address, s.Words[..(int)(e0 - s.Address)]);
            if (s.End > e1) yield return new Block(e1 + 1, s.Words[(int)(e1 + 1 - s.Address)..]);
        }
    }

    // ───────────── 진행률 ─────────────

    private void Estimate(int programWords, int sectorCount)
    {
        double rom = _loaders.Stage1.ToStream().Length * 2 * 10.0 / _opt.RomBaud + 0.002 * _loaders.Stage1.ToStream().Length;
        double baud = Math.Max(_opt.SafeBaud, _opt.TargetBaud);
        _weights[UpdateStage.WaitDevice] = 0.5;
        _weights[UpdateStage.LoadStage1] = rom;
        _weights[UpdateStage.SwitchBaud] = 0.3;
        _weights[UpdateStage.LoadKernel] = _loaders.Kernel.TotalWords * 2 * 10.0 / baud + 0.2;
        _weights[UpdateStage.Erase] = sectorCount * 2.0;
        _weights[UpdateStage.Program] = programWords * 2 * 10.0 / baud + programWords * 50e-6 + programWords / 512.0 * 0.01;
        _weights[UpdateStage.Verify] = 0.5;
        _weights[UpdateStage.Finalize] = 0.1;
    }

    /// <summary>예상 소요 시간(초): 장치 대기 제외</summary>
    public double EstimateSeconds()
    {
        if (_weights.Count == 0)
            Estimate(PlanChunks().Sum(c => c.Words.Length), _opt.EraseAll ? 4 : _image.UsedSectors.Count);
        return _weights.Where(kv => kv.Key != UpdateStage.WaitDevice).Sum(kv => kv.Value);
    }

    private void Begin(UpdateStage stage, string message)
    {
        if (_stageTimes.Count > 0 || stage != UpdateStage.WaitDevice) _stageTimes[_stage] = _sw.Elapsed - _stageStart;
        _stage = stage;
        _stageStart = _sw.Elapsed;
        Report(0, message);
    }

    private double Elapsed(UpdateStage s) => (_sw.Elapsed - _stageStart).TotalSeconds;

    private void Report(double stageFraction, string message)
    {
        if (_progress == null) return;
        double total = _weights.Values.Sum();
        double before = _weights.Where(kv => kv.Key < _stage).Sum(kv => kv.Value);
        double cur = _weights.TryGetValue(_stage, out double w) ? w : 0;
        double overall = _stage == UpdateStage.Done ? 1 : total > 0 ? Math.Clamp((before + cur * stageFraction) / total, 0, 1) : 0;
        TimeSpan? remaining = null;
        if (_stage is > UpdateStage.WaitDevice and < UpdateStage.Done)
        {
            double left = _weights.Where(kv => kv.Key > _stage).Sum(kv => kv.Value) + cur * (1 - stageFraction);
            remaining = TimeSpan.FromSeconds(left);
        }
        _progress.Report(new UpdateProgress(_stage, overall, stageFraction, message, _link.BaudRate, _sw.Elapsed, remaining));
    }

    private void Log(LogLevel level, string message) => _log?.Invoke(level, message);
}
