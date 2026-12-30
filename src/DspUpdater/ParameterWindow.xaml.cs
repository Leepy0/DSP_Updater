using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DspUpdater.Core;
using Microsoft.Win32;

namespace DspUpdater;

/// <summary>
/// AGV 파라미터 읽기 · 수정. 이미 연결된 커널(ParameterSession)을 받아 쓰고, 링크는 여는 쪽이 닫음.
/// 저장할 때마다 범위 확인 → 백업 파일 → 쓰기 → 다시 읽어 비교
/// </summary>
public partial class ParameterWindow : Window
{
    public static string BackupDir => Path.Combine(Path.GetDirectoryName(AppSettings.LogDir)!, "eeprom");

    private readonly ParameterSession? _session;    // null이면 장치 없이 미리 값만 정하는 창
    private readonly ParamPreset _preset = ParamPreset.Empty;
    private readonly Action<LogLevel, string> _log;
    private ushort[] _words;
    private List<ParamRow> _rows = [];
    private bool _busy;
    private bool _broken;       // 통신이 끊기거나 쓰기가 실패해 이 연결로는 더 저장하지 않음

    /// <summary>저장에 성공한 횟수</summary>
    public int SavedCount { get; private set; }

    /// <summary>저장한 값 (이전 값과 새 값)</summary>
    public List<string> SavedChanges { get; } = [];

    /// <summary>마지막으로 저장이 실패한 채 닫혔는지</summary>
    public bool SaveFailed { get; private set; }

    /// <summary>마지막으로 읽은 TYPE · ID</summary>
    public AgvIdentity Agv => AgvIdentity.Parse(_words);

    public ParameterWindow(ParameterSession session, ushort[] words, Action<LogLevel, string> log)
    {
        InitializeComponent();
        _session = session;
        _words = words;
        _log = log;
        ShowWords();
        InitKeys();
    }

    /// <summary>업데이트할 때마다 넣을 값을 미리 정하는 창. 채운 칸만 적용되고 빈 칸은 장치 값 그대로</summary>
    public ParameterWindow(ParamPreset preset, Action<LogLevel, string> log)
    {
        InitializeComponent();
        _preset = preset;
        _words = [];
        _log = log;
        Title = "업데이트시 자동 적용할 값";
        DeviceText.Text = "업데이트시 자동 적용할 값";
        NoteText.Text = (preset.NewApp ? "새 앱" : "레거시 앱") + " 기준 이름과 범위, AGV ID 제외 (장치마다 다름)";
        TypePanel.Visibility = Visibility.Visible;
        TypeBox.Text = preset.Type?.ToString() ?? "";
        BackupButton.Visibility = Visibility.Collapsed;
        UndoButton.Content = "모두 비우기";
        UndoButton.ToolTip = "모든 칸 비우기";
        CloseButton.Content = "취소";
        _rows = ParamPreset.Table(preset.NewApp).Select(d => new ParamRow(d, 0, blank: true, optional: true)).ToList();
        foreach (ParamRow r in _rows)
        {
            if (preset.Values.TryGetValue(r.Def.Addr, out short v)) r.SetNew(v);
            r.PropertyChanged += OnRowChanged;
        }
        Arrange();
        Refresh();
        InitKeys();
    }

    /// <summary>미리 정한 값 (저장을 눌렀을 때만)</summary>
    public ParamPreset? NewPreset { get; private set; }

    private ParamPreset EnteredPreset() => new(_preset.NewApp,
        _rows.Where(r => r.State == ParamState.Changed).ToDictionary(r => r.Def.Addr, r => r.NewValue!.Value), TypeValid(out int? t) ? t : _preset.Type);

    /// <summary>대상 TYPE 칸. 비우면 모든 TYPE(null)</summary>
    private bool TypeValid(out int? type)
    {
        string text = TypeBox.Text.Trim();
        type = int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int t) && t <= ParamPreset.MaxType ? t : null;
        return text.Length == 0 || type != null;
    }

    private void OnTypeChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) Refresh();
    }

    private void InitKeys()
    {
        Closing += OnWindowClosing;
        Loaded += (_, _) => Keyboard.Focus(Search);
        InputBindings.Add(new KeyBinding(new RelayCommand(FocusSearch), Key.F, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(() => { if (SaveButton.IsEnabled) OnSave(this, new RoutedEventArgs()); }), Key.S, ModifierKeys.Control));
    }

    private bool Blank => _words.Take(AgvIdentity.ParamWords).All(w => w == 0xFFFF);

    private void ShowWords()
    {
        AgvIdentity agv = Agv;
        bool newApp = ParamTable.IsNewApp(_words);
        DeviceText.Text = Blank ? "EEPROM 비어 있음" : $"TYPE {agv.Type} · ID {agv.Id}";
        NoteText.Text = Blank
            ? "앱 첫 부팅 시 기본값 저장, 백업 불러와서 저장도 가능"
            : (newApp ? "새 앱 기준 이름과 범위" : "레거시 앱 기준 이름과 범위")
              + (agv.ChecksumOk ? "" : ", 체크섬 불일치 (저장 시 자동 수정)");
        foreach (ParamRow r in _rows) r.PropertyChanged -= OnRowChanged;
        _rows = ParamTable.For(_words).Select(d => new ParamRow(d, (short)_words[d.Addr], Blank)).ToList();
        foreach (ParamRow r in _rows) r.PropertyChanged += OnRowChanged;
        Arrange();
        Refresh();
    }

    // ───────────── 배치 · 찾기 ─────────────

    private const double ColumnMinWidth = 340;
    private int _columnCount;

    /// <summary>창 폭에 맞는 열 수</summary>
    private int FitColumns() => Math.Clamp((int)((Scroller.ActualWidth - 24) / ColumnMinWidth), 1, 3);

    private void OnListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (FitColumns() != _columnCount) Arrange();
    }

    /// <summary>
    /// 레거시 메뉴 순서대로 위에서 아래, 왼쪽에서 오른쪽 열로 채움. 묶음이 열을 넘으면 제목을 다시 붙임.
    /// 1200 폭이면 USE / OTH / OTH와 LAMP 세 열로 48개가 한 화면에 들어옴
    /// </summary>
    private void Arrange()
    {
        _columnCount = FitColumns();
        string q = Search.Text.Trim();
        var shown = _rows.Where(r => r.Matches(q)).ToList();
        NoMatch.Visibility = shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        // 줄 수 = 값 + 묶음 제목 + 열이 바뀌며 다시 붙는 제목
        int lines = shown.Count + shown.Select(r => r.Group).Distinct().Count() + _columnCount - 1;
        int perColumn = (lines + _columnCount - 1) / _columnCount;
        // 찾은 것이 몇 개뿐이면 첫 열에 모아 바로 눈에 들어오게
        perColumn = Math.Max(perColumn, 12);
        var columns = new List<List<ParamSection>> { new() };
        int used = 0;
        foreach (var g in shown.GroupBy(r => r.Group))
        {
            var rest = g.ToList();
            bool more = false;
            while (rest.Count > 0)
            {
                int room = perColumn - used - 1;
                bool last = columns.Count >= _columnCount;
                if (!last && room < Math.Min(3, rest.Count))
                {
                    columns.Add([]);
                    used = 0;
                    continue;
                }
                int n = last ? rest.Count : Math.Min(room, rest.Count);
                columns[^1].Add(new ParamSection(more ? $"{g.Key} 계속" : g.Key, rest.Take(n).ToList()));
                rest.RemoveRange(0, n);
                used += n + 1;
                more = true;
            }
        }
        while (columns.Count < _columnCount) columns.Add([]);
        Columns.ItemsSource = columns;
    }

    private void OnSearch(object sender, TextChangedEventArgs e)
    {
        if (_rows.Count > 0) Arrange();
    }

    private void FocusSearch()
    {
        Keyboard.Focus(Search);
        Search.SelectAll();
    }

    /// <summary>Enter · 아래 화살표는 첫 번째 값으로, Esc는 찾기 지우기 (비어 있으면 창 닫기)</summary>
    private void OnSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Down)
        {
            if (FirstInput(Columns) is TextBox first) Keyboard.Focus(first);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && Search.Text.Length > 0)
        {
            Search.Clear();
            e.Handled = true;
        }
    }

    private static TextBox? FirstInput(DependencyObject parent)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject c = VisualTreeHelper.GetChild(parent, i);
            if ((c as TextBox ?? FirstInput(c)) is TextBox t) return t;
        }
        return null;
    }

    // ───────────── 상태 · 저장 ─────────────

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ParamRow.State)) Refresh();
    }

    private int Pending => _rows.Count(r => r.IsEdited);

    /// <summary>버튼과 안내 줄을 지금 상태로. 안내 글이 있으면 그 글을 우선</summary>
    private void Refresh(string? message = null, string? brush = null)
    {
        var bad = _rows.Where(r => r.State == ParamState.Invalid).ToList();
        int n = Pending;
        if (_session == null)
        {
            UndoButton.IsEnabled = n > 0;
            bool typeOk = TypeValid(out int? type);
            SaveButton.IsEnabled = bad.Count == 0 && typeOk;
            SaveButton.Content = $"저장 ({n}개)";
            StatusText.Text = !typeOk ? $"대상 TYPE은 0~{ParamPreset.MaxType}" : bad.Count > 0 ? $"범위 밖 값: {string.Join(", ", bad.Take(6).Select(r => r.Name))}"
                : "입력한 칸만 적용, 빈 칸은 장치 값 유지\n업데이트 완료 시 " + (type is int tt ? $"TYPE {tt} 장치에만 자동 저장, 다른 TYPE은 펌웨어만" : "모든 TYPE 장치에 자동 저장");
            StatusText.SetResourceReference(TextBlock.ForegroundProperty,
                bad.Count > 0 || !typeOk ? "SystemFillColorCriticalBrush" : "TextFillColorSecondaryBrush");
            return;
        }
        bool editable = !_busy && !_broken && _session.CanWrite;
        Columns.IsEnabled = BackupButton.IsEnabled = editable;
        UndoButton.IsEnabled = editable && n > 0;
        CloseButton.IsEnabled = !_busy;
        SaveButton.IsEnabled = editable && n > 0 && bad.Count == 0;
        SaveButton.Content = n > 0 ? $"장치에 저장 ({n}개)" : "장치에 저장";
        if (message == null)
        {
            if (!_session.CanWrite) message = "읽기 전용, 파라미터 쓰기 미지원 로더";
            else if (bad.Count > 0 && (n > 0 || !Blank))
            {
                string names = string.Join(", ", bad.Take(6).Select(r => r.Name)) + (bad.Count > 6 ? $" 외 {bad.Count - 6}개" : "");
                message = $"범위 밖 값: {names}\n하나라도 범위 밖이면 앱 부팅 시 파라미터 전체를 기본값으로 초기화, 수정 후 저장 가능";
                brush = "SystemFillColorCriticalBrush";
            }
            else message = n > 0 ? "저장 전까지 장치 변경 없음" : "값 수정 후 장치에 저장\n위아래 키: 1씩, Page Up/Down: 10씩, Enter: 다음 값";
        }
        StatusText.Text = message;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, brush ?? "TextFillColorSecondaryBrush");
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (_busy || _broken || _rows.Any(r => r.State == ParamState.Invalid) || !TypeValid(out _)) return;
        if (_session is not ParameterSession session)
        {
            NewPreset = EnteredPreset();
            Close();
            return;
        }
        ParamPlan plan = ParamTable.Plan(_words, _rows.Where(r => r.IsEdited).ToDictionary(r => r.Def.Addr, r => r.NewValue!.Value));
        if (plan.Changed.Count == 0 || plan.Invalid.Count > 0) return;
        ushort[] before = _words;

        // 체크섬 안의 값은 되돌린 레거시 앱도 검사함: 새 앱에서만 되는 값이면 미리 알림
        string legacyBad = !ParamTable.IsNewApp(before) ? "" : string.Join(", ", plan.Changed
            .Where(d => d.InSum && !ParamTable.Legacy.Single(l => l.Addr == d.Addr).AppAccepts((short)plan.Words[d.Addr])).Select(d => d.Name));
        const int show = 12;
        string list = string.Join("\n", plan.Changed.Take(show).Select(d => $"{d.Name}: 현재 {Text(d, before)}, 새 값 {Text(d, plan.Words)}"))
                      + (plan.Changed.Count > show ? $"\n외 {plan.Changed.Count - show}개" : "");
        // 다른 AGV의 백업을 불러오면 ID까지 바뀜: 같은 ID가 두 대가 되지 않게 목록과 따로 맨 위에
        string idNote = plan.Changed.Any(d => d.Addr == AgvIdentity.IdAddr) ? $"AGV ID 변경: {IdChange(before, plan.Words)}\n\n" : "";
        if (!ConfirmDialog.Show(this, "장치 저장 확인",
                $"{idNote}{list}\n\n저장 전 현재 값 자동 백업"
                + (legacyBad.Length > 0 ? $"\n{legacyBad}: 레거시 앱 범위 밖, 레거시 펌웨어로 되돌리면 파라미터 전체 초기화" : ""),
                "장치에 저장", "취소")) return;

        string backup;
        try
        {
            backup = SaveBackup(before);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log(LogLevel.Error, $"파라미터 백업 저장 실패: {ex.Message}");
            Refresh($"백업 파일 저장 실패, 장치 변경 없음\n{BackupDir}", "SystemFillColorCriticalBrush");
            return;
        }
        _log(LogLevel.Info, $"파라미터 백업: {backup}");

        _busy = true;
        Refresh("저장 중, 전원 끄지 말 것, 케이블 빼지 말 것");
        string? message = null, brush = null;
        try
        {
            _words = await Task.Run(() => session.Write(before, plan.Words));
            SavedCount++;
            SaveFailed = false;
            var saved = plan.Changed.Select(d => $"{d.Name} {Text(d, before)}에서 {Text(d, plan.Words)}").ToList();
            SavedChanges.AddRange(saved);
            string changes = string.Join(", ", saved);
            _log(LogLevel.Info, $"파라미터 저장, 다시 읽어 확인: {changes}");
            message = $"{plan.Changed.Count}개 저장 완료, 다시 읽어 확인\n전원 다시 켠 후 적용";
            brush = "SystemFillColorSuccessBrush";
        }
        catch (EepromChangedException ex)
        {
            _log(LogLevel.Error, ex.Message);
            _broken = true;
            message = "읽은 후 장치 값 변경됨, 저장 안 함\n창 닫고 다시 읽기(Ctrl+E)";
        }
        catch (Exception ex) when (ex is EepromVerifyException or LinkException or DeviceException or IOException
                                       or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
        {
            _log(LogLevel.Error, $"파라미터 저장 실패: {ex.Message}");
            _broken = SaveFailed = true;
            string what = ex switch
            {
                EepromVerifyException v => $"EEPROM 쓰기 확인 실패 (주소 {v.Address})",
                DeviceException d => $"장치 오류 ({Status.Describe(d.StatusCode)})",
                _ => "통신 끊김",
            };
            message = $"{what}, 일부만 저장됐을 가능성 있음\n창 닫고 장치 전원 껐다 켠 뒤 다시 읽기, 필요하면 백업 불러오기";
        }
        finally
        {
            _busy = false;
        }
        if (!_broken) ShowWords();
        Refresh(message, brush ?? "SystemFillColorCriticalBrush");
    }

    private static string IdChange(ushort[] from, ushort[] to) =>
        $"현재 {(from[AgvIdentity.IdAddr] == 0xFFFF ? "없음" : (short)from[AgvIdentity.IdAddr])}, 새 값 {(short)to[AgvIdentity.IdAddr]}";

    /// <summary>쓰기 전 장치 값을 백업 폴더에 저장하고 경로를 돌려줌</summary>
    public static string SaveBackup(ushort[] words)
    {
        DateTime now = DateTime.Now;
        Directory.CreateDirectory(BackupDir);
        string path = Path.Combine(BackupDir, ParamBackup.FileName(words, now));
        File.WriteAllText(path, ParamBackup.ToText(words, now));
        return path;
    }

    private static string Text(ParamDef d, ushort[] words) => words[d.Addr] == 0xFFFF && !d.AppAccepts(-1) ? "없음" : d.Format((short)words[d.Addr]);

    private void OnLoadBackup(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "파라미터 백업 불러오기", Filter = "파라미터 백업 (*.eeprom)|*.eeprom" };
        if (Directory.Exists(BackupDir)) dlg.InitialDirectory = BackupDir;
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            var info = new FileInfo(dlg.FileName);
            if (info.Length > 64 * 1024) throw new InvalidDataException("파라미터 백업 파일 아님");
            ushort[] w = ParamBackup.Parse(File.ReadAllText(dlg.FileName));
            // 새 앱 백업을 레거시 상태 장치에 (또는 반대로) 넣으면 뜻이 다른 번호가 섞임. 빈 EEPROM은 기준이 없으므로 허용
            if (!Blank && ParamTable.IsNewApp(w) != ParamTable.IsNewApp(_words))
            {
                Refresh("레거시 앱과 새 앱 간 백업 호환 불가", "SystemFillColorCriticalBrush");
                return;
            }
            // 체크섬 밖 램프 값은 빈 칸(0xFFFF)일 수 있음: 그런 값은 그대로 둠
            foreach (ParamRow r in _rows)
                if (r.Def.InSum || r.Def.Allows((short)w[r.Def.Addr])) r.SetNew((short)w[r.Def.Addr]);
            _log(LogLevel.Info, $"파라미터 백업 불러오기: {dlg.FileName}");
            AgvIdentity a = AgvIdentity.Parse(w);
            bool otherId = !Blank && Agv.Id != a.Id;
            if (_rows.All(r => r.State != ParamState.Invalid))
                Refresh((otherId ? $"다른 AGV의 백업, 저장 시 AGV ID도 변경 ({IdChange(_words, w)})\n" : "") + $"TYPE {a.Type} · ID {a.Id} 백업을 새 값으로 입력, 현재와 다른 값 {Pending}개\n저장 전까지 장치 변경 없음",
                    otherId ? "SystemFillColorCautionBrush" : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            _log(LogLevel.Error, $"백업 불러오기 실패: {ex.Message}");
            Refresh($"백업 불러오기 실패, {(ex is InvalidDataException ? ex.Message : "파일 읽기 오류")}", "SystemFillColorCriticalBrush");
        }
    }

    private void OnUndo(object sender, RoutedEventArgs e)
    {
        foreach (ParamRow r in _rows) r.Undo();
        Refresh();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_busy) { e.Cancel = true; return; }
        if (_session == null)
        {
            if (NewPreset != null || _rows.All(r => r.State != ParamState.Invalid) && EnteredPreset().ToText() == _preset.ToText()) return;
            if (!ConfirmDialog.Show(this, "저장 안 한 값 있음", "변경한 값 저장 안 됨", "저장 안 하고 닫기", "계속 수정")) e.Cancel = true;
            return;
        }
        if (_broken || Pending == 0) return;
        if (!ConfirmDialog.Show(this, "저장 안 한 값 있음", $"변경한 값 {Pending}개 장치에 저장 안 됨", "저장 안 하고 닫기", "계속 수정"))
            e.Cancel = true;
    }

    private void OnInputFocus(object sender, KeyboardFocusChangedEventArgs e) => (sender as TextBox)?.SelectAll();

    /// <summary>처음 누르면 값 전체 선택: 바로 숫자를 치면 바뀜</summary>
    private void OnInputMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not TextBox { IsKeyboardFocused: false } t) return;
        t.Focus();
        e.Handled = true;
    }

    /// <summary>Enter는 다음 값(찾은 목록의 끝이면 찾기로), 위아래 키 · Page 키는 값 증감, Esc는 이 값만 되돌리기</summary>
    private void OnInputKey(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox { DataContext: ParamRow row } box) return;
        int delta = e.Key switch { Key.Up => 1, Key.Down => -1, Key.PageUp => 10, Key.PageDown => -10, _ => 0 };
        if (delta != 0)
        {
            row.Step(delta);
            box.SelectAll();
        }
        else if (e.Key == Key.Enter)
        {
            if (Search.Text.Length > 0 && ReferenceEquals(row, _rows.LastOrDefault(r => r.Matches(Search.Text.Trim())))) FocusSearch();
            else box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
        }
        else if (e.Key == Key.Escape && row.IsEdited)
        {
            row.Undo();
            box.SelectAll();
        }
        else return;
        e.Handled = true;
    }

    private void OnStep(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ParamRow row, Tag: string dir } b) return;
        row.Step(dir == "1" ? 1 : -1);
        // 이어서 숫자를 치거나 위아래 키를 쓸 수 있게 그 줄의 값으로
        DependencyObject? p = b;
        while (p != null && p is not Border { Name: "Line" }) p = VisualTreeHelper.GetParent(p);
        if (p != null && FirstInput(p) is TextBox t)
        {
            t.Focus();
            t.SelectAll();
        }
    }
}

/// <summary>한 열 안의 묶음 (USE, OTH, LAMP)</summary>
public sealed record ParamSection(string Title, IReadOnlyList<ParamRow> Rows);

public enum ParamState { Same, Changed, Invalid }

/// <summary>파라미터 창의 한 줄</summary>
public sealed class ParamRow : INotifyPropertyChanged
{
    private readonly short _current;
    private readonly bool _blank;
    private readonly bool _optional;     // 비워 두어도 되는 칸 (미리 정하는 값)
    private string _newText;

    public ParamRow(ParamDef def, short current, bool blank, bool optional = false)
    {
        Def = def;
        _current = current;
        _blank = blank || !def.InSum && current == -1;      // 체크섬 밖 빈 칸(0xFFFF)도 값 없음으로
        _optional = optional;
        CurrentText = optional ? "" : _blank ? "–" : def.Format(current);
        _newText = _blank ? "" : CurrentText;
        Evaluate();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ParamDef Def { get; }
    public string Name => Def.Name;
    public string Description => Def.Description;
    public string RangeText => Def.Unit.Length > 0 ? $"{Def.RangeText} {Def.Unit}" : Def.RangeText;
    public string DownName => $"{Def.Name} 줄이기";
    public string UpName => $"{Def.Name} 늘리기";
    public string CurrentText { get; }
    public string InputName => $"{Def.Name} 새 값";
    public string Tip => $"{Def.Name}: {Def.Description}\n{(_optional ? "" : $"현재 {CurrentText}, ")}범위 {RangeText}\n{Def.Macro}, EEPROM 주소 {Def.Addr}";
    public string Group => Def.Group switch { ParamGroup.Use => "USE", ParamGroup.Oth => "OTH", _ => "LAMP" };

    /// <summary>입력한 값 (EEPROM 정수). 읽을 수 없는 입력이면 null</summary>
    public short? NewValue { get; private set; }

    /// <summary>현재 값과 다르게 고쳤는지 (잘못된 입력 포함)</summary>
    public bool IsEdited { get; private set; }

    public ParamState State { get; private set; }

    public string NewText
    {
        get => _newText;
        set
        {
            if (_newText == value) return;
            _newText = value;
            Evaluate();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(NewText)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State)));
        }
    }

    public bool Matches(string q) => q.Length == 0
        || Def.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
        || Def.Description.Replace(" ", "").Contains(q.Replace(" ", ""), StringComparison.OrdinalIgnoreCase)
        || Def.Macro.Contains(q, StringComparison.OrdinalIgnoreCase)
        || Group.Equals(q, StringComparison.OrdinalIgnoreCase)
        || Def.Addr.ToString() == q;

    /// <summary>범위 안에서 증감. 값이 없거나 읽을 수 없으면 한계에서 시작</summary>
    public void Step(int delta) => SetNew(NewValue is short v ? Def.Step(v, delta) : Def.Step((short)(Def.Low % 10000), 0));

    public void SetNew(short v) => NewText = Def.Format(v);

    public void Undo() => NewText = _blank ? "" : CurrentText;

    private void Evaluate()
    {
        NewValue = Def.TryParse(_newText, out short v) ? v : null;
        if (_blank && _newText.Trim().Length == 0)
        {
            // 값이 없던 칸을 그대로 둠: 앱이 검사하는 값이면 저장 전에 채워야 함
            IsEdited = false;
            State = Def.InSum && !_optional ? ParamState.Invalid : ParamState.Same;
            return;
        }
        IsEdited = NewValue != _current || _blank;
        State = IsEdited
            ? NewValue is short n && Def.Allows(n) ? ParamState.Changed : ParamState.Invalid
            : Def.InSum && !Def.AppAccepts(_current) ? ParamState.Invalid : ParamState.Same;
    }
}
