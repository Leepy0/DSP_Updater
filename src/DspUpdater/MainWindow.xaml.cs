using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DspUpdater.Core;
using Microsoft.Win32;

namespace DspUpdater;

/// <summary>
/// 메인 화면 (1안): 매번 쓰는 것(파일 · 포트 · 시작 · 진행 · 결과)만 화면에, 나머지는 메뉴.
/// 창을 여백 없이 메뉴 막대 · 왼쪽(펌웨어 · 최근 파일 · 포트) · 오른쪽(상태 · 기록 · 시작) · 상태 막대로 채움
/// </summary>
public partial class MainWindow : Window
{
    private static readonly int[] RomBaudChoices = { 9600, 19200, 38400 };
    private const int RecentMax = 5;

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly ObservableCollection<LogLine> _log = new();
    private readonly ObservableCollection<StepItem> _steps = new();
    private FirmwareImage? _image;
    private bool _imageOk;
    private CancellationTokenSource? _cts;
    private UpdateSession? _session;
    private bool _running;
    private bool _loading = true;

    // 메뉴에서 바꾸는 설정
    private int _baud;
    private int _romBaud;
    private double _oscMHz;
    private bool _eraseAll;

    public MainWindow()
    {
        InitializeComponent();
        LogList.ItemsSource = _log;
        StepList.ItemsSource = _steps;
        foreach (UpdateStage s in Enum.GetValues<UpdateStage>().Where(s => s != UpdateStage.Done))
            _steps.Add(new StepItem(s, StageName(s)));

        _baud = _settings.GetInt("Baud", 115200);
        _romBaud = _settings.GetInt("RomBaud", 19200);
        _oscMHz = _settings.GetDouble("OscMHz", 20);
        _eraseAll = _settings.GetBool("EraseAll", true);
        SyncBaudMenu();
        RefreshPorts(_settings.Get("Port", ""));
        RefreshRecent();

        RestoreWindow();
        _loading = false;

        string last = _settings.Get("LastFile", "");
        if (last.Length > 0 && File.Exists(last)) LoadImage(last, quiet: true);
        SetIdle();
        InitAppUpdate();
    }

    // ───────────── 펌웨어 파일 ─────────────

    private void OnOpenFile(object sender, ExecutedRoutedEventArgs e)
    {
        if (_running) return;
        var dlg = new OpenFileDialog
        {
            Title = "펌웨어 파일 선택",
            Filter = "펌웨어 (*.bin;*.txt;*.hex;*.a00)|*.bin;*.txt;*.hex;*.a00|모든 파일 (*.*)|*.*",
        };
        string last = _settings.Get("LastFile", "");
        if (last.Length > 0 && Directory.Exists(Path.GetDirectoryName(last))) dlg.InitialDirectory = Path.GetDirectoryName(last);
        if (dlg.ShowDialog(this) == true) LoadImage(dlg.FileName, quiet: false);
    }

    private static readonly string[] FirmwareExtensions = [".bin", ".txt", ".hex", ".a00", ".a0", ".i00", ".i0"];

    private enum DropKind { None, Ok, Unknown, Busy, Folder }

    /// <summary>끌어온 항목 중 열 파일과 상태를 고른다. 여러 개면 펌웨어 확장자인 첫 파일.</summary>
    private (DropKind Kind, string? Path, int Count) InspectDrop(IDataObject data)
    {
        if (!data.GetDataPresent(DataFormats.FileDrop) || data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } items)
            return (DropKind.None, null, 0);
        if (_running) return (DropKind.Busy, null, items.Length);
        var files = items.Where(File.Exists).ToArray();
        if (files.Length == 0) return (DropKind.Folder, null, items.Length);
        string? known = files.FirstOrDefault(f => FirmwareExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()));
        return known != null ? (DropKind.Ok, known, items.Length) : (DropKind.Unknown, files[0], items.Length);
    }

    private System.Windows.Threading.DispatcherTimer? _dropHideTimer;

    private void OnDragOver(object sender, DragEventArgs e)
    {
        _dropHideTimer?.Stop();
        var (kind, path, count) = InspectDrop(e.Data);
        e.Effects = kind is DropKind.Ok or DropKind.Unknown ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        if (kind == DropKind.None) { DropOverlay.Visibility = Visibility.Collapsed; return; }

        bool ok = kind is DropKind.Ok or DropKind.Unknown;
        string accent = ok ? "AccentFillColorDefaultBrush" : "SystemFillColorCriticalBrush";
        DropFrame.SetResourceReference(Border.BorderBrushProperty, accent);
        DropIcon.SetResourceReference(TextBlock.ForegroundProperty, accent);
        DropIcon.Text = ok ? "\uE896" : "\uE733";
        (DropTitle.Text, DropDetail.Text) = kind switch
        {
            DropKind.Ok => ($"놓으면 {Path.GetFileName(path)}을(를) 엽니다",
                            count > 1 ? $"파일 {count}개 중 첫 펌웨어 파일만 엽니다." : "부트 테이블 또는 Intel HEX"),
            DropKind.Unknown => ($"놓으면 {Path.GetFileName(path)}을(를) 열어 봅니다",
                                 "펌웨어 확장자(.bin .txt .hex .a00)가 아닙니다. 내용으로 형식을 판별합니다."),
            DropKind.Busy => ("업데이트 중에는 파일을 바꿀 수 없습니다", "끝나거나 취소(Esc)한 뒤에 다시 놓으세요."),
            _ => ("폴더는 열 수 없습니다", "펌웨어 파일 하나를 끌어다 놓으세요."),
        };
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        // 자식 요소 사이를 지날 때도 Leave→Enter가 연달아 오므로 잠깐 기다렸다가 닫는다.
        // (창 밖으로 나가거나 Esc로 끌기를 그만두면 Over가 다시 오지 않아 닫힌다.)
        _dropHideTimer ??= CreateDropHideTimer();
        _dropHideTimer.Stop();
        _dropHideTimer.Start();
        e.Handled = true;
    }

    private System.Windows.Threading.DispatcherTimer CreateDropHideTimer()
    {
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        t.Tick += (_, _) => { t.Stop(); DropOverlay.Visibility = Visibility.Collapsed; };
        return t;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        _dropHideTimer?.Stop();
        DropOverlay.Visibility = Visibility.Collapsed;
        e.Handled = true;
        var (kind, path, _) = InspectDrop(e.Data);
        if (kind is not (DropKind.Ok or DropKind.Unknown) || path == null) return;
        Activate();
        LoadImage(path, quiet: false);
    }

    private void OnRecentClick(object sender, RoutedEventArgs e)
    {
        if (_running || sender is not FrameworkElement { Tag: string path }) return;
        if (!File.Exists(path))
        {
            ShowError("파일이 없습니다", path, "옮겨졌거나 지워졌습니다. 최근 목록에서 뺍니다.");
            RemoveRecent(path);
            return;
        }
        LoadImage(path, quiet: false);
    }

    private void LoadImage(string path, bool quiet)
    {
        try
        {
            FirmwareImage img = FirmwareImage.Load(path);
            var issues = img.Validate();
            _image = img;
            _imageOk = !issues.Any(i => i.IsError);
            FileContent.Visibility = Visibility.Visible;
            FileName.Text = Path.GetFileName(path);
            FilePath.Text = $"{Path.GetDirectoryName(path)} · {File.GetLastWriteTime(path):MM-dd HH:mm}";
            FileSize.Text = $"{img.WordCount * 2 / 1024.0:0.0} KB · 섹터 {(img.UsedSectorText.Length > 0 ? img.UsedSectorText : "없음")}" +
                            (img.ByteSwapped ? " · 바이트 순서 보정" : "");
            FileCrc.Text = $"0x{img.Crc32:X8}";
            FileIssues.ItemsSource = issues.Count == 0
                ? new[] { new IssueItem("✓", "플래시 범위 · 진입점 · CSM", "SystemFillColorSuccessBrush") }
                : issues.Select(i => new IssueItem(i.IsError ? "✕" : "!", i.Message,
                    i.IsError ? "SystemFillColorCriticalBrush" : "SystemFillColorCautionBrush")).ToArray();
            _settings.Set("LastFile", path);
            AddRecent(path);
            _settings.Save();
            if (!quiet) AddLog(LogLevel.Info, $"파일 열기: {path} ({img.FormatName}, CRC32 0x{img.Crc32:X8})");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException)
        {
            _image = null;
            _imageOk = false;
            FileContent.Visibility = Visibility.Collapsed;
            FileName.Text = "파일을 선택하세요";
            FilePath.Text = "부트 테이블(.bin, .txt) 또는 Intel HEX. 창 아무 곳에나 끌어다 놓아도 됩니다.";
            if (!quiet)
            {
                AddLog(LogLevel.Error, $"파일을 읽을 수 없습니다: {ex.Message}");
                ShowError("파일을 읽을 수 없습니다", ex.Message, "hex2000 출력 형식(-boot -sci8 -b, -a 또는 -i -romwidth 16)을 확인하세요.");
            }
        }
        SetIdle();
    }

    // ───────────── 최근 파일 ─────────────

    private List<string> RecentPaths() =>
        _settings.Get("Recent", "").Split('|', StringSplitOptions.RemoveEmptyEntries).ToList();

    private void AddRecent(string path)
    {
        var list = RecentPaths();
        list.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, path);
        _settings.Set("Recent", string.Join("|", list.Take(RecentMax)));
        RefreshRecent();
    }

    private void RemoveRecent(string path)
    {
        var list = RecentPaths();
        list.RemoveAll(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        _settings.Set("Recent", string.Join("|", list));
        _settings.Save();
        RefreshRecent();
    }

    /// <summary>왼쪽 패널에는 지금 파일을 뺀 최근 3개, 파일 메뉴에는 전부</summary>
    private void RefreshRecent()
    {
        string current = _settings.Get("LastFile", "");
        var items = RecentPaths().Select(p => new RecentItem(p)).ToList();
        var others = items.Where(r => !string.Equals(r.Path, current, StringComparison.OrdinalIgnoreCase)).Take(3).ToList();
        RecentList.ItemsSource = others;
        RecentEmpty.Visibility = others.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        RecentMenu.Items.Clear();
        foreach (RecentItem r in items)
        {
            var mi = new MenuItem { Header = r.Name, Tag = r.Path, ToolTip = r.Path };
            mi.Click += OnRecentClick;
            RecentMenu.Items.Add(mi);
        }
        RecentMenu.IsEnabled = items.Count > 0;
    }

    // ───────────── 포트 · 설정 메뉴 ─────────────

    private void OnRefreshPorts(object sender, RoutedEventArgs e) => RefreshPorts((PortBox.SelectedItem as string) ?? "");

    private void RefreshPorts(string select)
    {
        string[] ports = SerialPortLink.PortNames();
        PortBox.ItemsSource = ports;
        PortBox.SelectedItem = ports.Contains(select) ? select : ports.LastOrDefault();
        if (!_loading) SetIdle();
    }

    private void OnOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        SetIdle();
    }

    private void OnBaudMenu(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string t } && int.TryParse(t, out int b))
        {
            _baud = b;
            _settings.Set("Baud", b);
            _settings.Save();
        }
        SyncBaudMenu();
        SetIdle();
    }

    private void SyncBaudMenu()
    {
        Baud115.IsChecked = _baud == 115200;
        Baud230.IsChecked = _baud == 230400;
        Baud460.IsChecked = _baud == 460800;
        bool disabled = _running;
        Baud115.IsEnabled = Baud230.IsEnabled = Baud460.IsEnabled = !disabled;
    }

    /// <summary>거의 안 바꾸는 값: 크리스탈 · ROM 보율 · 섹터</summary>
    private void OnAdvanced(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        var w = new Window
        {
            Owner = this, Title = "고급 설정", Width = 400, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, FontFamily = FontFamily, FontSize = 14,
        };
        var root = new StackPanel { Margin = new Thickness(24) };
        TextBlock Label(string t) => new() { Text = t, FontSize = 12, Margin = new Thickness(0, 0, 0, 4) };

        root.Children.Add(Label("크리스탈 (MHz) · SYSCLK = 크리스탈 × PLL DIV / 2 ≤ 100 MHz"));
        var osc = new TextBox { Text = _oscMHz.ToString(CultureInfo.InvariantCulture), MinHeight = 36, Margin = new Thickness(0, 0, 0, 12) };
        root.Children.Add(osc);
        root.Children.Add(Label("ROM 부트 보율 (자동 보율 맞춤 단계)"));
        var rom = new ComboBox { MinHeight = 36, Margin = new Thickness(0, 0, 0, 12) };
        foreach (int b in RomBaudChoices) rom.Items.Add(new ComboBoxItem { Content = $"{b:N0} bps", Tag = b });
        rom.SelectedItem = rom.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (int)i.Tag == _romBaud) ?? rom.Items[1];
        root.Children.Add(rom);
        var erase = new CheckBox { Content = "이미지가 쓰지 않는 섹터도 지우기", IsChecked = _eraseAll, Margin = new Thickness(0, 0, 0, 8) };
        root.Children.Add(erase);
        var err = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        err.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
        root.Children.Add(err);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var save = new Button { Content = "저장", Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        save.SetResourceReference(StyleProperty, "AccentButtonStyle");
        var cancel = new Button { Content = "취소", Padding = new Thickness(16, 6, 16, 6), IsCancel = true };
        save.Click += (_, _) =>
        {
            if (!double.TryParse(osc.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) || v < 5 || v > 35)
            {
                err.Text = "크리스탈 주파수는 5~35 사이 숫자로 입력하세요.";
                return;
            }
            _oscMHz = v;
            _romBaud = rom.SelectedItem is ComboBoxItem { Tag: int rb } ? rb : 19200;
            _eraseAll = erase.IsChecked == true;
            _settings.Set("OscMHz", _oscMHz);
            _settings.Set("RomBaud", _romBaud);
            _settings.Set("EraseAll", _eraseAll);
            _settings.Save();
            w.Close();
        };
        cancel.Click += (_, _) => w.Close();
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        w.Content = root;
        w.ShowDialog();
        SetIdle();
    }

    private UpdateOptions Options() => new()
    {
        TargetBaud = _baud,
        RomBaud = _romBaud,
        OscMHz = _oscMHz,
        EraseAll = _eraseAll,
    };

    private void OnExit(object sender, RoutedEventArgs e) => Close();

    private void OnOpenLoaderFolder(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(Loaders.FolderPath);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Loaders.FolderPath}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            ShowError("폴더를 열 수 없습니다", ex.Message, "");
        }
    }

    // ───────────── 시작 · 취소 ─────────────

    private void OnStartKey(object sender, ExecutedRoutedEventArgs e)
    {
        if (!_running && StartButton.IsEnabled) StartUpdate();
    }

    private void OnCancelKey(object sender, ExecutedRoutedEventArgs e)
    {
        if (_running) RequestCancel();
    }

    private void OnStartStop(object sender, RoutedEventArgs e)
    {
        if (_running) RequestCancel();
        else StartUpdate();
    }

    private async void StartUpdate()
    {
        if (_image == null || !_imageOk) return;
        UpdateOptions opt = Options();
        if (PortBox.SelectedItem is not string port)
        {
            ShowError("COM 포트가 없습니다", "USB-시리얼 변환기를 꽂거나 PC COM 포트를 확인한 뒤 ↻를 누르세요.", "");
            return;
        }

        LoaderSet loaders;
        try
        {
            loaders = Loaders.Load();
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            ShowError("업데이트용 로더가 없습니다", ex.Message, "도구 › 로더 폴더 열기");
            return;
        }

        _settings.Set("Port", port);
        _settings.Save();
        FirmwareImage image = _image;
        _cts = new CancellationTokenSource();
        _running = true;
        foreach (StepItem s in _steps) s.Reset();
        SetRunningUi();
        AddLog(LogLevel.Info, $"시작: {port}, 목표 {opt.TargetBaud} bps, 크리스탈 {opt.OscMHz} MHz, 로더 {loaders.Source}");

        var progress = new Progress<UpdateProgress>(OnProgress);
        void Log(LogLevel l, string m) => Dispatcher.InvokeAsync(() => AddLog(l, m));
        CancellationToken ct = _cts.Token;
        try
        {
            UpdateResult r = await Task.Run(() =>
            {
                using var link = new SerialPortLink(port, opt.RomBaud);
                _session = new UpdateSession(link, loaders, image, opt, progress, Log);
                return _session.Run(ct);
            });
            _settings.Set("LastResult", $"ok|{r.Elapsed.TotalSeconds:0.0}|{DateTime.Now:MM-dd HH:mm}");
            ShowResult(true, $"완료 · {r.Elapsed.TotalSeconds:0.0}초",
                $"케이블을 빼고 장치 전원을 다시 켜면 새 펌웨어로 시작합니다. CRC32 0x{r.Crc32:X8}, {r.Baud:N0} bps, 재전송 {r.Retries}회.");
        }
        catch (OperationCanceledException)
        {
            bool touched = _session?.FlashTouched == true;
            AddLog(LogLevel.Warn, "사용자가 취소했습니다.");
            ShowResult(false, "취소됨", touched
                ? "플래시가 지워진 상태입니다. 케이블을 연결한 채로 장치 전원을 다시 켜고 업데이트를 다시 하세요."
                : "장치는 바뀌지 않았습니다.");
        }
        catch (Exception ex) when (ex is LinkException or DeviceException or InvalidOperationException or InvalidDataException
                                       or IOException or UnauthorizedAccessException or TimeoutException)
        {
            bool touched = _session?.FlashTouched == true;
            AddLog(LogLevel.Error, ex.Message);
            string fix = ex is UnauthorizedAccessException
                ? $"{port}를 다른 프로그램(SDFlash, 터미널)이 쓰고 있습니다. 닫고 다시 시도하세요."
                : touched
                    ? "케이블을 연결한 채로 장치 전원을 다시 켜고 업데이트를 다시 하세요. ROM 부트는 지워지지 않으므로 복구됩니다."
                    : "장치 전원을 다시 켜고 다시 시도하세요.";
            _settings.Set("LastResult", $"fail|0|{DateTime.Now:MM-dd HH:mm}");
            ShowResult(false, "실패", $"{ex.Message}\n{fix}");
        }
        finally
        {
            _running = false;
            _cts.Dispose();
            _cts = null;
            _settings.Save();
            SetIdleControls();
            UpdateStatusBar();
        }
    }

    private void RequestCancel()
    {
        if (_cts == null || _cts.IsCancellationRequested) return;
        if (_session?.FlashTouched == true)
        {
            bool stop = ConfirmDialog.Show(this, "업데이트를 중단할까요?",
                "플래시를 이미 지우기 시작했습니다. 지금 중단하면 장치에 펌웨어가 없는 상태로 남습니다. " +
                "케이블을 연결한 채로 다시 업데이트하면 복구됩니다.",
                "업데이트 중단", "계속 진행");
            if (!stop) return;
        }
        _cts.Cancel();
        StartButton.IsEnabled = false;
        StartButton.Content = "취소하는 중…";
    }

    // ───────────── 진행 표시 ─────────────

    private void OnProgress(UpdateProgress p)
    {
        foreach (StepItem s in _steps)
        {
            if (s.Stage < p.Stage) s.Complete(p.Elapsed);
            else if (s.Stage == p.Stage) s.Start(p.Elapsed);
        }
        Bar.IsIndeterminate = p.Stage == UpdateStage.WaitDevice;
        Bar.Value = p.Overall;
        SetMetrics(("진행", p.Stage == UpdateStage.WaitDevice ? "–" : $"{p.Overall * 100:0}%"),
                   ("경과 / 남은 시간", p.Remaining is TimeSpan rem
                       ? $"{p.Elapsed.TotalSeconds:0}초 / 약 {Math.Ceiling(rem.TotalSeconds):0}초"
                       : $"{p.Elapsed.TotalSeconds:0}초"),
                   ("통신 속도", $"{p.Baud:N0} bps"));
        if (p.Stage == UpdateStage.WaitDevice)
            SetState("⏻", "장치 전원을 켜세요", "케이블을 꽂은 상태에서 전원을 켜면 자동으로 시작합니다. " + p.Message, null);
        else
            SetState("⟳", StageName(p.Stage), p.Message, null);
    }

    private void SetMetrics((string Label, string Value) a, (string Label, string Value) b, (string Label, string Value) c)
    {
        M1Label.Text = a.Label; M1.Text = a.Value;
        M2Label.Text = b.Label; M2.Text = b.Value;
        M3Label.Text = c.Label; M3.Text = c.Value;
    }

    private void SetIdle()
    {
        if (_running) return;
        SetIdleControls();
        foreach (StepItem s in _steps) s.Reset();
        Bar.IsIndeterminate = false;
        Bar.Value = 0;

        if (_image == null)
            SetState("○", "펌웨어 파일을 선택하세요", "왼쪽 바꾸기 버튼이나 최근 파일에서 고르거나, 창에 끌어다 놓으세요.", null);
        else if (!_imageOk)
            SetState("✕", "이 파일은 쓸 수 없습니다", "왼쪽 검사 결과를 확인하세요.", "SystemFillColorCriticalBrush");
        else if (PortBox.SelectedItem == null)
            SetState("!", "COM 포트가 없습니다", "USB-시리얼 변환기를 꽂고 ↻를 누르세요.", "SystemFillColorCautionBrush");
        else
            SetState("●", "준비됨", "케이블을 꽂고 시작을 누른 뒤 장치 전원을 켜세요.", null);

        SetMetrics(("예상 시간", EstimateText()), ("통신 속도", $"{_baud:N0} bps"), ("지난 결과", LastResultText()));
        BaudHint.Text = _baud > 115200
            ? $"통신 속도 {_baud:N0} bps · 보드 트랜시버가 지원해야 합니다 (안 되면 115,200으로 자동 하향). 설정 메뉴에서 변경"
            : $"통신 속도 {_baud:N0} bps · 설정 메뉴에서 변경";
        UpdateStatusBar();
    }

    private string EstimateText()
    {
        if (_image == null || !_imageOk) return "–";
        try
        {
            double sec = new UpdateSession(new NullLink(), Loaders.Load(), _image, Options()).EstimateSeconds();
            return $"약 {Math.Ceiling(sec):0}초";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return "로더 없음";
        }
    }

    private string LastResultText()
    {
        string[] p = _settings.Get("LastResult", "").Split('|');
        if (p.Length < 3) return "–";
        return p[0] == "ok" ? $"✓ {p[1]}초" : "✕ 실패";
    }

    private void UpdateStatusBar()
    {
        string port = PortBox.SelectedItem as string ?? "포트 없음";
        StatusLeft.Text = $"{port} · {_baud:N0} bps · 크리스탈 {_oscMHz:0.###} MHz · ROM {_romBaud:N0} bps" + (_eraseAll ? "" : " · 사용 섹터만 지움");
        StatusRight.Text = $"v{Updater.VersionText} · {Updater.ChannelName}";
    }

    private void SetIdleControls()
    {
        bool ready = _image != null && _imageOk && PortBox.SelectedItem != null;
        StartButton.IsEnabled = ready;
        StartButton.Content = "업데이트 시작";
        FooterText.Text = "F5 시작 · Esc 취소";
        OpenButton.IsEnabled = true;
        RecentList.IsEnabled = true;
        ConnectionPanel.IsEnabled = true;
        SyncBaudMenu();
    }

    private void SetRunningUi()
    {
        StartButton.IsEnabled = true;
        StartButton.Content = "취소";
        FooterText.Text = "Esc 취소";
        OpenButton.IsEnabled = false;
        RecentList.IsEnabled = false;
        ConnectionPanel.IsEnabled = false;
        SyncBaudMenu();
    }

    private void ShowResult(bool ok, string title, string detail)
    {
        if (ok)
        {
            foreach (StepItem s in _steps) s.Complete(null);
            Bar.Value = 1;
            M1Label.Text = "진행";
            M1.Text = "100%";
            SetState("✓", title, detail, "SystemFillColorSuccessBrush");
        }
        else
        {
            foreach (StepItem s in _steps) s.FailIfActive();
            Bar.IsIndeterminate = false;
            SetState("✕", title, detail, "SystemFillColorCriticalBrush");
        }
    }

    private void SetState(string icon, string title, string detail, string? brushKey)
    {
        StateIcon.Text = icon;
        StateText.Text = title;
        StateDetail.Text = detail;
        if (brushKey != null) StateIcon.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        else StateIcon.ClearValue(TextBlock.ForegroundProperty);
    }

    private void ShowError(string title, string message, string fix)
    {
        MessageBox.Show(this, string.IsNullOrEmpty(fix) ? message : $"{message}\n\n{fix}", title, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    internal static string StageName(UpdateStage s) => s switch
    {
        UpdateStage.WaitDevice => "장치 연결",
        UpdateStage.LoadStage1 => "1단 로더",
        UpdateStage.SwitchBaud => "고속 전환",
        UpdateStage.LoadKernel => "플래시 커널",
        UpdateStage.Erase => "지우기",
        UpdateStage.Program => "쓰기",
        UpdateStage.Verify => "검증",
        UpdateStage.Finalize => "진입점",
        _ => "완료",
    };

    // ───────────── 기록 ─────────────

    private void AddLog(LogLevel level, string message)
    {
        _log.Add(new LogLine(DateTime.Now, level, message));
        if (_log.Count > 5000) _log.RemoveAt(0);
        LogList.ScrollIntoView(_log[^1]);
    }

    private void OnCopyLog(object sender, RoutedEventArgs e) => CopyLog();

    private void CopyLog()
    {
        var sb = new StringBuilder();
        foreach (LogLine l in _log) sb.AppendLine($"{l.At:yyyy-MM-dd HH:mm:ss.fff} {l.LevelText} {l.Message}");
        try
        {
            Clipboard.SetText(sb.ToString());
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            // 클립보드 사용 중
        }
    }

    /// <summary>기록 전체 보기 (Ctrl+L): 크게 보고 복사</summary>
    private void OnShowLog(object sender, ExecutedRoutedEventArgs e)
    {
        var w = new Window
        {
            Owner = this, Title = "기록", Width = 800, Height = 560, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = FontFamily, FontSize = 14,
        };
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var list = new ListBox
        {
            ItemsSource = _log, BorderThickness = new Thickness(0), Padding = new Thickness(12),
            ItemTemplate = (DataTemplate)Application.Current.FindResource("LogLineTemplate"),
        };
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        grid.Children.Add(list);
        var bar = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(12) };
        var copy = new Button { Content = "전체 복사", Padding = new Thickness(16, 6, 16, 6), Margin = new Thickness(0, 0, 8, 0) };
        copy.Click += (_, _) => CopyLog();
        var close = new Button { Content = "닫기", Padding = new Thickness(16, 6, 16, 6), IsCancel = true };
        close.Click += (_, _) => w.Close();
        bar.Children.Add(copy);
        bar.Children.Add(close);
        Grid.SetRow(bar, 1);
        grid.Children.Add(bar);
        w.Content = grid;
        if (_log.Count > 0) w.Loaded += (_, _) => list.ScrollIntoView(_log[^1]);
        w.Show();
    }

    // ───────────── 창 ─────────────

    private void RestoreWindow()
    {
        if (double.TryParse(_settings.Get("WinW", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double w) &&
            double.TryParse(_settings.Get("WinH", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out double h))
        {
            Width = Math.Max(MinWidth, w);
            Height = Math.Max(MinHeight, h);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_running)
        {
            bool stop = ConfirmDialog.Show(this, "업데이트 중입니다",
                "지금 닫으면 업데이트가 중단되고, 플래시를 지운 뒤라면 장치에 펌웨어가 없는 상태로 남습니다.",
                "중단하고 닫기", "계속 진행");
            if (!stop)
            {
                e.Cancel = true;
                return;
            }
            _cts?.Cancel();
        }
        if (WindowState == WindowState.Normal)
        {
            _settings.Set("WinW", Width);
            _settings.Set("WinH", Height);
        }
        _settings.Save();
        ApplyUpdateOnClose();
        base.OnClosing(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.F1)
        {
            ShowAbout();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    private sealed class NullLink : ISerialLink
    {
        public int BaudRate => 115200;
        public void SetBaud(int baud) { }
        public void Write(ReadOnlySpan<byte> data) { }
        public int ReadByte(int timeoutMs) => -1;
        public void DiscardInput() { }
        public void Drain() { }
        public void Dispose() { }
    }
}

public sealed record RecentItem(string Path)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public string When => File.Exists(Path) ? File.GetLastWriteTime(Path).ToString("MM-dd") : "없음";
}

public sealed record IssueItem(string Icon, string Text, string BrushKey)
{
    public Brush? Brush => Application.Current.TryFindResource(BrushKey) as Brush;
}

public sealed record LogLine(DateTime At, LogLevel Level, string Message)
{
    public string Time => At.ToString("HH:mm:ss");
    public string LevelText => Level switch { LogLevel.Warn => "! 주의", LogLevel.Error => "✕ 오류", _ => "정보" };
    public Brush? Brush => Level switch
    {
        LogLevel.Warn => Application.Current.TryFindResource("SystemFillColorCautionBrush") as Brush,
        LogLevel.Error => Application.Current.TryFindResource("SystemFillColorCriticalBrush") as Brush,
        _ => Application.Current.TryFindResource("TextFillColorSecondaryBrush") as Brush,
    };
}

/// <summary>단계 표시 (대기 ○ · 진행 ⟳ · 완료 ✓ · 실패 ✕)</summary>
public sealed class StepItem(UpdateStage stage, string name) : INotifyPropertyChanged
{
    private enum S { Pending, Active, Done, Failed }

    private S _state;
    private TimeSpan _start;
    private TimeSpan? _took;

    public UpdateStage Stage { get; } = stage;
    public string Name { get; } = name;

    public string Icon => _state switch { S.Done => "✓", S.Active => "⟳", S.Failed => "✕", _ => "○" };
    public string TimeText => _took is TimeSpan t ? $"{t.TotalSeconds:0.0}초" : _state == S.Active ? "진행 중" : "";

    public Brush? IconBrush => Find(_state switch
    {
        S.Done => "SystemFillColorSuccessBrush",
        S.Failed => "SystemFillColorCriticalBrush",
        S.Active => "AccentFillColorDefaultBrush",
        _ => "TextFillColorDisabledBrush",
    });

    public Brush? TextBrush => Find(_state == S.Pending ? "TextFillColorSecondaryBrush" : "TextFillColorPrimaryBrush");

    public Brush? BarBrush => Find(_state switch
    {
        S.Done => "TextFillColorSecondaryBrush",
        S.Active => "AccentFillColorDefaultBrush",
        S.Failed => "SystemFillColorCriticalBrush",
        _ => "ControlStrokeColorDefaultBrush",
    });

    private static Brush? Find(string key) => Application.Current.TryFindResource(key) as Brush;

    public void Reset() => Set(S.Pending, null);

    public void Start(TimeSpan at)
    {
        if (_state == S.Active) return;
        _start = at;
        Set(S.Active, null);
    }

    public void Complete(TimeSpan? at)
    {
        if (_state == S.Done) return;
        Set(S.Done, at is TimeSpan t && _state == S.Active ? t - _start : _took);
    }

    public void FailIfActive()
    {
        if (_state == S.Active) Set(S.Failed, null);
    }

    private void Set(S s, TimeSpan? took)
    {
        _state = s;
        _took = took;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
