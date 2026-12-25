using System;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using DspUpdater.Core;

namespace DspUpdater;

/// <summary>작업 완료 리스트: 창을 오른쪽으로 넓혀, 선택한 파일로 업데이트를 끝낸 AGV를 ID 순서로 표시</summary>
public partial class MainWindow
{
    private const double LeftPaneWidth = 360, DoneListWidth = 361, RightPaneMin = 480;

    private double _doneGrow;                   // 리스트를 열 때 실제로 넓힌 폭
    private double _doneShift;                  // 오른쪽 자리가 모자라 창을 왼쪽으로 옮긴 거리
    private double _doneLeft = double.NaN;      // 옮긴 뒤 위치: 그 뒤 사용자가 창을 옮겼으면 닫을 때 되돌리지 않음
    private double _baseMinWidth;

    private bool DoneListOpen => DonePanel.Visibility == Visibility.Visible;

    /// <summary>리스트 한 줄</summary>
    public sealed record DoneRow(int Id, int Type, string AtText, string SecondsText);

    private void InitDoneList()
    {
        DoneGrid.Columns.Add(TableColumn(DoneGrid, "ID", "Id", width: 48));
        DoneGrid.Columns.Add(TableColumn(DoneGrid, "TYPE", "Type", width: 64));
        DataGridTextColumn at = TableColumn(DoneGrid, "완료 시각", "AtText");
        at.MinWidth = 120;      // 세로 스크롤 막대가 생겨도 가로 스크롤 없이
        DoneGrid.Columns.Add(at);
        DoneGrid.Columns.Add(TableColumn(DoneGrid, "소요(초)", "SecondsText", width: 80));
    }

    private void OnToggleDoneList(object sender, RoutedEventArgs e)
    {
        if (DoneListOpen) CloseDoneList();
        else OpenDoneList();
    }

    private void OpenDoneList()
    {
        Rect b = NormalBounds(), wa = CurrentWorkArea();
        double width = Math.Max(b.Width, Math.Min(b.Width + DoneListWidth, wa.Width));
        double left = b.Left + width > wa.Right ? Math.Min(b.Left, Math.Max(wa.Left, wa.Right - width)) : b.Left;
        _doneGrow = width - b.Width;
        _doneShift = b.Left - left;
        _doneLeft = left;
        _baseMinWidth = MinWidth;

        DonePanel.Visibility = Visibility.Visible;
        if (_doneShift > 0) Left = left;
        Width = width;
        MinWidth = Math.Min(_baseMinWidth + DoneListWidth, width);
        FitPanes();
        RefreshDoneList();
    }

    private void CloseDoneList()
    {
        Rect b = BoundsWithoutDoneList();
        bool moveBack = _doneShift > 0 && b.Left != NormalBounds().Left;
        DonePanel.Visibility = Visibility.Collapsed;
        DoneGrid.ItemsSource = null;
        MinWidth = _baseMinWidth;
        Width = Math.Max(MinWidth, b.Width);
        if (moveBack) Left = b.Left;
        _doneGrow = _doneShift = 0;
        FitPanes();
        DoneListButton.Focus();
    }

    /// <summary>리스트를 닫았을 때의 창 위치와 크기 (열어 둔 채 끝내도 다음에 켤 때 넓어진 창으로 시작하지 않게)</summary>
    private Rect BoundsWithoutDoneList()
    {
        Rect b = NormalBounds();
        if (!DoneListOpen || b.IsEmpty) return b;
        double left = Math.Abs(b.Left - _doneLeft) < 1 ? b.Left + _doneShift : b.Left;
        return new Rect(left, b.Top, Math.Max(_baseMinWidth, b.Width - _doneGrow), b.Height);
    }

    private Rect NormalBounds() => WindowState == WindowState.Normal ? new Rect(Left, Top, Width, Height) : RestoreBounds;

    private void OnMainPanesSizeChanged(object sender, SizeChangedEventArgs e) => FitPanes();

    /// <summary>화면이 좁아 창을 다 넓히지 못하면, 리스트를 연 동안 왼쪽 칸(펌웨어 · 파라미터)을 접어 상태와 시작 버튼이 잘리지 않게</summary>
    private void FitPanes()
    {
        bool fold = DoneListOpen && MainPanes.ActualWidth < LeftPaneWidth + RightPaneMin + DoneListWidth;
        LeftPane.Visibility = fold ? Visibility.Collapsed : Visibility.Visible;
        LeftPaneColumn.Width = new GridLength(fold ? 0 : LeftPaneWidth);
    }

    /// <summary>파일을 바꾸거나 새 결과가 생기면 다시 채움 (닫혀 있으면 아무것도 안 함)</summary>
    private void RefreshDoneList()
    {
        if (!DoneListOpen) return;
        if (_image == null)
        {
            DoneFile.Text = "선택한 파일 없음";
            DoneFile.ToolTip = null;
            DoneCount.Text = "펌웨어 파일을 선택하면 표시";
            DoneGrid.ItemsSource = null;
            return;
        }
        uint crc = _image.Crc32;
        // 엑셀이 history.csv를 잡고 있어 아직 저장하지 못한 결과도 빠지지 않게 화면의 기록을 합침 (파일의 시각은 초 단위)
        var ok = AppLog.Recent(int.MaxValue).Concat(_results.Select(r => r.Entry).OfType<ResultEntry>())
            .Where(r => r.Crc == crc && r.Result == "ok")
            .DistinctBy(r => (r.At.Ticks / TimeSpan.TicksPerSecond, r.AgvType, r.AgvId));
        var (rows, unknown) = DoneList.Build(ok.Select(r => (r.At, r.AgvType, r.AgvId, r.Seconds, r.WriteSeconds != null)));
        DoneFile.Text = System.IO.Path.GetFileName(_image.Path);
        DoneFile.ToolTip = $"{_image.Path}\nCRC32 0x{crc:X8}, 다시 빌드한 파일은 다른 파일로 봄";
        DoneCount.Text = $"AGV {rows.Count}대 완료" + (unknown > 0 ? $" (TYPE, ID 모르는 {unknown}건 제외)" : "");
        DoneGrid.ItemsSource = rows.Select(r => new DoneRow(r.Id, r.Type,
            r.At.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
            r.Seconds?.ToString("0.0", CultureInfo.InvariantCulture) ?? "")).ToList();
    }

    /// <summary>창이 있는 모니터의 작업 영역 (SystemParameters.WorkArea는 주 모니터만 알려 줌)</summary>
    private Rect CurrentWorkArea()
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        IntPtr monitor = MonitorFromWindow(new WindowInteropHelper(this).Handle, 2);     // MONITOR_DEFAULTTONEAREST
        if (!GetMonitorInfo(monitor, ref info)) return SystemParameters.WorkArea;
        DpiScale dpi = VisualTreeHelper.GetDpi(this);
        return new Rect(info.workLeft / dpi.DpiScaleX, info.workTop / dpi.DpiScaleY,
                        (info.workRight - info.workLeft) / dpi.DpiScaleX, (info.workBottom - info.workTop) / dpi.DpiScaleY);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public int left, top, right, bottom;
        public int workLeft, workTop, workRight, workBottom;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MONITORINFO info);
}
