using System;
using System.Globalization;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using DspUpdater.Core;

namespace DspUpdater;

/// <summary>
/// 현장 기록: 날짜별 기록 파일(logs\yyyy-MM-dd.log)과 업데이트 결과 한 줄씩(logs\history.csv).
/// 쓰기는 LogWriter의 작업 스레드에서. history.csv를 Excel로 열어 두면 못 쓴 줄을 보관했다가 닫는 대로 쓰고,
/// 그 전에 프로그램을 끝내면 다음 실행 때 합침. 막혀 있으면 HistoryPending으로 화면에 알림
/// </summary>
public static class AppLog
{
    private const string HistoryHeader = "time,port,file,crc32,result,seconds,baud,detail,agv_type,agv_id,eeprom,file_time,wait";

    private static readonly LogWriter Writer = new(AppSettings.LogDir, "history.csv", HistoryHeader);

    /// <summary>쓰지 못하고 보관 중인 history.csv 줄 수</summary>
    public static int HistoryPending => Writer.CsvBlocked;

    /// <summary>history.csv 쓰기가 막히거나 풀림 (작업 스레드에서 호출)</summary>
    public static event Action? HistoryBlockedChanged
    {
        add => Writer.CsvBlockedChanged += value;
        remove => Writer.CsvBlockedChanged -= value;
    }

    public static string Folder => AppSettings.LogDir;

    public static void Write(DateTime at, LogLevel level, string message)
    {
        string level3 = level switch { LogLevel.Warn => "WARN", LogLevel.Error => "ERROR", _ => "INFO" };
        Writer.Append(Path.Combine(Folder, $"{at:yyyy-MM-dd}.log"), $"{at:HH:mm:ss.fff} {level3,-5} {message}");
    }

    /// <summary>끝내기 전 마지막 쓰기. 못 쓴 결과를 따로 보관하지도 못했으면 false (그대로 끝내면 사라짐)</summary>
    public static bool FlushForExit() => Writer.Flush() || Writer.CsvSafe;

    /// <summary>시각, 포트, 파일, CRC32, 결과(ok/fail/cancel), 초, bps, 내용, AGV TYPE·ID, EEPROM 상태(ok/checksum/blank/none, blank = TYPE · ID 없는 초기 보드), .out 파일 시각, 초에서 뺀 대기 시간(장치 응답 · 확인 창). 옛 기록은 마지막 칸이 없음</summary>
    public static ResultEntry History(string port, string file, uint crc, string result, double seconds, double wait, int baud, string detail,
                                      AgvIdentity? agv = null, DateTime? fileTime = null)
    {
        DateTime now = DateTime.Now;
        Writer.AppendCsv(Line(now, port, file, crc, result, seconds, wait, baud, detail, agv, fileTime));
        return new ResultEntry(now, result, file, fileTime, crc,
            agv == null || agv.Initial ? null : agv.Type, agv == null || agv.Initial ? null : agv.Id, EepromText(agv),
            detail.StartsWith(Csv.FlashErased, StringComparison.Ordinal), detail, seconds, baud, WaitExcluded: true);
    }

    /// <summary>지우기 직전에 '진행 중' 표시를 남김. 정상으로 끝나면 Dispose, 그대로 끝나면 다음 실행의 RecordInterrupted가 기록으로 옮김</summary>
    public static RunMarker? BeginRun(string port, string file, uint crc, int baud, AgvIdentity? agv, DateTime? fileTime)
    {
        try
        {
            return new RunMarker(Folder, Line(DateTime.Now, port, file, crc, "fail", 0, 0, baud, $"{Csv.FlashErased}; {InterruptedText}", agv, fileTime));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;        // 표시를 못 남겨도 업데이트는 진행
        }
    }

    /// <summary>쓰는 도중 끝난 지난 작업을 기록에 추가하고 돌려줌</summary>
    public static IReadOnlyList<ResultEntry> RecordInterrupted()
    {
        var list = new List<ResultEntry>();
        string[] head = Csv.Split(HistoryHeader);
        RunMarker.TakeLeftovers(Folder, line =>
        {
            Writer.AppendCsv(line);
            if (Parse(head, line) is ResultEntry r) list.Add(r);
        });
        return list;
    }

    private const string InterruptedText = "작업 중 프로그램 종료됨";

    private static string EepromText(AgvIdentity? agv) => agv == null ? "none" : agv.Initial ? "blank" : !agv.ChecksumOk ? "checksum" : "ok";

    private static string Line(DateTime at, string port, string file, uint crc, string result, double seconds, double wait, int baud, string detail,
                               AgvIdentity? agv, DateTime? fileTime) => string.Join(",",
        at.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), Csv.Field(port), Csv.Field(file), crc == 0 ? "" : $"0x{crc:X8}", result,
        seconds.ToString("0.0", CultureInfo.InvariantCulture), baud.ToString(CultureInfo.InvariantCulture), Csv.Field(detail),
        agv == null || agv.Initial ? "" : agv.Type.ToString(CultureInfo.InvariantCulture),
        agv == null || agv.Initial ? "" : agv.Id.ToString(CultureInfo.InvariantCulture), EepromText(agv),
        fileTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? "",
        wait.ToString("0.0", CultureInfo.InvariantCulture));

    /// <summary>최근 결과 (오래된 것부터, 아직 못 쓴 결과 포함). 재실행 때 메인 기록에 다시 표시</summary>
    public static IReadOnlyList<ResultEntry> Recent(int max)
    {
        IReadOnlyList<ResultEntry> all = All();
        return max >= all.Count ? all : all.Skip(all.Count - max).ToList();
    }

    private static readonly object ParseGate = new();
    private static IReadOnlyList<string>? _parsedFrom;
    private static IReadOnlyList<ResultEntry> _parsed = [];

    /// <summary>
    /// 모든 결과 (오래된 것부터). 기록이 그대로면 LogWriter가 같은 줄 목록을 돌려주므로 앞서 해석한 것을 다시 씀:
    /// 대기 화면으로 돌아올 때마다 history.csv 전체를 여러 번 읽고 해석하지 않게
    /// </summary>
    private static IReadOnlyList<ResultEntry> All()
    {
        IReadOnlyList<string> lines = Writer.ReadCsv();
        lock (ParseGate)
        {
            if (ReferenceEquals(lines, _parsedFrom)) return _parsed;
            string[] head = Csv.Split(lines[0].TrimStart('\uFEFF'));
            _parsed = lines.Skip(1).Select(l => Parse(head, l)).OfType<ResultEntry>().ToList();
            _parsedFrom = lines;
            return _parsed;
        }
    }

    private static ResultEntry? Parse(string[] head, string line)
    {
        string[] c = Csv.Split(line);
        string At(string name)
        {
            int i = Array.IndexOf(head, name);
            return i >= 0 && i < c.Length ? c[i] : "";
        }
        if (!DateTime.TryParseExact(At("time"), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime t)) return null;
        DateTime? ft = DateTime.TryParseExact(At("file_time"), "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime f) ? f : null;
        int? type = int.TryParse(At("agv_type"), out int tv) ? tv : null;
        int? id = int.TryParse(At("agv_id"), out int iv) ? iv : null;
        double? sec = double.TryParse(At("seconds"), NumberStyles.Float, CultureInfo.InvariantCulture, out double sv) ? sv : null;
        string detail = At("detail"), ee = At("eeprom");
        return new ResultEntry(t, At("result"), At("file").TrimStart('\''), ft, Csv.ParseCrc(At("crc32")) ?? 0, type, id, ee.Length == 0 ? "none" : ee,
            detail.StartsWith(Csv.FlashErased, StringComparison.Ordinal), detail, sec,
            int.TryParse(At("baud"), out int bv) ? bv : 0, At("wait").Length > 0);
    }

    /// <summary>
    /// 같은 펌웨어 파일(전체 경로)로 성공했던 AGV TYPE (지우기 전 대상 확인용).
    /// 파일 이름만 보면 흔한 이름(app_2808.out 등)이 다른 TYPE 프로젝트와 섞이므로 경로로 찾음
    /// </summary>
    public static int[] KnownAgvTypes(string filePath) => filePath.Length == 0 ? [] :
        Recent(int.MaxValue).Where(r => r.Result == "ok" && string.Equals(r.File, filePath, StringComparison.OrdinalIgnoreCase))
            .Select(r => r.AgvType).OfType<int>().Distinct().ToArray();

    /// <summary>이 펌웨어(CRC32)의 성공 · 실패 건수 (취소와 연결 전 실패 제외, 전체 기간)</summary>
    public static (int Ok, int Fail) CountFirmware(uint crc)
    {
        int ok = 0, fail = 0;
        foreach (ResultEntry r in All())
        {
            if (r.Crc != crc) continue;
            if (r.Result == "ok") ok++;
            else if (r.Result == "fail" && !Csv.NotConnected(r.Detail)) fail++;
        }
        return (ok, fail);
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
}

/// <summary>업데이트 결과 한 줄 (메인 기록 · history.csv)</summary>
public sealed record ResultEntry(DateTime At, string Result, string File, DateTime? FileTime, uint Crc, int? AgvType, int? AgvId, string Eeprom,
                                 bool FlashEmpty = false, string Detail = "", double? Seconds = null,
                                 int Baud = 0, bool WaitExcluded = false)
{
    /// <summary>업데이트에 걸린 시간으로 볼 수 있는 값: 성공했고 실제로 쓴 기록만 (같은 펌웨어라 건너뛴 기록은 몇 초 만에 끝남)</summary>
    public double? WriteSeconds => Result == "ok" && !ParamsOnly && !Csv.SkippedWrite(Detail) ? Seconds : null;

    /// <summary>표시용 주의 문구: 지운 뒤 멈춰 장치에 펌웨어가 없음</summary>
    public string? Warning => FlashEmpty ? "장치에 펌웨어 없음, 다시 업데이트 필요" : null;

    /// <summary>펌웨어를 쓰지 않고 파라미터만 수정한 기록</summary>
    public bool ParamsOnly => Detail.StartsWith(Csv.ParamsOnly, StringComparison.Ordinal);

    public DoneRecord ToDoneRecord() => new(At, AgvType, AgvId, Crc, Result, Detail, Seconds, Eeprom == "ok");

    /// <summary>업데이트 뒤 바뀐 파라미터 이름 (바뀐 것이 없으면 null)</summary>
    public string? ParamText => Csv.ParamNote(Detail);

    /// <summary>실패한 단계와 이유 (메인 기록의 둘째 줄). 실패가 아니거나 남은 내용이 없으면 null</summary>
    public string? FailText
    {
        get
        {
            if (Result != "fail") return null;
            string d = Detail;
            if (d.StartsWith(Csv.FlashErased, StringComparison.Ordinal)) d = d[Csv.FlashErased.Length..].TrimStart(';', ' ');
            if (d.StartsWith(Csv.ParamsOnly, StringComparison.Ordinal)) d = d[Csv.ParamsOnly.Length..].TrimStart(';', ' ');
            int pf = d.IndexOf(Csv.ParamsFailed, StringComparison.Ordinal);
            if (pf >= 0) return "파라미터 적용 실패: " + d[(pf + Csv.ParamsFailed.Length)..];
            int colon = d.IndexOf(": ", StringComparison.Ordinal);
            if (colon == 0) d = "포트 열기: " + d[2..];        // 포트를 못 열면 단계가 비어 있음
            else if (colon > 0 && Enum.TryParse(d[..colon], out UpdateStage st)) d = $"{MainWindow.StageName(st)}: {d[(colon + 2)..]}";
            return d.Length > 0 ? d : null;
        }
    }

    /// <summary>메인 기록의 둘째 줄: 실패면 이유, 아니면 바뀐 파라미터. 없으면 null</summary>
    public string? NoteText => FailText ?? ParamText;

    public string TimeText => At.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
    public string ResultText => Result switch { "ok" => "성공", "fail" => "실패", "cancel" => "취소", _ => Result };
    /// <summary>결과 아이콘 (Segoe Fluent Icons): 색은 아이콘에만 쓰고 글자는 기본색</summary>
    public string ResultIcon => Result switch { "ok" => "\uE73E", "fail" => "\uEA39", "cancel" => "\uE711", _ => "" };
    public string AgvText => AgvType is int t && AgvId is int i
        ? $"TYPE {t} · ID {i}" + (Eeprom == "checksum" ? " (체크섬 불일치)" : "")
        : Eeprom == "blank" ? "초기 보드" : "TYPE, ID 미확인";
    public string FileText => ParamsOnly ? "파라미터만 수정" : (FlashEmpty ? "펌웨어 없음, " : "") + System.IO.Path.GetFileName(File) + (FileTime is DateTime f ? $" ({f:MM-dd HH:mm})" : "");
    /// <summary>같은 펌웨어인지 (CRC32로 판단, 없으면 파일 이름·시각)</summary>
    public string FirmwareKey => Crc != 0 ? $"{Crc:X8}" : FileText;
}

/// <summary>메인 기록 목록 항목: 결과 줄 또는 펌웨어 변경 구분선</summary>
public sealed record ResultRow(ResultEntry? Entry, string? SeparatorText)
{
    public bool IsSeparator => Entry == null;
}
