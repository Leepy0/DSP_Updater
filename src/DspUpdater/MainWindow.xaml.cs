using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Windows.Threading;
using DspUpdater.Core;
using Microsoft.Win32;

namespace DspUpdater;

/// <summary>
/// 메인 화면 (1안): 매번 쓰는 것(파일 · 포트 · 시작 · 진행 · 결과)만 화면에, 나머지는 메뉴.
/// 창을 여백 없이 메뉴 막대 · 연결 막대(포트 · 장치) · 왼쪽(펌웨어 · 파라미터) · 오른쪽(상태 · 기록 · 시작) · 상태 막대로 채움
/// </summary>
public partial class MainWindow : Window
{
    private static readonly int[] RomBaudChoices = { 9600, 19200, 38400 };
    private const int RecentMax = 5;
    private const string FirmwareExt = FirmwareFolder.Extension;
    private const long MaxFileBytes = 64L * 1024 * 1024;

    // Segoe Fluent Icons
    private const string IcoOpen = "\uE8E5", IcoReady = "\uE768", IcoOk = "\uE73E", IcoError = "\uEA39", IcoWarn = "\uE7BA",
                         IcoSync = "\uE895", IcoPower = "\uE7E8", IcoCancel = "\uE711", IcoDrop = "\uE896", IcoBlocked = "\uE733";

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly ObservableCollection<LogLine> _log = new();
    private readonly ObservableCollection<ResultRow> _results = new();
    private ResultEntry? _lastResult;
    private readonly ObservableCollection<StepItem> _steps = new();
    private FirmwareImage? _image;
    private bool _imageOk;
    private bool _reloading;            // 다시 빌드된 파일을 확인하는 중
    private (DateTime Written, long Length) _imageStamp;
    private CancellationTokenSource? _cts;
    private UpdateSession? _session;
    private bool _running;
    private bool _loading = true;
    private bool _lastFailed;
    private DateTime _buttonChangedAt;
    private int _idleGen;
    private bool _portRefreshPending;
    private DispatcherTimer? _portTimer;
    private DispatcherTimer? _toastTimer;
    private Window? _logWindow;
    private bool _closeAfterRun;
    private bool? _useExternalLoaders;
    private bool _abortedClose;
    private bool _lastOk;
    private bool _autoRun;              // 지금 작업이 연속 작업(다음 장치 자동 대기)으로 시작됐는지
    private bool _rewrite;              // 지금(또는 실패한) 작업이 처음부터 다시 쓰기인지: 다시 시도와 연속 작업이 이어받음
    private bool _followResults = true; // 결과 기록이 최신 줄에 있음 (위로 올려 읽는 중이면 false)
    private int _chainCount;            // 연속 작업에서 이어서 성공한 대수 (실패 후 다시 시도해도 이어서 셈)
    private readonly HashSet<(int Type, int Id)> _chainSeen = [];   // 이미 센 AGV: 전원만 껐다 켠 같은 AGV를 두 번 세지 않게
    private uint _chainCrc;             // 세고 있는 펌웨어
    private string? _resumePort;        // 연속 작업 대기 중 분리된 포트: 다시 연결하면 이어서 대기
    private string _prevDone = "";      // 연속 작업: 직전 장치 요약 (다음 장치 대기 화면에 계속 표시)
    private string _prevParams = "";    // 연속 작업: 직전 장치에서 바뀐 파라미터 (같은 화면에 표시, 적용을 안 켰으면 빈 값)
    private bool _countdown;            // 다음 장치 대기까지 3초 세는 중
    private bool _countdownStop;
    private bool _portsLoaded;          // 켠 뒤 포트 목록을 한 번이라도 읽었음
    private string? _lostPort;          // 쓰던 USB 포트가 사라짐 (다른 포트를 대신 고르지 않음)
    private int _liveBaud;
    private int? _waitSeconds = 60;    // null: 제한 없이 기다림 (연속 작업)
    private bool _stepsShown;
    private bool _compact;
    private readonly HashSet<string> _unknownOk = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _holdTimer;
    private DateTime _holdUntil;
    private (string Title, string What) _holdInfo;

    // 메뉴에서 바꾸는 설정
    /// <summary>통신 속도 기본값. 보드나 변환기가 지원하지 않으면 UpdateSession이 낮춤</summary>
    private const int DefaultBaud = 625000;
    /// <summary>ROM 부트 통신 속도 기본값. 이 속도로 1단 로더가 실패하면 다음 시도부터 19,200으로 낮춤</summary>
    private const int DefaultRomBaud = 38400;
    private const int SlowRomBaud = 19200;
    private int _baud;
    private int _romBaud;
    private bool _romSlow;          // 38,400에서 ROM 부트 단계가 실패함 → 19,200으로 (그 속도로 성공하면 설정에 저장)
    private bool _romStepwise;      // 1단 로더 묶음 전송이 실패한 적 있음 → 프로그램을 켜 둔 동안 한 바이트씩 확인
    private bool _sound;            // 끝났을 때 알림 소리
    private bool _eraseTogether;    // 지울 섹터를 한 명령으로 (시험용)
    private double _oscMHz;
    private bool _eraseAll;
    private bool _autoNext;
    private bool _paramAfter;       // 업데이트가 성공하면 같은 연결로 미리 정한 파라미터 값 넣기

    public MainWindow()
    {
        InitializeComponent();
        LogList.ItemsSource = _results;
        InputBindings.Add(new KeyBinding(new RelayCommand(() => OnShowTable(this, new RoutedEventArgs())), Key.T, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(() => OnParameters(this, new RoutedEventArgs())), Key.E, ModifierKeys.Control));
        InputBindings.Add(new KeyBinding(new RelayCommand(ChooseFolder), Key.O, ModifierKeys.Control | ModifierKeys.Shift));
        IReadOnlyList<ResultEntry> interrupted = AppLog.RecordInterrupted();
        foreach (ResultEntry r in AppLog.Recent(200)) AddResult(r, scroll: false);
        // 엑셀을 닫아 밀린 결과가 저장되면 알림
        AppLog.HistoryBlockedChanged += () => Dispatcher.BeginInvoke(ShowHistoryBlocked);
        Loaded += (_, _) => { if (_results.Count > 0) LogList.ScrollIntoView(_results[^1]); };
        StepList.ItemsSource = _steps;
        // 기사에게 의미 있는 4단계로 묶어 보여 줌 (내부 단계 이름 · 시간은 상세 로그에)
        _steps.Add(new StepItem(UpdateStage.WaitDevice, UpdateStage.LoadKernel, "연결", "장치 연결, 로더 전송"));
        _steps.Add(new StepItem(UpdateStage.Erase, UpdateStage.Erase, "지우기", "바뀐 섹터만 지우기, 처음부터 다시 쓰기는 모든 섹터"));
        _steps.Add(new StepItem(UpdateStage.Program, UpdateStage.Program, "쓰기", "펌웨어 쓰기"));
        _steps.Add(new StepItem(UpdateStage.Verify, UpdateStage.Finalize, "검증", "CRC 확인, 진입점 쓰기"));
        TaskbarItemInfo = new TaskbarItemInfo();

        // 설정 파일을 손으로 고쳤거나 손상돼도 고급 설정 창과 같은 범위로 (틀린 값이면 기본값)
        // "Baud"는 설정 메뉴에서 고를 때만 저장됨: 고른 적 없는 PC(업데이트해 온 PC 포함)는 새 기본값을 씀
        _baud = _settings.GetInt("Baud", DefaultBaud);
        if (_baud is not (115200 or 230400 or 460800 or 625000)) _baud = DefaultBaud;
        // "RomBaud"도 고급 설정에서 다른 값을 고를 때만 저장됨
        _romBaud = _settings.GetInt("RomBaud", DefaultRomBaud);
        if (!RomBaudChoices.Contains(_romBaud)) _romBaud = DefaultRomBaud;
        _oscMHz = _settings.GetDouble("OscMHz", 20);
        if (!double.IsFinite(_oscMHz) || _oscMHz < 5 || _oscMHz > 35) _oscMHz = 20;
        _eraseAll = _settings.GetBool("EraseAll", true);
        _eraseTogether = _settings.GetBool("EraseTogether", false);
        _sound = _settings.GetBool("Sound", true);
        _autoNext = _settings.GetBool("AutoNext", false);
        _preset = ParamPreset.Parse(_settings.Get("ParamPreset", ""));
        _paramAfter = _settings.GetBool("ParamAfter", false) && _preset.Values.Count > 0;
        ApplyTheme(_settings.Get("Theme", "System"));
        SyncMenus();
        RefreshRecent();

        RestoreWindow();
        _loading = false;

        string last = _settings.Get("LastFile", "");
        if (last.Length > 0)
        {
            // 파일 확인은 화면 스레드 밖에서: 끊긴 네트워크 드라이브의 파일이면 수십 초 걸려 창이 늦게 뜸.
            // 로컬 파일은 바로 끝나므로 잠깐 기다렸다가 전과 같이 창이 뜨기 전에 읽고, 늦으면 창을 먼저 띄우고 확인되는 대로 읽음
            Task<bool> exists = Task.Run(() => File.Exists(last));
            if (!exists.Wait(300)) _ = LoadLastWhenFoundAsync(exists, last);
            else if (exists.Result) LoadImage(last, quiet: true);
        }
        SetIdle();
        _ = RefreshPortsAsync(_settings.Get("Port", ""), preferNew: false);
        _ = RefreshFolderAsync();
        // CCS 빌드 · 탐색기 복사 뒤 돌아오면 목록 갱신
        Activated += (_, _) =>
        {
            _ = RefreshFolderAsync();
            _ = ReloadIfRebuiltAsync();
        };
        InitAppUpdate();
        Loaded += (_, _) => StartButton.Focus();
        if (interrupted.Count > 0) _interrupted = interrupted[^1];
        ShowInterrupted();
    }

    /// <summary>시작할 때 바로 확인되지 않은 마지막 파일: 그사이 다른 파일을 열었거나 작업을 시작했으면 그대로 둠</summary>
    private async Task LoadLastWhenFoundAsync(Task<bool> exists, string path)
    {
        if (await exists && _image == null && !_running) LoadImage(path, quiet: true);
    }

    private ResultEntry? _interrupted;  // 지난 실행에서 쓰는 도중 끝난 작업: 다시 시작할 때까지 안내

    private void ShowInterrupted()
    {
        if (_interrupted is not ResultEntry r) return;
        SetState(IcoError, "작업 중단됨",
            $"{r.AgvText}, {r.TimeText}, {Path.GetFileName(r.File)}\n장치에 펌웨어 없음, 케이블 꽂은 채 장치 전원 껐다 켜고 다시 업데이트", "SystemFillColorCriticalBrush", tint: true);
    }

    // ───────────── 펌웨어 파일 ─────────────

    private void OnCanEditWhenIdle(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = !_running;

    private void OnOpenFile(object sender, ExecutedRoutedEventArgs e) => OpenFileDialogAndLoad();

    private void OpenFileDialogAndLoad()
    {
        if (_running) return;
        var dlg = new OpenFileDialog
        {
            Title = "펌웨어 .out 파일 선택",
            Filter = "TI 링커 출력 (*.out)|*.out",
        };
        string last = _settings.Get("LastFile", "");
        if (last.Length > 0 && Directory.Exists(Path.GetDirectoryName(last))) dlg.InitialDirectory = Path.GetDirectoryName(last);
        else if (FirmwareDir.Length > 0 && Directory.Exists(FirmwareDir)) dlg.InitialDirectory = FirmwareDir;
        if (dlg.ShowDialog(this) == true) LoadImage(dlg.FileName, quiet: false);
    }

    private void OnRecentClick(object sender, RoutedEventArgs e)
    {
        if (_running || sender is not FrameworkElement { Tag: string path }) return;
        if (!File.Exists(path))
        {
            RemoveRecent(path);
            ShowNotice("파일 없음", path, "이동 또는 삭제된 파일, 최근 파일 목록에서 제외");
            return;
        }
        LoadImage(path, quiet: false);
    }

    /// <summary>
    /// .out을 읽어 검사한다. 실패하면 지금 열려 있는 펌웨어는 그대로 두고 오류만 알린다.
    /// </summary>
    private bool LoadImage(string path, bool quiet)
    {
        try
        {
            if (!string.Equals(Path.GetExtension(path), FirmwareExt, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($".out 파일이 아님: {Path.GetFileName(path)}");
            var fi = new FileInfo(path);
            if (fi.Length > MaxFileBytes) throw new InvalidDataException($"파일 크기 초과 ({fi.Length / 1048576} MB, 최대 64 MB)");
            FirmwareImage img = FirmwareImage.Load(path);
            var issues = img.Validate();
            _image = img;
            _imageOk = !issues.Any(i => i.IsError);
            _imageStamp = (fi.LastWriteTimeUtc, fi.Length);
            _tableFileChanged?.Invoke();
            RefreshDoneList();
            FileContent.Visibility = Visibility.Visible;
            FileName.Text = Path.GetFileName(path);
            FilePath.Text = $"{Path.GetDirectoryName(path)} · {fi.LastWriteTime:MM-dd HH:mm}";
            FileInfoText.Text = $"{img.WordCount * 2 / 1024.0:0.0} KB · CRC32 0x{img.Crc32:X8}";
            FileInfoText.ToolTip = $"섹터 {(img.UsedSectorText.Length > 0 ? img.UsedSectorText : "없음")}, {img.FormatName}";
            FileIssues.ItemsSource = issues.Count == 0
                ? new[] { new IssueItem(IcoOk, "파일 검사 통과", "Ok") }
                : issues.Select(i => new IssueItem(i.IsError ? IcoError : IcoWarn, i.Message, i.IsError ? "Error" : "Warn")).ToArray();
            _settings.Set("LastFile", path);
            AddRecent(path);
            _settings.Save();
            if (!quiet) AddLog(LogLevel.Info, $"파일 열기: {path} ({img.FormatName}, CRC32 0x{img.Crc32:X8})");
            SetIdle();
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException
                                       or ArgumentException)
        {
            if (!quiet)
            {
                AddLog(LogLevel.Error, $"파일 읽기 실패: {path}: {ex.Message}");
                ShowNotice("파일 열기 실패", ex.Message,
                    "F2808 프로젝트를 플래시용으로 빌드한 .out 선택" +
                    (_image != null ? "\n기존 펌웨어 선택 유지" : ""));
            }
            else
            {
                SetIdle();
            }
            return false;
        }
    }

    /// <summary>
    /// 다른 창에서 돌아왔을 때 연 파일이 다시 빌드돼 있으면 새 내용으로 바꾸고 화면에 알림: 시작을 한 번만 눌러도 되게.
    /// 작업 중이거나 연속 작업 대기 중, 실패 안내가 떠 있을 때는 건드리지 않음 (그때는 시작 직전 확인이 걸러 냄)
    /// </summary>
    private async Task ReloadIfRebuiltAsync()
    {
        bool Busy() => _running || _countdown || _lastFailed || _holdTimer?.IsEnabled == true;
        if (_reloading || Busy() || _image is not FirmwareImage old) return;
        _reloading = true;
        try
        {
            var stamp = _imageStamp;
            // 네트워크 폴더가 느려도 화면이 멈추지 않게. 빌드가 아직 쓰는 중이면 읽기에 실패하므로 다음에 돌아올 때 다시 봄
            bool rebuilt = await Task.Run(() =>
            {
                var fi = new FileInfo(old.Path);
                return fi.Exists && (fi.LastWriteTimeUtc, fi.Length) != stamp && fi.Length <= MaxFileBytes
                       && FirmwareImage.Load(old.Path).Crc32 != old.Crc32;
            });
            if (!rebuilt || Busy() || !ReferenceEquals(_image, old) || !LoadImage(old.Path, quiet: false)) return;
            AddLog(LogLevel.Info, $"다시 빌드된 파일로 교체 (CRC32 0x{old.Crc32:X8} → 0x{_image.Crc32:X8})");
            if (_imageOk && PortBox.SelectedItem != null)
                SetState(IcoReady, "다시 빌드된 파일로 교체", $"CRC32 0x{old.Crc32:X8} → 0x{_image.Crc32:X8}\n장치 전원 끈 채 케이블 연결, 전원 켜고 업데이트 시작(F5)", null);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or FormatException or ArgumentException)
        {
            // 읽을 수 없으면 그대로 둠: 시작할 때 다시 확인하고 이유를 알림
        }
        finally
        {
            _reloading = false;
        }
    }

    /// <summary>시작 직전: 디스크의 파일이 바뀌었으면 다시 읽는다 (같은 이름으로 새로 빌드한 경우)</summary>
    private bool EnsureImageCurrent()
    {
        if (_image == null) return false;
        var fi = new FileInfo(_image.Path);
        if (!fi.Exists)
        {
            ShowNotice("펌웨어 파일 없음", _image.Path, "이동 또는 삭제된 파일, 다시 선택");
            return false;
        }
        if ((fi.LastWriteTimeUtc, fi.Length) == _imageStamp) return true;
        AddLog(LogLevel.Warn, $"파일 변경됨, 다시 읽음: {fi.Name} ({fi.LastWriteTime:HH:mm:ss})");
        uint before = _image.Crc32;
        if (!LoadImage(_image.Path, quiet: false) || !_imageOk) return false;
        if (_image.Crc32 != before)
        {
            // 확인한 것과 다른 바이너리를 쓰지 않도록 멈춤 (연속 작업도 여기서 멈춤)
            AddLog(LogLevel.Warn, $"펌웨어 파일 변경됨, 시작 안 함 (CRC32 0x{before:X8} → 0x{_image.Crc32:X8})");
            ShowNotice("펌웨어 파일 변경됨", $"{fi.Name}\nCRC32 0x{before:X8} → 0x{_image.Crc32:X8}",
                "변경된 파일 확인 후 다시 시작(F5)");
            return false;
        }
        return true;
    }

    // ───────────── 끌어다 놓기 ─────────────

    private enum DropKind { None, Ok, Busy, NotOut, NoOutInFolder, Virtual, TooBig }

    private IDataObject? _dropData;
    private (DropKind Kind, string? Path, string Detail) _dropInfo;
    private DispatcherTimer? _dropHideTimer;

    /// <summary>끌어온 것을 판정한다. 같은 끌기 동안에는 한 번만 계산 (파일 시스템 접근)</summary>
    private (DropKind Kind, string? Path, string Detail) InspectDrop(IDataObject data)
    {
        if (ReferenceEquals(data, _dropData) && !(_running && _dropInfo.Kind != DropKind.Busy)) return _dropInfo;
        _dropData = data;
        return _dropInfo = Classify(data);
    }

    private (DropKind, string?, string) Classify(IDataObject data)
    {
        if (!data.GetDataPresent(DataFormats.FileDrop))
            return data.GetDataPresent("FileGroupDescriptorW") || data.GetDataPresent("FileGroupDescriptor")
                ? (DropKind.Virtual, null, "")
                : (DropKind.None, null, "");
        if (data.GetData(DataFormats.FileDrop) is not string[] { Length: > 0 } items) return (DropKind.None, null, "");
        if (_running) return (DropKind.Busy, null, "");

        string? file = items.FirstOrDefault(p => File.Exists(p) && string.Equals(Path.GetExtension(p), FirmwareExt, StringComparison.OrdinalIgnoreCase));
        if (file != null)
        {
            if (new FileInfo(file).Length > MaxFileBytes) return (DropKind.TooBig, file, "");
            return (DropKind.Ok, file, items.Length > 1 ? $"{items.Length}개 중 첫 번째 .out" : "");
        }
        string? folder = items.FirstOrDefault(Directory.Exists);
        if (folder != null)
        {
            // CCS 프로젝트 폴더를 끌어온 경우: Debug · Release 아래 .out 중 가장 최근 것
            string[] outs;
            try
            {
                outs = Directory.EnumerateFiles(folder, "*" + FirmwareExt,
                    new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true })
                    .Take(50).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                outs = [];
            }
            if (outs.Length == 0) return (DropKind.NoOutInFolder, null, "");
            string newest = outs.OrderByDescending(File.GetLastWriteTimeUtc).First();
            return (DropKind.Ok, newest, outs.Length > 1
                ? $".out {outs.Length}개 중 가장 최근 파일: {Path.GetRelativePath(folder, newest)}"
                : Path.GetRelativePath(folder, newest));
        }
        return (DropKind.NotOut, items[0], "");
    }

    private void OnDragEnter(object sender, DragEventArgs e)
    {
        if (!ReferenceEquals(e.Data, _dropData)) _dropData = null;
        OnDragOver(sender, e);
    }

    private void OnDragOver(object sender, DragEventArgs e)
    {
        _dropHideTimer?.Stop();
        var (kind, path, detail) = InspectDrop(e.Data);
        e.Effects = kind == DropKind.Ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        if (kind == DropKind.None) { DropOverlay.Visibility = Visibility.Collapsed; return; }

        bool ok = kind == DropKind.Ok;
        string accent = ok ? "AccentFillColorDefaultBrush" : "SystemFillColorCriticalBrush";
        DropFrame.SetResourceReference(Border.BorderBrushProperty, accent);
        DropIcon.SetResourceReference(TextBlock.ForegroundProperty, accent);
        DropIcon.Text = ok ? IcoDrop : IcoBlocked;
        (DropTitle.Text, DropDetail.Text) = kind switch
        {
            DropKind.Ok => ($"놓으면 {Path.GetFileName(path)} 열기", detail),
            DropKind.Busy => ("업데이트 중 파일 변경 불가", "완료 또는 취소(Esc) 후 다시 놓기"),
            DropKind.NotOut => (".out 파일만 가능", $"놓은 파일: {Path.GetFileName(path)}"),
            DropKind.NoOutInFolder => ("폴더에 .out 없음", "CCS 프로젝트 폴더나 .out 파일을 놓기"),
            DropKind.Virtual => ("폴더에 먼저 저장 필요", "메일 첨부나 압축 파일에서 바로 열기 불가"),
            _ => ("파일 크기 초과", $"{Path.GetFileName(path)}: 64 MB 초과"),
        };
        DropOverlay.Visibility = Visibility.Visible;
    }

    private void OnDragLeave(object sender, DragEventArgs e)
    {
        // 자식 요소 사이를 지날 때도 Leave→Enter가 연달아 오므로 잠깐 기다렸다가 닫는다.
        // (창 밖으로 나가거나 Esc로 끌기를 그만두면 Over가 다시 오지 않아 닫힌다.)
        _dropHideTimer ??= NewTimer(150, () => { DropOverlay.Visibility = Visibility.Collapsed; _dropData = null; });
        _dropHideTimer.Stop();
        _dropHideTimer.Start();
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        _dropHideTimer?.Stop();
        DropOverlay.Visibility = Visibility.Collapsed;
        var (kind, path, _) = InspectDrop(e.Data);
        _dropData = null;
        e.Effects = kind == DropKind.Ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        if (kind != DropKind.Ok || path == null) return;
        // 끌기를 시작한 탐색기가 기다리지 않도록 드롭 처리를 끝낸 뒤 연다
        Dispatcher.BeginInvoke(() =>
        {
            Activate();
            LoadImage(path, quiet: false);
        }, DispatcherPriority.Background);
    }

    // ───────────── 최근 파일 ─────────────

    private List<string> RecentPaths() =>
        _settings.Get("Recent", "").Split('|', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => string.Equals(Path.GetExtension(p), FirmwareExt, StringComparison.OrdinalIgnoreCase)).ToList();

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

    /// <summary>왼쪽 패널에는 지금 파일을 뺀 최근 3개 (펌웨어 폴더를 정했으면 폴더 목록이 대신함), 파일 메뉴에는 전부</summary>
    private void RefreshRecent()
    {
        string current = _image?.Path ?? "";
        var items = RecentPaths().Select(p => new RecentItem(p)).ToList();
        var others = items.Where(r => !string.Equals(r.Path, current, StringComparison.OrdinalIgnoreCase)).Take(3).ToList();
        RecentList.ItemsSource = others;
        if (others.Count > 0) _ = FillRecentTimesAsync(others);
        RecentPanel.Visibility = others.Count == 0 || FirmwareDir.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        MarkCurrentInFolder();

        RecentMenu.Items.Clear();
        foreach (RecentItem r in items)
        {
            // 메뉴 글자에서 _ 하나는 바로 가기 표시라 사라짐: 파일 이름의 _는 두 번 써야 보임
            var mi = new MenuItem { Header = r.Name.Replace("_", "__"), Tag = r.Path, ToolTip = r.Path };
            mi.Click += OnRecentClick;
            RecentMenu.Items.Add(mi);
        }
        RecentMenu.IsEnabled = items.Count > 0 && !_running;
    }

    /// <summary>최근 파일 옆의 날짜는 화면 스레드 밖에서 읽어 채움 (끊긴 네트워크 드라이브의 파일이 화면을 멈추지 않게)</summary>
    private async Task FillRecentTimesAsync(List<RecentItem> shown)
    {
        List<RecentItem> filled = await Task.Run(() => shown.Select(r => r with { When = RecentItem.Stamp(r.Path) }).ToList());
        if (ReferenceEquals(RecentList.ItemsSource, shown)) RecentList.ItemsSource = filled;
    }

    // ───────────── COM 포트 ─────────────

    private string? SelectedPort => (PortBox.SelectedItem as PortInfo)?.Name;

    private void OnRefreshPorts(object sender, RoutedEventArgs e)
    {
        if (!_running) _ = RefreshPortsAsync(SelectedPort ?? "", preferNew: false, manual: true);
    }

    private void OnRefreshPortsKey(object sender, ExecutedRoutedEventArgs e) => OnRefreshPorts(sender, e);

    /// <summary>
    /// 포트 목록을 다시 읽는다 (WMI 장치 이름 포함, UI 스레드 밖).
    /// preferNew: USB를 새로 꽂았을 때 새로 생긴 포트를 고른다
    /// </summary>
    private async Task RefreshPortsAsync(string select, bool preferNew, bool manual = false)
    {
        var before = (PortBox.ItemsSource as IEnumerable<PortInfo>)?.Select(p => p.Name).ToHashSet() ?? [];
        if (!_portsLoaded && select.Length > 0)
        {
            // 켤 때: 지난번에 쓰던 포트가 그대로 있으면 장치 설명(WMI, PC에 따라 느림)을 기다리지 않고 이름만으로 먼저 고름.
            // 쓰던 포트가 없으면 어느 것이 USB 변환기인지 설명으로 골라야 하므로 아래에서 기다림
            string[] names = await Task.Run(PortInfo.Names);
            if (!_running && !_portsLoaded && PortBox.ItemsSource == null && names.Contains(select))
            {
                var quick = names.Select(n => new PortInfo(n, n == PortInfo.DemoPort ? PortInfo.DemoDescription : "")).ToList();
                _portsLoaded = true;
                _loading = true;
                PortBox.ItemsSource = quick;
                PortBox.SelectedItem = quick.First(p => p.Name == select);
                _loading = false;
                before = names.ToHashSet();
                SetIdle();
            }
        }
        bool first = !_portsLoaded;
        IReadOnlyList<PortInfo> ports = await Task.Run(() => PortInfo.Enumerate());
        if (_running) { _portRefreshPending = true; return; }
        _portsLoaded = true;
        string? was = SelectedPort;

        // 쓰던 포트(USB 변환기)가 사라지면 다른 포트를 대신 고르지 않음: 엉뚱한 포트에서 60초를 기다리지 않게
        if (select.Length > 0 && before.Contains(select) && ports.All(p => p.Name != select))
        {
            _lostPort = select;
            AddLog(LogLevel.Warn, $"{select} 분리됨");
        }
        PortInfo? pick = null;
        if (preferNew && (before.Count > 0 || _lostPort != null)) pick = ports.FirstOrDefault(p => !before.Contains(p.Name));
        pick ??= ports.FirstOrDefault(p => p.Name == (_lostPort ?? select));
        if (_lostPort == null)
            pick ??= ports.FirstOrDefault(p => p.LooksUsbSerial) ?? ports.FirstOrDefault();
        if (pick != null) _lostPort = null;
        _loading = true;
        PortBox.ItemsSource = ports;
        PortBox.SelectedItem = pick;
        _loading = false;
        ShowLatency();
        if (preferNew && pick != null && !before.Contains(pick.Name)) ShowToast($"{pick.Display} 감지됨");
        else if (manual) ShowToast(ports.Count > 0 ? $"포트 {ports.Count}개 찾음" : "포트 없음");
        bool changed = SelectedPort != was;
        // 마우스나 USB 메모리만 꽂아도 여기로 옴. 결과 화면(다시 시도 안내, 장치에 펌웨어 없음 등)을 지우지 않고 연결 막대만 바꿈
        if (_resumePort != null)
        {
            ShowPortState();
            SetIdleControls();
            // 다른 USB 자리에 꽂으면 번호가 바뀜: 새로 생긴 USB 시리얼 포트도 같은 변환기로 봄
            if (_autoNext && preferNew && pick != null && (pick.Name == _resumePort || (!before.Contains(pick.Name) && pick.LooksUsbSerial)))
            {
                AddLog(LogLevel.Info, $"{pick.Name} 다시 연결, 연속 작업 재개");
                StartUpdate(auto: true, _rewrite);
            }
        }
        else if (first || (changed && !_lastOk && !_lastFailed)) SetIdle();
        else
        {
            if (changed) _idleGen++;        // 다음 장치 대기 3초를 세는 중이면 멈춤: 다른 포트로 이어 가지 않게
            ShowPortState();
            if (changed || !_countdown) SetIdleControls();
        }
    }

    private void OnPortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (SelectedPort is string p)
        {
            _lostPort = null;
            _settings.Set("Port", p);
            _settings.Save();
        }
        ShowLatency();
        SetIdle();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // USB-시리얼을 꽂거나 빼면 포트 목록을 자동으로 다시 읽음
        if (PresentationSource.FromVisual(this) is HwndSource src) src.AddHook(WndProc);
        RestorePlacement();
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_DEVICECHANGE = 0x0219, DBT_DEVNODES_CHANGED = 0x0007, DBT_DEVICEARRIVAL = 0x8000, DBT_DEVICEREMOVECOMPLETE = 0x8004;
        if (msg == WM_DEVICECHANGE && (int)wParam is DBT_DEVNODES_CHANGED or DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE)
        {
            _portTimer ??= NewTimer(700, () =>
            {
                if (_running) _portRefreshPending = true;
                else _ = RefreshPortsAsync(SelectedPort ?? "", preferNew: true);
            });
            _portTimer.Stop();
            _portTimer.Start();
        }
        return IntPtr.Zero;
    }

    // ───────────── 설정 메뉴 ─────────────

    private void OnBaudMenu(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { Tag: string t } && int.TryParse(t, out int b))
        {
            _baud = b;
            _settings.Set("Baud", b);
            _settings.Save();
        }
        SyncMenus();
        SetIdle();
    }

    private void OnSoundMenu(object sender, RoutedEventArgs e)
    {
        _sound = SoundMenu.IsChecked;
        _settings.Set("Sound", _sound);
        _settings.Save();
        if (_sound) PlayTone(ok: true);     // 켜면 바로 들려줌
    }

    private void OnRunMode(object sender, RoutedEventArgs e) => SetAutoNext(ChainRadio.IsChecked == true);

    /// <summary>한 대씩 · 연속 작업 (시작 버튼 옆). 결과 화면은 그대로 둠</summary>
    private void SetAutoNext(bool on)
    {
        _autoNext = on;
        _settings.Set("AutoNext", _autoNext);
        _settings.Save();
        if (!on && _resumePort != null) SetIdle();
        SyncMenus();
    }

    private void OnThemeMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string t }) return;
        _settings.Set("Theme", t);
        _settings.Save();
        ApplyTheme(t);
        SyncMenus();
    }

    private static void ApplyTheme(string t)
    {
        Application.Current.ThemeMode = t switch { "Light" => ThemeMode.Light, "Dark" => ThemeMode.Dark, _ => ThemeMode.System };
        App.ThemeName = t;
        // 열려 있는 창의 제목 표시줄도 같은 테마로 (실행 중 전환 시 제목 표시줄만 밝게 남지 않게)
        foreach (Window w in Application.Current.Windows) App.ApplyTitleBar(w);
    }

    /// <summary>시작 버튼 옆 자동 적용 안내: 실제로 쓰는 동안 '적용 중', 성공하면 '적용 완료' (시작 전, 실패, 취소는 없음)</summary>
    private void SetStartNote(string text)
    {
        StartNote.Text = text;
        StartNote.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SyncMenus()
    {
        Baud115.IsChecked = _baud == 115200;
        Baud230.IsChecked = _baud == 230400;
        Baud460.IsChecked = _baud == 460800;
        Baud625.IsChecked = _baud == 625000;
        BaudMenu.IsEnabled = AdvancedMenu.IsEnabled = FolderMenu.IsEnabled = !_running;
        ChainRadio.IsChecked = _autoNext;
        SingleRadio.IsChecked = !_autoNext;
        ParamAfterCheck.IsChecked = _paramAfter;
        ParametersMenu.IsEnabled = ParametersButton.IsEnabled = PresetLink.IsEnabled = !_running;
        PresetLinkText.Text = _preset.Values.Count > 0 ? PresetSummary(3) : "적용할 값 설정…";
        PresetLink.ToolTip = _preset.Values.Count > 0 ? $"{string.Join("\n", _preset.Texts)}\n\n클릭해서 변경" : null;
        string theme = _settings.Get("Theme", "System");
        ThemeSystem.IsChecked = theme == "System";
        ThemeLight.IsChecked = theme == "Light";
        ThemeDark.IsChecked = theme == "Dark";
        SoundMenu.IsChecked = _sound;
        RecentMenu.IsEnabled = RecentMenu.Items.Count > 0 && !_running;
        CommandManager.InvalidateRequerySuggested();
    }

    /// <summary>거의 안 바꾸는 값: 크리스탈 · ROM 보율 · 섹터</summary>
    private void OnAdvanced(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        var w = new Window
        {
            Owner = this, Title = "고급 설정", Width = 400, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false, FontFamily = FontFamily, FontSize = 14,
            UseLayoutRounding = true,
        };
        var root = new StackPanel { Margin = new Thickness(24) };
        Label Lbl(string t, UIElement target) => new() { Content = t, Target = target, FontSize = 12, Padding = new Thickness(0), Margin = new Thickness(0, 0, 0, 4) };

        var osc = new TextBox { Text = _oscMHz.ToString(CultureInfo.InvariantCulture), MinHeight = 40, Margin = new Thickness(0, 0, 0, 12) };
        root.Children.Add(Lbl("크리스탈 주파수 (_MHz)", osc));
        root.Children.Add(osc);
        var rom = new ComboBox { MinHeight = 40, Margin = new Thickness(0, 0, 0, 12) };
        foreach (int b in RomBaudChoices) rom.Items.Add(new ComboBoxItem { Content = $"{b:N0} bps", Tag = b });
        rom.SelectedItem = rom.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (int)i.Tag == _romBaud) ?? rom.Items[1];
        root.Children.Add(Lbl("_ROM 부트 통신 속도 (bps)", rom));
        root.Children.Add(rom);
        var erase = new CheckBox { Content = "펌웨어 미사용 섹터도 지우기(_E)", IsChecked = _eraseAll, Margin = new Thickness(0, 0, 0, 8) };
        root.Children.Add(erase);
        var together = new CheckBox
        {
            Content = "섹터 한 번에 지우기, 시험용(_T)", IsChecked = _eraseTogether, Margin = new Thickness(0, 0, 0, 8),
            ToolTip = "지울 섹터를 명령 하나로 지움, 지우는 동안 섹터별 진행 표시 없음\n걸린 시간은 상세 로그의 구간별 시간에서 확인",
        };
        root.Children.Add(together);
        var loaderFolder = new Button { Content = "로더 폴더 열기", MinHeight = 40, Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 4, 0, 8), ToolTip = "시험용 외부 로더 폴더" };
        loaderFolder.Click += (_, _) => OpenFolder(Loaders.FolderPath);
        root.Children.Add(loaderFolder);
        var err = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        err.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
        root.Children.Add(err);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var save = new Button { Content = "저장", MinHeight = 40, Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        save.SetResourceReference(StyleProperty, "AccentButtonStyle");
        var cancel = new Button { Content = "취소", MinHeight = 40, Padding = new Thickness(16, 8, 16, 8), IsCancel = true };
        bool OscValid(out double v) =>
            double.TryParse(osc.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v >= 5 && v <= 35;
        osc.TextChanged += (_, _) =>
        {
            bool ok = OscValid(out _);
            save.IsEnabled = ok;
            err.Text = ok ? "" : "크리스탈 주파수는 5~35 MHz";
        };
        save.Click += (_, _) =>
        {
            if (!OscValid(out double v))
            {
                err.Text = "크리스탈 주파수는 5~35 MHz";
                osc.Focus();
                return;
            }
            _oscMHz = v;
            // 다른 값을 골랐을 때만 저장: 고른 적 없는 PC는 다음 버전의 기본값을 따름. 직접 고르면 자동으로 낮춘 상태도 풂
            if (rom.SelectedItem is ComboBoxItem { Tag: int rb } && rb != _romBaud)
            {
                _romBaud = rb;
                _romSlow = false;
                _settings.Set("RomBaud", _romBaud);
            }
            _eraseAll = erase.IsChecked == true;
            _eraseTogether = together.IsChecked == true;
            _settings.Set("OscMHz", _oscMHz);
            _settings.Set("EraseAll", _eraseAll);
            _settings.Set("EraseTogether", _eraseTogether);
            _settings.Save();
            w.Close();
        };
        cancel.Click += (_, _) => w.Close();
        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        root.Children.Add(buttons);
        w.Content = root;
        w.Loaded += (_, _) => osc.Focus();
        w.ShowDialog();
        SetIdle();
    }

    private UpdateOptions Options() => new()
    {
        TargetBaud = _baud,
        RomBaud = RomBaudNow(),
        RomEchoWindow = _romStepwise ? 1 : 32,
        OscMHz = _oscMHz,
        EraseAll = _eraseAll,
        EraseTogether = _eraseTogether,
        WaitDeviceSeconds = _autoNext ? null : 60,
    };

    /// <summary>
    /// 이번에 쓸 ROM 부트 통신 속도. 38,400은 크리스탈에 따라 ROM의 자동 보율 오차가 커지므로(16 MHz는 7%) 그런 보드는 계산으로 미리 19,200,
    /// 38,400에서 ROM 부트 단계가 실패한 적이 있으면 19,200
    /// </summary>
    private int RomBaudNow()
    {
        if (_romBaud <= SlowRomBaud) return _romBaud;
        return _romSlow || Math.Abs(F2808.RomBaudErrorPct(_oscMHz, _romBaud)) > 2.5 ? SlowRomBaud : _romBaud;
    }

    /// <summary>
    /// ROM 부트 단계(응답은 있는데 맞지 않음, 1단 로더 전송 실패)에서 실패했을 때 다음 시도를 더 안전하게:
    /// 38,400이었으면 먼저 19,200으로, 이미 19,200 이하면 1단 로더를 한 바이트씩 확인
    /// </summary>
    private void LowerRomAfterFailure(Exception ex, UpdateOptions opt)
    {
        UpdateStage? stage = _session?.Stage;
        bool wrongAnswer = stage == UpdateStage.WaitDevice && ex is LinkException { NoResponse: false };
        if (stage != UpdateStage.LoadStage1 && !wrongAnswer) return;
        if (opt.RomBaud > SlowRomBaud && !_romSlow)
        {
            _romSlow = true;
            AddLog(LogLevel.Warn, $"ROM 부트 {opt.RomBaud:N0} bps에서 실패, 다음 시도부터 {SlowRomBaud:N0} bps");
        }
        else if (stage == UpdateStage.LoadStage1 && !_romStepwise)
        {
            _romStepwise = true;
            AddLog(LogLevel.Warn, "다음 시도부터 1단 로더를 한 바이트씩 확인하며 전송");
        }
    }

    /// <summary>낮춘 속도로 ROM 부트를 통과함: 이 보드나 케이블은 38,400이 안 되는 것이므로 설정에 저장해 다음에 켤 때 다시 실패하지 않게</summary>
    private void KeepLoweredRomBaud()
    {
        if (!_romSlow || _romBaud <= SlowRomBaud || _session?.LoadedFromRom != true) return;
        _romBaud = SlowRomBaud;
        _settings.Set("RomBaud", _romBaud);
        AddLog(LogLevel.Warn, $"ROM 부트 {SlowRomBaud:N0} bps로 연결됨, 설정에 저장 (고급 설정에서 변경 가능)");
    }

    private void OnExit(object sender, RoutedEventArgs e) => Close();

    private void OnOpenLogFolder(object sender, RoutedEventArgs e) => OpenFolder(AppLog.Folder);

    private void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            AddLog(LogLevel.Error, $"폴더 열기 실패: {path}: {ex.Message}");
            ShowToast($"폴더 열기 실패: {path}");
        }
    }

    // ───────────── 시작 · 취소 ─────────────

    private void OnStartKey(object sender, ExecutedRoutedEventArgs e)
    {
        if (_running) return;
        if (_image == null) OpenFileDialogAndLoad();
        else if (StartButton.IsEnabled) StartNow();
    }

    /// <summary>펌웨어 처음부터 다시 쓰기 (Ctrl+F5)</summary>
    public static readonly RoutedUICommand RewriteCommand = new();

    private void OnCanRewrite(object sender, CanExecuteRoutedEventArgs e) => e.CanExecute = !_running && _image != null && StartButton.IsEnabled;

    /// <summary>
    /// 이번 작업만 장치 내용이 같아도 전부 지우고 다시 씀. 켜 두는 설정으로 만들지 않음: 플래시는 지울 수 있는 횟수가 정해져 있음
    /// </summary>
    private void OnRewrite(object sender, ExecutedRoutedEventArgs e)
    {
        if (_running || _image == null || !StartButton.IsEnabled) return;
        bool auto = _countdown;
        _countdownStop = true;
        StartUpdate(auto, rewrite: true);
    }

    private void OnCancelKey(object sender, ExecutedRoutedEventArgs e)
    {
        if (_running) RequestCancel();
        else if (_countdown) StopCountdown();
        else if (_resumePort != null)
        {
            SetIdle();
            ShowToast("연속 작업 정지");
        }
    }

    /// <summary>시작: 다음 장치 대기 3초를 세는 중이면 기다리지 않고 바로 연속 작업으로</summary>
    private void StartNow()
    {
        if (_countdown)
        {
            _countdownStop = true;
            StartUpdate(auto: true, _rewrite);
        }
        else StartUpdate(auto: _resumePort != null, (_lastFailed || _resumePort != null) && _rewrite);
    }

    private void StopCountdown()
    {
        _countdownStop = true;
        _countdown = false;
        SetIdleControls();
        ShowToast("연속 작업 정지");
    }

    private void OnStartStop(object sender, RoutedEventArgs e)
    {
        // 시작 버튼이 같은 자리에서 '취소'로 바뀌므로, 바뀐 직후의 두 번째 클릭(더블클릭)은 무시
        if ((DateTime.UtcNow - _buttonChangedAt).TotalMilliseconds < 500) return;
        if (_running) RequestCancel();
        else if (_image == null) OpenFileDialogAndLoad();
        else StartNow();
    }

    /// <summary>로더를 읽고 설정을 확인. 장치를 기다리기 전에 드러나는 문제는 화면에 알리고 null</summary>
    private LoaderSet? PrepareLoaders(FirmwareImage? image, UpdateOptions opt)
    {
        LoaderSet loaders;
        try
        {
            // exe 옆 loaders 폴더(외부 로더)는 장치에서 실행되는 코드라 프로그램을 켤 때마다 한 번 확인
            if (Loaders.ExternalPresent && _useExternalLoaders == null)
                _useExternalLoaders = ConfirmDialog.Show(this, "외부 로더 사용 확인",
                    $"loaders 폴더에 외부 로더 있음\n{Loaders.FolderPath}\n\n시험할 때만 외부 로더 사용",
                    "외부 로더 사용", "내장 로더 사용");
            loaders = Loaders.Load(_useExternalLoaders == true);
            if (Loaders.IsExternal(loaders)) AddLog(LogLevel.Warn, $"외부 로더 사용: {loaders.Source}");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            AddLog(LogLevel.Error, $"로더 읽기 실패: {ex.Message}");
            ShowNotice("로더 읽기 실패", "로더 파일 없음 또는 손상",
                "프로그램 다시 받기, 외부 로더 사용 중이면 loaders 폴더 비우기");
            return null;
        }

        // 설정 · 로더 문제는 장치를 기다리기 전에 알림
        try
        {
            new UpdateSession(new NullLink(), loaders, image, opt).CheckSetup();
        }
        catch (InvalidOperationException ex)
        {
            AddLog(LogLevel.Error, ex.Message);
            ShowNotice("크리스탈 주파수 설정 확인", $"{opt.OscMHz:0.###} MHz에서 115,200 bps 통신 불가",
                "설정 › 고급 설정에서 보드와 같은 주파수 입력");
            return null;
        }
        catch (InvalidDataException ex)
        {
            AddLog(LogLevel.Error, ex.Message);
            ShowNotice("로더 버전 불일치", "로더 파일에 설정 블록 없음",
                "프로그램 다시 받기, 외부 로더 사용 중이면 loaders 폴더 비우기");
            return null;
        }
        return loaders;
    }

    /// <param name="rewrite">장치 내용이 같아도 전부 지우고 다시 씀</param>
    private async void StartUpdate(bool auto, bool rewrite)
    {
        if (_running) return;
        if (!EnsureImageCurrent() || _image == null || !_imageOk)
        {
            if (auto) ChainStopped("펌웨어 파일 확인 필요");
            return;
        }
        // 자동으로 이어진 연속 작업은 다음 장치를 기다림: 아직 꽂혀 있는 직전 장치의 커널에 붙지 않게
        UpdateOptions opt = Options() with { ReuseKernel = !auto, RewriteAll = rewrite };
        if (SelectedPort is not string port)
        {
            if (auto) PauseChain(_lostPort ?? "");
            else ShowNotice("COM 포트 없음", "USB-시리얼 변환기 연결", "");
            return;
        }

        if (PrepareLoaders(_image, opt) is not LoaderSet loaders)
        {
            if (auto) ChainStopped("로더 확인 필요");
            return;
        }

        FirmwareImage image = _image;
        ParamPreset? preset = _paramAfter ? _preset : null;
        _autoRun = auto;
        _rewrite = rewrite;
        // 새 묶음을 시작할 때만 0부터: 실패 후 다시 시도는 이어서 셈
        if (!auto && !_lastFailed || _chainCrc != image.Crc32)
        {
            _chainCount = 0;
            _chainSeen.Clear();
            _chainCrc = image.Crc32;
        }
        _resumePort = null;
        _interrupted = null;
        _waitSeconds = opt.WaitDeviceSeconds;
        _liveBaud = opt.RomBaud;
        _holdTimer?.Stop();
        _session = null;
        _cts = new CancellationTokenSource();
        _running = true;
        SetStartNote("");
        KeepAwake(true);
        _lastFailed = false;
        _lastOk = false;
        foreach (StepItem s in _steps) s.Reset();
        SetRunningUi();
        AgvText.Text = "–";
        AgvText.ClearValue(TextBlock.ForegroundProperty);
        SetState(IcoSync, $"{port} 여는 중", "", null);
        ShowPortState();
        SetDeviceLink(DeviceLink.Waiting);
        AddLog(LogLevel.Info, $"시작{(rewrite ? " (처음부터 다시 쓰기)" : "")}: {port}, 파일 {Path.GetFileName(image.Path)} (CRC32 0x{image.Crc32:X8}), 목표 {opt.TargetBaud} bps, ROM 부트 {opt.RomBaud} bps, 크리스탈 {opt.OscMHz} MHz, 로더 {loaders.Source}");
        LogAdapter(port);

        DateTime? fileTime = File.Exists(image.Path) ? File.GetLastWriteTime(image.Path) : null;
        var progress = new Progress<UpdateProgress>(OnProgress);
        void Log(LogLevel l, string m) => Dispatcher.InvokeAsync(() => AddLog(l, m));
        CancellationToken ct = _cts.Token;
        bool opened = false;
        bool chainNext = false;
        bool fileChanged = false;
        var stamp = _imageStamp;
        RunMarker? marker = null;       // 지우기부터 끝날 때까지: 도중에 PC가 꺼지면 다음 실행 때 안내
        ISerialLink? link = null;       // 파라미터 적용이 이어서 쓰므로 끝날 때 닫음
        var sw = Stopwatch.StartNew();
        double Waited() => (_session?.ExcludedWait ?? TimeSpan.Zero).TotalSeconds;
        double WorkSeconds() => (sw.Elapsed - (_session?.ExcludedWait ?? TimeSpan.Zero)).TotalSeconds;
        try
        {
            UpdateResult r = await Task.Run(() =>
            {
                link = OpenLink(port, loaders, opt);
                opened = true;
                var session = new UpdateSession(link, loaders, image, opt, progress, Log);
                _session = session;
                session.AgvRead += a => Dispatcher.InvokeAsync(() => ShowAgv(a));
                // 지우기 전(장치는 아직 그대로) 대상 확인: 화면 스레드에서 묻고 답을 기다림
                session.ConfirmTarget = agv =>
                {
                    // 기다리는 동안 다시 빌드했으면 읽어 둔 이전 내용을 쓰지 않음 (확인 창이 떠 있는 동안 바뀐 것까지)
                    bool Changed() => fileChanged = image.ChangedOnDisk(stamp);
                    return !Changed() && Dispatcher.Invoke(() => ConfirmTarget(agv, image)) && !Changed();
                };
                session.BeforeErase = () => marker = AppLog.BeginRun(port, image.Path, image.Crc32, session.CurrentBaud, session.Agv, fileTime);
                UpdateResult done = session.Run(ct);
                marker?.Dispose();
                return done;
            });
            KeepLoweredRomBaud();
            bool paramOk = true;
            AgvIdentity? device = r.Agv;
            string paramNote = "", paramLog = "";
            bool paramSkipped = false;      // 대상 TYPE이 달라 적용하지 않음: 소리로도 알림
            if (preset != null)
            {
                foreach (StepItem s in _steps) s.Complete();
                SetState(IcoSync, "업데이트 완료, 파라미터 적용 중", "전원 끄지 말 것, 케이블 빼지 말 것", null);
                SetStartNote($"파라미터 {preset.Values.Count}개 적용 중");
                (paramOk, AgvIdentity? edited, paramNote, paramLog) = await ApplyPreset(_session!.Parameters(), preset);
                SetStartNote(paramOk && !paramLog.StartsWith(Csv.ParamsSkipped, StringComparison.Ordinal) ? $"파라미터 {preset.Values.Count}개 적용 완료" : "");
                paramSkipped = paramLog.StartsWith(Csv.ParamsSkipped, StringComparison.Ordinal) && edited is not { Initial: true };
                device = edited ?? device;
            }
            _settings.Set("LastResult", $"{(paramOk ? "ok" : "fail")}|{r.Elapsed.TotalSeconds:0.0}|{DateTime.Now:MM-dd HH:mm}");
            string sectors = r.ErasedSectors is { Count: > 0 } es ? $"{(rewrite ? "rewrite, " : "")}erased {string.Join("", es)}" : "unchanged";
            AddResult(AppLog.History(port, image.Path, image.Crc32, paramOk ? "ok" : "fail", r.Elapsed.TotalSeconds, Waited(), r.Baud,
                (r.BaudFellBack ? $"fallback from {r.RequestedBaud}; " : "") + sectors + (paramLog.Length > 0 ? $"; {(paramOk ? "" : Csv.ParamsFailed)}{paramLog}" : ""), device, fileTime));
            string fell = r.BaudFellBack
                ? $"\n{r.RequestedBaud:N0} bps 실패, {r.Baud:N0} bps로 진행"
                : "";
            string agv = AgvSummary(device);
            M1Label.Text = "소요 시간";
            if (!paramOk)
            {
                _rewrite = false;       // 펌웨어는 이미 다시 썼음
                // 값이 다른 장치가 섞이지 않게 연속 작업도 여기서 멈춤. 다시 시도하면 같은 펌웨어는 건너뛰고 파라미터만 다시 적용
                ShowResult(false, "업데이트 완료, 파라미터 적용 실패",
                    $"{agv}\n{paramNote}\n케이블과 전원 유지, 다시 시도 (F5) 또는 파라미터 읽기(Ctrl+E)로 확인");
                M1.Text = $"{r.Elapsed.TotalSeconds:0.0}초";
                Notify(ok: false);
            }
            else
            {
                // 큰 제목에는 지금 할 일을, 소요 시간은 지표 칸에. CRC · 보율 · 재전송은 상세 로그에
                ShowResult(true, r.Unchanged ? "이미 같은 펌웨어, 케이블 빼고 전원 다시 켜기" : "완료, 케이블 빼고 전원 다시 켜기",
                    $"{agv}{(rewrite ? "\n모든 섹터 지우고 처음부터 다시 쓰기 완료" : "")}{fell}{(paramNote.Length > 0 ? "\n" + paramNote : "")}" +
                    (r.Unchanged ? "\n다시 쓰기: 장치 › 펌웨어 처음부터 다시 쓰기(Ctrl+F5)" : ""));
                M1.Text = $"{r.Elapsed.TotalSeconds:0.0}초";
                _lastOk = true;
                if (device is not { Initial: false } a || _chainSeen.Add((a.Type, a.Id))) _chainCount++;
                _prevDone = agv;
                _prevParams = paramNote;
                Notify(ok: !paramSkipped);
                chainNext = _autoNext;
            }
        }
        catch (OperationCanceledException)
        {
            if (fileChanged)
            {
                AddLog(LogLevel.Warn, "펌웨어 파일 변경됨, 지우기 전에 중단");
            }
            else if (auto && _session is not { Stage: > UpdateStage.WaitDevice })
            {
                // 연속 작업은 다음 장치를 제한 없이 기다리므로 여기서 멈추는 것이 정상 종료: 취소 기록을 남기지 않음
                AddLog(LogLevel.Info, "다음 장치 대기 종료");
                ShowWaitEnded();
            }
            else
            {
                bool touched = _session?.FlashTouched == true;
                AddLog(LogLevel.Warn, _closeAfterRun ? "창 닫기로 중단" : "사용자 취소");
                AddResult(AppLog.History(port, image.Path, image.Crc32, "cancel", WorkSeconds(), Waited(), _session?.CurrentBaud ?? 0, touched ? Csv.FlashErased : "", _session?.Agv, fileTime));
                ShowResult(false, touched ? "취소됨, 장치에 펌웨어 없음" : "취소됨, 장치 변경 없음", touched
                    ? "다시 시도 (F5)"
                    : "");
            }
        }
        catch (Exception ex) when (ex is LinkException or DeviceException or InvalidOperationException or InvalidDataException
                                       or IOException or UnauthorizedAccessException or TimeoutException or ArgumentException)
        {
            bool touched = _session?.FlashTouched == true;
            LowerRomAfterFailure(ex, opt);
            // 다음 장치 대기 중 변환기 분리(또는 막 빠져 열리지 않음): 실패가 아니라 멈춤. 응답이 있었던 경우(부트 모드 아님 등)는 숨기지 않고 실패로 알림
            bool lostPort = auto && ex is IOException && (!opened || _session?.Stage == UpdateStage.WaitDevice);
            AddLog(lostPort ? LogLevel.Warn : LogLevel.Error, ex is LinkException { Detail: string d } ? $"{ex.Message} ({d})" : ex.Message);
            if (lostPort)
            {
                PauseChain(port);
            }
            else
            {
                ShowLinkFailure(ex, opened);
                var (what, fix) = Explain(ex, port, opened, touched);
                AddResult(AppLog.History(port, image.Path, image.Crc32, "fail", WorkSeconds(), Waited(), _session?.CurrentBaud ?? 0,
                               $"{(touched ? Csv.FlashErased + "; " : "")}{_session?.Stage}: {ex.Message}", _session?.Agv, fileTime));
                _settings.Set("LastResult", $"fail|0|{DateTime.Now:MM-dd HH:mm}");
                string stage = _session != null ? StageName(_session.Stage) : "포트 열기";
                ShowResult(false, touched ? $"{stage} 실패, 장치에 펌웨어 없음" : $"{stage} 실패, 장치 변경 없음", $"{what}\n{fix}");
                if (ex is LinkException { HoldPowerSeconds: > 0 } hold)
                    StartHoldCountdown(hold.HoldPowerSeconds, $"{stage} 실패, 장치에 펌웨어 없음", what);
                Notify(ok: false);
            }
        }
        finally
        {
            marker?.Dispose();
            await CloseLink(link);
            _running = false;
            if (!chainNext) KeepAwake(false);
            _cts?.Dispose();
            _cts = null;
            _settings.Save();
            EndDeviceLink();
            SetIdleControls();
            UpdateMetricsIdleSide();
            UpdateStatusBar();
            if (_holdTimer?.IsEnabled == true) OnHoldTick(null, EventArgs.Empty);
            if (_portRefreshPending)
            {
                _portRefreshPending = false;
                _ = RefreshPortsAsync(SelectedPort ?? "", preferNew: false);
            }
            StartButton.Focus();
        }

        if (_closeAfterRun)
        {
            // 작업 중 창 닫기: 기록을 남긴 뒤에 닫음
            _ = Dispatcher.BeginInvoke(Close);
            return;
        }
        if (fileChanged)
        {
            uint before = image.Crc32;
            if (LoadImage(image.Path, quiet: false))
                ShowNotice("펌웨어 파일 변경됨, 장치 변경 없음", $"{Path.GetFileName(image.Path)}\nCRC32 0x{before:X8} → 0x{_image!.Crc32:X8}",
                    "변경된 파일 확인, 장치 전원 껐다 켜고 다시 시작(F5)");
            Notify(ok: false);
            return;
        }
        if (chainNext) await WaitNextDevice();
    }

    /// <summary>연속 작업이 시작 전 문제로 멈춤: 이유는 이미 화면에 있음. 기사가 장치를 보고 있어도 알게 소리로</summary>
    private void ChainStopped(string why)
    {
        AddLog(LogLevel.Warn, $"연속 작업 정지: {why}");
        Notify(ok: false);
    }

    /// <summary>연속 작업 중 USB 변환기 분리: 소리와 이유를 알리고, 다시 연결하면 RefreshPortsAsync가 이어서 시작</summary>
    private void PauseChain(string port)
    {
        ShowWaitEnded();
        _resumePort = port;
        SetState(IcoWarn, "연속 작업 정지, USB 변환기 분리됨",
            $"{(port.Length > 0 ? port + " " : "")}변환기 다시 연결 시 다음 장치 대기 재개, Esc로 정지",
            "SystemFillColorCautionBrush", PrevNote(), tint: true);
        ChainStopped("USB 변환기 분리됨");
    }

    /// <summary>연속 작업 화면 아래의 옅은 한 줄: 직전 장치와 거기서 바뀐 파라미터. 직전 장치가 없으면 빈 값</summary>
    private string PrevNote() =>
        _prevDone.Length == 0 ? "" : $"직전 장치 성공: {_prevDone}{(_prevParams.Length > 0 ? ", " + _prevParams : "")}";

    /// <summary>연속 작업에서 '응답 없으면' 안내를 보이기까지의 시간: 장치를 바꾸는 동안에는 응답이 없는 것이 정상</summary>
    private const int ChainHintSeconds = 20;

    // ───────────── USB 변환기 지연 시간 (FTDI) ─────────────

    /// <summary>이보다 크면 줄이는 방법을 안내 (FTDI 기본값은 16 ms)</summary>
    private const int LatencyNoticeMs = 4;

    private int? _latencyMs;

    /// <summary>
    /// 고른 포트가 FTDI 변환기이고 지연 시간이 크면 연결 막대에 링크를 보임. 응답을 하나씩 기다리는 왕복이 약 90번이라
    /// 기본값 16 ms에서는 업데이트 한 번에 최대 1.4초가 더해짐
    /// </summary>
    private void ShowLatency()
    {
        _latencyMs = SelectedPort is string port ? FtdiLatency.Read(port) : null;
        bool notice = _latencyMs > LatencyNoticeMs;
        LatencyLink.Content = notice ? $"지연 {_latencyMs} ms" : null;
        LatencyLink.Visibility = notice ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnLatencyHelp(object sender, RoutedEventArgs e)
    {
        if (SelectedPort is not string port || _latencyMs is not int ms) return;
        bool open = ConfirmDialog.Show(this, "USB 변환기 지연 시간",
            $"{port} FTDI 변환기 지연 시간 {ms} ms\n2 ms로 낮추면 업데이트 약 1초 단축\n\n" +
            $"1. 장치 관리자 › 포트(COM & LPT) › {port} 속성\n" +
            "2. 포트 설정 › 고급 › Latency Timer (msec)를 2로\n" +
            "3. 변환기 다시 꽂기",
            "장치 관리자 열기", "닫기");
        if (!open) return;
        try
        {
            Process.Start(new ProcessStartInfo("devmgmt.msc") { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            ShowToast("장치 관리자 열기 실패");
        }
    }

    /// <summary>상세 로그에 변환기 이름과 지연 시간을 남김: 구간별 시간을 볼 때 어느 변환기였는지 알 수 있게</summary>
    private void LogAdapter(string port)
    {
        string name = (PortBox.SelectedItem as PortInfo)?.Description ?? "";
        int? ms = FtdiLatency.Read(port);
        AddLog(LogLevel.Info, $"변환기: {(name.Length > 0 ? name : "이름 미확인")}{(ms is int v ? $", FTDI 지연 시간 {v} ms" : "")}");
    }

    /// <summary>작업 중(다음 장치 대기 포함) PC가 절전으로 들어가지 않게. 화면은 꺼질 수 있음</summary>
    private static void KeepAwake(bool on) => SetThreadExecutionState(on ? 0x80000001 : 0x80000000);    // ES_CONTINUOUS, ES_SYSTEM_REQUIRED

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    /// <summary>
    /// 지우기 직전 확인 (작업 스레드가 기다림). EEPROM을 못 읽었거나 값을 믿을 수 없으면 물음. 초기 보드이거나 TYPE이 다른 것만으로는 묻지 않음.
    /// 기본 버튼 · Esc는 '중단'(장치 변경 없음)
    /// </summary>
    private bool ConfirmTarget(AgvIdentity? agv, FirmwareImage image)
    {
        if (_cts?.IsCancellationRequested == true) return false;
        int[] known = AppLog.KnownAgvTypes(image.Path);
        string? reason = AgvCheck.Reason(agv, known);
        if (reason == null)
        {
            if (agv is { Initial: true }) AddLog(LogLevel.Info, "대상 확인 생략: 초기 보드");
            if (AgvCheck.TypeChange(agv, known) is string change) AddLog(LogLevel.Info, $"대상 확인 생략: {change}");
            return true;
        }
        // 성공 기록도 TYPE도 없으면 비교할 것이 없으므로, 같은 파일은 프로그램을 켜 둔 동안 한 번만 물음
        string? once = agv == null && known.Length == 0 ? $"{image.Path}|{image.Crc32:X8}" : null;
        if (once != null && _unknownOk.Contains(once)) return true;
        AddLog(LogLevel.Warn, $"대상 확인: {reason}");
        Notify(ok: false);
        bool go = ConfirmDialog.Show(this, "대상 장치 확인",
            $"{reason}\n파일: {Path.GetFileName(image.Path)}\n\n중단 시 장치 변경 없음",
            "이 장치에 쓰기", "중단");
        AddLog(go ? LogLevel.Warn : LogLevel.Info, go ? "대상 확인: 쓰기 선택" : "대상 확인: 중단");
        if (go && once != null) _unknownOk.Add(once);
        return go;
    }

    private static string AgvSummary(AgvIdentity? a) =>
        a == null ? "TYPE, ID 미확인" : a.Initial ? "초기 보드" : $"TYPE {a.Type} · ID {a.Id}";

    /// <summary>
    /// 지우는 중 변환기가 빠졌을 때: 장치가 아직 지우는 중일 수 있으므로 정해진 시간 동안 '전원 끄지 말 것'을 세어 보여 줌.
    /// 변환기를 다시 꽂아 화면이 바뀌어도 이 안내는 남음
    /// </summary>
    private void StartHoldCountdown(int seconds, string title, string what)
    {
        _holdUntil = DateTime.UtcNow.AddSeconds(seconds);
        _holdInfo = (title, what);
        if (_holdTimer == null)
        {
            _holdTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _holdTimer.Tick += OnHoldTick;
        }
        _holdTimer.Start();
        OnHoldTick(null, EventArgs.Empty);
    }

    private void OnHoldTick(object? sender, EventArgs e)
    {
        if (_holdTimer == null) return;
        if (_running) { _holdTimer.Stop(); return; }
        int left = (int)Math.Ceiling((_holdUntil - DateTime.UtcNow).TotalSeconds);
        if (left > 0)
        {
            SetState(IcoWarn, $"장치 전원 끄지 말 것 ({left}초)", $"{_holdInfo.What}\n{left}초 뒤 변환기 다시 꽂기, 장치 전원 껐다 켜기, 다시 시도 (F5)",
                "SystemFillColorCriticalBrush", tint: true);
            return;
        }
        _holdTimer.Stop();
        SetState(IcoError, _holdInfo.Title, "이제 전원 꺼도 됨\n변환기 다시 꽂고, 다시 시도 (F5)",
            "SystemFillColorCriticalBrush", tint: true);
    }

    /// <summary>예외를 현장 문구로: 무엇이 왜 · 무엇을 할지. 원문은 기록에만</summary>
    private static (string What, string Fix) Explain(Exception ex, string port, bool opened, bool touched)
    {
        string retry = touched
            ? "다시 시도 (F5)"
            : "장치 전원 껐다 켜고 다시 시도 (F5)";
        return ex switch
        {
            UnauthorizedAccessException when !opened => ($"{port}: 다른 프로그램에서 사용 중", "SDFlash나 터미널 프로그램 닫고 다시 시도 (F5)"),
            IOException or ArgumentException when !opened => ($"{port} 열기 실패", "USB-시리얼 변환기 다시 꽂고 다시 시도 (F5)"),
            IOException or UnauthorizedAccessException or TimeoutException => ("통신 끊김, 케이블과 USB 변환기 확인", retry),
            LinkException le => (le.Message, le.Fix ?? retry),
            DeviceException { Command: Cmd.Erase or Cmd.Program } de =>
                ($"플래시 {(de.Command == Cmd.Erase ? "지우기" : "쓰기")} 오류 ({Status.Describe(de.StatusCode)})", retry + "\n반복되면 보드 점검"),
            DeviceException de => ($"장치 오류 ({Status.Describe(de.StatusCode)})", retry),
            _ => ("업데이트 오류, 상세 로그(Ctrl+L) 확인", retry),
        };
    }

    /// <summary>
    /// 연속 작업: 3초를 버튼 안에서 센 뒤 다음 장치를 자동으로 기다림.
    /// Esc는 멈춤, F5 · 버튼은 바로 시작. 그 사이 파일 · 포트를 바꾸면 멈춤
    /// </summary>
    private async Task WaitNextDevice()
    {
        int mark = _idleGen;
        _countdown = true;
        _countdownStop = false;
        try
        {
            for (int i = 3; i > 0; i--)
            {
                SetButton($"{i}초 뒤 다음 장치 (Esc로 정지)");
                await Task.Delay(1000);
                if (_running || _countdownStop || !_autoNext || _image == null) return;
                if (_lostPort != null && SelectedPort == null)
                {
                    PauseChain(_lostPort);
                    return;
                }
                if (_idleGen != mark) return;
            }
        }
        finally
        {
            _countdown = false;
            if (!_running)
            {
                KeepAwake(false);
                SetIdleControls();
            }
        }
        StartUpdate(auto: true, _rewrite);
    }

    private void RequestCancel()
    {
        if (_editing) return;       // 업데이트는 이미 끝남, 파라미터 창에서 닫음
        CancellationTokenSource? cts = _cts;
        if (cts == null || cts.IsCancellationRequested) return;
        if (_session?.FlashTouched == true)
        {
            bool stop = ConfirmDialog.Show(this, "업데이트 중단 확인",
                "지금 중단 시 장치에 펌웨어 없음, 동작 불가\n" +
                "중단까지 최대 15초, 그동안 전원 끄지 말 것\n" +
                "복구: 케이블 꽂은 채 다시 업데이트",
                "업데이트 중단", "계속 진행");
            if (!stop) return;
        }
        // 확인 창이 떠 있는 동안 작업이 끝났거나 (자동 대기로) 다음 작업이 시작됐으면 아무것도 하지 않음
        if (!_running || !ReferenceEquals(_cts, cts) || cts.IsCancellationRequested) return;
        cts.Cancel();
        StartButton.IsEnabled = false;
        SetButton(_session?.Stage == UpdateStage.Erase ? "취소 중… (최대 15초)" : "취소 중…");
    }

    // ───────────── 진행 표시 ─────────────

    private void OnProgress(UpdateProgress p)
    {
        if (!_running) return;
        foreach (StepItem s in _steps)
        {
            if (s.Last < p.Stage) s.Complete();
            else if (s.First <= p.Stage) s.Start();
        }
        bool waiting = p.Stage == UpdateStage.WaitDevice;
        if (_liveBaud != p.Baud)
        {
            _liveBaud = p.Baud;
            _deviceLink = DeviceLink.None;      // 속도 표시를 다시 그림
        }
        SetDeviceLink(waiting ? DeviceLink.Waiting : DeviceLink.Connected);
        TaskbarItemInfo.ProgressState = waiting ? TaskbarItemProgressState.Indeterminate : TaskbarItemProgressState.Normal;
        TaskbarItemInfo.ProgressValue = p.Overall;
        Bar.IsIndeterminate = waiting && _waitSeconds == null;
        if (waiting)
        {
            if (_waitSeconds is int limit)
            {
                // 기한이 있으면 남은 초를 크게, 막대는 줄어들게
                double left = Math.Max(0, limit - p.Elapsed.TotalSeconds);
                Bar.Value = limit > 0 ? left / limit : 0;
                M1Label.Text = "남은 시간";
                M1.Text = $"{Math.Ceiling(left):0}초";
            }
            else
            {
                M1Label.Text = "대기 시간";
                M1.Text = p.Elapsed.TotalSeconds < 60 ? $"{p.Elapsed.Seconds}초" : $"{(int)p.Elapsed.TotalMinutes}분 {p.Elapsed.Seconds}초";
            }
            string mode = _rewrite ? "펌웨어 처음부터 다시 쓰기\n" : "";
            if (_autoRun && _prevDone.Length > 0)
            {
                // 지금 할 일 두 줄만 진하게, 직전 장치 결과는 아래 옅은 한 줄로.
                // '응답 없으면' 안내는 장치를 바꿀 시간이 지난 뒤에만, 업데이트 모드가 아닌 장치가 보이면 바로 (그때는 옅은 줄 대신 안내)
                bool hint = p.Message == UpdateSession.HintNotBootMode ||
                            (p.Message == UpdateSession.HintNoResponse && p.Elapsed.TotalSeconds >= ChainHintSeconds);
                SetState(IcoPower, $"다음 장치 대기 ({_chainCount + 1}번째)",
                    $"{mode}1. 직전 장치: 케이블 빼고 전원 다시 켜기\n2. 다음 장치: 전원 끈 채 케이블 꽂고 전원 켜기{(hint ? "\n" + p.Message : "")}",
                    null, hint ? "" : PrevNote());
            }
            else
                SetState(IcoSync, "장치 연결 중", mode + p.Message, null);
            return;
        }
        Bar.Value = p.Overall;
        M1Label.Text = "진행";
        M1.Text = p.Remaining is TimeSpan rem
            ? $"{p.Overall * 100:0}%, {Math.Ceiling(rem.TotalSeconds):0}초 남음"
            : $"{p.Overall * 100:0}%";
        if (_session?.FlashTouched == true)
        {
            // 지우기부터 진입점 기록까지는 장치에 펌웨어가 없음: 쓰기 · 검증 중에도 같은 주의 표시
            SetState(IcoWarn, "업데이트 진행중", p.Message, "SystemFillColorCautionBrush");
        }
        else
            SetState(IcoSync, StageName(p.Stage), p.Message, null);
    }

    private void SetIdle()
    {
        if (_running || _loading) return;
        _idleGen++;
        SetStartNote("");
        ShowPortState();
        SetDeviceLink(DeviceLink.None);
        _lastFailed = false;
        _lastOk = false;
        _resumePort = null;
        SetIdleControls();
        foreach (StepItem s in _steps) s.Reset();
        _stepsShown = false;
        UpdateStepVisibility();
        Bar.IsIndeterminate = false;
        Bar.Value = 0;
        MetricsPanel.Opacity = 1;
        TaskbarItemInfo.ProgressState = TaskbarItemProgressState.None;

        if (_image == null)
            SetState(IcoOpen, "펌웨어 파일 선택", ".out 파일이나 CCS 프로젝트 폴더를 끌어다 놓기 가능", null);
        else if (!_imageOk)
            SetState(IcoError, "사용 불가 파일", "왼쪽 검사 결과 확인", "SystemFillColorCriticalBrush");
        else if (PortBox.SelectedItem == null && _lostPort != null)
            SetState(IcoWarn, $"{_lostPort} 분리됨", "USB 변환기 다시 꽂기, 또는 다른 포트 선택",
                "SystemFillColorCautionBrush");
        else if (PortBox.SelectedItem == null && !_portsLoaded)
            SetState(IcoSync, "COM 포트 찾는 중", "", null);
        else if (PortBox.SelectedItem == null)
            SetState(IcoWarn, "COM 포트 없음", "USB-시리얼 변환기 연결", "SystemFillColorCautionBrush");
        else
            SetState(IcoReady, "업데이트 준비됨",
                "1. 장치 전원 끈 채 케이블 연결\n2. 장치 전원 켜기\n3. 업데이트 시작(F5)", null);

        UpdateMetricsIdleSide();
        FilePath.Text = _image == null ? "" : FilePath.Text;
        UpdateStatusBar();
        ShowInterrupted();
        // 지우는 중 변환기 분리 안내는 포트가 다시 잡혀 화면이 바뀌어도 끝까지 보여 줌
        if (_holdTimer?.IsEnabled == true) OnHoldTick(null, EventArgs.Empty);
    }

    private void UpdateStepVisibility() =>
        StepList.Visibility = _stepsShown && !_compact ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>대기 화면 지표: 예상 시간 · 현재 파일 실적 (결과 화면에서는 첫 칸을 그대로 두고 실적만)</summary>
    private void UpdateMetricsIdleSide()
    {
        var (ok, fail) = _image == null ? (0, 0) : AppLog.CountFirmware(_image.Crc32);
        M2.Text = ok + fail == 0 ? "–" : fail == 0 ? $"성공 {ok}" : $"성공 {ok}, 실패 {fail}";
        if (_lastFailed || _lastOk) return;
        M1Label.Text = "예상 시간";
        M1.Text = EstimateText();
    }

    private string EstimateText()
    {
        if (_image == null || !_imageOk) return "–";
        try
        {
            // 같은 펌웨어를 같은 속도로 쓴 기록이 있으면 그 평균, 없으면 계산값
            double sec = AppLog.AverageWriteSeconds(_image.Crc32, Options().TargetBaud)
                         ?? new UpdateSession(new NullLink(), Loaders.Load(_useExternalLoaders == true), _image, Options()).EstimateSeconds();
            return $"약 {Math.Ceiling(sec):0}초";
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            return "로더 없음";
        }
    }

    private void UpdateStatusBar()
    {
        if (_toastTimer?.IsEnabled == true) return;
        // 포트와 지금 속도는 위 연결 막대에. 여기는 설정한 속도와, 고급 설정 가운데 기본값에서 바꾼 것만
        StatusLeft.Text = $"통신 속도 {_baud:N0} bps" +
                          (_oscMHz == 20 ? "" : $" · 크리스탈 {_oscMHz:0.###} MHz") + (_romBaud == DefaultRomBaud ? "" : $" · ROM 부트 {_romBaud:N0} bps") +
                          (_eraseAll ? "" : " · 사용 섹터만 지우기") + (_eraseTogether ? " · 섹터 한 번에 지우기" : "");
        // 저장 못 한 결과가 있으면 풀릴 때까지 계속 표시
        if (AppLog.HistoryPending is > 0 and int n) StatusLeft.Text = HistoryBlockedText(n);
        StatusRight.Text = $"v{Updater.VersionText} · {Updater.ChannelName}";
    }

    /// <summary>상태 막대에 3초 동안 짧은 알림</summary>
    private void ShowToast(string text)
    {
        _toastTimer ??= NewTimer(3000, UpdateStatusBar);
        _toastTimer.Stop();
        StatusLeft.Text = text;
        _toastTimer.Start();
    }

    private void SetIdleControls()
    {
        bool ready = _image != null && _imageOk && PortBox.SelectedItem != null;
        if (_image == null)
        {
            StartButton.IsEnabled = true;
            SetButton("펌웨어 파일 열기… (Ctrl+O)");
        }
        else
        {
            StartButton.IsEnabled = ready;
            // 성공 뒤에는 '다음 장치'임을 분명히 (케이블을 그대로 둔 채 같은 장치를 다시 하지 않게)
            SetButton(_lastFailed ? "다시 시도 (F5)" : _resumePort != null ? "다음 장치 대기 (F5)" : _lastOk ? "다음 장치 업데이트 (F5)" : "업데이트 시작 (F5)");
        }
        RecentList.IsEnabled = FolderPanel.IsEnabled = FolderButton.IsEnabled = true;
        ConnectionPanel.IsEnabled = true;
        SyncMenus();
    }

    private void SetRunningUi()
    {
        StartButton.IsEnabled = true;
        SetButton("취소 (Esc)");
        _stepsShown = true;
        UpdateStepVisibility();
        RecentList.IsEnabled = FolderPanel.IsEnabled = FolderButton.IsEnabled = false;
        ConnectionPanel.IsEnabled = false;
        MetricsPanel.Opacity = 1;
        SyncMenus();
    }

    private void SetButton(string text)
    {
        if (StartButton.Content as string == text) return;
        StartButton.Content = text;
        _buttonChangedAt = DateTime.UtcNow;
    }

    private void ShowResult(bool ok, string title, string detail)
    {
        if (ok)
        {
            foreach (StepItem s in _steps) s.Complete();
            Bar.IsIndeterminate = false;
            Bar.Value = 1;
            TaskbarItemInfo.ProgressState = TaskbarItemProgressState.Normal;
            TaskbarItemInfo.ProgressValue = 1;
            SetState(IcoOk, title, detail, "SystemFillColorSuccessBrush", tint: true);
        }
        else
        {
            _lastFailed = true;
            foreach (StepItem s in _steps) s.FailIfActive();
            Bar.IsIndeterminate = false;
            MetricsPanel.Opacity = 0.5;     // 멈춘 시점의 값: 정상 값처럼 보이지 않게
            if (M1Label.Text is "남은 시간" or "대기 시간")
            {
                // 장치를 기다리다 끝남: 세던 시간(남은 시간 0초)을 남기지 않음
                M1Label.Text = "진행";
                M1.Text = "–";
            }
            TaskbarItemInfo.ProgressState = TaskbarItemProgressState.Error;
            bool cancelled = title.StartsWith("취소", StringComparison.Ordinal);
            bool deviceIntact = title.EndsWith("장치 변경 없음", StringComparison.Ordinal);
            // 장치를 건드리지 않은 취소는 주의 색, 펌웨어가 지워진 상태면 위험 색
            SetState(cancelled ? IcoCancel : IcoError, title, detail,
                     cancelled && deviceIntact ? "SystemFillColorCautionBrush" : "SystemFillColorCriticalBrush", tint: true);
        }
    }

    /// <summary>다음 장치 자동 대기가 끝남 (사용자가 멈춤 · 변환기 분리): 실패가 아님</summary>
    private void ShowWaitEnded()
    {
        foreach (StepItem s in _steps) s.Reset();
        Bar.IsIndeterminate = false;
        Bar.Value = 0;
        TaskbarItemInfo.ProgressState = TaskbarItemProgressState.None;
        SetState(IcoReady, "다음 장치 대기 종료", "다음 장치에 케이블 꽂고 전원 켠 뒤 업데이트 시작(F5)", null, PrevNote());
    }

    /// <summary>시작 전 문제 · 파일 오류 등: 무엇 · 해결법을 상태 영역에 (모달 창 없이)</summary>
    private void ShowNotice(string title, string message, string fix)
    {
        if (_running) return;
        SetIdle();
        SetState(IcoWarn, title, string.IsNullOrEmpty(fix) ? message : $"{message}\n{fix}", "SystemFillColorCautionBrush");
    }

    /// <param name="note">안내 아래의 옅은 한 줄 (참고 내용)</param>
    /// <param name="tint">상태 영역 바탕도 상태 색으로 옅게: 끝난 결과와 정지처럼 화면에서 떨어져 있어도 알아봐야 하는 것만</param>
    private void SetState(string icon, string title, string detail, string? brushKey, string note = "", bool tint = false)
    {
        StateIcon.Text = icon;
        StateText.Text = title;
        StateDetail.Text = detail;
        StateDetail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        StateNote.Text = note;
        StateNote.ToolTip = note.Length > 0 ? note : null;
        StateNote.Visibility = note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (brushKey != null) StateIcon.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        else StateIcon.SetResourceReference(TextBlock.ForegroundProperty, "AccentFillColorDefaultBrush");
        string? back = !tint ? null : brushKey switch
        {
            "SystemFillColorSuccessBrush" => "SystemFillColorSuccessBackgroundBrush",
            "SystemFillColorCautionBrush" => "SystemFillColorCautionBackgroundBrush",
            "SystemFillColorCriticalBrush" => "SystemFillColorCriticalBackgroundBrush",
            _ => null,
        };
        if (back != null) StateBack.SetResourceReference(Border.BackgroundProperty, back);
        else StateBack.ClearValue(Border.BackgroundProperty);
    }

    /// <summary>끝났을 때: 소리 · 작업 표시줄 깜빡임 (기사가 장치를 보고 있어도 알 수 있게)</summary>
    private void Notify(bool ok)
    {
        if (_sound) PlayTone(ok);
        if (IsActive) return;
        var info = new FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
            hwnd = new WindowInteropHelper(this).Handle,
            dwFlags = 0x3 | 0xC,     // FLASHW_ALL | FLASHW_TIMERNOFG
            uCount = 5,
        };
        FlashWindowEx(ref info);
    }

    private System.Media.SoundPlayer? _okTone, _failTone;

    /// <summary>
    /// 앱이 직접 만든 소리: 성공은 높은 소리 한 번, 실패와 정지는 낮은 소리 두 번.
    /// Windows 기본 알림음은 PC의 소리 구성에 따라 둘이 비슷하거나 꺼져 있을 수 있음. 소리 장치가 없으면 조용히 넘어감
    /// </summary>
    private void PlayTone(bool ok)
    {
        try
        {
            _okTone ??= new System.Media.SoundPlayer(new MemoryStream(Tone.Success()));
            _failTone ??= new System.Media.SoundPlayer(new MemoryStream(Tone.Failure()));
            System.Media.SoundPlayer player = ok ? _okTone : _failTone;
            player.Stream!.Position = 0;
            player.Play();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or TimeoutException or System.ComponentModel.Win32Exception)
        {
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FLASHWINFO
    {
        public uint cbSize;
        public IntPtr hwnd;
        public uint dwFlags;
        public uint uCount;
        public uint dwTimeout;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

    /// <summary>화면에 보이는 단계 이름 (진행 단계 4개와 같은 말: 연결 · 지우기 · 쓰기 · 검증)</summary>
    internal static string StageName(UpdateStage s) => s switch
    {
        UpdateStage.WaitDevice => "장치 연결",
        UpdateStage.LoadStage1 or UpdateStage.SwitchBaud or UpdateStage.LoadKernel => "연결",
        UpdateStage.Erase => "지우기",
        UpdateStage.Program => "쓰기",
        UpdateStage.Verify or UpdateStage.Finalize => "검증",
        _ => "완료",
    };

    // ───────────── 기록 ─────────────

    private void AddLog(LogLevel level, string message)
    {
        var line = new LogLine(DateTime.Now, level, message);
        AppLog.Write(line.At, level, message);
        _log.Add(line);
        if (_log.Count > 5000) _log.RemoveAt(0);
    }

    /// <summary>메인 결과 기록에 한 줄 추가. 앞 결과와 펌웨어(CRC32)가 다르면 구분선 먼저</summary>
    private void AddResult(ResultEntry r, bool scroll = true)
    {
        if (_lastResult != null && !r.ParamsOnly && _lastResult.FirmwareKey != r.FirmwareKey)
            _results.Add(new ResultRow(null, $"펌웨어 변경: {(r with { FlashEmpty = false }).FileText}"));
        var row = new ResultRow(r, null);
        _results.Add(row);
        if (!r.ParamsOnly) _lastResult = r;
        while (_results.Count > 400) _results.RemoveAt(0);
        // 끝 따라가기: 사용자가 위로 올려 읽는 중이면 따라가지 않음
        if (scroll && _followResults) LogList.ScrollIntoView(row);
        if (scroll) RefreshDoneList();
        LogEmpty.Visibility = _results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (scroll && AppLog.HistoryPending > 0) ShowHistoryBlocked();
    }

    private static string HistoryBlockedText(int n) => $"결과 {n}건 저장 대기, 엑셀에서 연 history.csv 닫기";

    private void ShowHistoryBlocked()
    {
        int n = AppLog.HistoryPending;
        ShowNotice2(n > 0 ? HistoryBlockedText(n) : "대기 중이던 결과 저장 완료");
    }

    /// <summary>
    /// 결과 기록은 최신 줄을 따라감. 위쪽 상태 안내가 길어져 목록이 줄어들어도 최신 줄이 가려지지 않게 하고,
    /// 사용자가 위로 올려 읽는 중이면 그대로 둠
    /// </summary>
    private void OnResultsScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer sv) return;
        if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0) _followResults = sv.VerticalOffset >= sv.ScrollableHeight - 1;
        else if (_followResults) sv.ScrollToEnd();
    }

    /// <summary>
    /// 오른쪽 영역이 낮으면(1366×768 · 150% 배율 등) 단계 목록을 접고 여백을 줄여, 상태 · 기록 · 시작 버튼이 다 보이게
    /// </summary>
    private void OnRightPaneSizeChanged(object sender, SizeChangedEventArgs e)
    {
        _compact = e.NewSize.Height < 420;
        // 좁은 창에서는 버튼을 줄여 작업 방식 두 칸이 잘리지 않게
        StartButton.Width = Math.Clamp(e.NewSize.Width - 224, 240, 320);
        UpdateStepVisibility();
        StatePanel.Margin = _compact ? new Thickness(16, 8, 16, 8) : new Thickness(16);
        StateDetailBox.MinHeight = _compact ? 0 : 60;      // 작은 창에서는 안내 자리를 잡아 두지 않고 기록 칸에 양보
    }

    /// <summary>폴더 목록 높이: 창이 허락하는 만큼 늘리되 아래 파라미터 칸까지 스크롤 없이 보이게. 작은 창에서도 세 줄은 남김</summary>
    private void OnLeftPaneSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double rest = FirmwarePanel.ActualHeight - FolderScroll.ActualHeight + ParamPanel.ActualHeight + 4 * 16 + 1;
        FolderScroll.MaxHeight = Math.Max(120, Math.Floor(LeftPane.ActualHeight - rest));
    }

    /// <summary>상태 막대 알림 (작업 중에도 표시, 상태 영역은 건드리지 않음)</summary>
    private void ShowNotice2(string text)
    {
        AddLog(LogLevel.Warn, text);
        ShowToast(text);
    }

    private void CopyLog(IEnumerable<LogLine> lines)
    {
        var sb = new StringBuilder();
        int n = 0;
        foreach (LogLine l in lines)
        {
            sb.AppendLine($"{l.At:yyyy-MM-dd HH:mm:ss.fff} {l.LevelText} {l.Message}");
            n++;
        }
        try
        {
            Clipboard.SetText(sb.ToString());
            ShowToast($"{n}줄 복사됨");
        }
        catch (COMException)
        {
            ShowToast("다른 프로그램에서 클립보드 사용 중, 잠시 후 다시 복사");
        }
    }

    /// <summary>기록 전체 보기 (Ctrl+L): 레벨 필터 · 검색 · 끝 따라가기. 한 창만 띄움</summary>
    private void OnShowLog(object sender, ExecutedRoutedEventArgs e)
    {
        if (_logWindow != null)
        {
            if (_logWindow.WindowState == WindowState.Minimized) _logWindow.WindowState = WindowState.Normal;
            _logWindow.Activate();
            return;
        }
        var w = new Window
        {
            Owner = this, Title = "상세 로그", WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = FontFamily, FontSize = 14, UseLayoutRounding = true,
        };
        FitWindow(w, "Log", 800, 560, 560, 360);
        var view = new CollectionViewSource { Source = _log }.View;
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var top = new Grid { Margin = new Thickness(16, 16, 16, 8) };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var level = new ComboBox { MinHeight = 40, Width = 140, Margin = new Thickness(0, 0, 8, 0), ToolTip = "종류" };
        level.Items.Add("전체");
        level.Items.Add("주의 이상");
        level.Items.Add("오류만");
        level.SelectedIndex = 0;
        var search = new TextBox { MinHeight = 40, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "검색 (Ctrl+F)" };
        Grid.SetColumn(search, 1);
        top.Children.Add(level);
        top.Children.Add(search);
        grid.Children.Add(top);

        var list = new ListBox
        {
            ItemsSource = view, BorderThickness = new Thickness(0), Padding = new Thickness(16, 0, 16, 0),
            ItemTemplate = (DataTemplate)Application.Current.FindResource("LogLineTemplate"),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetIsVirtualizing(list, true);
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        Grid.SetRow(list, 1);
        grid.Children.Add(list);

        view.Filter = o =>
        {
            if (o is not LogLine l) return false;
            if (level.SelectedIndex == 1 && l.Level == LogLevel.Info) return false;
            if (level.SelectedIndex == 2 && l.Level != LogLevel.Error) return false;
            string q = search.Text.Trim();
            return q.Length == 0 || l.Message.Contains(q, StringComparison.OrdinalIgnoreCase);
        };
        level.SelectionChanged += (_, _) => view.Refresh();
        search.TextChanged += (_, _) => view.Refresh();

        var bar = new Grid { Margin = new Thickness(16) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var follow = new CheckBox { Content = "새 기록 자동 스크롤", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
        bar.Children.Add(follow);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        Grid.SetColumn(buttons, 1);
        var copy = new Button { Content = "보이는 로그 복사", MinHeight = 40, Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 8, 0) };
        copy.Click += (_, _) => CopyLog(view.Cast<LogLine>());
        var folder = new Button { Content = "기록 폴더", MinHeight = 40, Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 8, 0) };
        folder.Click += (_, _) => OpenFolder(AppLog.Folder);
        var close = new Button { Content = "닫기", MinHeight = 40, Padding = new Thickness(16, 8, 16, 8), IsCancel = true };
        close.Click += (_, _) => w.Close();
        buttons.Children.Add(copy);
        buttons.Children.Add(folder);
        buttons.Children.Add(close);
        bar.Children.Add(buttons);
        Grid.SetRow(bar, 2);
        grid.Children.Add(bar);
        w.Content = grid;

        // 새 줄이 오면 끝으로. 위로 스크롤하면 자동으로 따라가기를 끔
        void OnNew(object? s, System.Collections.Specialized.NotifyCollectionChangedEventArgs a)
        {
            if (follow.IsChecked == true && !list.Items.IsEmpty) list.ScrollIntoView(list.Items[^1]);
        }
        _log.CollectionChanged += OnNew;
        list.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_, a) =>
        {
            if (a.VerticalChange < 0 && a.ExtentHeightChange == 0) follow.IsChecked = false;
        }));
        follow.Checked += (_, _) => { if (!list.Items.IsEmpty) list.ScrollIntoView(list.Items[^1]); };
        w.InputBindings.Add(new KeyBinding(new RelayCommand(() => search.Focus()), Key.F, ModifierKeys.Control));
        w.Loaded += (_, _) => { if (!list.Items.IsEmpty) list.ScrollIntoView(list.Items[^1]); };
        w.Closed += (_, _) =>
        {
            _log.CollectionChanged -= OnNew;
            _logWindow = null;
        };
        _logWindow = w;
        w.Show();
    }

    // ───────────── 창 · 키보드 ─────────────

    /// <summary>
    /// 보조 창(표 · 기록): 저장해 둔 크기로 열되 작업 영역 안으로 맞추고(1366×768 · 150% 배율에서도 아래 버튼이 보이게), 닫을 때 크기를 저장
    /// </summary>
    private void FitWindow(Window w, string key, double defW, double defH, double minW, double minH)
    {
        Rect wa = SystemParameters.WorkArea;
        w.MinWidth = Math.Min(minW, wa.Width);
        w.MinHeight = Math.Min(minH, wa.Height);
        w.Width = Math.Clamp(_settings.GetDouble(key + "W", defW), w.MinWidth, Math.Max(w.MinWidth, wa.Width * 0.95));
        w.Height = Math.Clamp(_settings.GetDouble(key + "H", defH), w.MinHeight, Math.Max(w.MinHeight, wa.Height * 0.95));
        w.Loaded += (_, _) =>
        {
            // 주인 창 가운데에 두면 화면 밖으로 나갈 수 있으므로 작업 영역 안으로
            w.Left = Math.Clamp(w.Left, wa.Left, Math.Max(wa.Left, wa.Right - w.ActualWidth));
            w.Top = Math.Clamp(w.Top, wa.Top, Math.Max(wa.Top, wa.Bottom - w.ActualHeight));
        };
        w.Closing += (_, _) =>
        {
            Rect r = w.WindowState == WindowState.Normal ? new Rect(w.Left, w.Top, w.ActualWidth, w.ActualHeight) : w.RestoreBounds;
            if (r.IsEmpty) return;
            _settings.Set(key + "W", r.Width);
            _settings.Set(key + "H", r.Height);
            _settings.Save();
        };
    }

    /// <summary>메인 결과 기록: Enter는 상세 로그, Ctrl+C는 선택한 줄 복사</summary>
    private void OnLogListKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplicationCommands.Find.Execute(null, this);
            e.Handled = true;
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control)
        {
            var sb = new StringBuilder();
            foreach (ResultRow row in LogList.SelectedItems.OfType<ResultRow>().OrderBy(r => _results.IndexOf(r)))
            {
                if (row.Entry is ResultEntry r)
                    sb.AppendLine($"{r.TimeText}\t{r.ResultText}\t{r.AgvText}\t{r.FileText}\t{(r.ParamsOnly ? "" : $"0x{r.Crc:X8}")}{(r.NoteText is string pt ? "\t" + pt : "")}");
                else
                    sb.AppendLine(row.SeparatorText);
            }
            if (sb.Length > 0)
            {
                try
                {
                    Clipboard.SetText(sb.ToString());
                    ShowToast($"{LogList.SelectedItems.Count}줄 복사됨");
                }
                catch (COMException)
                {
                    ShowToast("다른 프로그램에서 클립보드 사용 중, 잠시 후 다시 복사");
                }
            }
            e.Handled = true;
        }
    }

    /// <summary>크기만 먼저 (Show 전), 위치 · 최대화는 핸들이 생긴 뒤. 모두 작업 영역 안으로</summary>
    private void RestoreWindow()
    {
        Rect wa = SystemParameters.WorkArea;
        double w = _settings.GetDouble("WinW", Width), h = _settings.GetDouble("WinH", Height);
        MinHeight = Math.Min(MinHeight, wa.Height);
        MinWidth = Math.Min(MinWidth, wa.Width);
        Width = Math.Clamp(w, MinWidth, wa.Width);
        Height = Math.Clamp(h, MinHeight, wa.Height);
    }

    private void RestorePlacement()
    {
        double left = _settings.GetDouble("WinX", double.NaN), top = _settings.GetDouble("WinY", double.NaN);
        if (!double.IsNaN(left) && !double.IsNaN(top))
        {
            // 저장된 위치가 지금 모니터 구성 밖이면 가운데 그대로
            var screen = new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop,
                                  SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight);
            if (screen.Contains(new Point(left + 64, top + 16)))
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = left;
                Top = top;
            }
        }
        if (_settings.GetBool("WinMax", false)) WindowState = WindowState.Maximized;
    }

    private void SavePlacement()
    {
        Rect r = BoundsWithoutDoneList();
        if (r.IsEmpty) return;
        _settings.Set("WinX", r.Left);
        _settings.Set("WinY", r.Top);
        _settings.Set("WinW", r.Width);
        _settings.Set("WinH", r.Height);
        _settings.Set("WinMax", WindowState == WindowState.Maximized);
    }

    /// <summary>시연용 가상 장치: EEPROM에 TYPE 181 · ID 3 (DSPU_DEMO_AGV로 변경), 보율만큼 실제 대기. 연속 작업의 다음 장치는 onAfter초 뒤에 전원이 켜짐</summary>
    private static SimulatedDevice DemoDevice(LoaderSet loaders, UpdateOptions opt, int onAfter)
    {
        var ee = Enumerable.Repeat((ushort)0xFFFF, 256).ToArray();
        ushort[] p = [0, 30, 25, 13, 0, 0, 1, 11, 11, 10, 0, 50, 10, 20, 0, 0, 0, 22, 5, 35, 0, 0, 202, 40, 60, 3, 181, 0, 7, 1,
                      0, 0, 0, 0, 54, 5, 5, 0, 0, 0, 5, 0, 0, 0, 0, 11];
        // DSPU_DEMO_AGV=TYPE:ID 로 바꿀 수 있음 (기본 181:3)
        string[] agv = (Environment.GetEnvironmentVariable("DSPU_DEMO_AGV") ?? "").Split(':');
        if (agv.Length == 2 && ushort.TryParse(agv[0], out ushort dt) && ushort.TryParse(agv[1], out ushort di)) { p[26] = dt; p[25] = di; }
        short sum = 0;
        unchecked { for (int i = 1; i < p.Length; i++) sum += (short)p[i]; }
        p[0] = (ushort)sum;
        Array.Copy(p, ee, p.Length);
        var dev = new SimulatedDevice(loaders.Stage1.Entry, loaders.Kernel.Entry, opt.OscMHz, opt.RomBaud) { Eeprom = ee, PaceWithBaud = true, NoResponse = onAfter > 0 };
        if (onAfter > 0) _ = Task.Delay(TimeSpan.FromSeconds(onAfter)).ContinueWith(_ => dev.NoResponse = false, TaskScheduler.Default);
        return dev;
    }

    /// <summary>EEPROM에서 읽은 AGV TYPE·ID 표시. 체크섬 불일치 · 범위 밖 값은 주의 색, 초기 보드는 기본색</summary>
    private void ShowAgv(AgvIdentity a)
    {
        if (a is { ChecksumOk: true, InRange: true }) _settings.Set("ParamType", a.Type);     // 자동 적용할 값을 처음 정할 때의 대상 TYPE
        AgvText.Text = a.Initial ? "초기 보드" : $"TYPE {a.Type} · ID {a.Id}";
        AgvText.ToolTip = a.Text;
        if (!a.Initial && (!a.ChecksumOk || !a.InRange))
            AgvText.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
        else
            AgvText.ClearValue(TextBlock.ForegroundProperty);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_running)
        {
            // 작업을 멈추고 결과(history.csv · 포트 닫기)를 남긴 뒤 닫음: 여기서는 닫기를 미루고, 작업이 끝나면 StartUpdate가 다시 Close
            e.Cancel = true;
            if (_editing) return;
            if (_closeAfterRun)
            {
                ShowToast("중단 중, 완료 후 창 닫힘");
                return;
            }
            bool erased = _session?.FlashTouched == true;
            bool stop = ConfirmDialog.Show(this, "업데이트 진행 중",
                erased
                    ? "지금 닫으면 장치에 펌웨어 없음, 동작 불가\n닫힐 때까지 최대 15초, 그동안 전원 끄지 말 것\n복구: 케이블 꽂은 채 다시 업데이트"
                    : "지금 닫아도 장치 변경 없음",
                "중단 후 닫기", "계속 진행");
            if (!stop || !_running) return;
            _closeAfterRun = true;
            _abortedClose = true;
            _cts?.Cancel();
            StartButton.IsEnabled = false;
            SetButton("중단 중… 완료 후 창 닫힘");
            return;
        }
        // 못 쓴 결과는 옆 파일에 있어 다음 실행 때 합쳐짐. 그것도 안 됐을 때만 물음
        if (!AppLog.FlushForExit() && !App.IsSessionEnding
            && ConfirmDialog.Show(this, "결과 저장 실패", $"결과 {AppLog.HistoryPending}건 저장 안 됨\n엑셀에서 연 history.csv 닫고 다시 닫기", "저장 안 하고 닫기", "돌아가기") is false)
        {
            e.Cancel = true;
            return;
        }
        bool abort = _abortedClose;
        SavePlacement();
        _settings.Save();
        _logWindow?.Close();
        _tableWindow?.Close();
        // 업데이트를 중단하며 닫을 때는 프로그램 교체를 하지 않음 (다음에 정상 종료할 때 적용)
        if (!abort) ApplyUpdateOnClose();
        base.OnClosing(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.F1)
        {
            ShowAbout();
            e.Handled = true;
        }
        else if (e.Key == Key.F6)
        {
            MovePane(back: (Keyboard.Modifiers & ModifierKeys.Shift) != 0);
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    /// <summary>F6 / Shift+F6: 포트 → 왼쪽(파일 · 파라미터) → 기록 → 시작 버튼, 보이는 순서로 영역 이동</summary>
    private void MovePane(bool back)
    {
        UIElement[] panes = _running ? [LogList, StartButton] : [PortBox, OpenButton, LogList, StartButton];
        var focused = Keyboard.FocusedElement as DependencyObject;
        int cur = Array.FindIndex(panes, p => focused != null && (p == focused || p.IsAncestorOf(focused)));
        if (cur < 0 && focused != null && LeftPane.IsAncestorOf(focused)) cur = Array.IndexOf(panes, OpenButton);
        int next = ((cur < 0 ? (back ? 0 : -1) : cur) + (back ? -1 : 1) + panes.Length) % panes.Length;
        if (panes[next] is ListBox lb && !lb.Items.IsEmpty)
        {
            lb.SelectedIndex = lb.Items.Count - 1;
            (lb.ItemContainerGenerator.ContainerFromIndex(lb.SelectedIndex) as UIElement ?? lb).Focus();
        }
        else panes[next].Focus();
    }

    private DispatcherTimer NewTimer(int ms, Action tick)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { t.Stop(); tick(); };
        return t;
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

internal sealed class RelayCommand(Action run) : ICommand
{
    public event EventHandler? CanExecuteChanged { add { } remove { } }
    public bool CanExecute(object? parameter) => true;
    public void Execute(object? parameter) => run();
}

public sealed record RecentItem(string Path, string When = "")
{
    public string Name => System.IO.Path.GetFileName(Path);
    /// <summary>파일 날짜 또는 '파일 없음'. 파일을 확인하므로 화면 스레드 밖에서 호출</summary>
    public static string Stamp(string path)
    {
        try
        {
            return File.Exists(path) ? File.GetLastWriteTime(path).ToString("MM-dd") : "파일 없음";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }
}

/// <summary>검사 결과 한 줄. Kind: Ok · Warn · Error (색은 XAML DataTrigger)</summary>
public sealed record IssueItem(string Icon, string Text, string Kind);

public sealed record LogLine(DateTime At, LogLevel Level, string Message)
{
    public string Time => At.ToString("HH:mm:ss");
    public string LevelText => Level switch { LogLevel.Warn => "주의", LogLevel.Error => "오류", _ => "정보" };
}

/// <summary>
/// 진행 단계 표시 (내부 단계 First~Last를 묶은 하나). State(Pending · Active · Done · Failed)에 따라 XAML이 색을 고름.
/// 단계별 소요 시간은 화면에 두지 않고 상세 로그에 남김
/// </summary>
public sealed class StepItem(UpdateStage first, UpdateStage last, string name, string tip) : INotifyPropertyChanged
{
    public enum StepState { Pending, Active, Done, Failed }

    public UpdateStage First { get; } = first;
    public UpdateStage Last { get; } = last;
    public string Name { get; } = name;
    public string Tip { get; } = tip;
    public StepState State { get; private set; }

    public string Icon => State switch { StepState.Done => "\uE73E", StepState.Active => "\uE895", StepState.Failed => "\uE711", _ => "\uEA3A" };

    public void Reset() => Set(StepState.Pending);

    public void Start()
    {
        if (State != StepState.Active) Set(StepState.Active);
    }

    public void Complete()
    {
        if (State != StepState.Done) Set(StepState.Done);
    }

    public void FailIfActive()
    {
        if (State == StepState.Active) Set(StepState.Failed);
    }

    private void Set(StepState s)
    {
        State = s;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
