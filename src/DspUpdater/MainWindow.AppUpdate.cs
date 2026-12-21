using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using DspUpdater.Core;
using Microsoft.Win32;

namespace DspUpdater;

/// <summary>
/// 프로그램 자동 업데이트: 시작 3초 뒤 확인 → 상태 칩 → 받기(SHA-256) → 닫을 때 교체.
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
    private string? _updError;
    private DateTime? _updCheckedAt;
    private bool _restartAfterClose;
    private Action? _aboutRefresh;
    private TextBlock? _aboutStatus;
    private object? _aboutKey;

    private bool AutoCheck => _settings.GetBool(AutoCheckKey, true);

    private void InitAppUpdate()
    {
        Updater.CleanupLeftovers();
        if (_settings.Values.Remove("UpdatedFrom", out string? from))
            AddLog(LogLevel.Info, $"프로그램 {Updater.VersionText} 버전으로 업데이트 완료 (이전 {from})");
        else if (_settings.Values.Remove("RolledBackFrom", out string? rolled))
            AddLog(LogLevel.Info, $"{Updater.VersionText} 버전으로 되돌림 · {rolled} 버전은 자동으로 다시 받지 않음");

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
            }
        };
    }

    private async Task CheckForUpdateAsync(bool manual)
    {
        if (_updChecking || _updState == UpdState.Downloading) return;
        _updChecking = true;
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
                ex is OperationCanceledException ? "응답 없음 (15초) · 네트워크 · 프록시 확인" : ex.Message;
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
            UpdState.Available when _updRelease != null => $"새 버전 {_updRelease.Version.ToString(3)}",
            UpdState.Downloading => $"업데이트 받는 중 {_updProgress:0}%",
            UpdState.Ready when _updPending != null => $"{_updPending.Version.ToString(3)} 준비됨 · 닫을 때 적용",
            _ => null,
        };
        UpdateChip.Visibility = text != null ? Visibility.Visible : Visibility.Collapsed;
        UpdateChipText.Text = text ?? "";
        // 정보 창: 상태가 바뀔 때만 다시 만들고, 받는 중 진행률은 글자만 바꿈 (버튼 클릭이 사라지지 않게)
        var key = (_updState, _updChecking, _updError, _updCheckedAt, _updRelease?.Version, _updPending?.Version);
        if (_aboutStatus != null && key.Equals(_aboutKey))
        {
            _aboutStatus.Text = AboutStatusText();
            return;
        }
        _aboutKey = key;
        _aboutRefresh?.Invoke();
    }

    private void OnUpdateChip(object sender, RoutedEventArgs e) => ShowAbout();

    private void OnAbout(object sender, RoutedEventArgs e) => ShowAbout();

    private async void StartUpdateDownload(ReleaseInfo r)
    {
        if (_updState == UpdState.Downloading) return;
        if (!Updater.CanWriteExeDir())
        {
            MessageBox.Show(this, $"프로그램 폴더({Path.GetDirectoryName(Updater.ExePath)}) 쓰기 불가 → 자동 교체 불가\n'파일로 저장'으로 받아 직접 교체",
                "프로그램 업데이트", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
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
            AddLog(LogLevel.Info, $"프로그램 {r.Version.ToString(3)} 버전 받음 · 닫을 때 교체");
        }
        catch (OperationCanceledException)
        {
            _updState = UpdState.Available;
        }
        catch (Exception ex)
        {
            _updState = UpdState.Available;
            _updError = ex is UpdateException ue ? $"{ue.Message} {ue.Fix}" : ex.Message;
        }
        finally
        {
            _updCts = null;
            cts.Dispose();
            RefreshUpdateUi();
        }
    }

    private async void SaveLatestToFile()
    {
        if (_updLatest == null) return;
        var dlg = new SaveFileDialog { FileName = Updater.AssetName, Filter = "프로그램 (*.exe)|*.exe" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
            ShowToast("최신 버전 파일로 저장 중…");
            await Updater.DownloadToAsync(_updLatest, dlg.FileName, new Progress<double>(p => ShowToast($"최신 버전 파일로 저장 중 {p:0}%")), cts.Token);
            ShowToast("저장 완료");
            Updater.ShowInFolder(dlg.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex is UpdateException ue ? $"{ue.Message}\n{ue.Fix}" : ex.Message, "파일로 저장", MessageBoxButton.OK, MessageBoxImage.Warning);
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
            Updater.Apply(_updPending);
            _settings.Values["UpdatedFrom"] = Updater.VersionText;
            Updater.SavePending(_settings.Values, null);
            _settings.Save();
        }
        catch (Exception ex)
        {
            if (ex is UpdateException { DropPending: true })
            {
                Updater.SavePending(_settings.Values, null);
                _settings.Save();
            }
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
            Title = "정보 · 프로그램 업데이트",
            Width = 480,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            FontFamily = FontFamily,
            FontSize = 14,
        };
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
                loaderText = $"업데이트용 로더: {Loaders.Load(_useExternalLoaders == true).Source}" +
                             (Loaders.ExternalPresent && _useExternalLoaders != true ? $" · {Loaders.FolderPath}에 외부 로더 있음 (시작할 때 확인)" : "");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException)
            {
                loaderText = $"업데이트용 로더 없음 · {Loaders.FolderPath} 에 stage1.bin, kernel.bin 필요";
            }
            root.Children.Add(Caption(loaderText, 0, 16));

            root.Children.Add(new TextBlock { Text = "프로그램 업데이트", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
            _aboutStatus = new TextBlock { Text = AboutStatusText(), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
            root.Children.Add(_aboutStatus);

            if (_updState == UpdState.Available && _updRelease != null && !string.IsNullOrWhiteSpace(_updRelease.Notes))
                root.Children.Add(new TextBox
                {
                    Text = _updRelease.Notes.Trim(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 160,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 12), FontSize = 12,
                });

            var row = new WrapPanel { Margin = new Thickness(0, 4, 0, 12) };
            if (_updState == UpdState.Available && _updRelease != null && Updater.CanSelfUpdate)
            {
                ReleaseInfo rel = _updRelease;
                row.Children.Add(Btn($"{rel.Version.ToString(3)} 받기", () => StartUpdateDownload(rel), primary: true));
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
            if (_updState == UpdState.Ready && !_running)
                row.Children.Add(Btn("지금 닫고 다시 시작", () =>
                {
                    _restartAfterClose = true;
                    w.Close();
                    Close();
                }, primary: true));
            if (_updState is UpdState.None or UpdState.Available && !_updChecking)
                row.Children.Add(Btn("지금 확인", () => _ = CheckForUpdateAsync(manual: true), primary: _updState == UpdState.None));
            if (_updLatest != null)
                row.Children.Add(Btn("파일로 저장…", SaveLatestToFile));
            row.Children.Add(Btn("릴리스 페이지", () => Updater.OpenPage(Updater.ReleasesPage)));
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
                root.Children.Add(Caption($"이전 버전 {old} 보관 중", 0, 4));
                root.Children.Add(Btn($"{old} 버전으로 되돌리기", () =>
                {
                    if (!ConfirmDialog.Show(w, "이전 버전으로 되돌리기",
                            $"현재 버전({Updater.VersionText}) 삭제 후 {old} 버전으로 재시작", $"{old}로 되돌리기", "취소"))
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
        _aboutKey = (_updState, _updChecking, _updError, _updCheckedAt, _updRelease?.Version, _updPending?.Version);
        w.Closed += (_, _) =>
        {
            _aboutRefresh = null;
            _aboutStatus = null;
        };
        w.ShowDialog();
    }

    private string AboutStatusText() =>
        _updChecking ? "확인 중…"
        : _updState == UpdState.Downloading ? $"받는 중 {_updProgress:0}%"
        : _updState == UpdState.Ready && _updPending != null ? $"{_updPending.Version.ToString(3)} 버전 받아 둠 · 프로그램 닫을 때 교체"
        : _updState == UpdState.Available && _updRelease != null ? $"새 버전 {_updRelease.Version.ToString(3)} 있음"
        : _updError != null ? $"확인 실패: {_updError}"
        : _updCheckedAt != null ? $"최신 버전 ({_updCheckedAt:MM-dd HH:mm} 확인)"
        : !Updater.CanSelfUpdate ? "로컬 빌드는 자동 업데이트 안 함"
        : _settings.Get(LastCheckKey, "") is { Length: > 0 } last ? $"이번 실행에서는 아직 확인 안 함 · 마지막 확인 {last}"
        : "아직 확인 안 함 · 지금 확인 누르기";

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
