using System;
using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace DspUpdater;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        string log = WriteErrorLog(e.Exception);
        MessageBox.Show($"예상하지 못한 오류가 생겼습니다. 프로그램은 계속 쓸 수 있습니다.\n\n{e.Exception.Message}\n\n로그: {log}",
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
