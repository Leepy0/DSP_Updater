using System;
using System.Globalization;
using System.IO;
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

    /// <summary>시각, 포트, 파일, CRC32, 결과(ok/fail/cancel), 초, bps, 내용</summary>
    public static void History(string port, string file, uint crc, string result, double seconds, int baud, string detail)
    {
        if (!File.Exists(HistoryPath))
            Append(HistoryPath, "time,port,file,crc32,result,seconds,baud,detail" + Environment.NewLine);
        string line = string.Join(",",
            DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), Csv(port), Csv(file), $"0x{crc:X8}", result,
            seconds.ToString("0.0", CultureInfo.InvariantCulture), baud.ToString(CultureInfo.InvariantCulture), Csv(detail));
        Append(HistoryPath, line + Environment.NewLine);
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
