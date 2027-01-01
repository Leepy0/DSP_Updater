using System.Diagnostics;

namespace DspUpdater.Core;

public enum UpdateStage { WaitDevice, LoadStage1, SwitchBaud, LoadKernel, Erase, Program, Verify, Finalize, Done }

public enum LogLevel { Info, Warn, Error }

public sealed record UpdateOptions
{
    /// <summary>ROM SCI 부트 단계 보율 (자동 보율 맞춤, TI 권장 저속)</summary>
    public int RomBaud { get; init; } = 19200;

    /// <summary>
    /// 1단 로더를 보낼 때 echo를 묶어 확인하는 바이트 수. 1이면 한 바이트마다 echo를 기다림(변환기 지연이 바이트 수만큼 쌓임).
    /// ROM은 FIFO 없이 받으므로 보율 오차(최대 2.5%)로 밀리는 양이 한 바이트를 넘지 않게 32로 제한
    /// </summary>
    public int RomEchoWindow { get; init; } = 32;

    /// <summary>PLL을 올린 직후 쓰는 보율 (어떤 RS232 트랜시버로도 동작)</summary>
    public int SafeBaud { get; init; } = 115200;

    /// <summary>목표 보율. 실패하면 SafeBaud로 내려감</summary>
    public int TargetBaud { get; init; } = 115200;

    public double OscMHz { get; init; } = 20;
    public double SysclkMHz { get; init; } = 100;

    /// <summary>false면 이미지가 쓰는 섹터만 지움</summary>
    public bool EraseAll { get; init; } = true;

    /// <summary>장치 내용이 같아도 건너뛰지 않고 네 섹터를 모두 지우고 처음부터 다시 씀 (EraseAll보다 우선)</summary>
    public bool RewriteAll { get; init; }

    /// <summary>장치 응답을 기다리는 시간. null이면 제한 없음: 응답이 오거나 취소할 때까지 기다림 (연속 작업)</summary>
    public int? WaitDeviceSeconds { get; init; } = 60;

    /// <summary>
    /// 앞 작업의 커널이 장치에 아직 돌고 있으면 전원을 다시 켜지 않고 이어서 씀.
    /// 연속 작업에서 다음 장치를 기다릴 때는 false: 방금 끝낸 장치에 다시 붙지 않게
    /// </summary>
    public bool ReuseKernel { get; init; } = true;

    public int EraseTimeoutMs { get; init; } = 20000;

    /// <summary>지우기 응답이 끊겼을 때 커널이 다시 응답하기를 기다리는 시간 (지우기 중 전원 차단 방지)</summary>
    public int EraseRecoverSeconds { get; init; } = 30;

    /// <summary>
    /// 지울 섹터를 명령 하나로 지움 (시험용, 기본은 섹터마다 한 명령). Flash API는 마스크에 든 섹터를 D부터 A 순서로 지우므로
    /// 진입점 섹터가 마지막인 것은 같음. 지우는 동안에는 섹터 단위 진행 표시와 취소가 없음
    /// </summary>
    public bool EraseTogether { get; init; }
}

public sealed record UpdateProgress(UpdateStage Stage, double Overall, double StageFraction, string Message, int Baud,
                                    TimeSpan Elapsed, TimeSpan? Remaining);

public sealed record UpdateResult(TimeSpan Elapsed, int Baud, int Retries, uint Crc32, int WordsProgrammed,
                                  IReadOnlyDictionary<UpdateStage, TimeSpan> StageTimes, int RequestedBaud = 0,
                                  AgvIdentity? Agv = null, IReadOnlyList<char>? ErasedSectors = null)
{
    /// <summary>목표 보율을 못 쓰고 안전 보율로 내려갔는지</summary>
    public bool BaudFellBack => RequestedBaud > Baud;

    /// <summary>장치 플래시가 이미 이 펌웨어와 같아 지우기 · 쓰기를 하지 않음</summary>
    public bool Unchanged => ErasedSectors is { Count: 0 };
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
    private readonly FirmwareImage? _imageOrNull;
    private readonly UpdateOptions _opt;
    private readonly IProgress<UpdateProgress>? _progress;
    private readonly Action<LogLevel, string>? _log;
    private readonly DeviceClient _dev;
    private readonly Stopwatch _sw = new();
    private readonly Dictionary<UpdateStage, double> _weights = new();
    private readonly Dictionary<UpdateStage, TimeSpan> _stageTimes = new();
    private UpdateStage _stage;
    private TimeSpan _stageStart;
    private bool _eepromWrite;           // 커널 v1.3+ (EEWRITE)
    private int _programWindow = 1;     // 커널 v1.2+는 쓰는 동안 다음 블록을 받음 (LoadKernel에서 정함)

    /// <param name="image">null이면 연결만 가능 (Connect로 파라미터 읽기 · 쓰기)</param>
    public UpdateSession(ISerialLink link, LoaderSet loaders, FirmwareImage? image, UpdateOptions opt,
                         IProgress<UpdateProgress>? progress = null, Action<LogLevel, string>? log = null)
    {
        _link = link;
        _loaders = loaders;
        _imageOrNull = image;
        _opt = opt;
        _progress = progress;
        _log = log;
        _dev = new DeviceClient(link);
    }

    private FirmwareImage _image => _imageOrNull ?? throw new InvalidOperationException("펌웨어 파일 없음");

    /// <summary>erase를 시작했는지 (이후 중단하면 장치에 앱이 없음)</summary>
    public bool FlashTouched { get; private set; }

    public int CurrentBaud => _link.BaudRate;

    /// <summary>
    /// 소요 시간에서 뺄 시간: 장치 응답 대기와 지우기 전 확인 창. 사람이 움직이는 시간이라 예상 시간 · 평균과 비교할 수 없음
    /// </summary>
    public TimeSpan ExcludedWait { get; private set; }

    /// <summary>지금(또는 실패한) 단계</summary>
    public UpdateStage Stage => _stage;

    /// <summary>이번 연결에서 ROM 부트로 1단 로더까지 올림 (돌고 있던 커널에 이어 붙은 것이 아님)</summary>
    public bool LoadedFromRom { get; private set; }

    /// <summary>EEPROM에서 읽은 AGV TYPE·ID (읽기 전이거나 실패하면 null)</summary>
    public AgvIdentity? Agv { get; private set; }

    /// <summary>AGV TYPE·ID를 읽었을 때 (작업 스레드에서 호출)</summary>
    public event Action<AgvIdentity>? AgvRead;

    /// <summary>
    /// 지우기 직전 확인 (작업 스레드에서 호출, 플래시는 아직 그대로). false면 장치를 건드리지 않고 취소.
    /// 인수는 읽은 AGV 정보 (EEPROM 읽기 실패면 null)
    /// </summary>
    public Func<AgvIdentity?, bool>? ConfirmTarget { get; set; }

    /// <summary>처음 지우기 직전 한 번 (작업 스레드에서 호출). 여기서부터 끝날 때까지 장치에 펌웨어가 없음</summary>
    public Action? BeforeErase { get; set; }

    /// <summary>지울 섹터 (비교 결과). 지우기 전이면 null</summary>
    public IReadOnlyList<char>? EraseSectors { get; private set; }

    /// <summary>
    /// Run이나 Connect가 끝난 뒤 같은 연결에서 EEPROM 파라미터 읽기 · 쓰기. 커널은 전원을 끌 때까지 계속 돌고 있음.
    /// 링크를 닫기 전까지만 사용
    /// </summary>
    public ParameterSession Parameters() => new(_dev, _eepromWrite);

    /// <summary>펌웨어는 그대로 두고 커널까지만 올림 (파라미터만 읽기 · 쓰기)</summary>
    public void Connect(CancellationToken ct)
    {
        _sw.Restart();
        EstimateConnect();
        try
        {
            ConnectKernel(ct);
        }
        catch (LinkException le) when (le.Fix == null)
        {
            var (what, fix) = Friendly(_stage);
            throw new LinkException(what, fix, le.Message);
        }
    }

    private void ConnectKernel(CancellationToken ct)
    {
        double lspclk = F2808.SysclkMHz(_opt.OscMHz, F2808.PllDiv(_opt.OscMHz, _opt.SysclkMHz)) * 1e6;
        bool running = WaitDevice(ct);
        ExcludedWait = _sw.Elapsed;
        if (running)
        {
            JoinKernel(lspclk, ct);
        }
        else
        {
            LoadStage1(lspclk, ct);
            SwitchBaud(lspclk, ct);
            LoadKernel(ct);
        }
        ReadAgv(ct);
    }

    public UpdateResult Run(CancellationToken ct)
    {
        _sw.Restart();
        var chunks = PlanChunks();
        int[] sectors = CandidateSectors().ToArray();
        Estimate(chunks.Sum(c => c.Words.Length), sectors.Length);

        int programmed = 0;
        try
        {
            ConnectKernel(ct);
            TimeSpan askedAt = _sw.Elapsed;
            bool go = ConfirmTarget == null || ConfirmTarget(Agv);
            ExcludedWait += _sw.Elapsed - askedAt;
            if (!go)
            {
                Log(LogLevel.Warn, "지우기 전 확인에서 중단, 장치 변경 없음");
                throw new OperationCanceledException("지우기 전 확인에서 중단");
            }
            int[] erase = PlanErase(sectors, ct);
            EraseSectors = erase.Select(i => F2808.Sectors[i].Name).ToArray();
            if (erase.Length == 0)
            {
                Log(LogLevel.Info, "장치에 이미 같은 펌웨어 있음, 지우기와 쓰기 생략");
            }
            else
            {
                Erase(erase, ct);
                programmed = Program(chunks.Where(c => erase.Contains(F2808.SectorIndex(c.Address))).ToList(), ct);
                Verify(ct);
                if (!_image.KeepsBootloader) WriteEntryPoint();
            }
        }
        catch (LinkException le) when (le.Fix == null)
        {
            // 통신 원문(명령 코드 · 보율)은 기록에만, 화면에는 단계별 현장 문구
            var (what, fix) = Friendly(_stage);
            throw new LinkException(what, fix, le.Message);
        }

        Begin(UpdateStage.Done, "완료");
        Report(1, "업데이트 완료");
        TimeSpan elapsed = _sw.Elapsed - ExcludedWait;
        Log(LogLevel.Info, $"완료: {elapsed.TotalSeconds:0.0}초, {_link.BaudRate} bps, 재전송 {_dev.Retries}회, CRC32 0x{_image.Crc32:X8}");
        Log(LogLevel.Info, $"구간별 시간: {StageTimesText(_stageTimes, _compareTime)}");
        return new UpdateResult(elapsed, _link.BaudRate, _dev.Retries, _image.Crc32, programmed, _stageTimes, _opt.TargetBaud, Agv,
                                EraseSectors);
    }

    /// <summary>
    /// 장치를 기다리기 전에 설정 · 로더를 미리 확인 (응답을 기다린 뒤에야 드러나지 않게).
    /// 크리스탈 설정으로 안전 보율을 못 맞추면 InvalidOperationException, 로더 설정 블록이 없으면 InvalidDataException
    /// </summary>
    public void CheckSetup()
    {
        double lspclk = F2808.SysclkMHz(_opt.OscMHz, F2808.PllDiv(_opt.OscMHz, _opt.SysclkMHz)) * 1e6;
        var (_, _, err) = F2808.Brr(lspclk, _opt.SafeBaud);
        if (Math.Abs(err) > 2.5)
            throw new InvalidOperationException($"{_opt.SafeBaud} bps 설정 불가 (오차 {err:0.0}%), 크리스탈 주파수 설정 확인");
        if (_loaders.Stage1.WordAt(F2808.Stage1ConfigAddr) != F2808.Stage1ConfigMagic)
            throw new InvalidDataException("1단 로더에 설정 블록(0xB800, 매직 0x5331) 없음, firmware/stage1 다시 빌드 필요");
        if (_loaders.Kernel.WordAt(F2808.KernelConfigAddr) != F2808.KernelConfigMagic)
            throw new InvalidDataException("플래시 커널에 설정 블록(0x8000, 매직 0x4B31) 없음, firmware/kernel 다시 빌드 필요");
    }

    /// <summary>통신 끊김 · 무응답을 단계별 현장 문구로 (무엇 · 할 일)</summary>
    private (string What, string Fix) Friendly(UpdateStage stage) => stage switch
    {
        UpdateStage.LoadStage1 => ("ROM 부트 통신 불안정",
            "케이블 다시 꽂고 장치 전원 껐다 켜고 다시 시도 (F5)\n반복되면 설정 › 고급 설정에서 ROM 부트 통신 속도를 9,600으로"),
        UpdateStage.SwitchBaud => ("속도 전환 중 응답 없음",
            "장치 전원 껐다 켜고 다시 시도 (F5)\n반복되면 설정 › 고급 설정에서 크리스탈 주파수 확인"),
        UpdateStage.LoadKernel => ("로더 전송 중 통신 끊김",
            "장치 전원 껐다 켜고 다시 시도 (F5)\n반복되면 설정에서 통신 속도를 115,200으로"),
        UpdateStage.Erase or UpdateStage.Program or UpdateStage.Verify or UpdateStage.Finalize when FlashTouched =>
            ("펌웨어 쓰는 중 통신 끊김",
             "다시 시도 (F5)"),
        _ => ("장치 응답 없음", "케이블 확인, 장치 전원 껐다 켜고 다시 시도 (F5)"),
    };

    // ───────────── 0. 장치 대기 (자동 보율 맞춤) ─────────────

    /// <summary>true면 ROM이 아니라 앞 작업에서 올린 커널이 응답함 (링크는 그 보율로 맞춰 둠)</summary>
    private bool WaitDevice(CancellationToken ct)
    {
        Begin(UpdateStage.WaitDevice, HintWaiting);
        _link.SetBaud(_opt.RomBaud);
        var sw = Stopwatch.StartNew();
        int noise = 0;              // ROM 응답이 아닌 데이터를 받은 횟수: 장치는 켜졌지만 SCI 부트가 아님
        double noiseSince = 0;      // 그 데이터를 처음 받은 시각
        double noiseAt = 0;         // 마지막으로 받은 시각
        int silent = 0;             // 연속으로 아무것도 못 받은 횟수
        bool searched = false;      // 커널 찾기는 한 번만
        bool reported = false;
        var received = new List<byte>();
        _romSent = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            double t = sw.Elapsed.TotalSeconds;
            if (_opt.WaitDeviceSeconds is int limit && t > limit)
            {
                if (noise > 0)
                    throw new LinkException("응답은 있으나 업데이트 모드 아님",
                        "업데이트용 케이블인지 확인, 다시 시도 (F5)");
                throw new LinkException($"{limit}초 동안 장치 응답 없음",
                    "케이블과 COM 포트 확인, 다시 시도 (F5)") { NoResponse = true };
            }
            List<byte> got = AskRom(out bool quiet);
            if (quiet && got.Contains((byte)'A'))
            {
                if (noise == 0 && got.Count == 1) break;
                // 응답이 늦게 와서 'A'를 한 번 더 보냈다면 ROM이 그것을 키 바이트로 받아 echo함 → 이 상태로는 1단 로더가 안 들어감
                if (noise == 0 && got.All(b => b == 'A'))
                    throw new LinkException("ROM 부트 응답 지연", "장치 전원 껐다 켜고 다시 시도 (F5)");
                // AGV 앱이 보낸 데이터에 우연히 'A'가 있을 수 있음: 부트 테이블 첫 바이트의 echo로 ROM인지 확인
                _link.Write(new[] { BootKeyLow });
                if (_link.ReadByte(200) == BootKeyLow)
                {
                    _romSent = 1;
                    break;
                }
            }
            if (got.Count > 0)
            {
                silent = 0;
                received.AddRange(got.Take(16 - received.Count));
                if (noise++ == 0)
                {
                    noiseSince = t;
                    Log(LogLevel.Info, "AGV 앱 통신으로 보이는 데이터 수신, 업데이트 모드 대기 중");
                }
                noiseAt = t;
            }
            else
            {
                // 커널 찾기는 ROM보다 뒤에: 자동 보율 맞춤 중인 ROM에 다른 보율의 프레임을 보내면 엉뚱한 보율로 잡힐 수 있음.
                // 실행 중 케이블을 감지하는 AGV 앱은 약 1초 뒤 리셋해 ROM으로 가므로 1.5초 조용할 때만
                if (++silent >= KernelSearchTries && !searched && _opt.ReuseKernel)
                {
                    searched = true;
                    if (FindKernel(ct)) return true;
                }
                if (_opt.WaitDeviceSeconds == null && t - noiseAt > 3)
                    noise = 0;      // 오래 기다리는 동안 케이블을 옮기며 생긴 잡음이나 이전 장치의 안내가 남지 않게
            }
            if (!reported && t >= 3)
            {
                reported = true;
                Log(LogLevel.Info, received.Count == 0
                    ? $"3초 동안 'A'에 응답 없음 ({_opt.RomBaud} bps, 받은 바이트 없음)"
                    : $"3초 동안 'A'에 맞는 응답 없음 ({_opt.RomBaud} bps, 받은 바이트 {Convert.ToHexString(received.ToArray())})");
            }
            string hint = noise >= 3 && t - noiseSince >= 3      // 앱이 스스로 업데이트 모드로 가는 시간은 기다려 줌
                ? HintNotBootMode
                : noise == 0 && t >= 3        // 전원이 먼저 켜져 있으면 바로 응답함. 기다리는 중에 전원을 껐다 켜도 이어서 연결됨
                    ? HintNoResponse
                    : HintWaiting;
            Report(0, hint);
        }
        _link.DiscardInput();
        Log(LogLevel.Info, $"ROM 부트로더 응답 ({_opt.RomBaud} bps)");
        return false;
    }

    /// <summary>장치를 기다리는 동안의 안내 (화면이 어느 안내인지 가려서 보여 줄 수 있게 공개)</summary>
    public const string HintWaiting = "장치 응답 대기 중";
    public const string HintNoResponse = "응답 없으면 케이블 꽂은 채 장치 전원 껐다 켜기";
    public const string HintNotBootMode = "업데이트 모드 아님, 케이블 꽂은 채 장치 전원 껐다 켜기";

    /// <summary>부트 테이블 첫 바이트 (키 0x08AA의 하위)</summary>
    private const byte BootKeyLow = 0xAA;

    /// <summary>응답 없는 'A'(150 ms)가 이만큼 이어지면 커널 찾기</summary>
    private const int KernelSearchTries = 10;

    /// <summary>ROM인지 확인하며 이미 보내고 echo까지 받은 1단 로더 바이트 수</summary>
    private int _romSent;

    /// <summary>'A'를 보내고 답을 끊길 때까지 모음. quiet = 답이 끝남 (false면 데이터가 계속 들어오는 중)</summary>
    private List<byte> AskRom(out bool quiet)
    {
        var got = new List<byte>();
        _link.DiscardInput();
        _link.Write(new[] { (byte)'A' });
        int b = _link.ReadByte(150);
        while (b >= 0 && got.Count < 64)
        {
            got.Add((byte)b);
            b = _link.ReadByte(30);
        }
        quiet = b < 0;
        return got;
    }

    /// <summary>앞 작업의 커널이 돌고 있는지 쓰는 보율마다 PING. 없으면 ROM 보율로 되돌리고 false</summary>
    private bool FindKernel(CancellationToken ct)
    {
        foreach (int baud in new[] { _opt.TargetBaud, _opt.SafeBaud, 625000, 460800, 230400 }.Distinct())
        {
            if (!PortAccepts(baud)) continue;
            byte role, major, minor;
            try
            {
                (role, major, minor) = _dev.Ping(60, 1, ct);
            }
            catch (LinkException)
            {
                continue;
            }
            if (role == 2 && (major > 1 || minor >= 3)) return true;
            if (role == 2)
            {
                // EEPROM 쓰기가 없는 옛 커널: 장치를 리셋해 ROM 부트부터 다시 (케이블이 부트 핀을 잡고 있음)
                Log(LogLevel.Info, $"옛 커널 v{major}.{minor} 실행 중, 장치 리셋");
                try
                {
                    _dev.Reset(ct);
                }
                catch (LinkException)
                {
                }
            }
            else
            {
                Log(LogLevel.Warn, $"중단된 로더 실행 중 (role {role}), 장치 전원 껐다 켜기 필요");
            }
            break;
        }
        _link.SetBaud(_opt.RomBaud);
        return false;
    }

    /// <summary>
    /// PC 포트를 이 보율로 바꿈. 포트나 드라이버가 지원하지 않으면 false
    /// (메인보드 COM은 115,200 bps가 상한인 것이 있음). 변환기가 빠진 경우는 다음 통신에서 드러남
    /// </summary>
    private bool PortAccepts(int baud)
    {
        try
        {
            _link.SetBaud(baud);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return false;
        }
    }

    /// <summary>돌고 있는 커널에 이어서 연결: 앞 연결의 흔적을 지우고 목표 보율로</summary>
    private void JoinKernel(double lspclkHz, CancellationToken ct)
    {
        foreach (UpdateStage s in new[] { UpdateStage.LoadStage1, UpdateStage.SwitchBaud, UpdateStage.LoadKernel }) _weights[s] = 0;
        Begin(UpdateStage.LoadKernel, "실행 중인 로더에 연결 중");
        _dev.Resync(ct);
        RaiseBaud(lspclkHz, ct);
        var (_, major, minor) = _dev.Ping(300, 3, ct);
        SetKernel(major, minor);
        Log(LogLevel.Info, $"실행 중인 커널 v{major}.{minor}에 이어서 연결 ({_link.BaudRate} bps), 로더 전송 생략");
    }

    private void SetKernel(byte major, byte minor)
    {
        _programWindow = major > 1 || minor >= 2 ? DeviceClient.ProgramWindow : 1;
        _eepromWrite = major > 1 || minor >= 3;
    }

    // ───────────── 1. 1단 로더 (ROM, 바이트별 echo) ─────────────

    private void LoadStage1(double lspclkHz, CancellationToken ct)
    {
        Begin(UpdateStage.LoadStage1, "로더 전송 중");
        int div = F2808.PllDiv(_opt.OscMHz, _opt.SysclkMHz);
        var (brr, actual, err) = F2808.Brr(lspclkHz, _opt.SafeBaud);
        if (Math.Abs(err) > 2.5)
            throw new InvalidOperationException($"{_opt.SafeBaud} bps 설정 불가 (오차 {err:0.0}%), 크리스탈 주파수 설정 확인");

        // 1단 로더 설정 블록 패치 (원본은 그대로 두고 복사본에)
        var stage1 = BootTable.Parse(_loaders.Stage1.ToStream());
        ushort sysMHz = (ushort)Math.Round(F2808.SysclkMHz(_opt.OscMHz, div));
        if (stage1.WordAt(F2808.Stage1ConfigAddr) != F2808.Stage1ConfigMagic ||
            !stage1.TryPatch(F2808.Stage1ConfigAddr + 1, new[] { (ushort)div, (ushort)0, brr }))
            throw new InvalidDataException("1단 로더에 설정 블록(0xB800, 매직 0x5331) 없음, firmware/stage1 다시 빌드 필요");
        // 1단 로더 v1.1+: 설정 블록 5번째 워드 = SYSCLK MHz (타이머 기준). 옛 로더는 이 자리가 없음
        stage1.TryPatch(F2808.Stage1ConfigAddr + 4, new[] { sysMHz });
        Log(LogLevel.Info, $"PLL DIV={div} (SYSCLK {F2808.SysclkMHz(_opt.OscMHz, div):0.#} MHz), 안전 보율 BRR={brr} ({actual:0} bps)");

        byte[] stream = stage1.ToStream();
        int window = Math.Clamp(_opt.RomEchoWindow, 1, 32);
        for (int i = _romSent; i < stream.Length; i++)
        {
            if ((i & 31) == 0)
            {
                ct.ThrowIfCancellationRequested();
                Report((double)i / stream.Length, $"로더 전송 중 {i}/{stream.Length} 바이트");
            }
            if ((i - _romSent) % window == 0) _link.Write(stream.AsSpan(i, Math.Min(window, stream.Length - i)));
            int echo = _link.ReadByte(500);
            if (echo != stream[i])
            {
                Log(LogLevel.Error, echo < 0 ? $"ROM echo 없음 ({i}번째 바이트)" : $"ROM echo 불일치 ({i}번째 바이트, 보냄 0x{stream[i]:X2}, 받음 0x{echo:X2})");
                throw new LinkException(echo < 0 ? "ROM 부트 응답 끊김" : "ROM 부트 통신 불안정",
                    "케이블 다시 꽂고 장치 전원 껐다 켜고 다시 시도 (F5)\n반복되면 설정 › 고급 설정에서 ROM 부트 통신 속도를 9,600으로");
            }
        }

        // 1단 로더 시작 신호 (ROM 보율). 못 받아도 1단 로더는 돌고 있을 수 있으므로 안전 보율 PING으로 판단
        int ready = -1;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 2000 && ready != 0xC3) ready = _link.ReadByte(200);
        if (ready != 0xC3) Log(LogLevel.Warn, $"1단 로더 시작 신호(0xC3) 못 받음, {_opt.SafeBaud} bps로 확인");
        LoadedFromRom = true;
        Log(LogLevel.Info, $"1단 로더 실행 ({stream.Length} 바이트, {Elapsed(UpdateStage.LoadStage1):0.0}초)");
    }

    // ───────────── 2. 보율 전환 ─────────────

    private void SwitchBaud(double lspclkHz, CancellationToken ct)
    {
        Begin(UpdateStage.SwitchBaud, "통신 속도 전환 중");
        Thread.Sleep(30);   // PLL 잠금 · BRR 변경 대기
        _link.SetBaud(_opt.SafeBaud);
        _link.DiscardInput();
        var (role, _, _) = _dev.Ping(300, 6, ct);
        if (role == 2)
            throw new LinkException("이전 업데이트의 플래시 커널이 아직 실행 중", "장치 전원 껐다 켜고 다시 시도 (F5)");
        if (role != 1) throw new LinkException($"1단 로더가 아닌 장치 응답 (role {role})", "장치 전원 껐다 켜고 다시 시도 (F5)");
        Report(0.5, $"{_opt.SafeBaud} bps 연결");

        if (_opt.TargetBaud > _opt.SafeBaud) RaiseBaud(lspclkHz, ct);
        Log(LogLevel.Info, $"통신 속도 {_link.BaudRate} bps");
    }

    private const int MidBaud = 460800;

    /// <summary>지금 보율에서 목표 보율로. 460,800보다 빠른 목표가 안 되면 460,800을 시도하고, 그것도 안 되면 지금 보율 유지</summary>
    private void RaiseBaud(double lspclkHz, CancellationToken ct)
    {
        int now = _link.BaudRate;
        var (nowBrr, _, _) = F2808.Brr(lspclkHz, now);
        int[] tries = _opt.TargetBaud > MidBaud ? [_opt.TargetBaud, MidBaud] : [_opt.TargetBaud];
        foreach (int baud in tries)
        {
            if (baud == now) break;
            var (brr, _, err) = F2808.Brr(lspclkHz, baud);
            if (Math.Abs(err) > 2.5)
                Log(LogLevel.Warn, $"{baud} bps 오차 {err:0.0}%, 사용 안 함");
            else if (TryBaud(baud, brr, now, nowBrr, ct))
                break;
        }
        if (_link.BaudRate != _opt.TargetBaud)
            Log(LogLevel.Warn, $"{_opt.TargetBaud} bps 사용 불가, {_link.BaudRate} bps로 진행");
    }

    /// <summary>
    /// 새 보율로 가장 긴 블록 2개를 보내 봄. 1단 로더는 커널이 들어갈 RAM에 씀(곧 덮어씀).
    /// 커널에는 WRITE가 없어 아무것도 쓰지 않고 명령 오류로 답함: CRC까지 맞게 받았다는 뜻이므로 통과.
    /// PING처럼 짧은 프레임만 되고 긴 블록은 깨지는 링크를 플래시를 지우기 전에 걸러 냄
    /// </summary>
    private void TestLongFrames(CancellationToken ct)
    {
        var words = new ushort[Frame.MaxDataWords];
        for (int i = 0; i < words.Length; i++)
            words[i] = (i & 3) switch { 0 => 0x5555, 1 => 0xFF00, 2 => 0x0000, _ => (ushort)(i * 40503) };
        for (int i = 0; i < 2; i++)
        {
            try
            {
                _dev.WriteRam(F2808.KernelConfigAddr, words, ct, timeoutMs: 200, retries: 1);
            }
            catch (DeviceException ex) when (ex.StatusCode == Status.BadCommand)
            {
            }
        }
    }

    /// <summary>
    /// BAUD 명령 → PC도 전환 → PING, 긴 블록 확인. 실패하면 안전 보율로 되돌림.
    /// 장치는 새 보율에서 정상 프레임을 하나라도 받으면 그 보율에 머물고, 1초 안에 못 받으면 스스로 복귀함.
    /// PC→장치만 되고 장치→PC가 깨지는 링크(트랜시버 상한 · USB-시리얼 수신 오차)에서는 장치가 새 보율에 남으므로
    /// 새 보율로 BAUD(안전 보율)를 한 번 더 보내 되돌린 뒤 안전 보율로 확인
    /// </summary>
    private bool TryBaud(int baud, ushort brr, int fallback, ushort fallbackBrr, CancellationToken ct)
    {
        // 장치를 바꾸기 전에 PC 포트가 되는지 먼저
        bool supported = PortAccepts(baud);
        _link.SetBaud(fallback);
        if (!supported)
        {
            Log(LogLevel.Warn, $"COM 포트가 {baud} bps 미지원");
            return false;
        }
        try
        {
            _dev.SetBaud(brr, ct);
        }
        catch (LinkException)
        {
            // BAUD 응답 없음: 장치가 전환했는지 모름. 전환했다면 1초 유예 뒤 스스로 복귀
            Log(LogLevel.Warn, $"{baud} bps 전환 응답 없음, {fallback} bps로 확인");
            Thread.Sleep(1300);
            _dev.Ping(300, 6, ct);
            return false;
        }
        _link.SetBaud(baud);
        Thread.Sleep(10);
        try
        {
            _dev.Ping(150, 3, ct);
            TestLongFrames(ct);
            return true;
        }
        catch (LinkException)
        {
            Log(LogLevel.Warn, $"{baud} bps 통신 불안정, {fallback} bps로 되돌림");
        }
        try
        {
            _dev.SetBaud(fallbackBrr, ct, timeoutMs: 150, retries: 3);   // 장치가 새 보율에 머물렀을 때만 닿음, 응답은 못 받아도 됨
        }
        catch (LinkException)
        {
        }
        _link.SetBaud(fallback);
        // 장치가 BAUD(안전)를 받았으면 1초 유예 안에 이 PING이 닿아야 하고, 못 받았으면 1초 뒤 스스로 복귀하므로 1.8초 동안 시도
        _dev.Ping(300, 6, ct);
        return false;
    }

    // ───────────── 3. 커널 ─────────────

    private void LoadKernel(CancellationToken ct)
    {
        Begin(UpdateStage.LoadKernel, "로더 전송 중");
        // 커널 설정 블록: 실제 SYSCLK(kHz) → Flash API 스케일 계수. 틀리면 플래시 타이밍이 어긋나므로 필수
        BootTable k = BootTable.Parse(_loaders.Kernel.ToStream());
        uint khz = (uint)Math.Round(F2808.SysclkMHz(_opt.OscMHz, F2808.PllDiv(_opt.OscMHz, _opt.SysclkMHz)) * 1000);
        if (k.WordAt(F2808.KernelConfigAddr) != F2808.KernelConfigMagic ||
            !k.TryPatch(F2808.KernelConfigAddr + 1, new[] { (ushort)khz, (ushort)(khz >> 16) }))
            throw new InvalidDataException("플래시 커널에 설정 블록(0x8000, 매직 0x4B31) 없음, firmware/kernel 다시 빌드 필요");
        int total = k.TotalWords, done = 0;
        foreach (Block b in k.Blocks)
        {
            for (int off = 0; off < b.Words.Length; off += Frame.MaxDataWords)
            {
                int n = Math.Min(Frame.MaxDataWords, b.Words.Length - off);
                _dev.WriteRam(b.Address + (uint)off, b.Words.AsSpan(off, n), ct);
                done += n;
                Report((double)done / total, $"로더 전송 중 {done * 2 / 1024.0:0.0}/{total * 2 / 1024.0:0.0} KB");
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
        if (role != 2) throw new LinkException($"플래시 커널 시작 실패 (role {role})", "장치 전원 껐다 켜고 다시 시도 (F5)");
        SetKernel(major, minor);
        string api = _dev.LastPingExtra is ushort v ? $", Flash API 0x{v:X4}" : "";
        Log(LogLevel.Info, $"플래시 커널 v{major}.{minor} 실행 ({total} 워드, {Elapsed(UpdateStage.LoadKernel):0.0}초{api})");
    }

    // ───────────── 3-1. EEPROM의 AGV TYPE·ID (기록용, 실패해도 업데이트 계속) ─────────────

    private void ReadAgv(CancellationToken ct)
    {
        try
        {
            Agv = AgvIdentity.Parse(_dev.EeRead(0, AgvIdentity.ParamWords, ct));
            Log(Agv.Initial || (Agv.ChecksumOk && Agv.InRange) ? LogLevel.Info : LogLevel.Warn, Agv.Text);
            AgvRead?.Invoke(Agv);
        }
        catch (DeviceException de) when (de.StatusCode == Status.BadCommand)
        {
            Log(LogLevel.Warn, "AGV TYPE, ID 미확인: EEPROM 읽기 미지원 로더");
        }
        catch (DeviceException de)
        {
            Log(LogLevel.Warn, $"AGV TYPE, ID 미확인: EEPROM 읽기 오류 ({de.Message})");
        }
        catch (LinkException le)
        {
            // 플래시를 건드리기 전이라 계속 진행. 링크가 정말 끊겼으면 다음 단계(섹터 비교)에서 멈춤
            Log(LogLevel.Warn, $"AGV TYPE, ID 미확인: EEPROM 응답 없음 ({le.Message})");
        }
    }

    // ───────────── 3-2. 섹터 비교: 이미 같은 섹터는 지우지 않음 ─────────────

    /// <summary>
    /// 섹터별로 장치 CRC와 이미지(빈 곳은 0xFFFF) CRC를 비교해 지울 섹터를 고름. 지우기 전이라 장치는 그대로.
    /// 하나라도 다르면 섹터 A(진입점)도 함께 지움: 중간에 끊겼을 때 옛 진입점으로 반쯤 쓴 펌웨어가 시작하지 않게.
    /// 부트로더를 남기는 파일은 섹터 A를 지우지 않으므로 이 보호가 없음.
    /// RewriteAll이면 비교 결과는 기록만 하고(장치에 든 것이 파일과 같았는지 알 수 있게) 후보를 모두 지움
    /// </summary>
    private int[] PlanErase(int[] candidates, CancellationToken ct)
    {
        Begin(UpdateStage.Erase, "장치 플래시와 비교 중");
        TimeSpan began = _sw.Elapsed;
        var differ = new List<int>();
        foreach (int s in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var (name, start, _) = F2808.Sectors[s];
            uint expected = Crc.Crc32Words(SectorImage(s));
            uint actual = _dev.Crc32(start, F2808.SectorWords, 15000, ct);
            if (actual != expected) differ.Add(s);
            Log(LogLevel.Info, $"섹터 {name}: {(actual != expected ? "다름" : _opt.RewriteAll ? "같음, 다시 씀" : "같음, 건너뜀")}");
        }
        _compareTime = _sw.Elapsed - began;
        if (_opt.RewriteAll) return candidates;
        if (differ.Count == 0) return [];
        const int a = 3;
        if (!_image.KeepsBootloader && !differ.Contains(a)) differ.Add(a);
        return differ.OrderBy(i => i).ToArray();   // D → C → B → A (진입점 섹터를 마지막에)
    }

    /// <summary>섹터 전체의 기대 내용 (이미지에 없는 주소는 지운 값 0xFFFF)</summary>
    internal ushort[] SectorImage(int sector)
    {
        uint start = F2808.Sectors[sector].Start;
        var w = new ushort[F2808.SectorWords];
        for (int i = 0; i < w.Length; i++) w[i] = _image.WordAt(start + (uint)i) ?? 0xFFFF;
        return w;
    }

    // ───────────── 4. 지우기 ─────────────

    /// <summary>
    /// 섹터 지우기. 한 섹터를 지우는 동안(최대 15초)은 취소해도 그 섹터가 끝날 때까지 기다림:
    /// Flash API는 섹터를 먼저 0으로 쓴 뒤 지우므로, 이 사이 전원이 끊기면 섹터 A의 CSM 암호가 0이 되어 장치가 영구 잠길 수 있음
    /// </summary>
    private void Erase(int[] sectors, CancellationToken ct)
    {
        // 기본은 섹터마다 한 명령. 시험용 설정이면 지울 섹터를 한 명령으로 (Flash API가 마스크의 섹터를 D부터 A 순서로 지움)
        int[][] groups = _opt.EraseTogether && sectors.Length > 1 ? [sectors] : sectors.Select(x => new[] { x }).ToArray();
        int done = 0;
        foreach (int[] g in groups)
        {
            ct.ThrowIfCancellationRequested();
            ushort mask = (ushort)g.Aggregate(0, (m, x) => m | F2808.Sectors[x].Mask);
            string name = string.Join(", ", g.Select(x => F2808.Sectors[x].Name));
            int timeout = _opt.EraseTimeoutMs * g.Length, hold = EraseHoldSeconds * g.Length;
            if (!FlashTouched) BeforeErase?.Invoke();
            FlashTouched = true;     // 보고보다 먼저: 지우는 동안 화면에 전원 차단 금지 경고가 떠 있어야 함
            Report((double)done / sectors.Length, g.Length > 1 ? $"섹터 {name} 지우는 중" : $"섹터 {name} 지우는 중 ({done + 1}/{sectors.Length})");
            var t = Stopwatch.StartNew();
            try
            {
                _dev.Erase(mask, timeout, CancellationToken.None);
            }
            catch (IOException io)
            {
                // USB-시리얼이 빠지면 커널 응답을 확인할 수 없음: 장치는 아직 지우는 중일 수 있으므로 바로 전원을 끄라고 하지 않음
                Log(LogLevel.Error, $"섹터 {name} 지우는 중 COM 포트 끊김 ({io.Message})");
                throw new LinkException("지우는 중 USB 변환기 분리됨, 장치는 아직 지우는 중일 수 있음",
                    $"{hold}초 동안 장치 전원 끄지 말 것\n그다음 변환기 다시 꽂고, 장치 전원 껐다 켜고 다시 시도 (F5)", io.Message)
                    { HoldPowerSeconds = hold };
            }
            catch (LinkException le)
            {
                Log(LogLevel.Error, $"섹터 {name} 지우기 응답 없음 ({le.Message}), 커널 응답 대기");
                if (!WaitKernelAlive(name, g.Length)) throw;
                Log(LogLevel.Warn, $"커널 응답 확인, 섹터 {name} 다시 지움");
                _dev.Erase(mask, timeout, CancellationToken.None);
            }
            catch (DeviceException de) when (de.CsmLocked)
            {
                throw new LinkException("CSM 암호로 장치 잠김, 지우기 불가",
                    "장치 전원 껐다 켜기, JTAG로 CSM 상태 확인 필요", de.Message);
            }
            done += g.Length;
            Log(LogLevel.Info, $"섹터 {name} 지움 {t.Elapsed.TotalSeconds:0.00}초");
        }
    }

    /// <summary>지우는 중 변환기가 빠졌을 때 전원을 끄지 말라고 할 시간 (섹터 지우기 최대 15초 + 여유)</summary>
    public const int EraseHoldSeconds = 20;

    /// <summary>지우기 응답이 끊겼을 때: 장치가 아직 지우는 중일 수 있으므로 전원을 끄라고 하기 전에 커널이 돌아오는지 확인</summary>
    /// <param name="count">한 명령으로 지우던 섹터 수 (그만큼 오래 기다림)</param>
    private bool WaitKernelAlive(string sector, int count)
    {
        var sw = Stopwatch.StartNew();
        int limit = _opt.EraseRecoverSeconds * count;
        while (sw.Elapsed.TotalSeconds < limit)
        {
            Report(0, $"섹터 {sector} 지우기 응답 대기 중, 전원 끄지 말 것 ({limit - (int)sw.Elapsed.TotalSeconds}초)");
            try
            {
                var (role, _, _) = _dev.Ping(500, 0, CancellationToken.None);
                if (role == 2) return true;
            }
            catch (LinkException)
            {
            }
            Thread.Sleep(1000);
        }
        throw new LinkException($"섹터 {sector} 지우기 중 장치 응답 끊김",
            "이제 전원 꺼도 됨\n다시 시도 (F5)");
    }

    // ───────────── 5. 쓰기 ─────────────

    private int Program(List<Block> chunks, CancellationToken ct)
    {
        Begin(UpdateStage.Program, "펌웨어 쓰는 중");
        int total = Math.Max(1, chunks.Sum(c => c.Words.Length)), done = 0;
        _dev.ProgramAll(chunks, _programWindow, c =>
        {
            done += c.Words.Length;
            Report((double)done / total, $"펌웨어 쓰는 중 {done * 2 / 1024.0:0.0}/{total * 2 / 1024.0:0.0} KB");
        }, () => Log(LogLevel.Warn, "연속 전송 중 블록 유실 반복, 한 블록씩 확인하며 계속"), ct);
        Log(LogLevel.Info, $"{done} 워드 기록 ({Elapsed(UpdateStage.Program):0.0}초, 빈 블록 건너뜀)");
        return done;
    }

    // ───────────── 6. 검증 ─────────────

    private void Verify(CancellationToken ct)
    {
        Begin(UpdateStage.Verify, "검증 중");
        var regions = SplitAroundEntry(_image.Segments).ToList();
        for (int i = 0; i < regions.Count; i++)
        {
            Block r = regions[i];
            uint expected = Crc.Crc32Words(r.Words);
            uint actual = _dev.Crc32(r.Address, (uint)r.Words.Length, 15000, ct);
            if (actual != expected)
                throw new LinkException("쓴 내용이 파일과 다름 (CRC 불일치)",
                    "다시 시도 (F5)\n반복되면 설정에서 통신 속도를 115,200으로 바꾸거나 USB 변환기 교체",
                    $"검증 실패: 0x{r.Address:X6}부터 {r.Words.Length} 워드 CRC 불일치 (기대 0x{expected:X8}, 장치 0x{actual:X8})");
            Report((double)(i + 1) / regions.Count, $"검증 중 {i + 1}/{regions.Count}");
        }
        Log(LogLevel.Info, $"CRC 검증 통과 ({regions.Count}개 구간)");
    }

    // ───────────── 7. 진입점 ─────────────

    /// <summary>
    /// 검증까지 끝났으므로 취소를 받지 않음 (진입점 2워드, 0.1초).
    /// 진입점이 0xFFFF면 지운 값 그대로라 쓰지 않고 확인만 함
    /// </summary>
    private void WriteEntryPoint()
    {
        Begin(UpdateStage.Finalize, "마무리 중");
        ushort[] entry = { _image.WordAt(F2808.EntryPoint) ?? 0xFFFF, _image.WordAt(F2808.EntryPoint + 1) ?? 0xFFFF };
        if (!FirmwareImage.IsLongBranch(entry[0]))
            Log(LogLevel.Warn, $"파일의 진입점이 없거나 분기 명령이 아님 (0x{entry[0]:X4} 0x{entry[1]:X4}), 파일 그대로 씀");
        if (entry.Any(w => w != 0xFFFF)) _dev.Program(F2808.EntryPoint, entry, 2000, CancellationToken.None);
        uint crc = _dev.Crc32(F2808.EntryPoint, 2, 2000, CancellationToken.None);
        if (crc != Crc.Crc32Words(entry))
            throw new LinkException("진입점이 파일과 다름 (CRC 불일치)",
                "다시 시도 (F5)", $"진입점 CRC 불일치 (기대 0x{Crc.Crc32Words(entry):X8}, 장치 0x{crc:X8})");
        Report(1, "마무리 완료");
    }

    // ───────────── 계획 ─────────────

    /// <summary>비교하고 지울 섹터 후보. 부트로더를 남기는 파일은 설정과 상관없이 파일이 쓰는 섹터만</summary>
    private IReadOnlyList<int> CandidateSectors() =>
        !_image.KeepsBootloader && (_opt.EraseAll || _opt.RewriteAll) ? [0, 1, 2, 3] : _image.UsedSectors;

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

    /// <summary>섹터 하나 지우는 시간 (실보드 측정값, 2026-12-24)</summary>
    private const double EraseSecondsPerSector = 1.15;

    private void Estimate(int programWords, int sectorCount)
    {
        EstimateConnect();
        double baud = Math.Max(_opt.SafeBaud, _opt.TargetBaud);
        _weights[UpdateStage.Erase] = sectorCount * EraseSecondsPerSector + 0.2;
        _weights[UpdateStage.Program] = Math.Max(programWords * 2 * 10.0 / baud, programWords * 50e-6) + 0.2;   // 받으면서 씀: 느린 쪽이 시간을 정함
        _weights[UpdateStage.Verify] = 0.5;
        _weights[UpdateStage.Finalize] = 0.1;
    }

    private void EstimateConnect()
    {
        // ROM: 묶음마다 보내기 + 마지막 echo 1바이트 + 변환기 지연(약 2 ms, FTDI 기본 설정이면 최대 16 ms)
        int romBytes = _loaders.Stage1.ToStream().Length, romWindow = Math.Clamp(_opt.RomEchoWindow, 1, 32);
        double rom = romBytes * 10.0 / _opt.RomBaud + Math.Ceiling((double)romBytes / romWindow) * (10.0 / _opt.RomBaud + 0.002);
        double baud = Math.Max(_opt.SafeBaud, _opt.TargetBaud);
        _weights[UpdateStage.WaitDevice] = 0.5;
        _weights[UpdateStage.LoadStage1] = rom;
        _weights[UpdateStage.SwitchBaud] = 0.3;
        _weights[UpdateStage.LoadKernel] = _loaders.Kernel.TotalWords * 2 * 10.0 / baud + 0.2;
    }

    /// <summary>예상 소요 시간(초): 장치 대기 제외</summary>
    public double EstimateSeconds()
    {
        if (_weights.Count == 0)
            Estimate(PlanChunks().Sum(c => c.Words.Length), CandidateSectors().Count);
        return _weights.Where(kv => kv.Key != UpdateStage.WaitDevice).Sum(kv => kv.Value);
    }

    private TimeSpan _compareTime;      // 지우기 단계 가운데 장치 플래시와 비교한 시간

    /// <summary>
    /// 상세 로그에 남기는 구간별 시간. 지우기 단계는 비교(장치 CRC)와 지우기로 나눔.
    /// 장치 대기에는 사람이 케이블을 꽂고 전원을 켜는 시간이 들어 있음
    /// </summary>
    public static string StageTimesText(IReadOnlyDictionary<UpdateStage, TimeSpan> times, TimeSpan compare)
    {
        var parts = new List<string>();
        void Add(string name, TimeSpan t) => parts.Add($"{name} {Math.Max(0, t.TotalSeconds):0.0}초");
        foreach (UpdateStage s in Enum.GetValues<UpdateStage>())
        {
            if (!times.TryGetValue(s, out TimeSpan t)) continue;
            switch (s)
            {
                case UpdateStage.WaitDevice: Add("장치 대기", t); break;
                case UpdateStage.LoadStage1: Add("1단 로더", t); break;
                case UpdateStage.SwitchBaud: Add("속도 전환", t); break;
                case UpdateStage.LoadKernel: Add("커널", t); break;
                case UpdateStage.Erase:
                    Add("비교", compare);
                    Add("지우기", t - compare);
                    break;
                case UpdateStage.Program: Add("쓰기", t); break;
                case UpdateStage.Verify: Add("검증", t); break;
                case UpdateStage.Finalize: Add("마무리", t); break;
            }
        }
        return string.Join(" · ", parts);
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
