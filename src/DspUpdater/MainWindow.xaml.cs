using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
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

public partial class MainWindow : Window
{
    private static readonly int[] BaudChoices = { 115200, 230400, 460800 };
    private static readonly int[] RomBaudChoices = { 9600, 19200, 38400 };

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly ObservableCollection<LogLine> _log = new();
    private readonly ObservableCollection<StepItem> _steps = new();
    private FirmwareImage? _image;
    private bool _imageOk;
    private CancellationTokenSource? _cts;
    private UpdateSession? _session;
    private bool _running;
    private bool _loading = true;

    public MainWindow()
    {
        InitializeComponent();
        LogList.ItemsSource = _log;
        StepList.ItemsSource = _steps;
        foreach (UpdateStage s in Enum.GetValues<UpdateStage>().Where(s => s != UpdateStage.Done))
            _steps.Add(new StepItem(s, StageName(s)));

        foreach (int b in BaudChoices) BaudBox.Items.Add(new ComboBoxItem { Content = $"{b:N0} bps", Tag = b });
        foreach (int b in RomBaudChoices) RomBaudBox.Items.Add(new ComboBoxItem { Content = $"{b:N0} bps", Tag = b });
        SelectByTag(BaudBox, _settings.GetInt("Baud", 115200));
        SelectByTag(RomBaudBox, _settings.GetInt("RomBaud", 19200));
        OscBox.Text = _settings.GetDouble("OscMHz", 20).ToString(CultureInfo.InvariantCulture);
        EraseAllBox.IsChecked = _settings.GetBool("EraseAll", true);
        RefreshPorts(_settings.Get("Port", ""));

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

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = !_running && e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        if (_running || e.Data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } files) return;
        LoadImage(files[0], quiet: false);
    }

    private void LoadImage(string path, bool quiet)
    {
        try
        {
            FirmwareImage img = FirmwareImage.Load(path);
            var issues = img.Validate();
            _image = img;
            _imageOk = !issues.Any(i => i.IsError);
            FileEmpty.Visibility = Visibility.Collapsed;
            FileContent.Visibility = Visibility.Visible;
            FileName.Text = Path.GetFileName(path);
            FilePath.Text = $"{Path.GetDirectoryName(path)} · {File.GetLastWriteTime(path):yyyy-MM-dd HH:mm}";
            FileFormat.Text = img.FormatName + (img.ByteSwapped ? " (바이트 순서 자동 보정)" : "");
            FileSize.Text = $"{img.WordCount:N0} 워드 ({img.WordCount * 2 / 1024.0:0.0} KB)";
            FileSectors.Text = img.UsedSectorText.Length > 0 ? img.UsedSectorText : "없음";
            FileCrc.Text = $"0x{img.Crc32:X8}";
            FileIssues.ItemsSource = issues.Count == 0
                ? new[] { new IssueItem("✓", "검사 통과: 플래시 범위, 진입점, CSM 암호 영역", "SystemFillColorSuccessBrush") }
                : issues.Select(i => new IssueItem(i.IsError ? "✕" : "!", i.Message,
                    i.IsError ? "SystemFillColorCriticalBrush" : "SystemFillColorCautionBrush")).ToArray();
            _settings.Set("LastFile", path);
            _settings.Save();
            if (!quiet) AddLog(LogLevel.Info, $"파일 열기: {path} ({img.FormatName}, CRC32 0x{img.Crc32:X8})");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException)
        {
            _image = null;
            _imageOk = false;
            FileEmpty.Visibility = Visibility.Visible;
            FileContent.Visibility = Visibility.Collapsed;
            if (!quiet)
            {
                AddLog(LogLevel.Error, $"파일을 읽을 수 없습니다: {ex.Message}");
                ShowError("파일을 읽을 수 없습니다", ex.Message, "hex2000 출력 형식(-boot -sci8 -b, -a 또는 -i -romwidth 16)을 확인하세요.");
            }
        }
        SetIdle();
    }

    // ───────────── 연결 설정 ─────────────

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

    private static void SelectByTag(ComboBox box, int value)
    {
        box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (int)i.Tag == value) ?? box.Items[0];
    }

    private static int TagOf(ComboBox box) => box.SelectedItem is ComboBoxItem { Tag: int v } ? v : 0;

    private UpdateOptions? ReadOptions(out string? error)
    {
        error = null;
        if (!double.TryParse(OscBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out double osc) || osc < 5 || osc > 35)
        {
            error = "크리스탈 주파수는 5~35 MHz 숫자로 입력하세요.";
            return null;
        }
        return new UpdateOptions
        {
            TargetBaud = TagOf(BaudBox),
            RomBaud = TagOf(RomBaudBox),
            OscMHz = osc,
            EraseAll = EraseAllBox.IsChecked == true,
        };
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
        UpdateOptions? opt = ReadOptions(out string? optError);
        if (opt == null)
        {
            ShowError("설정을 확인하세요", optError ?? "", "");
            return;
        }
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
            ShowError("업데이트용 로더가 없습니다", ex.Message, "");
            return;
        }

        SaveOptions(port, opt);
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
            ShowResult(true, $"완료 · {r.Elapsed.TotalSeconds:0.0}초",
                $"케이블을 빼고 장치 전원을 다시 켜면 새 펌웨어로 시작합니다. CRC32 0x{r.Crc32:X8}, {r.Baud:N0} bps, 재전송 {r.Retries}회.");
            _settings.Set("LastResult", $"{DateTime.Now:yyyy-MM-dd HH:mm} 성공 {r.Elapsed.TotalSeconds:0.0}초 · {image.Path}");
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
            ShowResult(false, "실패", $"{ex.Message}\n{fix}");
            _settings.Set("LastResult", $"{DateTime.Now:yyyy-MM-dd HH:mm} 실패 · {ex.Message}");
        }
        finally
        {
            _running = false;
            _cts.Dispose();
            _cts = null;
            _settings.Save();
            SetIdleControls();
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

    private void SaveOptions(string port, UpdateOptions opt)
    {
        _settings.Set("Port", port);
        _settings.Set("Baud", opt.TargetBaud);
        _settings.Set("RomBaud", opt.RomBaud);
        _settings.Set("OscMHz", opt.OscMHz);
        _settings.Set("EraseAll", opt.EraseAll);
        _settings.Save();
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
        PercentText.Text = p.Stage == UpdateStage.WaitDevice ? "–" : $"{p.Overall * 100:0}%";
        TimeText.Text = p.Remaining is TimeSpan rem ? $"{p.Elapsed.TotalSeconds:0}초 / 약 {Math.Ceiling(rem.TotalSeconds):0}초" : $"{p.Elapsed.TotalSeconds:0}초";
        SpeedText.Text = $"{p.Baud:N0} bps";
        if (p.Stage == UpdateStage.WaitDevice)
        {
            SetState("⏻", "장치 전원을 켜세요", "케이블을 꽂은 상태에서 전원을 켜면 자동으로 시작합니다. " + p.Message, null);
        }
        else
        {
            SetState("⟳", StageName(p.Stage), p.Message, null);
        }
    }

    private void SetIdle()
    {
        if (_running) return;
        SetIdleControls();
        foreach (StepItem s in _steps) s.Reset();
        Bar.IsIndeterminate = false;
        Bar.Value = 0;
        PercentText.Text = "–";
        TimeText.Text = "–";
        SpeedText.Text = "–";

        if (_image == null)
            SetState("○", "펌웨어 파일을 선택하세요", "왼쪽에서 파일을 고르거나 창에 끌어다 놓으세요.", null);
        else if (!_imageOk)
            SetState("✕", "이 파일은 쓸 수 없습니다", "왼쪽 검사 결과를 확인하세요.", "SystemFillColorCriticalBrush");
        else if (PortBox.SelectedItem == null)
            SetState("!", "COM 포트가 없습니다", "USB-시리얼 변환기를 꽂고 ↻를 누르세요.", "SystemFillColorCautionBrush");
        else
            SetState("●", "준비됨", "케이블을 장치에 꽂고 업데이트 시작을 누른 뒤 장치 전원을 켜세요.", null);

        UpdateEstimate();
    }

    private void UpdateEstimate()
    {
        UpdateOptions? opt = ReadOptions(out string? err);
        int baud = TagOf(BaudBox);
        BaudHint.Text = baud > 115200
            ? "보드 RS232 트랜시버가 이 속도를 지원해야 합니다. 안 되면 자동으로 115,200 bps로 내려갑니다."
            : "어떤 RS232 트랜시버에서도 동작하는 기본값입니다.";
        if (err != null)
        {
            FooterText.Text = err;
            return;
        }
        if (_image == null || !_imageOk || opt == null)
        {
            FooterText.Text = _settings.Get("LastResult", "");
            return;
        }
        try
        {
            LoaderSet loaders = Loaders.Load();
            double sec = new UpdateSession(new NullLink(), loaders, _image, opt).EstimateSeconds();
            FooterText.Text = $"예상 약 {Math.Ceiling(sec):0}초 (지우기 일반값 기준, 장치 대기 제외)";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            FooterText.Text = "업데이트용 로더(stage1.bin, kernel.bin)가 없습니다. 정보(ⓘ)를 확인하세요.";
        }
    }

    private void SetIdleControls()
    {
        bool ready = _image != null && _imageOk && PortBox.SelectedItem != null;
        StartButton.IsEnabled = ready;
        StartButton.Content = "업데이트 시작 (F5)";
        OpenButton.IsEnabled = true;
        ConnectionPanel.IsEnabled = true;
    }

    private void SetRunningUi()
    {
        StartButton.IsEnabled = true;
        StartButton.Content = "취소 (Esc)";
        OpenButton.IsEnabled = false;
        ConnectionPanel.IsEnabled = false;
    }

    private void ShowResult(bool ok, string title, string detail)
    {
        if (ok)
        {
            foreach (StepItem s in _steps) s.Complete(null);
            Bar.Value = 1;
            PercentText.Text = "100%";
            SetState("✓", title, detail, "SystemFillColorSuccessBrush");
        }
        else
        {
            foreach (StepItem s in _steps) s.FailIfActive();
            Bar.IsIndeterminate = false;
            SetState("✕", title, detail, "SystemFillColorCriticalBrush");
        }
        FooterText.Text = _settings.Get("LastResult", "");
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

    private bool _follow = true;

    private void AddLog(LogLevel level, string message)
    {
        _log.Add(new LogLine(DateTime.Now, level, message));
        if (_log.Count > 5000) _log.RemoveAt(0);
        if (_follow && FollowBox.IsChecked == true) LogList.ScrollIntoView(_log[^1]);
    }

    private void OnLogScroll(object sender, ScrollChangedEventArgs e)
    {
        // 위로 스크롤하면 끝 따라가기 해제
        if (e.VerticalChange < 0 && e.ExtentHeightChange == 0) FollowBox.IsChecked = false;
    }

    private void OnCopyLog(object sender, RoutedEventArgs e)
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
