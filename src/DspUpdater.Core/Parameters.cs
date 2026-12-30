using System.Globalization;

namespace DspUpdater.Core;

/// <summary>레거시 키패드 메뉴의 분류 (init_DA_PARA의 Use · No Use · LAMP)</summary>
public enum ParamGroup { Use, Oth, Lamp }

/// <summary>
/// AGV 앱이 EEPROM에 두는 파라미터 하나. 번호는 EEPROM 주소와 같음.
/// 한계가 10000을 넘으면 앱의 자리별 한계 (10055 = 십의 자리 0~5, 일의 자리 0~5)
/// </summary>
/// <param name="Decimals">FND가 소수점을 찍는 자리 수. 화면 값과 EEPROM 값(정수)의 차이</param>
/// <param name="InSum">앱이 부팅 때 한계를 검사하고 체크섬(주소 0)에 넣는 값인지 (1~45)</param>
public sealed record ParamDef(int Addr, string Name, string Macro, string Description, ParamGroup Group,
                              int Low, int Up, int Decimals = 0, bool OnOff = false, string Unit = "")
{
    public bool InSum => Addr is >= 1 and <= ParamTable.LastSaved;

    public bool PerDigit => Low > 10000 || Up > 10000;

    /// <summary>앱이 부팅 때 쓰는 규칙. 하나라도 어긋나면 앱이 1~45 전체를 기본값으로 되돌림</summary>
    public bool AppAccepts(short v)
    {
        if (!PerDigit) return v >= Low && v <= Up;
        for (int p = 1; p <= 1000; p *= 10)
        {
            int up = Digit(Up, p), d = Digit(v, p);
            if (up > 0 && (d < Digit(Low, p) || d > up)) return false;
        }
        return true;
    }

    /// <summary>새로 입력할 수 있는 값. 자리별 한계에서 앱이 검사하지 않는 자리(한계 0)도 막음</summary>
    public bool Allows(short v) => AppAccepts(v) && (!PerDigit || v >= 0 && v <= Up % 10000);

    /// <summary>FND에 보이는 모양 (소수점 포함)</summary>
    public string Format(short v)
    {
        if (OnOff && v is (0 or 1)) return v == 1 ? "ON" : "OFF";
        if (PerDigit && v >= 0) return v.ToString("00", CultureInfo.InvariantCulture);
        return (v / Scale).ToString("F" + Decimals, CultureInfo.InvariantCulture);
    }

    public bool TryParse(string text, out short value)
    {
        value = 0;
        string t = text.Trim();
        if (OnOff)
        {
            if (t.Equals("ON", StringComparison.OrdinalIgnoreCase)) { value = 1; return true; }
            if (t.Equals("OFF", StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (!decimal.TryParse(t, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out decimal d)
            || Math.Abs(d) > 100000) return false;
        d *= Scale;
        if (d != decimal.Truncate(d) || d < short.MinValue || d > short.MaxValue) return false;
        value = (short)d;
        return true;
    }

    public string RangeText
    {
        get
        {
            if (OnOff) return "ON, OFF";
            if (!PerDigit) return $"{Format((short)Low)} ~ {Format((short)Up)}";
            int tens = Digit(Up, 10), ones = Digit(Up, 1);
            return tens == ones ? $"각 자리 0 ~ {ones}" : $"십의 자리 0 ~ {tens}, 일의 자리 0 ~ {ones}";
        }
    }

    /// <summary>
    /// 증감 버튼 · 위아래 키: 지금 값에서 delta만큼 움직인 허용 값. 끝에서는 한계에 멈추고, 자리별 한계는 막힌 자리를 건너뜀
    /// </summary>
    public short Step(short v, int delta)
    {
        int up = PerDigit ? Up % 10000 : Up, low = PerDigit ? Low % 10000 : Low;
        int t = Math.Clamp(v + delta, low, up);
        while (!Allows((short)t) && t > low && t < up) t += Math.Sign(delta);
        return (short)t;
    }

    private decimal Scale => Decimals switch { 1 => 10m, 2 => 100m, _ => 1m };

    private static int Digit(int v, int place) => v % (place * 10) / place;
}

/// <summary>
/// 파라미터 표. 순서 · 분류 · 표시 이름은 레거시 키패드 메뉴와 같음.
/// 새 앱(주소 50 = 0xA55A)이 쓰던 EEPROM이면 뜻이 바뀐 번호의 이름 · 한계만 새 앱 것으로 바꿈
/// </summary>
public static class ParamTable
{
    public const int ReadWords = 128;       // 작은 칩(93C56)도 128워드
    public const int LastSaved = 45;
    public const int MarkerAddr = 50;
    public const ushort NewAppMarker = 0xA55A;

    public static IReadOnlyList<ParamDef> Legacy { get; } =
    [
        U(1, "DRS", "DRIVING_SPEED", "주행 속도", 7, 60, unit: "m/min"),
        U(2, "LOS", "LOW_SPEED", "저속 주행 속도", 3, 60, unit: "m/min"),
        U(3, "TNS", "TURN_SPEED", "회전 속도", 3, 40, unit: "m/min"),
        U(7, "BPS", "BUMPER_ON_OFF", "범퍼 사용 (앞, 뒤)", 10000, 10055),
        U(8, "OBS", "OBS_SENSOR_ON_OFF", "장애물 센서 사용 (앞, 뒤)", 10000, 10022),
        U(14, "AS", "AUTO_START_TIME", "자동 출발 시간", 0, 999, unit: "초"),
        U(17, "TFB", "TURN_FORBACK", "회전 방식, 전후진 방식", 10000, 10022),
        U(19, "SL", "STOP_LENGTH", "정지 거리", 0, 300, unit: "cm"),
        U(22, "WS", "WHEEL_SIZE", "바퀴 지름", 10, 500, 1, unit: "cm"),
        U(23, "RG", "REDUCTION_GEAR", "감속비", 1, 250),
        U(24, "WW", "WHEEL_WIDTH", "좌우 바퀴 간격", 30, 300, unit: "cm"),
        U(25, "ID_", "AGV_ID", "AGV ID", 0, 99),
        U(26, "AT", "AGV_TYPE", "AGV TYPE", 0, 999),
        U(28, "ACD", "ACTUATOR_DELAY", "액추에이터 지연", 0, 999, unit: "×0.1초"),
        U(32, "FL", "FOWARD_STOP_LENGTH", "전진 정지 거리", 0, 900, unit: "cm"),

        O(4, "ATD", "AUTO_DRIVING", "자동 주행 방식", 0, 3),
        O(5, "ITM", "INTERFACE_MODE", "인터페이스 방식", 0, 99),
        O(6, "SND", "SOUND_ON_OFF", "소리", 0, 1) with { OnOff = true },
        O(9, "DSM", "DISPLAY_MODE", "표시 방식", 1, 10),
        O(10, "BO-", "BAT_OFFSET", "배터리 전압 보정", -9, 9, 1, unit: "V"),
        O(11, "JSP", "JOG_SPEED", "수동 주행 속도", 7, 60, unit: "m/min"),
        O(12, "ACC", "DELTA_ACC", "가속", 5, 60),
        O(13, "DCC", "DELTA_DCC", "감속", 20, 60),
        O(15, "ST", "STATION_NO", "스테이션 번호", 0, 99),
        O(16, "BRM", "BRANCH_MODE", "분기 방식", 0, 9),
        O(18, "TAG", "TAG_NUMBER", "태그 자릿수", 5, 9),
        O(20, "K_P", "GAIN_P_KP", "조향 비례 이득", 0, 99),
        O(21, "K_I", "GAIN_P_KI", "조향 적분 이득", 0, 20, 1),
        O(29, "SSN", "SWITCH_START_NUM", "스위치 출발 번호", 1, 99),
        O(30, "TTY", "TAG_TYPE", "태그 종류", 0, 99),
        O(31, "MPU", "MINI_PC_USE", "미니 PC 사용", 0, 99),
        O(33, "ASS", "ACS_STATION_STANDBY", "ACS 그룹, 대기 스테이션", 10000, 10066),
        O(34, "BGO", "BRANCH_GAP_OFFSET", "분기 간격 보정", 1, 99),
        O(35, "CIT", "CROSS_IN_TIME", "교차로 진입 시간", 0, 99, 1, unit: "초"),
        O(36, "WRT", "WIRELESS_RETRY_TIME", "무선 재전송 간격", 1, 99, 1, unit: "초"),
        O(37, "CT", "CHARGE_TIME", "ACS 재전송 간격", 0, 989, unit: "초"),
        O(38, "SO-", "STRAIGHT_OFFSET", "직진 보정", -99, 99),
        O(39, "SU", "SPOT_USE", "스폿 사용", 0, 999),
        O(40, "EST", "ERROR_STATUS_TRANSMIT", "오류 상태 보고 간격", 0, 99, unit: "분"),
        O(41, "RCI", "RETRY_COLLISION_INTAG", "교차로 진입 재전송 간격", 0, 99),
        O(42, "LUS", "LOADING_UNLOADING_SET", "교차로 보고 방식", 0, 10011),
        O(43, "C-", "RPM_OFFSET_C", "조향 회전수 보정", -999, 999, 2),
        O(44, "CO-", "CURVE_OFFSET", "곡선 보정", -99, 99),
        O(45, "AV-", "ACS_VERSION", "ACS 버전", 0, 99),

        L(27, "LO", "LAMP_EXT_OUT", "램프 확장 출력 사용", 0, 1),
        L(104, "G", "LAMP_EXT_G", "초록 램프 출력 번호", 0, 36),
        L(105, "R", "LAMP_EXT_R", "빨강 램프 출력 번호", 0, 36),
        L(106, "Y", "LAMP_EXT_Y", "노랑 램프 출력 번호", 0, 36),
    ];

    /// <summary>새 앱의 표. FND가 파라미터에 소수점을 찍지 않으므로 값도 정수 그대로</summary>
    public static IReadOnlyList<ParamDef> NewApp { get; } = Legacy.Select(d => d.Addr switch
    {
        3 => d with { Up = 25 },
        22 => d with { Unit = "mm" },
        10 => d with { Unit = "×0.1 V" },
        28 => d with { Name = "SPN", Description = "최저 속도", Unit = "m/min" },
        31 => d with { Name = "CML", Description = "통신, 0 지그비, 1 WiFi", Up = 1 },
        35 => d with { Name = "CD", Description = "교차로 대기 정지 거리", Up = 999, Unit = "cm" },
        36 => d with { Description = "ACS 재전송 간격, 0은 미사용", Low = 0, Unit = "×0.1초" },
        38 => d with { Name = "GSR", Description = "미사용", Low = 0, Up = 2 },
        39 => d with { Name = "LG", Description = "이전 동작 재현 비트", Up = 4095 },
        43 => d with { Name = "SR" },
        44 => d with { Name = "GTO", Description = "가이드 시간 제한", Low = 0 },
        _ => d,
    }).Select(d => d with { Decimals = 0 }).ToArray();

    public static bool IsNewApp(IReadOnlyList<ushort> words) => words[MarkerAddr] == NewAppMarker;

    /// <summary>이 EEPROM에 맞는 표. 레거시 FND는 TYPE 60x에서 28 · 30번을 ED · EV_로 표시</summary>
    public static IReadOnlyList<ParamDef> For(IReadOnlyList<ushort> words)
    {
        if (IsNewApp(words)) return NewApp;
        if ((short)words[AgvIdentity.TypeAddr] / 10 != 60) return Legacy;
        return Legacy.Select(d => d.Addr switch { 28 => d with { Name = "ED" }, 30 => d with { Name = "EV_" }, _ => d }).ToArray();
    }

    /// <summary>주소 0에 두는 체크섬 (int16, 1~45의 합)</summary>
    public static ushort Checksum(IReadOnlyList<ushort> words)
    {
        ushort sum = 0;
        unchecked { for (int i = 1; i <= LastSaved; i++) sum += words[i]; }
        return sum;
    }

    /// <summary>
    /// 바꿀 값을 넣은 결과. 앱이 거부할 값이 1~45에 하나라도 있으면 (고치지 않은 값 포함) 그 목록을 Invalid로 돌려줌:
    /// 그대로 쓰면 다음 부팅 때 앱이 파라미터 전체를 기본값으로 되돌림
    /// </summary>
    public static ParamPlan Plan(IReadOnlyList<ushort> current, IReadOnlyDictionary<int, short> edits)
    {
        ushort[] next = current.ToArray();
        var invalid = new List<ParamDef>();
        var changed = new List<ParamDef>();
        foreach (ParamDef d in For(current))
        {
            if (edits.TryGetValue(d.Addr, out short v) && (ushort)v != current[d.Addr])
            {
                next[d.Addr] = (ushort)v;
                changed.Add(d);
                if (!d.Allows(v)) invalid.Add(d);
            }
            else if (d.InSum && !d.AppAccepts((short)current[d.Addr])) invalid.Add(d);
        }
        next[0] = Checksum(next);
        return new ParamPlan(next, changed, invalid);
    }

    private static ParamDef U(int a, string n, string m, string t, int lo, int up, int dec = 0, string unit = "") => new(a, n, m, t, ParamGroup.Use, lo, up, dec, Unit: unit);
    private static ParamDef O(int a, string n, string m, string t, int lo, int up, int dec = 0, string unit = "") => new(a, n, m, t, ParamGroup.Oth, lo, up, dec, Unit: unit);
    private static ParamDef L(int a, string n, string m, string t, int lo, int up) => new(a, n, m, t, ParamGroup.Lamp, lo, up);
}

/// <param name="Words">쓴 뒤의 전체 내용 (체크섬 포함)</param>
public sealed record ParamPlan(ushort[] Words, IReadOnlyList<ParamDef> Changed, IReadOnlyList<ParamDef> Invalid);

/// <summary>
/// 업데이트할 때마다 장치에 넣을 값. 정한 번호만 쓰고 나머지는 장치 값 그대로.
/// AGV ID는 장치마다 달라야 하므로 넣지 못함
/// </summary>
/// <param name="NewApp">값을 정할 때 쓴 표 (새 앱 / 레거시). 뜻이 다른 번호를 엉뚱한 장치에 쓰지 않게 함께 보관</param>
/// <param name="Type">대상 TYPE. null이면 모든 TYPE (TYPE을 저장하지 않던 버전의 설정)</param>
public sealed record ParamPreset(bool NewApp, IReadOnlyDictionary<int, short> Values, int? Type = null)
{
    public const int MaxType = 999;

    /// <summary>이 장치에 적용할 수 없는 이유 (펌웨어는 그대로 성공). 적용 대상이면 null. 값으로 TYPE을 바꾸는 경우 이미 바뀐 장치도 대상</summary>
    public string? SkipReason(AgvIdentity agv) =>
        agv.Initial ? "초기 보드"
        : Type is int t && agv.Type != t && !(Values.TryGetValue(AgvIdentity.TypeAddr, out short to) && agv.Type == to)
            ? $"대상 TYPE {t}, 장치 TYPE {agv.Type}" : null;

    public static ParamPreset Empty { get; } = new(false, new Dictionary<int, short>());

    /// <summary>미리 정할 수 있는 파라미터</summary>
    public static IReadOnlyList<ParamDef> Table(bool newApp) =>
        (newApp ? ParamTable.NewApp : ParamTable.Legacy).Where(d => d.Addr != AgvIdentity.IdAddr).ToArray();

    /// <summary>정한 값을 메뉴 순서로: "DRS 35, LOS 20"</summary>
    public IReadOnlyList<string> Texts =>
        Table(NewApp).Where(d => Values.ContainsKey(d.Addr)).Select(d => $"{d.Name} {d.Format(Values[d.Addr])}").ToArray();

    /// <summary>설정 파일에 두는 모양: "legacy;type=181;1=35;2=20" (모든 TYPE이면 type 없음)</summary>
    public string ToText() => string.Join(";", new[] { NewApp ? "new" : "legacy" }
        .Concat(Type is int t ? [string.Create(CultureInfo.InvariantCulture, $"type={t}")] : Array.Empty<string>())
        .Concat(Values.OrderBy(v => v.Key).Select(v => string.Create(CultureInfo.InvariantCulture, $"{v.Key}={v.Value}"))));

    /// <summary>읽을 수 없거나 허용하지 않는 항목이 하나라도 있으면 전체를 버림 (일부만 적용되지 않게)</summary>
    public static ParamPreset Parse(string text)
    {
        string[] f = text.Split(';');
        if (f[0] is not ("new" or "legacy")) return Empty;
        bool newApp = f[0] == "new";
        var table = Table(newApp).ToDictionary(d => d.Addr);
        var values = new Dictionary<int, short>();
        int? type = null;
        foreach (string item in f.Skip(1))
        {
            string[] kv = item.Split('=');
            if (kv is ["type", string tv] && type == null)
            {
                if (!int.TryParse(tv, NumberStyles.None, CultureInfo.InvariantCulture, out int t) || t > MaxType) return Empty;
                type = t;
                continue;
            }
            if (kv.Length != 2 || !int.TryParse(kv[0], NumberStyles.None, CultureInfo.InvariantCulture, out int a)
                || !short.TryParse(kv[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out short v)
                || !table.TryGetValue(a, out ParamDef? d) || !d.Allows(v) || !values.TryAdd(a, v)) return Empty;
        }
        return new ParamPreset(newApp, values, type);
    }

    /// <summary>장치에서 읽은 값에 적용한 결과. 하나라도 쓸 수 없으면 아무것도 쓰지 않도록 이유만 돌려줌</summary>
    public (ParamPlan? Plan, string? Problem) Check(IReadOnlyList<ushort> words)
    {
        if (words.Take(AgvIdentity.ParamWords).All(w => w == 0xFFFF)) return (null, "장치 EEPROM 비어 있음");
        var device = ParamTable.For(words).ToDictionary(d => d.Addr);
        var other = Table(NewApp).Where(d => Values.ContainsKey(d.Addr) && device[d.Addr].Name != d.Name).Select(d => d.Name).ToList();
        if (other.Count > 0) return (null, $"이 장치에서는 뜻이 다른 파라미터: {string.Join(", ", other)}");
        ParamPlan plan = ParamTable.Plan(words, Values);
        return plan.Invalid.Count > 0
            ? (null, $"범위 밖 값: {string.Join(", ", plan.Invalid.Select(d => $"{d.Name} {d.Format((short)plan.Words[d.Addr])}"))}")
            : (plan, null);
    }
}

/// <summary>장치 EEPROM이 화면에 읽어 둔 내용과 달라 쓰지 않음</summary>
public sealed class EepromChangedException() : Exception("읽은 후 장치 EEPROM 변경됨");

/// <summary>쓴 뒤 다시 읽은 값이 다름</summary>
public sealed class EepromVerifyException(int address) : Exception($"EEPROM 주소 {address}: 쓴 값과 읽은 값 불일치")
{
    public int Address { get; } = address;
}

/// <summary>커널이 돌고 있는 연결에서 EEPROM 읽기 · 쓰기. 플래시는 건드리지 않음</summary>
public sealed class ParameterSession(DeviceClient dev, bool canWrite)
{
    /// <summary>커널 v1.3+ (EEWRITE 지원)</summary>
    public bool CanWrite { get; } = canWrite;

    public ushort[] Read(CancellationToken ct = default) => dev.EeRead(0, ParamTable.ReadWords, ct);

    /// <summary>
    /// 바뀐 워드만 씀: 값 먼저, 체크섬(주소 0) 마지막. 쓰기 전에 읽어 둔 내용과 같은지, 쓴 뒤에 전체가 기대와 같은지 확인.
    /// 돌려주는 값은 다시 읽은 전체 내용. 도중에 취소를 받지 않음
    /// </summary>
    public ushort[] Write(ushort[] before, ushort[] after)
    {
        if (before.Length != ParamTable.ReadWords || after.Length != ParamTable.ReadWords)
            throw new ArgumentException($"EEPROM 워드 {ParamTable.ReadWords}개 필요");
        if (!Read().AsSpan().SequenceEqual(before)) throw new EepromChangedException();
        for (int a = 1; a < after.Length; a++)
            if (after[a] != before[a]) WriteWord(a, after[a]);
        if (after[0] != before[0]) WriteWord(0, after[0]);
        ushort[] back = Read();
        for (int a = 0; a < back.Length; a++)
            if (back[a] != after[a]) throw new EepromVerifyException(a);
        return back;
    }

    private void WriteWord(int addr, ushort value)
    {
        try
        {
            dev.EeWrite((ushort)addr, [value]);
        }
        catch (DeviceException de) when (de.StatusCode == Status.VerifyError)
        {
            throw new EepromVerifyException(addr);
        }
    }
}

/// <summary>쓰기 전 백업 파일: 설명 줄(#)과 "주소,값(16진)" 128줄</summary>
public static class ParamBackup
{
    private const string Magic = "# DSP Updater EEPROM backup v1";

    public static string FileName(ushort[] words, DateTime at) =>
        $"TYPE{(short)words[AgvIdentity.TypeAddr]}-ID{(short)words[AgvIdentity.IdAddr]}-{at:yyyyMMdd-HHmmss-fff}.eeprom";

    public static string ToText(ushort[] words, DateTime at) =>
        string.Join("\r\n", new[] { Magic, $"# {at:yyyy-MM-dd HH:mm:ss}" }
            .Concat(words.Select((w, i) => string.Create(CultureInfo.InvariantCulture, $"{i},{w:X4}")))) + "\r\n";

    public static ushort[] Parse(string text)
    {
        string[] lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
        if (lines.Length == 0 || lines[0] != Magic) throw new InvalidDataException("파라미터 백업 파일 아님");
        var words = new ushort[ParamTable.ReadWords];
        var seen = new HashSet<int>();
        foreach (string l in lines.Where(l => l[0] != '#'))
        {
            string[] f = l.Split(',');
            if (f.Length != 2 || !int.TryParse(f[0], NumberStyles.None, CultureInfo.InvariantCulture, out int a) || a >= words.Length
                || !ushort.TryParse(f[1], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort v) || !seen.Add(a))
                throw new InvalidDataException("파라미터 백업 파일 손상");
            words[a] = v;
        }
        if (seen.Count != words.Length) throw new InvalidDataException("파라미터 백업 파일 손상");
        return words;
    }
}
