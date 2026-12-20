using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace DspUpdater;

public partial class App : Application
{
    /// <summary>Windows 로그오프 · 종료 중 (닫을 때 프로그램 교체를 하지 않음)</summary>
    public static bool IsSessionEnding { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;
        // 작업 스레드 · 포트 내부 스레드 예외: 프로세스가 끝나더라도 원인은 남김
        AppDomain.CurrentDomain.UnhandledException += (_, a) =>
        {
            if (a.ExceptionObject is Exception ex) WriteErrorLog(ex);
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, a) =>
        {
            WriteErrorLog(a.Exception);
            a.SetObserved();
        };
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        IsSessionEnding = true;
        base.OnSessionEnding(e);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        string log = WriteErrorLog(e.Exception);
        MessageBox.Show($"예상하지 못한 오류 발생 · 프로그램은 계속 사용 가능\n\n{e.Exception.Message}\n\n로그: {log}",
            "DSP Updater", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    public static string WriteErrorLog(Exception ex)
    {
        try
        {
            Directory.CreateDirectory(AppSettings.LogDir);
            string path = Path.Combine(AppSettings.LogDir, $"error-{DateTime.Now:yyyyMMdd-HHmmss}.txt");
            File.WriteAllText(path, $"{DateTime.Now:O}\n{Updater.VersionText} ({Updater.ChannelName})\n\n{ex}");
            return path;
        }
        catch (Exception)
        {
            return "(기록 실패)";
        }
    }
}
