using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace DspUpdater;

public partial class App : Application
{
    /// <summary>Windows 로그오프 · 종료 중 (닫을 때 프로그램 교체를 하지 않음)</summary>
    public static bool IsSessionEnding { get; private set; }

    /// <summary>설정한 화면 테마 (System · Light · Dark)</summary>
    public static string ThemeName { get; set; } = "System";

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // 모든 창(코드로 만드는 표 · 기록 · 정보 · 확인 창 포함)의 제목 표시줄을 테마에 맞춤
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            if (s is Window w) ApplyTitleBar(w);
        }));
        // 도움말 풍선은 창의 글꼴을 물려받지 않으므로 따로 맞춤
        EventManager.RegisterClassHandler(typeof(ToolTip), ToolTip.OpenedEvent, new RoutedEventHandler((s, _) =>
        {
            if (s is ToolTip t) t.SetResourceReference(Control.FontFamilyProperty, "UiFont");
        }));
        DispatcherUnhandledException += OnUnhandledException;
        // 작업 스레드 · 포트 내부 스레드 예외: 프로세스가 끝나더라도 원인은 남김
        AppDomain.CurrentDomain.UnhandledException += (_, a) =>
        {
            if (a.ExceptionObject is Exception ex) WriteErrorLog(ex);
            AppLog.FlushForExit();
        };
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, a) =>
        {
            WriteErrorLog(a.Exception);
            a.SetObserved();
        };
    }

    /// <summary>어두운 테마인지 (시스템 따름이면 Windows 앱 모드 설정)</summary>
    public static bool IsDark
    {
        get
        {
            if (ThemeName == "Dark") return true;
            if (ThemeName == "Light") return false;
            try
            {
                using RegistryKey? k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                return k?.GetValue("AppsUseLightTheme") is int v && v == 0;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }

    /// <summary>제목 표시줄 밝기 (DWMWA_USE_IMMERSIVE_DARK_MODE = 20, Windows 10 20H1+ · 11)</summary>
    public static void ApplyTitleBar(Window w)
    {
        IntPtr hwnd = new WindowInteropHelper(w).Handle;
        if (hwnd == IntPtr.Zero) return;
        int dark = IsDark ? 1 : 0;
        try
        {
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        IsSessionEnding = true;
        base.OnSessionEnding(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLog.FlushForExit();
        base.OnExit(e);
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        string log = WriteErrorLog(e.Exception);
        MessageBox.Show($"오류 발생, 프로그램은 계속 사용 가능\n\n{e.Exception.Message}\n\n로그: {log}",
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
