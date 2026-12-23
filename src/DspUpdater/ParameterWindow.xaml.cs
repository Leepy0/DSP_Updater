using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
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

    private readonly ParameterSession _session;
    private readonly Action<LogLevel, string> _log;
    private ushort[] _words;
    private List<ParamRow> _rows = [];
    private bool _busy;
    private bool _broken;       // 통신이 끊기거나 쓰기가 실패해 이 연결로는 더 저장하지 않음

    /// <summary>저장에 성공한 횟수</summary>
    public int SavedCount { get; private set; }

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
        Closing += OnWindowClosing;
        Loaded += (_, _) => Keyboard.Focus(CloseButton);
    }

    private bool Blank => _words.Take(AgvIdentity.ParamWords).All(w => w == 0xFFFF);

    private void ShowWords()
    {
        AgvIdentity agv = Agv;
        bool newApp = ParamTable.IsNewApp(_words);
        DeviceText.Text = Blank ? "EEPROM 비어 있음" : $"TYPE {agv.Type} · ID {agv.Id}";
        NoteText.Text = Blank
            ? "앱을 한 번 부팅하면 기본값이 채워짐, 백업이 있으면 불러와서 저장 가능"
            : (newApp ? "새 앱 기준 이름과 범위" : "레거시 앱 기준 이름과 범위")
              + (agv.ChecksumOk ? "" : ", 체크섬 불일치: 저장하면 바로잡힘");
        foreach (ParamRow r in _rows) r.PropertyChanged -= OnRowChanged;
        _rows = ParamTable.For(_words).Select(d => new ParamRow(d, (short)_words[d.Addr], Blank)).ToList();
        foreach (ParamRow r in _rows) r.PropertyChanged += OnRowChanged;
        var view = new CollectionViewSource { Source = _rows };
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ParamRow.Group)));
        Rows.ItemsSource = view.View;
        Refresh();
    }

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
        bool editable = !_busy && !_broken && _session.CanWrite;
        Rows.IsEnabled = BackupButton.IsEnabled = editable;
        UndoButton.IsEnabled = editable && n > 0;
        CloseButton.IsEnabled = !_busy;
        SaveButton.IsEnabled = editable && n > 0 && bad.Count == 0;
        SaveButton.Content = n > 0 ? $"장치에 저장 ({n}개)" : "장치에 저장";
        if (message == null)
        {
            if (!_session.CanWrite) message = "읽기 전용, 로더가 파라미터 쓰기를 지원하지 않음";
            else if (bad.Count > 0 && (n > 0 || !Blank))
            {
                string names = string.Join(", ", bad.Take(6).Select(r => r.Name)) + (bad.Count > 6 ? $" 외 {bad.Count - 6}개" : "");
                message = $"범위 밖 값: {names}\n하나라도 범위 밖이면 앱이 부팅할 때 파라미터 전체를 기본값으로 초기화, 고쳐야 저장 가능";
                brush = "SystemFillColorCriticalBrush";
            }
            else message = n > 0 ? "저장 전까지 장치 변경 없음" : "새 값 칸을 고친 뒤 장치에 저장";
        }
        StatusText.Text = message;
        StatusText.SetResourceReference(TextBlock.ForegroundProperty, brush ?? "TextFillColorSecondaryBrush");
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (_busy || _broken || _rows.Any(r => r.State == ParamState.Invalid)) return;
        ParamPlan plan = ParamTable.Plan(_words, _rows.Where(r => r.IsEdited).ToDictionary(r => r.Def.Addr, r => r.NewValue!.Value));
        if (plan.Changed.Count == 0 || plan.Invalid.Count > 0) return;
        ushort[] before = _words;

        // 체크섬 안의 값은 되돌린 레거시 앱도 검사함: 새 앱에서만 되는 값이면 미리 알림
        string legacyBad = !ParamTable.IsNewApp(before) ? "" : string.Join(", ", plan.Changed
            .Where(d => d.InSum && !ParamTable.Legacy.Single(l => l.Addr == d.Addr).AppAccepts((short)plan.Words[d.Addr])).Select(d => d.Name));
        const int show = 12;
        string list = string.Join("\n", plan.Changed.Take(show).Select(d => $"{d.Name}: 현재 {Text(d, before)}, 새 값 {Text(d, plan.Words)}"))
                      + (plan.Changed.Count > show ? $"\n외 {plan.Changed.Count - show}개" : "");
        if (!ConfirmDialog.Show(this, "장치에 저장할지 확인",
                $"{list}\n\n현재 값은 백업 파일로 먼저 저장"
                + (legacyBad.Length > 0 ? $"\n{legacyBad}: 레거시 앱 범위 밖, 레거시 펌웨어로 되돌리면 파라미터 전체 초기화" : ""),
                "장치에 저장", "취소")) return;

        string backup;
        try
        {
            DateTime now = DateTime.Now;
            Directory.CreateDirectory(BackupDir);
            backup = Path.Combine(BackupDir, ParamBackup.FileName(before, now));
            File.WriteAllText(backup, ParamBackup.ToText(before, now));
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
            _words = await Task.Run(() => _session.Write(before, plan.Words));
            SavedCount++;
            SaveFailed = false;
            string changes = string.Join(", ", plan.Changed.Select(d => $"{d.Name} {Text(d, before)}에서 {Text(d, plan.Words)}"));
            _log(LogLevel.Info, $"파라미터 저장, 다시 읽어 확인: {changes}");
            message = $"{plan.Changed.Count}개 저장, 다시 읽어 확인함\n전원을 다시 켜면 적용";
            brush = "SystemFillColorSuccessBrush";
        }
        catch (EepromChangedException ex)
        {
            _log(LogLevel.Error, ex.Message);
            _broken = true;
            message = "읽은 뒤 장치 값이 바뀜, 저장 안 함\n창을 닫고 장치 전원 껐다 켠 뒤 다시 읽기";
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
            message = $"{what}, 일부만 저장됐을 수 있음\n창을 닫고 장치 전원 껐다 켠 뒤 다시 읽기, 필요하면 백업 불러오기";
        }
        finally
        {
            _busy = false;
        }
        if (!_broken) ShowWords();
        Refresh(message, brush ?? "SystemFillColorCriticalBrush");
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
                Refresh("레거시 앱과 새 앱의 백업은 서로 불러올 수 없음", "SystemFillColorCriticalBrush");
                return;
            }
            // 체크섬 밖 램프 값은 빈 칸(0xFFFF)일 수 있음: 그런 값은 그대로 둠
            foreach (ParamRow r in _rows)
                if (r.Def.InSum || r.Def.Allows((short)w[r.Def.Addr])) r.SetNew((short)w[r.Def.Addr]);
            _log(LogLevel.Info, $"파라미터 백업 불러옴: {dlg.FileName}");
            AgvIdentity a = AgvIdentity.Parse(w);
            if (_rows.All(r => r.State != ParamState.Invalid))
                Refresh($"TYPE {a.Type} · ID {a.Id} 백업을 새 값 칸에 넣음, 다른 값 {Pending}개\n저장 전까지 장치 변경 없음");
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
        if (_broken || Pending == 0) return;
        if (!ConfirmDialog.Show(this, "저장 안 한 값 있음", $"고친 값 {Pending}개를 장치에 저장하지 않음", "저장 안 하고 닫기", "계속 수정"))
            e.Cancel = true;
    }

    private void OnInputFocus(object sender, KeyboardFocusChangedEventArgs e) => (sender as TextBox)?.SelectAll();

    /// <summary>Enter · 아래 화살표는 다음 칸, 위 화살표는 앞 칸</summary>
    private void OnInputKey(object sender, KeyEventArgs e)
    {
        FocusNavigationDirection? dir = e.Key switch
        {
            Key.Enter or Key.Down => FocusNavigationDirection.Next,
            Key.Up => FocusNavigationDirection.Previous,
            _ => null,
        };
        if (dir is not { } d) return;
        (sender as UIElement)?.MoveFocus(new TraversalRequest(d));
        e.Handled = true;
    }
}

public enum ParamState { Same, Changed, Invalid }

/// <summary>파라미터 창의 한 줄</summary>
public sealed class ParamRow : INotifyPropertyChanged
{
    private readonly short _current;
    private readonly bool _blank;
    private string _newText;

    public ParamRow(ParamDef def, short current, bool blank)
    {
        Def = def;
        _current = current;
        _blank = blank || !def.InSum && current == -1;      // 체크섬 밖 빈 칸(0xFFFF)도 값 없음으로
        CurrentText = _blank ? "–" : def.Format(current);
        _newText = _blank ? "" : CurrentText;
        Evaluate();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ParamDef Def { get; }
    public string Name => Def.Name;
    public string Description => Def.Description;
    public string RangeText => Def.RangeText;
    public string CurrentText { get; }
    public string InputName => $"{Def.Name} 새 값";
    public string Tip => $"{Def.Macro}, EEPROM 주소 {Def.Addr}";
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

    public void SetNew(short v) => NewText = Def.Format(v);

    public void Undo() => NewText = _blank ? "" : CurrentText;

    private void Evaluate()
    {
        NewValue = Def.TryParse(_newText, out short v) ? v : null;
        if (_blank && _newText.Trim().Length == 0)
        {
            // 값이 없던 칸을 그대로 둠: 앱이 검사하는 값이면 저장 전에 채워야 함
            IsEdited = false;
            State = Def.InSum ? ParamState.Invalid : ParamState.Same;
            return;
        }
        IsEdited = NewValue != _current || _blank;
        State = IsEdited
            ? NewValue is short n && Def.Allows(n) ? ParamState.Changed : ParamState.Invalid
            : Def.InSum && !Def.AppAccepts(_current) ? ParamState.Invalid : ParamState.Same;
    }
}
