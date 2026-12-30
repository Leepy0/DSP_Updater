using System;
using System.Globalization;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using DspUpdater.Core;

namespace DspUpdater;

/// <summary>
/// 현장 기록: 날짜별 기록 파일(logs\yyyy-MM-dd.log)과 업데이트 결과 한 줄씩(logs\history.csv).
/// 쓰기 실패는 화면 동작을 막지 않지만 버리지도 않음: 못 쓴 줄은 보관했다가 다음 쓰기 때 먼저 씀
/// (history.csv를 Excel로 열어 두면 Excel이 파일을 잠그므로). 보관 중이면 HistoryPending으로 화면에 알림
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private static readonly List<(string Path, string Text)> Pending = new();

    /// <summary>쓰지 못하고 보관 중인 history.csv 줄 수</summary>
    public static int HistoryPending
    {
        get
        {
            lock (Gate) return Pending.Count(p => p.Path == HistoryPath);
        }
    }

    public static string Folder => AppSettings.LogDir;
    private static string HistoryPath => Path.Combine(Folder, "history.csv");

    public static void Write(DateTime at, LogLevel level, string message)
    {
        string level3 = level switch { LogLevel.Warn => "WARN", LogLevel.Error => "ERROR", _ => "INFO" };
        Append(Path.Combine(Folder, $"{at:yyyy-MM-dd}.log"), $"{at:HH:mm:ss.fff} {level3,-5} {message}{Environment.NewLine}");
    }

    /// <summary>detail 열 머리: 플래시를 지운 뒤 멈춤 (장치에 펌웨어 없음)</summary>
    public const string FlashErased = "flash erased";

    private const string HistoryHeader = "time,port,file,crc32,result,seconds,baud,detail,agv_type,agv_id,eeprom,file_time,wait";

    /// <summary>시각, 포트, 파일, CRC32, 결과(ok/fail/cancel), 초, bps, 내용, AGV TYPE·ID, EEPROM 상태(ok/checksum/blank/none, blank = TYPE · ID 없는 초기 보드), .out 파일 시각, 초에서 뺀 대기 시간(장치 응답 · 확인 창). 옛 기록은 마지막 칸이 없음</summary>
    public static ResultEntry History(string port, string file, uint crc, string result, double seconds, double wait, int baud, string detail,
                                      AgvIdentity? agv = null, DateTime? fileTime = null)
    {
        UpgradeHeader();
        DateTime now = DateTime.Now;
        if (!File.Exists(HistoryPath))
            Append(HistoryPath, HistoryHeader + Environment.NewLine);
        string ee = agv == null ? "none" : agv.Initial ? "blank" : !agv.ChecksumOk ? "checksum" : "ok";
        string line = string.Join(",",
            now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), CsvField(port), CsvField(file), $"0x{crc:X8}", result,
            seconds.ToString("0.0", CultureInfo.InvariantCulture), baud.ToString(CultureInfo.InvariantCulture), CsvField(detail),
            agv == null || agv.Initial ? "" : agv.Type.ToString(CultureInfo.InvariantCulture),
            agv == null || agv.Initial ? "" : agv.Id.ToString(CultureInfo.InvariantCulture), ee,
            fileTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "",
            wait.ToString("0.0", CultureInfo.InvariantCulture));
        Append(HistoryPath, line + Environment.NewLine);
        return new ResultEntry(now, result, file, fileTime, crc,
            agv == null || agv.Initial ? null : agv.Type, agv == null || agv.Initial ? null : agv.Id, ee,
            detail.StartsWith(FlashErased, StringComparison.Ordinal), detail, seconds, baud, WaitExcluded: true);
    }

    /// <summary>최근 결과 (오래된 것부터). 재실행 때 메인 기록에 다시 표시</summary>
    public static IReadOnlyList<ResultEntry> Recent(int max)
    {
        try
        {
            if (!File.Exists(HistoryPath)) return [];
            var lines = File.ReadLines(HistoryPath, Encoding.UTF8).ToList();
            if (lines.Count < 2) return [];
            string[] head = Csv.Split(lines[0].TrimStart('\uFEFF'));
            int Col(string n) => Array.IndexOf(head, n);
            int cTime = Col("time"), cFile = Col("file"), cCrc = Col("crc32"), cRes = Col("result"),
                cType = Col("agv_type"), cId = Col("agv_id"), cEe = Col("eeprom"), cFt = Col("file_time"), cDetail = Col("detail"), cSec = Col("seconds"), cBaud = Col("baud"), cWait = Col("wait");
            var list = new List<ResultEntry>();
            foreach (string l in lines.Skip(Math.Max(1, lines.Count - max)))
            {
                string[] c = Csv.Split(l);
                string At(int i) => i >= 0 && i < c.Length ? c[i] : "";
                if (!DateTime.TryParseExact(At(cTime), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime t)) continue;
                DateTime? ft = DateTime.TryParseExact(At(cFt), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime f) ? f : null;
                uint crc = Csv.ParseCrc(At(cCrc)) ?? 0;
                int? type = int.TryParse(At(cType), out int tv) ? tv : null;
                int? id = int.TryParse(At(cId), out int iv) ? iv : null;
                double? sec = double.TryParse(At(cSec), NumberStyles.Float, CultureInfo.InvariantCulture, out double sv) ? sv : null;
                list.Add(new ResultEntry(t, At(cRes), At(cFile).TrimStart('\''), ft, crc, type, id, cEe < 0 ? "none" : At(cEe),
                    At(cDetail).StartsWith(FlashErased, StringComparison.Ordinal), At(cDetail), sec,
                    int.TryParse(At(cBaud), out int bv) ? bv : 0, At(cWait).Length > 0));
            }
            return list;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// 같은 펌웨어 파일(전체 경로)로 성공했던 AGV TYPE (지우기 전 대상 확인용).
    /// 파일 이름만 보면 흔한 이름(app_2808.out 등)이 다른 TYPE 프로젝트와 섞이므로 경로로 찾음
    /// </summary>
    public static int[] KnownAgvTypes(string filePath)
    {
        try
        {
            if (!File.Exists(HistoryPath) || filePath.Length == 0) return [];
            using var fs = new FileStream(HistoryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var rd = new StreamReader(fs, Encoding.UTF8);
            string? first = rd.ReadLine();
            if (first == null) return [];
            string[] head = Csv.Split(first.TrimStart('\uFEFF'));
            int cFile = Array.IndexOf(head, "file"), cRes = Array.IndexOf(head, "result"), cType = Array.IndexOf(head, "agv_type");
            if (cFile < 0 || cRes < 0 || cType < 0) return [];
            var types = new HashSet<int>();
            for (string? l = rd.ReadLine(); l != null; l = rd.ReadLine())
            {
                string[] c = Csv.Split(l);
                if (c.Length <= Math.Max(cFile, Math.Max(cRes, cType)) || c[cRes] != "ok") continue;
                if (!string.Equals(c[cFile].TrimStart('\''), filePath, StringComparison.OrdinalIgnoreCase)) continue;
                if (int.TryParse(c[cType], NumberStyles.Integer, CultureInfo.InvariantCulture, out int t)) types.Add(t);
            }
            return types.ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>이 펌웨어(CRC32)의 성공 · 실패 건수 (취소 제외, 전체 기간)</summary>
    public static (int Ok, int Fail) CountFirmware(uint crc)
    {
        try
        {
            if (!File.Exists(HistoryPath)) return (0, 0);
            using var fs = new FileStream(HistoryPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var rd = new StreamReader(fs, Encoding.UTF8);
            var lines = new List<string>();
            for (string? l = rd.ReadLine(); l != null; l = rd.ReadLine()) lines.Add(l);
            return Csv.CountFirmware(lines, crc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (0, 0);
        }
    }

    /// <summary>
    /// 이 펌웨어를 이 통신 속도로 쓴 평균 시간(초), 기록이 없으면 null. 예상 시간에 쓰므로 대기 시간이 섞인 옛 기록과
    /// 속도를 낮춰 다시 연결한 기록은 뺌
    /// </summary>
    public static double? AverageWriteSeconds(uint crc, int baud) =>
        Recent(int.MaxValue)
            .Where(r => r.Crc == crc && r.Baud == baud && r.WaitExcluded && r.WriteSeconds != null
                        && !r.Detail.StartsWith("fallback from ", StringComparison.Ordinal))
            .Average(r => r.WriteSeconds);

    /// <summary>옛 history.csv(열이 적음)는 머리줄만 새 열 목록으로 바꿈. 열은 끝에만 추가되므로 기존 줄은 그대로 읽힘</summary>
    private static void UpgradeHeader()
    {
        try
        {
            if (!File.Exists(HistoryPath)) return;
            string? first = File.ReadLines(HistoryPath, Encoding.UTF8).FirstOrDefault();
            if (first == null || first.TrimStart('\uFEFF') == HistoryHeader) return;
            var rest = File.ReadLines(HistoryPath, Encoding.UTF8).Skip(1).ToList();
            // 임시 파일에 다 쓴 뒤 바꿔 끼움: 중간에 실패해도 기존 기록이 잘리지 않음
            string tmp = HistoryPath + ".tmp";
            File.WriteAllLines(tmp, new[] { HistoryHeader }.Concat(rest), Encoding.UTF8);
            File.Move(tmp, HistoryPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string CsvField(string s) => Csv.Field(s);

    /// <summary>
    /// 덧붙여 쓰기: 보관 중인 줄부터 순서대로. 잠겨 있으면 잠깐씩 세 번 다시 시도하고, 그래도 안 되면 보관 (프로그램 종료 전까지)
    /// </summary>
    private static bool Append(string path, string text)
    {
        lock (Gate)
        {
            Pending.Add((path, text));
            while (Pending.Count > 0)
            {
                var (p, t) = Pending[0];
                if (!TryAppend(p, t)) return false;
                Pending.RemoveAt(0);
            }
            return true;
        }
    }

    private static bool TryAppend(string path, string text)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                byte[] b = Encoding.UTF8.GetBytes(text);
                if (fs.Length == 0) fs.Write(Encoding.UTF8.GetPreamble());
                fs.Write(b);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Thread.Sleep(100);
            }
        }
        return false;
    }
}

/// <summary>업데이트 결과 한 줄 (메인 기록 · history.csv)</summary>
public sealed record ResultEntry(DateTime At, string Result, string File, DateTime? FileTime, uint Crc, int? AgvType, int? AgvId, string Eeprom,
                                 bool FlashEmpty = false, string Detail = "", double? Seconds = null,
                                 int Baud = 0, bool WaitExcluded = false)
{
    /// <summary>업데이트에 걸린 시간으로 볼 수 있는 값: 성공했고 실제로 쓴 기록만 (같은 펌웨어라 건너뛴 기록은 몇 초 만에 끝남)</summary>
    public double? WriteSeconds => Result == "ok" && !Csv.SkippedWrite(Detail) ? Seconds : null;

    /// <summary>표시용 주의 문구: 지운 뒤 멈춰 장치에 펌웨어가 없음</summary>
    public string? Warning => FlashEmpty ? "장치에 펌웨어 없음, 다시 업데이트 필요" : null;

    /// <summary>업데이트 뒤 바뀐 파라미터 이름 (바뀐 것이 없으면 null)</summary>
    public string? ParamText => Csv.ParamNote(Detail);

    public string TimeText => At.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    public string ResultText => Result switch { "ok" => "성공", "fail" => "실패", "cancel" => "취소", _ => Result };
    /// <summary>결과 아이콘 (Segoe Fluent Icons): 색은 아이콘에만 쓰고 글자는 기본색</summary>
    public string ResultIcon => Result switch { "ok" => "\uE73E", "fail" => "\uEA39", "cancel" => "\uE711", _ => "" };
    public string AgvText => AgvType is int t && AgvId is int i
        ? $"TYPE {t} · ID {i}" + (Eeprom == "checksum" ? " (체크섬 불일치)" : "")
        : Eeprom == "blank" ? "초기 보드" : "TYPE, ID 미확인";
    public string FileText => (FlashEmpty ? "펌웨어 없음, " : "") + System.IO.Path.GetFileName(File) + (FileTime is DateTime f ? $" ({f:MM-dd HH:mm})" : "");
    /// <summary>같은 펌웨어인지 (CRC32로 판단, 없으면 파일 이름·시각)</summary>
    public string FirmwareKey => Crc != 0 ? $"{Crc:X8}" : FileText;
}

/// <summary>메인 기록 목록 항목: 결과 줄 또는 펌웨어 변경 구분선</summary>
public sealed record ResultRow(ResultEntry? Entry, string? SeparatorText)
{
    public bool IsSeparator => Entry == null;
}
