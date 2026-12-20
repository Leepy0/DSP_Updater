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
/// 창을 여백 없이 메뉴 막대 · 왼쪽(펌웨어 · 최근 파일 · 포트) · 오른쪽(상태 · 기록 · 시작) · 상태 막대로 채움
/// </summary>
public partial class MainWindow : Window
{
    private static readonly int[] RomBaudChoices = { 9600, 19200, 38400 };
    private const int RecentMax = 5;
    private const string FirmwareExt = ".out";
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

    // 메뉴에서 바꾸는 설정
    private int _baud;
    private int _romBaud;
    private double _oscMHz;
    private bool _eraseAll;
    private bool _autoNext;

    public MainWindow()
    {
        InitializeComponent();
        LogList.ItemsSource = _results;
        InputBindings.Add(new KeyBinding(new RelayCommand(() => OnShowTable(this, new RoutedEventArgs())), Key.T, ModifierKeys.Control));
        foreach (ResultEntry r in AppLog.Recent(200)) AddResult(r, scroll: false);
        Loaded += (_, _) => { if (_results.Count > 0) LogList.ScrollIntoView(_results[^1]); };
        StepList.ItemsSource = _steps;
        foreach (UpdateStage s in Enum.GetValues<UpdateStage>().Where(s => s != UpdateStage.Done))
            _steps.Add(new StepItem(s, StageName(s)));
        TaskbarItemInfo = new TaskbarItemInfo();

        // 설정 파일을 손으로 고쳤거나 손상돼도 고급 설정 창과 같은 범위로 (틀린 값이면 기본값)
        _baud = _settings.GetInt("Baud", 115200);
        if (_baud is not (115200 or 230400 or 460800)) _baud = 115200;
        _romBaud = _settings.GetInt("RomBaud", 19200);
        if (!RomBaudChoices.Contains(_romBaud)) _romBaud = 19200;
        _oscMHz = _settings.GetDouble("OscMHz", 20);
        if (!double.IsFinite(_oscMHz) || _oscMHz < 5 || _oscMHz > 35) _oscMHz = 20;
        _eraseAll = _settings.GetBool("EraseAll", true);
        _autoNext = _settings.GetBool("AutoNext", false);
        ApplyTheme(_settings.Get("Theme", "System"));
        SyncMenus();
        RefreshRecent();

        RestoreWindow();
        _loading = false;

        string last = _settings.Get("LastFile", "");
        if (last.Length > 0 && File.Exists(last)) LoadImage(last, quiet: true);
        SetIdle();
        _ = RefreshPortsAsync(_settings.Get("Port", ""), preferNew: false);
        InitAppUpdate();
        Loaded += (_, _) => StartButton.Focus();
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
        if (dlg.ShowDialog(this) == true) LoadImage(dlg.FileName, quiet: false);
    }

    private void OnRecentClick(object sender, RoutedEventArgs e)
    {
        if (_running || sender is not FrameworkElement { Tag: string path }) return;
        if (!File.Exists(path))
        {
            RemoveRecent(path);
            ShowNotice("파일 없음", path, "이동 또는 삭제됨 · 최근 목록에서 제외");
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
                throw new InvalidDataException($"{Path.GetFileName(path)}은(는) .out 파일 아님");
            var fi = new FileInfo(path);
            if (fi.Length > MaxFileBytes) throw new InvalidDataException($"파일 크기 초과 ({fi.Length / 1048576} MB)");
            FirmwareImage img = FirmwareImage.Load(path);
            var issues = img.Validate();
            _image = img;
            _imageOk = !issues.Any(i => i.IsError);
            _imageStamp = (fi.LastWriteTimeUtc, fi.Length);
            FileContent.Visibility = Visibility.Visible;
            FileName.Text = Path.GetFileName(path);
            FilePath.Text = $"{Path.GetDirectoryName(path)} · {fi.LastWriteTime:MM-dd HH:mm}";
            FileSize.Text = $"{img.WordCount * 2 / 1024.0:0.0} KB · 섹터 {(img.UsedSectorText.Length > 0 ? img.UsedSectorText : "없음")} · {img.FormatName}";
            FileCrc.Text = $"0x{img.Crc32:X8}";
            FileIssues.ItemsSource = issues.Count == 0
                ? new[] { new IssueItem(IcoOk, "플래시 범위 · 진입점 · CSM", "Ok") }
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
                    "CCS 플래시 빌드한 F2808 프로젝트의 .out(Debug 또는 Release 폴더) 선택" +
                    (_image != null ? " · 현재 열린 펌웨어 유지" : ""));
            }
            else
            {
                SetIdle();
            }
            return false;
        }
    }

    /// <summary>시작 직전: 디스크의 파일이 바뀌었으면 다시 읽는다 (같은 이름으로 새로 빌드한 경우)</summary>
    private bool EnsureImageCurrent()
    {
        if (_image == null) return false;
        var fi = new FileInfo(_image.Path);
        if (!fi.Exists)
        {
            ShowNotice("펌웨어 파일 없음", _image.Path, "이동 또는 삭제됨 · 파일 다시 선택");
            return false;
        }
        if ((fi.LastWriteTimeUtc, fi.Length) == _imageStamp) return true;
        AddLog(LogLevel.Warn, $"파일 변경 감지 · 다시 읽음: {fi.Name} ({fi.LastWriteTime:HH:mm:ss})");
        uint before = _image.Crc32;
        if (!LoadImage(_image.Path, quiet: false) || !_imageOk) return false;
        if (_image.Crc32 != before) ShowToast($"파일 변경 감지 · 다시 읽음 · CRC32 0x{_image.Crc32:X8}");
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
            return (DropKind.Ok, file, items.Length > 1 ? $"{items.Length}개 중 첫 .out 파일만 열기" : "");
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
                ? $"폴더 안 .out {outs.Length}개 중 최신 파일 ({Path.GetRelativePath(folder, newest)})"
                : $"폴더 안 {Path.GetRelativePath(folder, newest)}");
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
            DropKind.Ok => ($"놓으면 {Path.GetFileName(path)} 열기", detail.Length > 0 ? detail : "TI 링커 출력 (.out)"),
            DropKind.Busy => ("업데이트 중 파일 변경 불가", "완료 또는 취소(Esc) 후 다시 놓기"),
            DropKind.NotOut => (".out 파일만 가능", $"{Path.GetFileName(path)}은(는) .out 아님 · CCS 빌드 결과 폴더(Debug · Release)의 .out 사용"),
            DropKind.NoOutInFolder => ("폴더 안에 .out 없음", "CCS 프로젝트 폴더, Debug · Release 폴더 또는 .out 파일 사용"),
            DropKind.Virtual => ("폴더에 먼저 저장 필요", "메일 첨부·압축 파일 안의 파일은 바로 열기 불가 · 바탕 화면 등에 저장 후 끌어오기"),
            _ => ("파일 크기 초과", $"{Path.GetFileName(path)} 64 MB 초과 · 펌웨어 .out 여부 확인"),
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

    /// <summary>왼쪽 패널에는 지금 파일을 뺀 최근 3개, 파일 메뉴에는 전부</summary>
    private void RefreshRecent()
    {
        string current = _image?.Path ?? "";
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
        RecentMenu.IsEnabled = items.Count > 0 && !_running;
    }

    // ───────────── COM 포트 ─────────────

    private string? SelectedPort => (PortBox.SelectedItem as PortInfo)?.Name;

    private void OnRefreshPorts(object sender, RoutedEventArgs e) => _ = RefreshPortsAsync(SelectedPort ?? "", preferNew: false);

    /// <summary>
    /// 포트 목록을 다시 읽는다 (WMI 장치 이름 포함, UI 스레드 밖).
    /// preferNew: USB를 새로 꽂았을 때 새로 생긴 포트를 고른다
    /// </summary>
    private async Task RefreshPortsAsync(string select, bool preferNew)
    {
        var before = (PortBox.ItemsSource as IEnumerable<PortInfo>)?.Select(p => p.Name).ToHashSet() ?? [];
        IReadOnlyList<PortInfo> ports = await Task.Run(() => PortInfo.Enumerate());
        if (_running) { _portRefreshPending = true; return; }

        PortInfo? pick = null;
        if (preferNew && before.Count > 0) pick = ports.FirstOrDefault(p => !before.Contains(p.Name));
        pick ??= ports.FirstOrDefault(p => p.Name == select)
              ?? ports.FirstOrDefault(p => p.LooksUsbSerial)
              ?? ports.FirstOrDefault();
        _loading = true;
        PortBox.ItemsSource = ports;
        PortBox.SelectedItem = pick;
        _loading = false;
        if (preferNew && pick != null && !before.Contains(pick.Name)) ShowToast($"{pick.Display} 연결됨");
        SetIdle();
    }

    private void OnPortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (SelectedPort is string p)
        {
            _settings.Set("Port", p);
            _settings.Save();
        }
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

    private void OnAutoNextMenu(object sender, RoutedEventArgs e)
    {
        _autoNext = AutoNextMenu.IsChecked;
        _settings.Set("AutoNext", _autoNext);
        _settings.Save();
        SetIdle();
    }

    private void OnThemeMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string t }) return;
        _settings.Set("Theme", t);
        _settings.Save();
        ApplyTheme(t);
        SyncMenus();
    }

    private static void ApplyTheme(string t) =>
        Application.Current.ThemeMode = t switch { "Light" => ThemeMode.Light, "Dark" => ThemeMode.Dark, _ => ThemeMode.System };

    private void SyncMenus()
    {
        Baud115.IsChecked = _baud == 115200;
        Baud230.IsChecked = _baud == 230400;
        Baud460.IsChecked = _baud == 460800;
        Baud115.IsEnabled = Baud230.IsEnabled = Baud460.IsEnabled = AdvancedMenu.IsEnabled = !_running;
        AutoNextMenu.IsChecked = _autoNext;
        string theme = _settings.Get("Theme", "System");
        ThemeSystem.IsChecked = theme == "System";
        ThemeLight.IsChecked = theme == "Light";
        ThemeDark.IsChecked = theme == "Dark";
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
        root.Children.Add(Lbl("크리스탈 _MHz · SYSCLK = 크리스탈 × PLL DIV / 2 ≤ 100 MHz", osc));
        root.Children.Add(osc);
        var rom = new ComboBox { MinHeight = 40, Margin = new Thickness(0, 0, 0, 12) };
        foreach (int b in RomBaudChoices) rom.Items.Add(new ComboBoxItem { Content = $"{b:N0} bps", Tag = b });
        rom.SelectedItem = rom.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (int)i.Tag == _romBaud) ?? rom.Items[1];
        root.Children.Add(Lbl("_ROM 부트 보율 (자동 보율 맞춤 단계)", rom));
        root.Children.Add(rom);
        var erase = new CheckBox { Content = "이미지가 쓰지 않는 섹터도 지우기(_E)", IsChecked = _eraseAll, Margin = new Thickness(0, 0, 0, 8) };
        root.Children.Add(erase);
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
            err.Text = ok ? "" : "크리스탈 주파수: 5~35 사이 숫자 입력";
        };
        save.Click += (_, _) =>
        {
            if (!OscValid(out double v))
            {
                err.Text = "크리스탈 주파수: 5~35 사이 숫자 입력";
                osc.Focus();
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
        w.Loaded += (_, _) => osc.Focus();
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

    private void OnOpenLoaderFolder(object sender, RoutedEventArgs e) => OpenFolder(Loaders.FolderPath);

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
        else if (StartButton.IsEnabled) StartUpdate(auto: false);
    }

    private void OnCancelKey(object sender, ExecutedRoutedEventArgs e)
    {
        if (_running) RequestCancel();
    }

    private void OnStartStop(object sender, RoutedEventArgs e)
    {
        // 시작 버튼이 같은 자리에서 '취소'로 바뀌므로, 바뀐 직후의 두 번째 클릭(더블클릭)은 무시
        if ((DateTime.UtcNow - _buttonChangedAt).TotalMilliseconds < 500) return;
        if (_running) RequestCancel();
        else if (_image == null) OpenFileDialogAndLoad();
        else StartUpdate(auto: false);
    }

    private async void StartUpdate(bool auto)
    {
        if (_running) return;
        if (!EnsureImageCurrent() || _image == null || !_imageOk) return;
        UpdateOptions opt = Options();
        if (SelectedPort is not string port)
        {
            ShowNotice("COM 포트 없음", "USB-시리얼 변환기 연결 시 자동 인식", "PC COM 포트 사용 시 ↻ 클릭");
            return;
        }

        LoaderSet loaders;
        try
        {
            // exe 옆 loaders 폴더(외부 로더)는 장치에서 실행되는 코드라 프로그램을 켤 때마다 한 번 확인
            if (Loaders.ExternalPresent && _useExternalLoaders == null)
                _useExternalLoaders = ConfirmDialog.Show(this, "외부 로더 사용 확인",
                    $"· 프로그램 옆 loaders 폴더에 로더 있음 (프로그램에 포함된 것 아님)\n· {Loaders.FolderPath}\n· 시험용이 아니면 포함된 로더 사용",
                    "외부 로더 사용", "포함된 로더 사용");
            loaders = Loaders.Load(_useExternalLoaders == true);
            if (Loaders.IsExternal(loaders)) AddLog(LogLevel.Warn, $"외부 로더 사용: {loaders.Source}");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            ShowNotice("업데이트용 로더 없음", ex.Message, "도구 › 로더 폴더 열기 → stage1.bin, kernel.bin 넣기");
            return;
        }

        FirmwareImage image = _image;
        _session = null;
        _cts = new CancellationTokenSource();
        _running = true;
        _lastFailed = false;
        foreach (StepItem s in _steps) s.Reset();
        SetRunningUi();
        AgvText.Text = "–";
        AgvText.ClearValue(TextBlock.ForegroundProperty);
        SetState(IcoSync, $"{port} 여는 중", "", null);
        AddLog(LogLevel.Info, $"시작: {port}, 파일 {Path.GetFileName(image.Path)} (CRC32 0x{image.Crc32:X8}), 목표 {opt.TargetBaud} bps, 크리스탈 {opt.OscMHz} MHz, 로더 {loaders.Source}");

        DateTime? fileTime = File.Exists(image.Path) ? File.GetLastWriteTime(image.Path) : null;
        var progress = new Progress<UpdateProgress>(OnProgress);
        void Log(LogLevel l, string m) => Dispatcher.InvokeAsync(() => AddLog(l, m));
        CancellationToken ct = _cts.Token;
        bool opened = false;
        bool chainNext = false;
        var sw = Stopwatch.StartNew();
        try
        {
            UpdateResult r = await Task.Run(() =>
            {
                using ISerialLink link = port == PortInfo.DemoPort && PortInfo.DemoEnabled
                    ? DemoDevice(loaders, opt)
                    : new SerialPortLink(port, opt.RomBaud);
                opened = true;
                var session = new UpdateSession(link, loaders, image, opt, progress, Log);
                _session = session;
                session.AgvRead += a => Dispatcher.InvokeAsync(() => ShowAgv(a));
                // 지우기 전(장치는 아직 그대로) 대상 확인: 화면 스레드에서 묻고 답을 기다림
                session.ConfirmTarget = agv => Dispatcher.Invoke(() => ConfirmTarget(agv, image));
                return session.Run(ct);
            });
            _settings.Set("LastResult", $"ok|{r.Elapsed.TotalSeconds:0.0}|{DateTime.Now:MM-dd HH:mm}");
            string sectors = r.ErasedSectors is { Count: > 0 } es ? $"erased {string.Join("", es)}" : "unchanged";
            AddResult(AppLog.History(port, image.Path, image.Crc32, "ok", r.Elapsed.TotalSeconds, r.Baud,
                (r.BaudFellBack ? $"fallback from {r.RequestedBaud}; " : "") + sectors, r.Agv, fileTime));
            string fell = r.BaudFellBack
                ? $"\n· {r.RequestedBaud:N0} bps 실패 → {r.Baud:N0} bps로 진행\n· 이 보드는 설정 › 통신 속도 {r.Baud:N0}로 두면 회당 1~2초 단축"
                : "";
            ShowResult(true, r.Unchanged ? $"이미 같은 펌웨어 · 변경 없음 · {r.Elapsed.TotalSeconds:0.0}초" : $"완료 · {r.Elapsed.TotalSeconds:0.0}초",
                $"부트 점퍼 제거 후 장치 전원 재투입 → {(r.Unchanged ? "기존" : "새")} 펌웨어로 시작{fell}\n{(r.Agv != null ? r.Agv.Text + " · " : "")}CRC32 0x{r.Crc32:X8} · {r.Baud:N0} bps · 재전송 {r.Retries}회");
            Notify(ok: true);
            chainNext = _autoNext;
        }
        catch (OperationCanceledException)
        {
            bool touched = _session?.FlashTouched == true;
            AddLog(LogLevel.Warn, _closeAfterRun ? "창 닫기로 중단" : "사용자 취소");
            AddResult(AppLog.History(port, image.Path, image.Crc32, "cancel", sw.Elapsed.TotalSeconds, _session?.CurrentBaud ?? 0, touched ? AppLog.FlashErased : "", _session?.Agv, fileTime));
            ShowResult(false, touched ? "취소됨 · 장치에 펌웨어 없음" : "취소됨 · 장치는 그대로", touched
                ? "플래시 삭제 후 중단 · 케이블·부트 점퍼 유지, 장치 전원 재투입 후 다시 시도(F5)"
                : "장치 변경 없음");
        }
        catch (Exception ex) when (ex is LinkException or DeviceException or InvalidOperationException or InvalidDataException
                                       or IOException or UnauthorizedAccessException or TimeoutException or ArgumentException)
        {
            bool touched = _session?.FlashTouched == true;
            // 다음 장치 자동 대기 중 시간 초과 · 변환기 분리: 실패가 아니라 대기 종료
            bool waitingTimeout = auto && ex is LinkException or IOException && _session?.Stage == UpdateStage.WaitDevice && !touched;
            AddLog(waitingTimeout ? LogLevel.Info : LogLevel.Error, ex is LinkException { Detail: string d } ? $"{ex.Message} ({d})" : ex.Message);
            if (waitingTimeout)
            {
                // 다음 장치 자동 대기 중 시간 초과: 실패가 아니라 대기 종료
                foreach (StepItem s in _steps) s.Reset();
                SetState(IcoReady, "다음 장치 대기 종료", "다음 장치 연결 후 업데이트 시작(F5)", null);
            }
            else
            {
                var (what, fix) = Explain(ex, port, opened, touched);
                AddResult(AppLog.History(port, image.Path, image.Crc32, "fail", sw.Elapsed.TotalSeconds, _session?.CurrentBaud ?? 0,
                               $"{(touched ? AppLog.FlashErased + "; " : "")}{_session?.Stage}: {ex.Message}", _session?.Agv, fileTime));
                _settings.Set("LastResult", $"fail|0|{DateTime.Now:MM-dd HH:mm}");
                string stage = _session != null ? StageName(_session.Stage) : "포트 열기";
                ShowResult(false, touched ? $"{stage} 실패 · 장치에 펌웨어 없음" : $"{stage} 실패 · 장치는 그대로", $"{what}\n{fix}");
                Notify(ok: false);
            }
        }
        finally
        {
            _running = false;
            _cts?.Dispose();
            _cts = null;
            _settings.Save();
            SetIdleControls();
            UpdateMetricsIdleSide();
            UpdateStatusBar();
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
        if (chainNext) await WaitNextDevice();
    }

    /// <summary>
    /// 지우기 직전 확인 (작업 스레드가 기다림). 이 펌웨어 파일로 성공했던 AGV TYPE과 다르거나 EEPROM 값을 믿을 수 없으면 물음.
    /// 기본 버튼 · Esc는 '중단'(장치 변경 없음)
    /// </summary>
    private bool ConfirmTarget(AgvIdentity? agv, FirmwareImage image)
    {
        if (_cts?.IsCancellationRequested == true) return false;
        int[] known = AppLog.KnownAgvTypes(Path.GetFileName(image.Path));
        string? reason = AgvCheck.Reason(agv, known);
        if (reason == null) return true;
        AddLog(LogLevel.Warn, $"대상 확인: {reason}");
        Notify(ok: false);
        bool go = ConfirmDialog.Show(this, "이 장치에 쓸지 확인",
            $"· {reason}\n· 아직 장치는 그대로 (중단하면 변경 없음)\n· 파일: {Path.GetFileName(image.Path)}",
            "이 장치에 쓰기", "중단");
        AddLog(go ? LogLevel.Warn : LogLevel.Info, go ? "대상 확인: 사용자가 쓰기 선택" : "대상 확인: 중단");
        return go;
    }

    /// <summary>예외를 현장 문구로: 무엇이 왜 · 무엇을 할지. 원문은 기록에만</summary>
    private static (string What, string Fix) Explain(Exception ex, string port, bool opened, bool touched)
    {
        string retry = touched
            ? "케이블·부트 점퍼 유지, 장치 전원 재투입 후 다시 시도(F5) · 다시 쓰면 복구됨"
            : "장치 전원 재투입 후 다시 시도(F5)";
        return ex switch
        {
            UnauthorizedAccessException when !opened => ($"{port} 다른 프로그램에서 사용 중", "SDFlash · 터미널 프로그램 종료 후 다시 시도(F5)"),
            IOException or ArgumentException when !opened => ($"{port} 열기 실패", "USB-시리얼 변환기 재연결, 포트 선택 후 다시 시도(F5)"),
            IOException or UnauthorizedAccessException or TimeoutException => ("통신 끊김 (케이블 또는 USB 변환기 분리)", retry),
            LinkException le => (le.Message, le.Fix ?? retry),
            DeviceException { Command: Cmd.Erase or Cmd.Program } de =>
                ($"장치가 플래시 {(de.Command == Cmd.Erase ? "지우기" : "쓰기")} 오류 보고 ({Status.Describe(de.StatusCode)})", retry + " · 반복되면 보드 점검"),
            DeviceException de => ($"장치 오류 보고 · {de.Message}", retry),
            _ => (ex.Message, retry),
        };
    }

    /// <summary>연속 작업: 3초 뒤 다음 장치를 자동으로 기다림 (그 사이 다른 조작을 하면 취소)</summary>
    private async Task WaitNextDevice()
    {
        int mark = _idleGen;
        FooterText.Text = "3초 뒤 다음 장치 대기 · 설정에서 끄기 가능";
        await Task.Delay(3000);
        if (_running || _idleGen != mark || !_autoNext || _image == null) { UpdateFooter(); return; }
        StartUpdate(auto: true);
    }

    private void RequestCancel()
    {
        CancellationTokenSource? cts = _cts;
        if (cts == null || cts.IsCancellationRequested) return;
        if (_session?.FlashTouched == true)
        {
            bool stop = ConfirmDialog.Show(this, "업데이트 중단 확인",
                "· 플래시 삭제 시작됨\n· 지금 중단 시 장치에 펌웨어 없는 상태로 남음\n" +
                "· 지우는 중인 섹터는 끝까지 지운 뒤 멈춤 (최대 15초)\n" +
                "· 케이블·부트 점퍼 유지 후 다시 업데이트하면 복구",
                "업데이트 중단", "계속 진행");
            if (!stop) return;
        }
        // 확인 창이 떠 있는 동안 작업이 끝났거나 (자동 대기로) 다음 작업이 시작됐으면 아무것도 하지 않음
        if (!_running || !ReferenceEquals(_cts, cts) || cts.IsCancellationRequested) return;
        cts.Cancel();
        StartButton.IsEnabled = false;
        SetButton(_session?.Stage == UpdateStage.Erase ? "취소하는 중… (섹터 지우기 끝나면)" : "취소하는 중…");
    }

    // ───────────── 진행 표시 ─────────────

    private void OnProgress(UpdateProgress p)
    {
        if (!_running) return;
        foreach (StepItem s in _steps)
        {
            if (s.Stage < p.Stage) s.Complete(p.Elapsed);
            else if (s.Stage == p.Stage) s.Start(p.Elapsed);
        }
        bool waiting = p.Stage == UpdateStage.WaitDevice;
        Bar.IsIndeterminate = waiting;
        Bar.Value = p.Overall;
        TaskbarItemInfo.ProgressState = waiting ? TaskbarItemProgressState.Indeterminate : TaskbarItemProgressState.Normal;
        TaskbarItemInfo.ProgressValue = p.Overall;
        SetMetrics(("진행", waiting ? "–" : $"{p.Overall * 100:0}%"),
                   ("경과 / 남은 시간", p.Remaining is TimeSpan rem && !waiting
                       ? $"{p.Elapsed.TotalSeconds:0}초 / 약 {Math.Ceiling(rem.TotalSeconds):0}초"
                       : $"{p.Elapsed.TotalSeconds:0}초"),
                   ("통신 속도", $"{p.Baud:N0} bps"));
        if (waiting)
            SetState(IcoPower, "부트 점퍼 꽂고 장치 전원 켜기", p.Message, null);
        else if (p.Stage == UpdateStage.Erase && _session?.FlashTouched == true)
            SetState(IcoWarn, "플래시 지우는 중 · 전원 · 케이블 분리 금지", p.Message, "SystemFillColorCautionBrush");
        else
            SetState(IcoSync, StageName(p.Stage), p.Message, null);
    }

    private void SetMetrics((string Label, string Value) a, (string Label, string Value) b, (string Label, string Value) c)
    {
        M1Label.Text = a.Label; M1.Text = a.Value;
        M2Label.Text = b.Label; M2.Text = b.Value;
        M3Label.Text = c.Label; M3.Text = c.Value;
    }

    private void SetIdle()
    {
        if (_running || _loading) return;
        _idleGen++;
        _lastFailed = false;
        SetIdleControls();
        foreach (StepItem s in _steps) s.Reset();
        Bar.IsIndeterminate = false;
        Bar.Value = 0;
        MetricsPanel.Opacity = 1;
        TaskbarItemInfo.ProgressState = TaskbarItemProgressState.None;

        if (_image == null)
            SetState(IcoOpen, "펌웨어 .out 파일 선택", "아래 버튼(Ctrl+O) 또는 최근 파일에서 선택 · .out 파일이나 CCS 프로젝트 폴더를 창에 끌어다 놓기 가능", null);
        else if (!_imageOk)
            SetState(IcoError, "사용 불가 파일", "왼쪽 검사 결과 확인", "SystemFillColorCriticalBrush");
        else if (PortBox.SelectedItem == null)
            SetState(IcoWarn, "COM 포트 없음", "USB-시리얼 변환기 연결 시 자동 인식", "SystemFillColorCautionBrush");
        else
            SetState(IcoReady, "준비됨", "① 케이블 연결  ② 부트 점퍼 꽂기  ③ 업데이트 시작(F5)  ④ 장치 전원 켜기", null);

        UpdateMetricsIdleSide();
        FilePath.Text = _image == null ? ".out 파일 · 창 아무 곳에나 끌어다 놓기 가능" : FilePath.Text;
        BaudHint.Text = _baud > 115200
            ? $"통신 속도 {_baud:N0} bps · 보드 트랜시버 지원 필요 (실패 시 115,200으로 자동 하향) · 설정 메뉴에서 변경"
            : $"통신 속도 {_baud:N0} bps · 설정 메뉴에서 변경";
        UpdateStatusBar();
    }

    /// <summary>대기 화면 지표: 예상 시간 · 오늘 실적 · 통신 속도 (통신 속도는 항상 셋째 칸)</summary>
    private void UpdateMetricsIdleSide()
    {
        var (ok, fail) = AppLog.Today();
        string today = ok + fail == 0 ? "–" : fail == 0 ? $"성공 {ok}" : $"성공 {ok} · 실패 {fail}";
        if (_lastFailed)
        {
            M2Label.Text = "오늘";
            M2.Text = today;
            return;
        }
        SetMetrics(("예상 시간", EstimateText()), ("오늘", today), ("통신 속도", $"{_baud:N0} bps"));
    }

    private string EstimateText()
    {
        if (_image == null || !_imageOk) return "–";
        try
        {
            double sec = new UpdateSession(new NullLink(), Loaders.Load(_useExternalLoaders == true), _image, Options()).EstimateSeconds();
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
        string port = SelectedPort ?? "포트 없음";
        StatusLeft.Text = $"{port} · {_baud:N0} bps · 크리스탈 {_oscMHz:0.###} MHz · ROM {_romBaud:N0} bps" +
                          (_eraseAll ? "" : " · 사용 섹터만 지움") + (_autoNext ? " · 다음 장치 자동 대기" : "");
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
            SetButton("펌웨어 열기… (Ctrl+O)");
        }
        else
        {
            StartButton.IsEnabled = ready;
            SetButton(_lastFailed ? "다시 시도 (F5)" : "업데이트 시작 (F5)");
        }
        OpenButton.Content = _image == null ? "열기…" : "바꾸기…";
        RecentList.IsEnabled = true;
        ConnectionPanel.IsEnabled = true;
        UpdateFooter();
        SyncMenus();
    }

    private void UpdateFooter() =>
        FooterText.Text = _running ? "Esc 취소" : _image == null ? "Ctrl+O 열기 · F6 영역 이동" : "F5 시작 · F6 영역 이동";

    private void SetRunningUi()
    {
        StartButton.IsEnabled = true;
        SetButton("취소 (Esc)");
        UpdateFooter();
        RecentList.IsEnabled = false;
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
            foreach (StepItem s in _steps) s.Complete(null);
            Bar.IsIndeterminate = false;
            Bar.Value = 1;
            M1Label.Text = "진행";
            M1.Text = "100%";
            TaskbarItemInfo.ProgressState = TaskbarItemProgressState.Normal;
            TaskbarItemInfo.ProgressValue = 1;
            SetState(IcoOk, title, detail, "SystemFillColorSuccessBrush");
        }
        else
        {
            _lastFailed = true;
            foreach (StepItem s in _steps) s.FailIfActive();
            Bar.IsIndeterminate = false;
            MetricsPanel.Opacity = 0.5;     // 멈춘 시점의 값: 정상 값처럼 보이지 않게
            M3Label.Text = "마지막 통신 속도";
            TaskbarItemInfo.ProgressState = TaskbarItemProgressState.Error;
            bool cancelled = title.StartsWith("취소", StringComparison.Ordinal);
            bool deviceIntact = title.EndsWith("장치는 그대로", StringComparison.Ordinal);
            // 장치를 건드리지 않은 취소는 주의 색, 펌웨어가 지워진 상태면 위험 색
            SetState(cancelled ? IcoCancel : IcoError, title, detail,
                     cancelled && deviceIntact ? "SystemFillColorCautionBrush" : "SystemFillColorCriticalBrush");
        }
    }

    /// <summary>시작 전 문제 · 파일 오류 등: 무엇 · 해결법을 상태 영역에 (모달 창 없이)</summary>
    private void ShowNotice(string title, string message, string fix)
    {
        if (_running) return;
        SetIdle();
        SetState(IcoWarn, title, string.IsNullOrEmpty(fix) ? message : $"{message}\n{fix}", "SystemFillColorCautionBrush");
    }

    private void SetState(string icon, string title, string detail, string? brushKey)
    {
        StateIcon.Text = icon;
        StateText.Text = title;
        StateDetail.Text = detail;
        StateDetail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (brushKey != null) StateIcon.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        else StateIcon.SetResourceReference(TextBlock.ForegroundProperty, "AccentFillColorDefaultBrush");
    }

    /// <summary>끝났을 때: 소리 · 작업 표시줄 깜빡임 (기사가 장치를 보고 있어도 알 수 있게)</summary>
    private void Notify(bool ok)
    {
        if (ok) System.Media.SystemSounds.Asterisk.Play();
        else System.Media.SystemSounds.Hand.Play();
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

    internal static string StageName(UpdateStage s) => s switch
    {
        UpdateStage.WaitDevice => "장치 연결",
        UpdateStage.LoadStage1 => "1단 로더",
        UpdateStage.SwitchBaud => "고속 전환",
        UpdateStage.LoadKernel => "커널",
        UpdateStage.Erase => "지우기",
        UpdateStage.Program => "쓰기",
        UpdateStage.Verify => "검증",
        UpdateStage.Finalize => "진입점",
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
        bool atEnd = !scroll || IsScrolledToEnd(LogList);
        if (_lastResult != null && _lastResult.FirmwareKey != r.FirmwareKey)
            _results.Add(new ResultRow(null, $"펌웨어 변경 · {r.FileText}"));
        var row = new ResultRow(r, null);
        _results.Add(row);
        _lastResult = r;
        while (_results.Count > 400) _results.RemoveAt(0);
        // 끝 따라가기: 사용자가 위로 올려 읽는 중이면 따라가지 않음
        if (scroll && atEnd) LogList.ScrollIntoView(row);
        LogEmpty.Visibility = _results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (scroll && AppLog.HistoryPending > 0)
            ShowNotice2($"결과 {AppLog.HistoryPending}건 history.csv에 아직 못 씀 · Excel 등에서 열려 있으면 닫기 (다음 기록 때 함께 씀)");
    }

    /// <summary>
    /// 오른쪽 영역이 낮으면(1366×768 · 150% 배율 등) 단계 목록을 접고 여백을 줄여, 상태 · 기록 · 시작 버튼이 다 보이게
    /// </summary>
    private void OnRightPaneSizeChanged(object sender, SizeChangedEventArgs e)
    {
        bool compact = e.NewSize.Height < 420;
        StepList.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        StatePanel.Margin = compact ? new Thickness(24, 12, 24, 8) : new Thickness(24, 20, 24, 16);
    }

    /// <summary>상태 막대 알림 (작업 중에도 표시, 상태 영역은 건드리지 않음)</summary>
    private void ShowNotice2(string text)
    {
        AddLog(LogLevel.Warn, text);
        ShowToast(text);
    }

    private static bool IsScrolledToEnd(DependencyObject list)
    {
        ScrollViewer? sv = FindChild<ScrollViewer>(list);
        return sv == null || sv.ScrollableHeight <= 0 || sv.VerticalOffset >= sv.ScrollableHeight - 1;
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            DependencyObject c = VisualTreeHelper.GetChild(parent, i);
            if (c is T t) return t;
            if (FindChild<T>(c) is T found) return found;
        }
        return null;
    }

    private void OnCopyLog(object sender, RoutedEventArgs e) => CopyLog(_log);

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
            ShowToast($"기록 {n}줄 복사됨");
        }
        catch (COMException)
        {
            ShowToast("클립보드 사용 중 (다른 프로그램) · 잠시 후 다시 복사");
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
            Owner = this, Title = "기록", Width = 800, Height = 560, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = FontFamily, FontSize = 14, UseLayoutRounding = true,
        };
        var view = new CollectionViewSource { Source = _log }.View;
        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var top = new Grid { Margin = new Thickness(12, 12, 12, 8) };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var level = new ComboBox { MinHeight = 40, Width = 140, Margin = new Thickness(0, 0, 8, 0), ToolTip = "레벨" };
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
            ItemsSource = view, BorderThickness = new Thickness(0), Padding = new Thickness(12),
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

        var bar = new Grid { Margin = new Thickness(12) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var follow = new CheckBox { Content = "끝 따라가기", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
        bar.Children.Add(follow);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        Grid.SetColumn(buttons, 1);
        var copy = new Button { Content = "보이는 기록 복사", MinHeight = 40, Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 8, 0) };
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
        Rect r = WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;
        if (r.IsEmpty) return;
        _settings.Set("WinX", r.Left);
        _settings.Set("WinY", r.Top);
        _settings.Set("WinW", r.Width);
        _settings.Set("WinH", r.Height);
        _settings.Set("WinMax", WindowState == WindowState.Maximized);
    }

    /// <summary>시연용 가상 장치: EEPROM에 TYPE 181 · ID 3 (DSPU_DEMO_AGV로 변경), 보율만큼 실제 대기</summary>
    private static SimulatedDevice DemoDevice(LoaderSet loaders, UpdateOptions opt)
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
        return new SimulatedDevice(loaders.Stage1.Entry, loaders.Kernel.Entry, opt.OscMHz, opt.RomBaud) { Eeprom = ee, PaceWithBaud = true };
    }

    /// <summary>EEPROM에서 읽은 AGV TYPE·ID 표시. 체크섬 불일치 · 빈 EEPROM은 주의 색</summary>
    private void ShowAgv(AgvIdentity a)
    {
        AgvText.Text = a.Blank ? "EEPROM 비어 있음" : $"TYPE {a.Type} · ID {a.Id}";
        AgvText.ToolTip = a.Text;
        if (a.Blank || !a.ChecksumOk || !a.InRange)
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
            if (_closeAfterRun)
            {
                ShowToast("멈추는 중 · 끝나면 창이 닫힘");
                return;
            }
            bool stop = ConfirmDialog.Show(this, "업데이트 진행 중",
                "· 지금 닫으면 업데이트 중단\n· 플래시 삭제 후라면 장치에 펌웨어 없는 상태로 남음\n· 기록을 남기고 닫힘 (지우는 중이면 그 섹터가 끝난 뒤)",
                "중단하고 닫기", "계속 진행");
            if (!stop || !_running) return;
            _closeAfterRun = true;
            _abortedClose = true;
            _cts?.Cancel();
            StartButton.IsEnabled = false;
            SetButton("멈추는 중… 끝나면 닫힘");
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

    /// <summary>F6 / Shift+F6: 왼쪽(파일 · 포트) → 시작 버튼 → 기록 순서로 영역 이동</summary>
    private void MovePane(bool back)
    {
        UIElement[] panes = [OpenButton.IsEnabled ? OpenButton : PortBox, StartButton, LogList];
        var focused = Keyboard.FocusedElement as DependencyObject;
        int cur = Array.FindIndex(panes, p => focused != null && (p == focused || p.IsAncestorOf(focused)));
        if (cur < 0 && focused != null && LeftPane.IsAncestorOf(focused)) cur = 0;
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

public sealed record RecentItem(string Path)
{
    public string Name => System.IO.Path.GetFileName(Path);
    public string When => File.Exists(Path) ? File.GetLastWriteTime(Path).ToString("MM-dd") : "파일 없음";
}

/// <summary>검사 결과 한 줄. Kind: Ok · Warn · Error (색은 XAML DataTrigger)</summary>
public sealed record IssueItem(string Icon, string Text, string Kind);

public sealed record LogLine(DateTime At, LogLevel Level, string Message)
{
    public string Time => At.ToString("HH:mm:ss");
    public string LevelText => Level switch { LogLevel.Warn => "주의", LogLevel.Error => "오류", _ => "정보" };
}

/// <summary>단계 표시. State(Pending · Active · Done · Failed)에 따라 XAML이 색을 고름</summary>
public sealed class StepItem(UpdateStage stage, string name) : INotifyPropertyChanged
{
    public enum StepState { Pending, Active, Done, Failed }

    private TimeSpan _start;
    private TimeSpan? _took;

    public UpdateStage Stage { get; } = stage;
    public string Name { get; } = name;
    public StepState State { get; private set; }

    public string Icon => State switch { StepState.Done => "\uE73E", StepState.Active => "\uE895", StepState.Failed => "\uE711", _ => "\uEA3A" };
    public string TimeText => _took is TimeSpan t ? $"{t.TotalSeconds:0.0}초" : State == StepState.Active ? "진행 중" : "";

    public void Reset() => Set(StepState.Pending, null);

    public void Start(TimeSpan at)
    {
        if (State == StepState.Active) return;
        _start = at;
        Set(StepState.Active, null);
    }

    public void Complete(TimeSpan? at)
    {
        if (State == StepState.Done) return;
        Set(StepState.Done, at is TimeSpan t && State == StepState.Active ? t - _start : _took);
    }

    public void FailIfActive()
    {
        if (State == StepState.Active) Set(StepState.Failed, null);
    }

    private void Set(StepState s, TimeSpan? took)
    {
        State = s;
        _took = took;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
