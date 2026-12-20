using System;
using System.Globalization;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using DspUpdater.Core;

namespace DspUpdater;

/// <summary>
/// 현장 기록: 날짜별 기록 파일(logs\yyyy-MM-dd.log)과 업데이트 결과 한 줄씩(logs\history.csv).
/// 쓰기 실패는 화면 동작을 막지 않음
/// </summary>
public static class AppLog
{
    public static string Folder => AppSettings.LogDir;
    private static string HistoryPath => Path.Combine(Folder, "history.csv");

    public static void Write(DateTime at, LogLevel level, string message)
    {
        string level3 = level switch { LogLevel.Warn => "WARN", LogLevel.Error => "ERROR", _ => "INFO" };
        Append(Path.Combine(Folder, $"{at:yyyy-MM-dd}.log"), $"{at:HH:mm:ss.fff} {level3,-5} {message}{Environment.NewLine}");
    }

    private const string HistoryHeader = "time,port,file,crc32,result,seconds,baud,detail,agv_type,agv_id,eeprom,file_time";

    /// <summary>시각, 포트, 파일, CRC32, 결과(ok/fail/cancel), 초, bps, 내용, AGV TYPE·ID, EEPROM 상태(ok/checksum/blank/none), .out 파일 시각</summary>
    public static ResultEntry History(string port, string file, uint crc, string result, double seconds, int baud, string detail,
                                      AgvIdentity? agv = null, DateTime? fileTime = null)
    {
        UpgradeHeader();
        DateTime now = DateTime.Now;
        if (!File.Exists(HistoryPath))
            Append(HistoryPath, HistoryHeader + Environment.NewLine);
        string ee = agv == null ? "none" : agv.Blank ? "blank" : !agv.ChecksumOk ? "checksum" : "ok";
        string line = string.Join(",",
            now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), Csv(port), Csv(file), $"0x{crc:X8}", result,
            seconds.ToString("0.0", CultureInfo.InvariantCulture), baud.ToString(CultureInfo.InvariantCulture), Csv(detail),
            agv == null || agv.Blank ? "" : agv.Type.ToString(CultureInfo.InvariantCulture),
            agv == null || agv.Blank ? "" : agv.Id.ToString(CultureInfo.InvariantCulture), ee,
            fileTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "");
        Append(HistoryPath, line + Environment.NewLine);
        return new ResultEntry(now, result, file, fileTime, crc,
            agv == null || agv.Blank ? null : agv.Type, agv == null || agv.Blank ? null : agv.Id, ee);
    }

    /// <summary>최근 결과 (오래된 것부터). 재실행 때 메인 기록에 다시 표시</summary>
    public static IReadOnlyList<ResultEntry> Recent(int max)
    {
        try
        {
            if (!File.Exists(HistoryPath)) return [];
            var lines = File.ReadLines(HistoryPath, Encoding.UTF8).ToList();
            if (lines.Count < 2) return [];
            string[] head = SplitCsv(lines[0].TrimStart('\uFEFF'));
            int Col(string n) => Array.IndexOf(head, n);
            int cTime = Col("time"), cFile = Col("file"), cCrc = Col("crc32"), cRes = Col("result"),
                cType = Col("agv_type"), cId = Col("agv_id"), cEe = Col("eeprom"), cFt = Col("file_time");
            var list = new List<ResultEntry>();
            foreach (string l in lines.Skip(Math.Max(1, lines.Count - max)))
            {
                string[] c = SplitCsv(l);
                string At(int i) => i >= 0 && i < c.Length ? c[i] : "";
                if (!DateTime.TryParseExact(At(cTime), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime t)) continue;
                DateTime? ft = DateTime.TryParseExact(At(cFt), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime f) ? f : null;
                uint crc = uint.TryParse(At(cCrc).Replace("0x", ""), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint cv) ? cv : 0;
                int? type = int.TryParse(At(cType), out int tv) ? tv : null;
                int? id = int.TryParse(At(cId), out int iv) ? iv : null;
                list.Add(new ResultEntry(t, At(cRes), At(cFile), ft, crc, type, id, cEe < 0 ? "none" : At(cEe)));
            }
            return list;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private static string[] SplitCsv(string line)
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

    /// <summary>오늘 성공 · 실패 건수 (취소 제외)</summary>
    public static (int Ok, int Fail) Today()
    {
        try
        {
            if (!File.Exists(HistoryPath)) return (0, 0);
            string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            int ok = 0, fail = 0;
            foreach (string l in File.ReadLines(HistoryPath, Encoding.UTF8).Where(l => l.StartsWith(today, StringComparison.Ordinal)))
            {
                string[] c = l.Split(',');
                if (c.Length < 5) continue;
                if (c[4] == "ok") ok++;
                else if (c[4] == "fail") fail++;
            }
            return (ok, fail);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, 0);
        }
    }

    /// <summary>옛 history.csv(열이 적음)는 머리줄만 새 열 목록으로 바꿈. 열은 끝에만 추가되므로 기존 줄은 그대로 읽힘</summary>
    private static void UpgradeHeader()
    {
        try
        {
            if (!File.Exists(HistoryPath)) return;
            string? first = File.ReadLines(HistoryPath, Encoding.UTF8).FirstOrDefault();
            if (first == null || first.TrimStart('\uFEFF') == HistoryHeader) return;
            var rest = File.ReadLines(HistoryPath, Encoding.UTF8).Skip(1).ToList();
            File.WriteAllLines(HistoryPath, new[] { HistoryHeader }.Concat(rest), Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string Csv(string s) => s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{s.Replace("\"", "\"\"").Replace('\n', ' ').Replace('\r', ' ')}\"" : s;

    private static void Append(string path, string text)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.AppendAllText(path, text, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 디스크 · 권한 문제는 무시 (화면 기록은 남음)
        }
    }
}

/// <summary>업데이트 결과 한 줄 (메인 기록 · history.csv)</summary>
public sealed record ResultEntry(DateTime At, string Result, string File, DateTime? FileTime, uint Crc, int? AgvType, int? AgvId, string Eeprom)
{
    public string TimeText => At.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    public string ResultText => Result switch { "ok" => "성공", "fail" => "실패", "cancel" => "취소", _ => Result };
    public string AgvText => AgvType is int t && AgvId is int i
        ? $"TYPE {t} · ID {i}" + (Eeprom == "checksum" ? " (체크섬 불일치)" : "")
        : Eeprom == "blank" ? "EEPROM 비어 있음" : "TYPE·ID 미확인";
    public string FileText => System.IO.Path.GetFileName(File) + (FileTime is DateTime f ? $" ({f:MM-dd HH:mm})" : "");
    /// <summary>같은 펌웨어인지 (CRC32로 판단, 없으면 파일 이름·시각)</summary>
    public string FirmwareKey => Crc != 0 ? $"{Crc:X8}" : FileText;
}

/// <summary>메인 기록 목록 항목: 결과 줄 또는 펌웨어 변경 구분선</summary>
public sealed record ResultRow(ResultEntry? Entry, string? SeparatorText)
{
    public bool IsSeparator => Entry == null;
}
