using System.Text;

namespace DspUpdater.Core;

/// <summary>history.csv · 표 복사용 CSV 도우미</summary>
public static class Csv
{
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
    /// 오늘 성공 · 실패 건수 (취소 제외). 머리줄에서 time · result 열 위치를 찾고, 따옴표 안의 쉼표에 밀리지 않게 칸 단위로 셈
    /// </summary>
    public static (int Ok, int Fail) CountDay(IEnumerable<string> lines, DateTime day)
    {
        string prefix = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        int cTime = 0, cRes = 4, ok = 0, fail = 0;
        bool first = true;
        foreach (string l in lines)
        {
            if (first)
            {
                first = false;
                string[] h = Split(l.TrimStart('\uFEFF'));
                if (Array.IndexOf(h, "result") is int ri and >= 0) { cRes = ri; cTime = Math.Max(0, Array.IndexOf(h, "time")); continue; }
            }
            if (!l.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string[] c = Split(l);
            if (c.Length <= Math.Max(cRes, cTime) || !c[cTime].StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (c[cRes] == "ok") ok++;
            else if (c[cRes] == "fail") fail++;
        }
        return (ok, fail);
    }
}
