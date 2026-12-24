using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using DspUpdater.Core;
using Microsoft.Win32;

namespace DspUpdater;

/// <summary>
/// 프로그램 자동 업데이트: 시작 3초 뒤 확인 → 상태 칩 → '업데이트' → 받기(SHA-256) → 교체 → 바로 다시 시작.
/// 장치 작업 중이거나 다른 창에서 입력 중이면 받아 두기만 하고, 닫을 때나 '다시 시작해 적용'을 누를 때 교체.
/// 확인은 github.com 매니페스트 우선 (사내망에서 api.github.com이 막혀도 동작). 확인 실패는 조용히 넘어감
/// </summary>
public partial class MainWindow
{
    private enum UpdState { None, Available, Downloading, Ready }

    private const string AutoCheckKey = "UpdateAuto";
    private const string SkipKey = "UpdateSkip";
    private const string LastCheckKey = "UpdateLastCheck";

    private UpdState _updState;
    private ReleaseInfo? _updRelease;
    private ReleaseInfo? _updLatest;
    private PendingUpdate? _updPending;
    private CancellationTokenSource? _updCts;
    private double _updProgress;
    private bool _updChecking;
    private string? _updError;      // 새 버전 확인 실패
    private string? _updFail;       // 받기 · 교체 실패, 또는 바로 다시 시작하지 못한 이유
    private bool _updSaving;        // '파일로 저장' 받는 중
    private DateTime? _updCheckedAt;
    private bool _restartAfterClose;
    private Action? _aboutRefresh;
    private Window? _aboutWindow;
    private TextBlock? _aboutStatus;
    private ProgressBar? _aboutBar;
    private object? _aboutKey;

    private bool AutoCheck => _settings.GetBool(AutoCheckKey, true);

    private void InitAppUpdate()
    {
        Updater.CleanupLeftovers();
        if (_settings.Values.Remove("UpdatedFrom", out string? from))
        {
            AddLog(LogLevel.Info, $"프로그램 업데이트 완료: {from} → {Updater.VersionText}");
            Loaded += (_, _) => ShowToast($"프로그램 업데이트 완료, 버전 {Updater.VersionText}");
        }
        else if (_settings.Values.Remove("RolledBackFrom", out string? rolled))
            AddLog(LogLevel.Info, $"{Updater.VersionText} 버전으로 되돌림, {rolled} 버전은 자동 업데이트에서 제외");

        _updPending = Updater.LoadPending(_settings.Values);
        if (_updPending != null) _updState = UpdState.Ready;
        RefreshUpdateUi();

        Loaded += async (_, _) =>
        {
            if (!Updater.CanSelfUpdate || !AutoCheck) return;
            await Task.Delay(3000);
            await CheckForUpdateAsync(manual: false);
        };
        Closed += (_, _) =>
        {
            if (!_restartAfterClose) return;
            try
            {
                Updater.Restart();
            }
            catch (Exception ex)
            {
                App.WriteErrorLog(ex);
                MessageBox.Show($"프로그램을 다시 시작하지 못함, 직접 다시 켜기\n\n{ex.Message}", "DSP Updater", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        };
    }

    private async Task CheckForUpdateAsync(bool manual)
    {
        if (_updChecking || _updState == UpdState.Downloading) return;
        _updChecking = true;
        if (manual) _updFail = null;
        RefreshUpdateUi();
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            ReleaseInfo? r = await Updater.GetLatestAsync(cts.Token);
            _updLatest = r;
            _updError = null;
            _updCheckedAt = DateTime.Now;
            _settings.Set(LastCheckKey, _updCheckedAt.Value.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture));
            _settings.Save();
            if (r == null || !Updater.IsNewer(r.Version))
            {
                _updRelease = null;
                if (_updState == UpdState.Available) _updState = UpdState.None;
            }
            else if (_updPending != null && _updPending.Version >= r.Version)
            {
                _updRelease = r;
                _updState = UpdState.Ready;
            }
            else if (manual || _settings.Get(SkipKey, "") != r.Version.ToString(3))
            {
                _updRelease = r;
                _updState = UpdState.Available;
            }
        }
        catch (Exception ex)
        {
            _updError = ex is UpdateException ue ? $"{ue.Message} {ue.Fix}" :
                ex is OperationCanceledException ? "15초 동안 응답 없음, 네트워크와 프록시 확인" : ex.Message;
        }
        finally
        {
            _updChecking = false;
            RefreshUpdateUi();
        }
    }

    private void RefreshUpdateUi()
    {
        string? text = _updState switch
        {
            UpdState.Available when _updFail != null => "프로그램 업데이트 실패",
            UpdState.Available when _updRelease != null => $"새 버전 {_updRelease.Version.ToString(3)}",
            UpdState.Downloading => $"업데이트 받는 중 {_updProgress:0}%",
            UpdState.Ready when _updPending != null => $"닫을 때 {_updPending.Version.ToString(3)} 적용",
            _ => null,
        };
        UpdateChip.Visibility = text != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateChipText.Text = text ?? "";
        // 정보 창: 상태가 바뀔 때만 다시 만들고, 받는 중 진행률은 글자만 바꿈 (버튼 클릭이 사라지지 않게)
        var key = AboutKey();
        if (_aboutStatus != null && key.Equals(_aboutKey))
        {
            _aboutStatus.Text = AboutStatusText();
            if (_aboutBar != null) _aboutBar.Value = _updProgress;
            return;
        }
        _aboutKey = key;
        _aboutRefresh?.Invoke();
    }

    private object AboutKey() => (_updState, _updChecking, _updError, _updFail, _updCheckedAt, _updRelease?.Version, _updPending?.Version);

    private void OnUpdateChip(object sender, RoutedEventArgs e) => ShowAbout();

    private void OnAbout(object sender, RoutedEventArgs e) => ShowAbout();

    /// <summary>'업데이트': 받기 → 교체 → 다시 시작까지 한 번에</summary>
    private async void StartAppUpdate(ReleaseInfo r)
    {
        if (_updState == UpdState.Downloading) return;
        if (!Updater.CanWriteExeDir())
        {
            FailUpdate($"프로그램 폴더에 쓸 수 없음 ({Path.GetDirectoryName(Updater.ExePath)})\n'파일로 저장'으로 받아 직접 교체");
            return;
        }
        _updFail = null;
        var cts = new CancellationTokenSource();
        _updCts = cts;
        _updState = UpdState.Downloading;
        _updProgress = 0;
        RefreshUpdateUi();
        try
        {
            var progress = new Progress<double>(p =>
            {
                _updProgress = p;
                RefreshUpdateUi();
            });
            _updPending = await Updater.DownloadAsync(r, progress, cts.Token);
            Updater.SavePending(_settings.Values, _updPending);
            _settings.Save();
            _updState = UpdState.Ready;
            AddLog(LogLevel.Info, $"프로그램 {r.Version.ToString(3)} 버전 받음");
        }
        catch (OperationCanceledException)
        {
            _updState = UpdState.Available;
        }
        catch (Exception ex)
        {
            _updState = UpdState.Available;
            FailUpdate(ExplainUpdate(ex), ex);
        }
        finally
        {
            _updCts = null;
            cts.Dispose();
            RefreshUpdateUi();
        }
        if (_updState == UpdState.Ready) RestartToUpdate();
    }

    private static string ExplainUpdate(Exception ex) => ex switch
    {
        UpdateException ue => $"{ue.Message}\n{ue.Fix}",
        System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode code } => $"서버 응답 오류 ({(int)code})\n잠시 뒤 다시 시도",
        System.Net.Http.HttpRequestException =>
            "파일 서버에 연결 실패\n네트워크 확인, 사내망이면 아래 주소 허용 필요\ngithub.com, release-assets.githubusercontent.com",
        IOException => $"파일 받기 실패 ({ex.Message})\n네트워크와 디스크 여유 공간 확인 후 다시 시도",
        _ => ex.Message,
    };

    /// <summary>이유를 정보 창과 상태 칩에 남김 (정보 창을 닫아 둔 사이에 실패해도 보이게)</summary>
    private void FailUpdate(string reason, Exception? ex = null)
    {
        _updFail = reason;
        AddLog(LogLevel.Error, $"프로그램 업데이트 실패: {reason.Replace("\n", ", ", StringComparison.Ordinal)}" + (ex != null ? $" ({ex.Message})" : ""));
        RefreshUpdateUi();
    }

    /// <summary>지금 다시 시작하면 안 되는 이유, 없으면 null</summary>
    private string? RestartBlocker()
    {
        if (_running || _countdown) return "장치 작업 중";
        if (_holdTimer?.IsEnabled == true) return "장치 전원 유지 안내 중";
        if (_updSaving) return "파일 저장 중";
        // 떠 있는 대화상자(파라미터 값 정하기, 파일 열기 등)는 부모 창을 비활성화함: 입력 중인 내용을 잃지 않게
        IEnumerable<Window> windows = _aboutWindow != null ? [_aboutWindow] : Application.Current.Windows.OfType<Window>();
        return windows.Any(w => new WindowInteropHelper(w).Handle is var h && h != IntPtr.Zero && !IsWindowEnabled(h)) ? "다른 창에서 작업 중" : null;
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hwnd);

    /// <summary>받아 둔 버전으로 교체하고 바로 다시 시작. 교체에 실패하면 프로그램을 닫지 않고 이유를 보여 줌</summary>
    private void RestartToUpdate()
    {
        if (_updPending == null || App.IsSessionEnding) return;
        string? blocker = RestartBlocker() ?? (Updater.OtherInstanceRunning() ? "DSP Updater 창이 하나 더 열려 있음" : null);
        if (blocker != null)
        {
            _updFail = $"{blocker}, 아직 다시 시작하지 않음\n끝난 뒤 '다시 시작해 적용' 누르기, 그냥 닫아도 적용됨";
            AddLog(LogLevel.Info, $"프로그램 다시 시작 미룸: {blocker}");
            ShowToast($"새 버전 받음, 다시 시작 미룸: {blocker}");
            RefreshUpdateUi();
            return;
        }
        try
        {
            ApplyPending();
        }
        catch (Exception ex)
        {
            if (ex is UpdateException { DropPending: true })
            {
                DropPending();
                _updState = _updRelease != null ? UpdState.Available : UpdState.None;
            }
            App.WriteErrorLog(ex);
            FailUpdate(ExplainUpdate(ex));
            return;
        }
        _restartAfterClose = true;
        _aboutWindow?.Close();
        Close();
    }

    private void ApplyPending()
    {
        Updater.Apply(_updPending!);
        _settings.Values["UpdatedFrom"] = Updater.VersionText;
        DropPending();
    }

    private void DropPending()
    {
        _updPending = null;
        Updater.SavePending(_settings.Values, null);
        _settings.Save();
    }

    private async void SaveLatestToFile()
    {
        if (_updLatest == null) return;
        var dlg = new SaveFileDialog { FileName = Updater.AssetName, Filter = "프로그램 (*.exe)|*.exe" };
        _updSaving = true;
        try
        {
            if (dlg.ShowDialog(this) != true) return;
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            ShowToast("최신 버전 저장 중…");
            await Updater.DownloadToAsync(_updLatest, dlg.FileName, new Progress<double>(p => ShowToast($"최신 버전 저장 중 {p:0}%")), cts.Token);
            ShowToast("저장 완료");
            Updater.ShowInFolder(dlg.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ExplainUpdate(ex), "파일로 저장", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _updSaving = false;
        }
    }

    /// <summary>
    /// 닫을 때: 받아 둔 exe로 교체 (이름 바꾸기 두 번). 업데이트 중 · Windows 종료 중 · 같은 프로그램 창이 더 있으면 다음에 닫을 때로 미룸
    /// </summary>
    private void ApplyUpdateOnClose()
    {
        if (_updPending == null || !Updater.CanSelfUpdate) return;
        if (App.IsSessionEnding || Updater.OtherInstanceRunning())
        {
            _restartAfterClose = false;
            return;
        }
        try
        {
            ApplyPending();
        }
        catch (Exception ex)
        {
            if (ex is UpdateException { DropPending: true }) DropPending();
            _restartAfterClose = false;
            App.WriteErrorLog(ex);
        }
    }

    // ───────────── 정보 창 ─────────────

    private void ShowAbout()
    {
        var w = new Window
        {
            Owner = this,
            Title = "프로그램 정보",
            Width = 480,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            FontFamily = FontFamily,
            FontSize = 14,
        };
        _aboutWindow = w;
        var root = new StackPanel { Margin = new Thickness(24) };
        w.Content = root;

        void Rebuild()
        {
            root.Children.Clear();
            root.Children.Add(new TextBlock { Text = "DSP Updater", FontSize = 20, FontWeight = FontWeights.SemiBold });
            root.Children.Add(Caption($"버전 {Updater.VersionText} · {Updater.ChannelName}" + (Updater.Commit != null ? $" · {Updater.Commit}" : ""), 4, 16));

            string loaderText;
            try
            {
                loaderText = $"로더: {Loaders.Load(_useExternalLoaders == true).Source}" +
                             (Loaders.ExternalPresent && _useExternalLoaders != true ? $"\n외부 로더 있음: {Loaders.FolderPath}" : "");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                loaderText = $"로더 없음, {Loaders.FolderPath} 폴더에 stage1.bin과 kernel.bin 필요";
            }
            root.Children.Add(Caption(loaderText, 0, 16));

            root.Children.Add(new TextBlock { Text = "프로그램 업데이트", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
            _aboutStatus = new TextBlock { Text = AboutStatusText(), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
            root.Children.Add(_aboutStatus);

            _aboutBar = null;
            if (_updState == UpdState.Downloading)
            {
                _aboutBar = new ProgressBar { Maximum = 100, Value = _updProgress, Margin = new Thickness(0, 0, 0, 12) };
                root.Children.Add(_aboutBar);
            }
            if (_updFail != null)
            {
                bool failed = _updState != UpdState.Ready || _updPending == null;
                var fail = new TextBlock { Text = (failed ? "업데이트 실패: " : "") + _updFail, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
                fail.SetResourceReference(TextBlock.ForegroundProperty, failed ? "SystemFillColorCriticalBrush" : "SystemFillColorCautionBrush");
                root.Children.Add(fail);
            }
            if (_updState != UpdState.None && _updRelease != null && !string.IsNullOrWhiteSpace(_updRelease.Notes))
                root.Children.Add(NotesView(_updRelease.Notes));

            var row = new WrapPanel { Margin = new Thickness(0, 4, 0, 12) };
            if (_updState == UpdState.Available && _updRelease != null && Updater.CanSelfUpdate)
            {
                ReleaseInfo rel = _updRelease;
                row.Children.Add(Btn("업데이트", () => StartAppUpdate(rel), primary: true));
                row.Children.Add(Btn("이 버전 건너뛰기", () =>
                {
                    _settings.Set(SkipKey, rel.Version.ToString(3));
                    _settings.Save();
                    _updState = UpdState.None;
                    RefreshUpdateUi();
                }));
            }
            if (_updState == UpdState.Downloading)
                row.Children.Add(Btn("받기 취소", () => _updCts?.Cancel()));
            if (_updState == UpdState.Ready)
                row.Children.Add(Btn("다시 시작해 적용", RestartToUpdate, primary: true));
            if (_updState is UpdState.None or UpdState.Available && !_updChecking)
                row.Children.Add(Btn("지금 확인", () => _ = CheckForUpdateAsync(manual: true), primary: _updState == UpdState.None));
            if (_updLatest != null)
                row.Children.Add(Btn("파일로 저장…", SaveLatestToFile));
            row.Children.Add(Btn("릴리스 페이지", () => Updater.OpenPage(Updater.ReleasesPage)));
            if (_updState is UpdState.Available or UpdState.Downloading && Updater.CanSelfUpdate)
                root.Children.Add(Caption("받은 뒤 프로그램 바로 다시 시작", 4, 0));
            root.Children.Add(row);

            var auto = new CheckBox { Content = "시작할 때 새 버전 확인", IsChecked = AutoCheck, Margin = new Thickness(0, 0, 0, 12) };
            auto.Click += (_, _) =>
            {
                _settings.Set(AutoCheckKey, auto.IsChecked == true);
                _settings.Save();
            };
            root.Children.Add(auto);

            if (Updater.OldVersionText is string old && Updater.CanSelfUpdate)
            {
                root.Children.Add(Caption($"이전 버전: {old}", 0, 4));
                root.Children.Add(Btn($"{old} 버전으로 되돌리기", () =>
                {
                    if (!ConfirmDialog.Show(w, "이전 버전으로 되돌리기",
                            $"현재 버전 {Updater.VersionText} 삭제 후 {old} 버전으로 다시 시작", $"{old}로 되돌리기", "취소"))
                        return;
                    try
                    {
                        Updater.Rollback();
                        _settings.Values["RolledBackFrom"] = Updater.VersionText;
                        _settings.Set(SkipKey, Updater.VersionText);
                        _updPending = null;
                        Updater.SavePending(_settings.Values, null);
                        _settings.Save();
                        _restartAfterClose = true;
                        w.Close();
                        Close();
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show(w, ex.Message, "되돌리기", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }));
            }

            var close = Btn("닫기", w.Close);
            close.IsCancel = true;
            close.HorizontalAlignment = HorizontalAlignment.Right;
            close.Margin = new Thickness(0, 12, 0, 0);
            root.Children.Add(close);
        }

        Rebuild();
        _aboutRefresh = Rebuild;
        _aboutKey = AboutKey();
        w.Closed += (_, _) =>
        {
            _aboutRefresh = null;
            _aboutStatus = null;
            _aboutBar = null;
            _aboutWindow = null;
        };
        w.ShowDialog();
    }

    private string AboutStatusText() =>
        _updChecking ? "확인 중…"
        : _updState == UpdState.Downloading ? $"받는 중 {_updProgress:0}%"
        : _updState == UpdState.Ready && _updPending != null ? $"{_updPending.Version.ToString(3)} 버전 받음, 다시 시작하면 적용"
        : _updState == UpdState.Available && _updRelease != null ? $"새 버전 {_updRelease.Version.ToString(3)} 있음"
        : _updError != null ? $"확인 실패: {_updError}"
        : _updCheckedAt != null ? $"최신 버전 ({_updCheckedAt:MM-dd HH:mm} 확인)"
        : !Updater.CanSelfUpdate ? "로컬 빌드는 자동 업데이트 안 됨"
        : _settings.Get(LastCheckKey, "") is { Length: > 0 } last ? $"마지막 확인 {last}"
        : "확인한 적 없음";

    /// <summary>'필수' 줄은 경고색 상자에 크고 굵게, 나머지는 간격을 두고 아래에 작게</summary>
    private static ScrollViewer NotesView(string notes)
    {
        var (required, other) = ReleaseNotes.Split(notes);
        var panel = new StackPanel();
        if (required.Count > 0)
        {
            var body = new StackPanel();
            var head = new TextBlock { Text = "필수", FontSize = 18, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
            head.SetResourceReference(TextBlock.ForegroundProperty, "SystemFillColorCautionBrush");
            body.Children.Add(head);
            foreach (string line in required)
                body.Children.Add(new TextBlock { Text = line, FontSize = 14, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) });
            var box = new Border { Child = body, Padding = new Thickness(16, 12, 16, 12), CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(4, 0, 0, 0) };
            box.SetResourceReference(Border.BackgroundProperty, "SystemFillColorCautionBackgroundBrush");
            box.SetResourceReference(Border.BorderBrushProperty, "SystemFillColorCautionBrush");
            panel.Children.Add(box);
        }
        if (other.Count > 0)
            panel.Children.Add(new TextBlock
            {
                Text = string.Join("\n", other), FontSize = 12, LineHeight = 20, TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, required.Count > 0 ? 16 : 0, 0, 0),
            });
        return new ScrollViewer { Content = panel, MaxHeight = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 4, 0, 12) };
    }

    private static TextBlock Caption(string text, double top, double bottom)
    {
        var t = new TextBlock { Text = text, FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, top, 0, bottom) };
        t.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        return t;
    }

    private static Button Btn(string text, Action onClick, bool primary = false)
    {
        var b = new Button { Content = text, MinHeight = 40, Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 0, 8, 8) };
        if (primary) b.SetResourceReference(StyleProperty, "AccentButtonStyle");
        b.Click += (_, _) => onClick();
        return b;
    }
}
