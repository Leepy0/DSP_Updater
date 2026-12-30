namespace DspUpdater.Core;

/// <summary>
/// AGV DSP 앱이 EEPROM(Microwire x16)에 저장한 파라미터에서 읽은 호기 정보.
/// 주소 0 = 체크섬 (int16) Σ 주소 1~45, 주소 25 = AGV_ID (0~99), 주소 26 = AGV_TYPE (0~999)
/// </summary>
public sealed record AgvIdentity(int Type, int Id, bool ChecksumOk, bool Blank)
{
    public const int ParamWords = 46;
    public const int IdAddr = 25;
    public const int TypeAddr = 26;

    public bool InRange => Type is >= 0 and <= 999 && Id is >= 0 and <= 99;

    /// <summary>초기 보드: TYPE과 ID가 모두 쓰인 적 없음 (0xFFFF). 하나만 없으면 이상한 값으로 봄</summary>
    public bool Initial => Type == -1 && Id == -1;

    /// <summary>로그 · 화면용 한 줄 (개조식)</summary>
    public string Text => Initial ? "초기 보드 (TYPE, ID 없음)"
        : $"AGV TYPE {Type} · ID {Id}" + (ChecksumOk ? "" : " (EEPROM 체크섬 불일치)") + (InRange ? "" : " (범위 밖 값)");

    public static AgvIdentity Parse(IReadOnlyList<ushort> w)
    {
        if (w.Count < ParamWords) throw new ArgumentException($"EEPROM 워드 {ParamWords}개 필요");
        bool blank = true;
        for (int i = 0; i < ParamWords; i++) if (w[i] != 0xFFFF) { blank = false; break; }
        short sum = 0;
        unchecked { for (int i = 1; i < ParamWords; i++) sum += (short)w[i]; }
        return new AgvIdentity((short)w[TypeAddr], (short)w[IdAddr], !blank && sum == (short)w[0], blank);
    }
}

/// <summary>
/// 지우기 전 대상 확인: EEPROM을 못 읽었거나 값을 믿을 수 없을 때만 확인을 받음.
/// TYPE이 이 펌웨어 파일로 성공했던 TYPE과 달라도 묻지 않음 (사용자 결정, 상세 로그에만 남김).
/// TYPE과 ID가 모두 없는 초기 보드는 묻지 않음 (읽기 실패는 초기 보드가 아님).
/// 플래시를 건드리기 전에 묻기 때문에 '중단'을 고르면 장치는 그대로
/// </summary>
public static class AgvCheck
{
    /// <param name="agv">읽은 값 (EEPROM 읽기 실패면 null)</param>
    /// <param name="knownTypes">같은 펌웨어 파일 이름으로 성공했던 AGV TYPE들 (기록)</param>
    /// <returns>확인이 필요하면 이유 한 줄, 아니면 null</returns>
    public static string? Reason(AgvIdentity? agv, IReadOnlyCollection<int> knownTypes)
    {
        if (agv == null)
            return "장치 TYPE 확인 불가" + (knownTypes.Count > 0 ? $", 이 파일의 이전 성공 TYPE {Known(knownTypes)}" : "");
        if (agv.Initial) return null;
        if (!agv.ChecksumOk) return $"장치 EEPROM 체크섬 불일치 (읽은 값 TYPE {agv.Type} · ID {agv.Id})";
        if (!agv.InRange) return $"장치 EEPROM 값이 범위 밖 (TYPE {agv.Type} · ID {agv.Id})";
        return null;
    }

    /// <summary>TYPE이 이 파일로 성공했던 TYPE과 다르면 로그용 한 줄, 아니면 null</summary>
    public static string? TypeChange(AgvIdentity? agv, IReadOnlyCollection<int> knownTypes) =>
        agv is { Initial: false } && knownTypes.Count > 0 && !knownTypes.Contains(agv.Type)
            ? $"장치 TYPE {agv.Type} · ID {agv.Id}, 이 파일의 이전 성공 TYPE {Known(knownTypes)}" : null;

    private static string Known(IReadOnlyCollection<int> types) => string.Join(", ", types.OrderBy(t => t));
}
