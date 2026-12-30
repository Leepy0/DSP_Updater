using System.Text;

namespace DspUpdater.Core;

/// <summary>history.csv · 표 복사용 CSV 도우미</summary>
public static class Csv
{
    /// <summary>내용 칸 머리: 플래시를 지운 뒤 멈춤 (장치에 펌웨어 없음)</summary>
    public const string FlashErased = "flash erased";

    /// <summary>내용 칸 머리: 펌웨어를 쓰지 않고 파라미터만 수정</summary>
    public const string ParamsOnly = "params only";

    /// <summary>내용 칸: 업데이트는 됐고 파라미터는 일부러 적용하지 않음</summary>
    public const string ParamsSkipped = "params skipped: ";

    /// <summary>내용 칸: 업데이트는 됐고 파라미터 적용만 실패</summary>
    public const string ParamsFailed = "params failed: ";

    /// <summary>
    /// 한 칸 쓰기. 쉼표 · 따옴표 · 줄바꿈은 따옴표로 감싸고, = + - @ 로 시작하면 앞에 '를 붙여
    /// Excel이 수식으로 실행하지 않게 함 (파일 이름 · 오류 문구가 셀 수식이 되는 것 방지)
    /// </summary>
    public static string Field(string s)
    {
        if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@' or '\t' or '\r') s = "'" + s;
        return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{s.Replace("\"", "\"\"").Replace('\n', ' ').Replace('\r', ' ')}\"" : s;
    }

    /// <summary>탭 구분 복사(Excel 붙여넣기)용 칸: 수식 시작 문자 무력화, 탭 · 줄바꿈은 공백</summary>
    public static string TabField(string s)
    {
        s = s.Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ');
        return s.Length > 0 && s[0] is '=' or '+' or '-' or '@' ? "'" + s : s;
    }

    /// <summary>한 줄 나누기 (따옴표 안의 쉼표 · "" 처리)</summary>
    public static string[] Split(string line)
    {
        var r = new List<string>();
        var sb = new StringBuilder();
        bool q = false;
        for (int i = 0; i < line.Length; i++)
        {
            char ch = line[i];
            if (q)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { sb.Append('"'); i++; }
                else if (ch == '"') q = false;
                else sb.Append(ch);
            }
            else if (ch == '"') q = true;
            else if (ch == ',') { r.Add(sb.ToString()); sb.Clear(); }
            else sb.Append(ch);
        }
        r.Add(sb.ToString());
        return r.ToArray();
    }

    /// <summary>
    /// 같은 펌웨어(CRC32)의 성공 · 실패 건수 (취소 제외, 전체 기간). 장치에 연결되기 전 실패(포트 열기 · 무응답)는 파일과 상관없어 세지 않음. 머리줄에서 crc32 · result 열 위치를 찾고, 따옴표 안의 쉼표에 밀리지 않게 칸 단위로 셈
    /// </summary>
    public static (int Ok, int Fail) CountFirmware(IEnumerable<string> lines, uint crc)
    {
        int cCrc = -1, cRes = -1, cDetail = -1, ok = 0, fail = 0;
        bool first = true;
        foreach (string l in lines)
        {
            string[] c = Split(first ? l.TrimStart('\uFEFF') : l);
            if (first)
            {
                first = false;
                cCrc = Array.IndexOf(c, "crc32");
                cRes = Array.IndexOf(c, "result");
                cDetail = Array.IndexOf(c, "detail");
                if (cCrc < 0 || cRes < 0) return (0, 0);
                continue;
            }
            if (c.Length <= Math.Max(cCrc, cRes) || ParseCrc(c[cCrc]) != crc) continue;
            if (c[cRes] == "ok") ok++;
            else if (c[cRes] == "fail" && !(cDetail >= 0 && cDetail < c.Length && NotConnected(c[cDetail]))) fail++;
        }
        return (ok, fail);
    }

    /// <summary>장치에 연결되기 전에 실패한 기록인지. 내용은 "단계: 이유"이고, 포트를 못 열었으면 단계가 비어 있음</summary>
    public static bool NotConnected(string detail) =>
        detail.StartsWith(": ", StringComparison.Ordinal) || detail.StartsWith($"{nameof(UpdateStage.WaitDevice)}: ", StringComparison.Ordinal);

    /// <summary>내용 칸이 '같은 펌웨어라 지우기와 쓰기 생략'인지. 앞에 속도 낮춤, 뒤에 파라미터 내용이 붙을 수 있음</summary>
    public static bool SkippedWrite(string detail) => detail.Split("; ").Any(s => s == "unchanged");

    /// <summary>내용 칸에서 업데이트 뒤 바뀐 파라미터 이름만 나열 (값은 history.csv와 상세 로그에). 일부러 적용하지 않았으면 그 이유. 바뀐 것이 없거나 실패면 null</summary>
    public static string? ParamNote(string detail)
    {
        int skip = detail.IndexOf(ParamsSkipped, StringComparison.Ordinal);
        if (skip >= 0) return $"파라미터 미적용: {detail[(skip + ParamsSkipped.Length)..]}";
        // "파라미터 2개 변경: DRS 30에서 35, WS 22에서 20.5", 옛 기록은 "파라미터 5개 저장함: DRS 35, … 외 1개"
        string? note = detail.Split("; ").FirstOrDefault(s => s.StartsWith("파라미터 ", StringComparison.Ordinal));
        int colon = note?.IndexOf(": ", StringComparison.Ordinal) ?? -1;
        if (note == null || colon < 0) return null;
        int more = note.LastIndexOf(" 외 ", StringComparison.Ordinal);
        string list = more > colon ? note[(colon + 2)..more] : note[(colon + 2)..];
        return "파라미터 변경: " + string.Join(", ", list.Split(", ").Select(s => s.Split(' ')[0]).Distinct()) + (more > colon ? note[more..] : "");
    }

    /// <summary>
    /// 소요 시간 평균. 대기 시간을 뺀 기록이 있으면 그것만 씀: 옛 기록은 장치 대기 · 확인 창 시간이 섞여 길게 나올 수 있음
    /// </summary>
    public static double? AverageSeconds(IReadOnlyCollection<(double Seconds, bool WaitExcluded)> items)
    {
        var clean = items.Where(i => i.WaitExcluded).ToList();
        return items.Count == 0 ? null : (clean.Count > 0 ? clean : items).Average(i => i.Seconds);
    }

    /// <summary>기록의 CRC32 칸 (0x1234ABCD). 읽을 수 없으면 null</summary>
    public static uint? ParseCrc(string s) =>
        uint.TryParse(s.Replace("0x", ""), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out uint v) ? v : null;
}
