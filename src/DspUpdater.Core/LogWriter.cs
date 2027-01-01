using System.Text;

namespace DspUpdater.Core;

/// <summary>
/// 기록 파일 쓰기: 줄을 받아 두고 작업 스레드에서 씀 (엑셀이 history.csv를 잡고 있어도 화면이 멈추지 않게).
/// 못 쓴 줄은 순서대로 보관하며 1초마다 다시 시도. CSV의 못 쓴 줄은 옆 파일(history-pending-*.csv)에도 두어, 그대로 끝나도 다음 실행 때 합침.
/// 읽기는 아직 못 쓴 줄까지 합쳐 돌려줌
/// </summary>
public sealed class LogWriter : IDisposable
{
    private const int MaxOther = 20000;     // CSV가 아닌 기록은 계속 못 쓰면 오래된 줄부터 버림

    private readonly object _gate = new();
    private readonly List<(string Path, string Line)> _queue = [];
    private readonly AutoResetEvent _wake = new(false);
    private readonly string _folder, _header;
    private readonly int _retryMs;
    private bool _csvBlocked;
    private FileStream? _spill;
    private int _spilled;
    private volatile bool _stop;

    public LogWriter(string folder, string csvName, string csvHeader, int retryMs = 1000)
    {
        _folder = folder;
        _header = csvHeader;
        _retryMs = retryMs;
        CsvPath = Path.Combine(folder, csvName);
        AdoptLeftovers();
        new Thread(Work) { IsBackground = true, Name = "LogWriter" }.Start();
    }

    public string CsvPath { get; }

    /// <summary>파일이 잠겨 쓰지 못하고 보관 중인 CSV 줄 수 (방금 넣어 아직 쓰기 전인 줄은 세지 않음)</summary>
    public int CsvBlocked
    {
        get
        {
            lock (_gate) return _csvBlocked ? _queue.Count(q => q.Path == CsvPath) : 0;
        }
    }

    /// <summary>CSV 쓰기가 막히거나 다시 풀렸을 때 (작업 스레드에서 호출)</summary>
    public event Action? CsvBlockedChanged;

    public void AppendCsv(string line) => Append(CsvPath, line);

    public void Append(string path, string line)
    {
        lock (_gate)
        {
            _queue.Add((path, line));
            if (path == CsvPath) _csvAppended++;
            if (_queue.Count > MaxOther)
            {
                int i = _queue.FindIndex(q => q.Path != CsvPath);
                if (i >= 0) _queue.RemoveAt(i);
            }
        }
        _wake.Set();
    }

    private (long Length, DateTime Written, int Queued, long Appended)? _csvKey;
    private IReadOnlyList<string>? _csvLines;
    private long _csvAppended;

    /// <summary>
    /// 머리줄부터 모든 CSV 줄. 파일을 읽을 수 없어도 보관 중인 줄은 돌려줌.
    /// 파일(크기 · 수정 시각)과 보관 중인 줄이 그대로면 앞서 읽은 목록을 그대로 돌려줌: 화면이 바뀔 때마다 전체를 다시 읽지 않게.
    /// 돌려준 목록은 고치지 말 것
    /// </summary>
    public IReadOnlyList<string> ReadCsv()
    {
        lock (_gate)
        {
            // 읽기 전 상태를 열쇠로: 읽는 사이 파일이 바뀌면 다음에 다시 읽음
            var key = CsvKey();
            if (_csvLines != null && key == _csvKey) return _csvLines;
            List<string> lines;
            bool read = true;
            try
            {
                lines = File.Exists(CsvPath) ? ReadShared(CsvPath) : [];
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                lines = [];
                read = false;       // 잠긴 파일: 풀려도 크기와 시각은 그대로일 수 있으므로 기억하지 않음
            }
            if (lines.Count == 0) lines.Add(_header);
            lines.AddRange(_queue.Where(q => q.Path == CsvPath).Select(q => q.Line));
            _csvKey = read ? key : null;
            _csvLines = read ? lines : null;
            return lines;
        }
    }

    private (long, DateTime, int, long) CsvKey()
    {
        long length = -1;
        DateTime written = default;
        try
        {
            var fi = new FileInfo(CsvPath);
            if (fi.Exists) (length, written) = (fi.Length, fi.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return (length, written, _queue.Count(q => q.Path == CsvPath), _csvAppended);
    }

    /// <summary>지금 쓸 수 있는 것을 모두 씀. 남은 것이 없으면 true</summary>
    public bool Flush()
    {
        lock (_gate)
        {
            WriteAll();
            return _queue.Count == 0;
        }
    }

    /// <summary>못 쓴 CSV 줄이 옆 파일에도 저장되지 않았으면 false (끝내면 사라짐)</summary>
    public bool CsvSafe
    {
        get
        {
            lock (_gate) return _queue.Count(q => q.Path == CsvPath) == _spilled;
        }
    }

    public void Dispose()
    {
        _stop = true;
        Flush();
        _wake.Set();
        lock (_gate)
        {
            _spill?.Dispose();      // 내용은 남김: 다음 실행이 합침
            _spill = null;
        }
    }

    private void Work()
    {
        while (!_stop)
        {
            bool waiting;
            lock (_gate) waiting = _queue.Count > 0;
            _wake.WaitOne(waiting ? _retryMs : Timeout.Infinite);
            if (_stop) return;
            bool before, after;
            lock (_gate)
            {
                before = _csvBlocked;
                WriteAll();
                after = _csvBlocked;
            }
            if (before != after) CsvBlockedChanged?.Invoke();
        }
    }

    /// <summary>파일마다 모아서 한 번씩만 시도 (잠금 안에서 기다리지 않음). 한 파일이 막혀도 다른 파일은 씀</summary>
    private void WriteAll()
    {
        foreach (string path in _queue.Select(q => q.Path).Distinct().ToList())
        {
            bool ok = TryWrite(path, _queue.Where(q => q.Path == path).Select(q => q.Line));
            if (ok) _queue.RemoveAll(q => q.Path == path);
            if (path != CsvPath) continue;
            _csvBlocked = !ok;
            Spill();
        }
    }

    private bool TryWrite(string path, IEnumerable<string> lines)
    {
        try
        {
            Directory.CreateDirectory(_folder);
            if (path == CsvPath) UpgradeHeader();
            using var fs = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var sb = new StringBuilder();
            if (fs.Length == 0)
            {
                fs.Write(Encoding.UTF8.GetPreamble());
                if (path == CsvPath) sb.Append(_header).Append("\r\n");
            }
            foreach (string l in lines) sb.Append(l).Append("\r\n");
            fs.Write(Encoding.UTF8.GetBytes(sb.ToString()));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>옛 CSV(열이 적음)는 머리줄만 새 열 목록으로 바꿈. 열은 끝에만 추가되므로 기존 줄은 그대로 읽힘</summary>
    private void UpgradeHeader()
    {
        try
        {
            if (!File.Exists(CsvPath)) return;
            string? first;
            using (var fs = new FileStream(CsvPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var rd = new StreamReader(fs, Encoding.UTF8))
                first = rd.ReadLine();
            if (first == null || first.TrimStart('\uFEFF') == _header) return;
            var rest = ReadShared(CsvPath).Skip(1);
            // 임시 파일에 다 쓴 뒤 바꿔 끼움: 중간에 실패해도 기존 기록이 잘리지 않음
            string tmp = CsvPath + ".tmp";
            File.WriteAllLines(tmp, new[] { _header }.Concat(rest), Encoding.UTF8);
            File.Move(tmp, CsvPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static List<string> ReadShared(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var rd = new StreamReader(fs, Encoding.UTF8);
        var lines = new List<string>();
        for (string? l = rd.ReadLine(); l != null; l = rd.ReadLine()) lines.Add(l);
        return lines;
    }

    // ───────────── 못 쓴 줄 보관 ─────────────

    /// <summary>못 쓴 CSV 줄 전체를 옆 파일에. 다 썼으면 옆 파일을 지움</summary>
    private void Spill()
    {
        var lines = _csvBlocked ? _queue.Where(q => q.Path == CsvPath).Select(q => q.Line).ToList() : [];
        if (lines.Count == _spilled) return;
        try
        {
            if (lines.Count == 0)
            {
                string? name = _spill?.Name;
                _spill?.Dispose();
                _spill = null;
                _spilled = 0;
                if (name != null) File.Delete(name);
                return;
            }
            // 켜져 있는 동안 열어 둠: 함께 켠 다른 창이 남은 기록으로 알고 가져가지 않게
            _spill ??= OwnedFile.Create(_folder, "history-pending-", ".csv");
            OwnedFile.Rewrite(_spill, string.Concat(lines.Select(l => l + "\r\n")));
            _spilled = lines.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private void AdoptLeftovers()
    {
        var found = OwnedFile.Leftovers(_folder, "history-pending-", ".csv");
        if (found.Count == 0) return;
        lock (_gate)
        {
            // 쓴 뒤 지우기 전에 끝난 경우 두 번 들어가지 않게
            var have = ReadCsv().ToHashSet();
            foreach (var (_, text) in found)
                foreach (string l in text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
                    if (have.Add(l)) _queue.Add((CsvPath, l));
            WriteAll();
            if (_queue.Count(q => q.Path == CsvPath) != _spilled) return;      // 새 보관 파일도 못 만들었으면 옛 파일을 그대로 둠
        }
        foreach (var (path, _) in found) OwnedFile.TryDelete(path);
    }
}

/// <summary>프로그램이 켜져 있는 동안 열어 두는 파일. 다시 켰을 때 아무도 열고 있지 않으면 비정상 종료로 남은 것</summary>
public static class OwnedFile
{
    public static FileStream Create(string folder, string prefix, string ext)
    {
        Directory.CreateDirectory(folder);
        return new FileStream(Path.Combine(folder, $"{prefix}{Guid.NewGuid():N}{ext}"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read);
    }

    /// <summary>내용을 통째로 바꾸고 디스크까지 내려보냄 (PC 전원이 꺼져도 남게)</summary>
    public static void Rewrite(FileStream fs, string text)
    {
        fs.SetLength(0);
        fs.Position = 0;
        fs.Write(Encoding.UTF8.GetBytes(text));
        fs.Flush(flushToDisk: true);
    }

    public static IReadOnlyList<(string Path, string Text)> Leftovers(string folder, string prefix, string ext)
    {
        var list = new List<(string, string)>();
        if (!Directory.Exists(folder)) return list;
        foreach (string path in Directory.EnumerateFiles(folder, $"{prefix}*{ext}").Order().ToList())
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                using var rd = new StreamReader(fs, Encoding.UTF8);
                list.Add((path, rd.ReadToEnd()));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 다른 창이 쓰는 중
            }
        }
        return list;
    }

    public static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// 지우기 직전에 남기는 '진행 중' 표시. 내용은 그대로 끝났을 때 history.csv에 넣을 줄이고, 정상으로 끝나면 지움.
/// 쓰는 도중 PC가 꺼지거나 프로그램이 강제로 끝나면 남아서, 다음 실행 때 기록으로 옮기고 안내
/// </summary>
public sealed class RunMarker : IDisposable
{
    private const string Prefix = "running-", Ext = ".txt";
    private FileStream? _file;

    public RunMarker(string folder, string line)
    {
        _file = OwnedFile.Create(folder, Prefix, Ext);
        OwnedFile.Rewrite(_file, line);
    }

    public void Dispose()
    {
        if (_file == null) return;
        string name = _file.Name;
        _file.Dispose();
        _file = null;
        OwnedFile.TryDelete(name);
    }

    /// <summary>비정상으로 끝난 작업의 줄을 record로 넘기고 표시를 지움. 내용이 깨진 표시는 버림</summary>
    public static void TakeLeftovers(string folder, Action<string> record)
    {
        foreach (var (path, text) in OwnedFile.Leftovers(folder, Prefix, Ext))
        {
            string line = text.Trim();
            if (line.Length > 0 && !line.Contains('\0') && Csv.Split(line).Length > 5) record(line);
            OwnedFile.TryDelete(path);
        }
    }
}
