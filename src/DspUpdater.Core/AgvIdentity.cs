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

    /// <summary>로그 · 화면용 한 줄 (개조식)</summary>
    public string Text => Blank ? "EEPROM 비어 있음 (TYPE·ID 없음)"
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
