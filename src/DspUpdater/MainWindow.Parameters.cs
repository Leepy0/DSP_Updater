using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

using DspUpdater.Core;

namespace DspUpdater;

/// <summary>파라미터 읽기 · 수정: 펌웨어를 건드리지 않는 단독 작업, 업데이트가 끝난 뒤 같은 연결로 이어서 하는 작업</summary>
public partial class MainWindow
{
    private bool _editing;      // 연결은 끝나고 파라미터를 읽는 중이거나 창이 떠 있음

    private void OnParamAfterMenu(object sender, RoutedEventArgs e) => SetParamAfter(ParamAfterMenu.IsChecked);

    private void OnParamAfterCheck(object sender, RoutedEventArgs e) => SetParamAfter(ParamAfterCheck.IsChecked == true);

    private void SetParamAfter(bool on)
    {
        _paramAfter = on;
        _settings.Set("ParamAfter", on);
        _settings.Save();
        SyncMenus();
    }

    private static ISerialLink OpenLink(string port, LoaderSet loaders, UpdateOptions opt) =>
        port == PortInfo.DemoPort && PortInfo.DemoEnabled ? DemoDevice(loaders, opt) : new SerialPortLink(port, opt.RomBaud);

    /// <summary>포트 닫기. USB 변환기가 빠진 뒤에는 오래 걸리거나 예외가 날 수 있어 작업 스레드에서</summary>
    private async Task CloseLink(ISerialLink? link)
    {
        if (link == null) return;
        try
        {
            await Task.Run(link.Dispose);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            AddLog(LogLevel.Warn, $"포트 닫기 오류: {ex.Message}");
        }
    }

    /// <summary>
    /// 연결된 커널로 EEPROM을 읽어 파라미터 창을 띄우고 닫힐 때까지 기다림. 통신 오류는 결과로 돌려줌 (업데이트 결과를 바꾸지 않게)
    /// </summary>
    private async Task<(bool Ok, AgvIdentity? Agv, string Note)> EditParameters(ParameterSession session)
    {
        _editing = true;
        StartButton.IsEnabled = false;
        SetButton("파라미터 수정 중");
        try
        {
            return await ShowParameters(session);
        }
        finally
        {
            _editing = false;
        }
    }

    private async Task<(bool Ok, AgvIdentity? Agv, string Note)> ShowParameters(ParameterSession session)
    {
        ushort[] words;
        try
        {
            words = await Task.Run(() => session.Read());
        }
        catch (Exception ex) when (ex is LinkException or DeviceException or IOException or InvalidOperationException
                                       or UnauthorizedAccessException or TimeoutException)
        {
            AddLog(LogLevel.Error, $"파라미터 읽기 실패: {ex.Message}");
            return (false, null, "파라미터 읽기 실패, 장치 파라미터 변경 없음");
        }
        AddLog(LogLevel.Info, $"파라미터 읽음 ({(ParamTable.IsNewApp(words) ? "새 앱" : "레거시")} 기준)");
        var w = new ParameterWindow(session, words, AddLog) { Owner = this, FontFamily = FontFamily };
        FitWindow(w, "Param", 1200, 740, 720, 400);
        w.ShowDialog();
        ShowAgv(w.Agv);
        string note = w.SaveFailed ? "파라미터 저장 실패, 전원 껐다 켠 뒤 값 확인"
            : w.SavedCount > 0 ? "파라미터 저장함" : "파라미터 변경 없음";
        return (!w.SaveFailed, w.Agv, note);
    }

    /// <summary>펌웨어는 그대로 두고 파라미터만. .out 파일이 없어도 됨</summary>
    private async void OnParameters(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        if (_countdown) StopCountdown();
        if (SelectedPort is not string port)
        {
            ShowNotice("COM 포트 없음", "USB-시리얼 변환기 꽂기", "");
            return;
        }
        UpdateOptions opt = Options() with { WaitDeviceSeconds = 60 };
        if (PrepareLoaders(null, opt) is not LoaderSet loaders) return;

        SetIdle();
        _autoRun = false;
        _waitSeconds = opt.WaitDeviceSeconds;
        _liveBaud = opt.RomBaud;
        _holdTimer?.Stop();
        _session = null;
        _cts = new CancellationTokenSource();
        _running = true;
        SetRunningUi();
        _stepsShown = false;            // 지우기 · 쓰기 단계가 없는 작업
        UpdateStepVisibility();
        AgvText.Text = "–";
        AgvText.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
        SetState(IcoSync, $"{port} 여는 중", "", null);
        AddLog(LogLevel.Info, $"파라미터 읽기 시작: {port}, 목표 {opt.TargetBaud} bps, 크리스탈 {opt.OscMHz} MHz, 로더 {loaders.Source}");
        var progress = new Progress<UpdateProgress>(OnProgress);
        void Log(LogLevel l, string m) => Dispatcher.InvokeAsync(() => AddLog(l, m));
        CancellationToken ct = _cts.Token;
        ISerialLink? link = null;
        bool opened = false;
        try
        {
            await Task.Run(() =>
            {
                link = OpenLink(port, loaders, opt);
                opened = true;
                var session = new UpdateSession(link, loaders, null, opt, progress, Log);
                _session = session;
                session.AgvRead += a => Dispatcher.InvokeAsync(() => ShowAgv(a));
                session.Connect(ct);
            });
            ct.ThrowIfCancellationRequested();
            SetState(IcoSync, "파라미터 수정 중", "파라미터 창을 닫을 때까지 전원 끄지 말 것, 케이블 빼지 말 것", null);
            Bar.Value = 1;
            var (ok, _, note) = await EditParameters(_session!.Parameters());
            if (ok) ShowResult(true, "완료, 케이블 빼고 전원 다시 켜기", $"{note}, 펌웨어 변경 없음");
            else ShowResult(false, "파라미터 작업 실패", $"{note}\n케이블 꽂은 채 장치 전원 껐다 켜고 파라미터 다시 읽기(Ctrl+E)");
        }
        catch (OperationCanceledException)
        {
            AddLog(LogLevel.Warn, "파라미터 읽기 취소");
            ShowResult(false, "취소됨, 장치 변경 없음", "");
        }
        catch (Exception ex) when (ex is LinkException or DeviceException or InvalidOperationException or InvalidDataException
                                       or IOException or UnauthorizedAccessException or TimeoutException or ArgumentException)
        {
            if (_session?.Stage == UpdateStage.LoadStage1 && !_romStepwise)
            {
                _romStepwise = true;
                AddLog(LogLevel.Warn, "다음 시도부터 1단 로더를 한 바이트씩 확인하며 전송");
            }
            AddLog(LogLevel.Error, ex is LinkException { Detail: string d } ? $"{ex.Message} ({d})" : ex.Message);
            var (what, fix) = Explain(ex, port, opened, touched: false);
            // F5는 펌웨어 업데이트이므로 여기서는 파라미터 읽기 단축키로 안내
            fix = fix.Replace("다시 시도(F5)", "파라미터 다시 읽기(Ctrl+E)", StringComparison.Ordinal);
            ShowResult(false, "파라미터 읽기 실패, 장치 변경 없음", $"{what}\n{fix}");
            Notify(ok: false);
        }
        finally
        {
            await CloseLink(link);
            _running = false;
            _lastFailed = false;        // 시작 버튼을 '다시 시도'로 바꾸지 않음 (그 버튼은 펌웨어 업데이트)
            _cts?.Dispose();
            _cts = null;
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
        if (_closeAfterRun) _ = Dispatcher.BeginInvoke(Close);
    }
}
