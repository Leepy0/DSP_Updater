using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

using DspUpdater.Core;

namespace DspUpdater;

/// <summary>파라미터 읽기 · 수정: 펌웨어를 건드리지 않는 단독 작업, 업데이트가 끝날 때마다 같은 연결로 미리 정한 값 넣기</summary>
public partial class MainWindow
{
    private bool _editing;      // 연결은 끝나고 파라미터를 읽거나 쓰는 중, 또는 창이 떠 있음
    private ParamPreset _preset = ParamPreset.Empty;    // 업데이트가 끝날 때마다 장치에 넣을 값

    private void OnParamAfterCheck(object sender, RoutedEventArgs e) => SetParamAfter(ParamAfterCheck.IsChecked == true);

    private void OnEditPreset(object sender, RoutedEventArgs e)
    {
        if (!_running && EditPreset()) SetParamAfter(_preset.Values.Count > 0);
    }

    /// <summary>넣을 값을 정하는 창. 저장했으면 true</summary>
    private bool EditPreset()
    {
        if (_countdown) StopCountdown();
        if (_resumePort != null) SetIdle();     // 창이 떠 있는 동안 연속 작업이 다시 시작되지 않게
        // 처음 정할 때는 마지막으로 읽은 장치의 앱(레거시 / 새 앱) 이름과 범위로
        ParamPreset start = _preset.Values.Count > 0 ? _preset : new ParamPreset(_settings.GetBool("ParamNewApp", false), _preset.Values,
            _settings.GetInt("ParamType", -1) is >= 0 and <= ParamPreset.MaxType and int t ? t : null);
        var w = new ParameterWindow(start, AddLog) { Owner = this, FontFamily = FontFamily };
        FitWindow(w, "Param", 1200, 740, 720, 400);
        w.ShowDialog();
        if (w.NewPreset == null) return false;
        _preset = w.NewPreset;
        _settings.Set("ParamPreset", _preset.ToText());
        AddLog(LogLevel.Info, _preset.Values.Count > 0 ? $"업데이트시 자동 적용할 값: {PresetTarget}, {string.Join(", ", _preset.Texts)}" : "업데이트시 자동 적용할 값 없음");
        return true;
    }

    private string PresetTarget => _preset.Type is int t ? $"TYPE {t}" : "모든 TYPE";

    private string PresetSummary(int max)
    {
        var t = _preset.Texts;
        return t.Count == 0 ? "" : $"{PresetTarget}: " + string.Join(", ", t.Take(max)) + (t.Count > max ? $" 외 {t.Count - max}개" : "");
    }

    private void SetParamAfter(bool on)
    {
        if (on && _preset.Values.Count == 0) on = !_running && EditPreset() && _preset.Values.Count > 0;
        _paramAfter = on;
        _settings.Set("ParamAfter", on);
        _settings.Save();
        SyncMenus();
    }

    private static ISerialLink OpenLink(string port, LoaderSet loaders, UpdateOptions opt) =>
        port == PortInfo.DemoPort && PortInfo.DemoEnabled ? DemoDevice(loaders, opt, opt.ReuseKernel ? 0 : 8) : new SerialPortLink(port, opt.RomBaud);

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
    /// 업데이트가 끝난 장치에 미리 정한 값 넣기: 읽기, 확인, 백업, 쓰기, 다시 읽어 비교.
    /// 하나라도 쓸 수 없으면 아무것도 쓰지 않음. 통신 오류도 결과로 돌려줌.
    /// Note는 상태 화면용(바뀐 이름만), Log는 기록용(이전 값과 새 값까지)
    /// </summary>
    private async Task<(bool Ok, AgvIdentity? Agv, string Note, string Log)> ApplyPreset(ParameterSession session, ParamPreset preset)
    {
        _editing = true;
        StartButton.IsEnabled = false;
        SetButton("파라미터 적용 중");
        bool writing = false;
        AgvIdentity? agv = null;
        try
        {
            if (!session.CanWrite) return Fail("파라미터 쓰기 미지원 로더");
            ushort[] words = await Task.Run(() => session.Read());
            agv = AgvIdentity.Parse(words);
            // 초기 보드(값이 비어 있어 항상 실패)와 대상이 아닌 TYPE은 펌웨어만: 업데이트는 성공
            if (preset.SkipReason(agv) is string skip)
            {
                AddLog(LogLevel.Warn, $"파라미터 미적용: {skip}");
                return (true, agv, $"파라미터 미적용: {skip}", Csv.ParamsSkipped + skip);
            }
            var (plan, problem) = preset.Check(words);
            if (plan == null) return Fail(problem!);
            if (plan.Changed.Count == 0)
            {
                AddLog(LogLevel.Info, $"파라미터 변경 없음: {string.Join(", ", preset.Texts)}");
                return (true, agv, "파라미터 변경 없음", "파라미터 변경 없음");
            }
            AddLog(LogLevel.Info, $"파라미터 백업: {ParameterWindow.SaveBackup(words)}");
            writing = true;
            ushort[] back = await Task.Run(() => session.Write(words, plan.Words));
            agv = AgvIdentity.Parse(back);
            ShowAgv(agv);
            string[] changes = plan.Changed.Select(d => $"{d.Name} {d.Format((short)words[d.Addr])}에서 {d.Format((short)back[d.Addr])}").ToArray();
            string all = string.Join(", ", changes);
            AddLog(LogLevel.Info, $"파라미터 저장, 다시 읽어 확인: {all}");
            string log = $"파라미터 {changes.Length}개 변경: {all}";
            return (true, agv, Csv.ParamNote(log) ?? "", log);
        }
        catch (Exception ex) when (ex is EepromVerifyException or EepromChangedException or LinkException or DeviceException or IOException
                                       or InvalidOperationException or UnauthorizedAccessException or TimeoutException)
        {
            return Fail(writing ? $"{ex.Message}, 일부만 저장됐을 가능성 있음" : ex.Message);
        }
        finally
        {
            _editing = false;
        }

        (bool, AgvIdentity?, string, string) Fail(string why)
        {
            AddLog(LogLevel.Error, $"파라미터 적용 실패: {why}");
            return (false, agv, why, why);
        }
    }

    /// <summary>
    /// 연결된 커널로 EEPROM을 읽어 파라미터 창을 띄우고 닫힐 때까지 기다림. 통신 오류는 결과로 돌려줌
    /// </summary>
    private async Task<(bool Ok, AgvIdentity? Agv, string Note, string Log)> EditParameters(ParameterSession session)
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

    private async Task<(bool Ok, AgvIdentity? Agv, string Note, string Log)> ShowParameters(ParameterSession session)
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
            return (false, null, "파라미터 읽기 실패, 장치 파라미터 변경 없음", "");
        }
        _settings.Set("ParamNewApp", ParamTable.IsNewApp(words));
        _settings.Save();
        AddLog(LogLevel.Info, $"파라미터 읽기 완료 ({(ParamTable.IsNewApp(words) ? "새 앱" : "레거시")} 기준)");
        var w = new ParameterWindow(session, words, AddLog) { Owner = this, FontFamily = FontFamily };
        FitWindow(w, "Param", 1200, 740, 720, 400);
        w.ShowDialog();
        ShowAgv(w.Agv);
        string note = w.SaveFailed ? "파라미터 저장 실패, 전원 껐다 켠 뒤 값 확인"
            : w.SavedCount > 0 ? "파라미터 저장 완료" : "파라미터 변경 없음";
        // 저장을 누른 적이 없으면 기록할 것이 없음
        string log = string.Join("; ", new[]
        {
            w.SaveFailed ? Csv.ParamsFailed + "일부만 저장됐을 가능성 있음" : "",
            w.SavedChanges.Count > 0 ? $"파라미터 {w.SavedChanges.Count}개 변경: {string.Join(", ", w.SavedChanges)}" : "",
        }.Where(t => t.Length > 0));
        return (!w.SaveFailed, w.Agv, note, log);
    }

    /// <summary>펌웨어는 그대로 두고 파라미터만. .out 파일이 없어도 됨</summary>
    private async void OnParameters(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        if (_countdown) StopCountdown();
        if (SelectedPort is not string port)
        {
            ShowNotice("COM 포트 없음", "USB-시리얼 변환기 연결", "");
            return;
        }
        UpdateOptions opt = Options() with { WaitDeviceSeconds = 60 };
        if (PrepareLoaders(null, opt) is not LoaderSet loaders) return;

        SetIdle();
        _autoRun = false;
        _rewrite = false;
        _waitSeconds = opt.WaitDeviceSeconds;
        _liveBaud = opt.RomBaud;
        _holdTimer?.Stop();
        _session = null;
        _cts = new CancellationTokenSource();
        _running = true;
        SetStartNote("");
        KeepAwake(true);
        SetRunningUi();
        _stepsShown = false;            // 지우기 · 쓰기 단계가 없는 작업
        UpdateStepVisibility();
        AgvText.Text = "–";
        AgvText.ClearValue(System.Windows.Controls.TextBlock.ForegroundProperty);
        SetState(IcoSync, $"{port} 여는 중", "", null);
        ShowPortState();
        SetDeviceLink(DeviceLink.Waiting);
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
            var editStart = DateTime.UtcNow;
            var (ok, agv, note, saved) = await EditParameters(_session!.Parameters());
            if (saved.Length > 0)
                AddResult(AppLog.History(port, "", 0, ok ? "ok" : "fail", 0, (DateTime.UtcNow - editStart).TotalSeconds, _session!.CurrentBaud,
                    $"{Csv.ParamsOnly}; {saved}", agv));
            if (ok) ShowResult(true, "완료, 케이블 빼고 전원 다시 켜기", $"{note}, 펌웨어 변경 없음\n전원 끄기 전에는 바로 다시 수정 가능(Ctrl+E)");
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
            ShowLinkFailure(ex, opened);
            var (what, fix) = Explain(ex, port, opened, touched: false);
            // F5는 펌웨어 업데이트이므로 여기서는 파라미터 읽기 단축키로 안내
            fix = fix.Replace("다시 시도 (F5)", "파라미터 다시 읽기(Ctrl+E)", StringComparison.Ordinal);
            ShowResult(false, "파라미터 읽기 실패, 장치 변경 없음", $"{what}\n{fix}");
            Notify(ok: false);
        }
        finally
        {
            await CloseLink(link);
            _running = false;
            KeepAwake(false);
            _lastFailed = false;        // 시작 버튼을 '다시 시도'로 바꾸지 않음 (그 버튼은 펌웨어 업데이트)
            _cts?.Dispose();
            _cts = null;
            EndDeviceLink();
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
