using System;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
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

    public enum DoneKind { Done, Erased, Remaining, Header }

    /// <summary>리스트 한 줄 (날짜와 시간 형식은 결과 기록과 같게). Header는 '남은 AGV' 제목 줄</summary>
    public sealed record DoneRow(DoneAgv Agv, DoneKind Kind = DoneKind.Done, string Label = "")
    {
        public string Id => Kind == DoneKind.Header ? "" : Agv.Id.ToString(CultureInfo.InvariantCulture);
        public string Type => Kind == DoneKind.Header ? "" : Agv.Type.ToString(CultureInfo.InvariantCulture);
        public string AtText => Kind switch
        {
            DoneKind.Done => Agv.At.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture),
            DoneKind.Erased => "펌웨어 없음",
            DoneKind.Remaining => "미완료",
            _ => "",
        };
        public string SecondsText => Kind == DoneKind.Header ? "" : Agv.Seconds is double s ? s.ToString("0.0", CultureInfo.InvariantCulture) + "초" : "–";
        public string? Tip => Kind switch
        {
            DoneKind.Done => $"TYPE {Type} · ID {Id}\n완료 {Agv.At:yyyy-MM-dd HH:mm:ss}",
            DoneKind.Erased => $"TYPE {Type} · ID {Id}\n{Agv.At:yyyy-MM-dd HH:mm:ss} 작업 중단, 다시 업데이트 필요",
            DoneKind.Remaining => $"TYPE {Type} · ID {Id}\n이전 업데이트 {Agv.At:yyyy-MM-dd HH:mm:ss} (다른 파일)",
            _ => "기록에 있는 같은 TYPE의 AGV 중 선택한 파일로 업데이트하지 않은 AGV",
        };
        /// <summary>화면 읽기 프로그램이 읽는 줄</summary>
        public override string ToString() => Kind switch
        {
            DoneKind.Done => $"TYPE {Type}, ID {Id}, 완료 {AtText}, 소요 {SecondsText}",
            DoneKind.Header => Label,
            _ => $"TYPE {Type}, ID {Id}, {AtText}",
        };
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
        DoneItems.ItemsSource = null;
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
            DoneCount.Text = "선택한 파일 없음";
            DoneFile.Text = "";
            DoneFile.ToolTip = null;
            ShowDoneNote("펌웨어 파일 선택 시 표시");
            DoneItems.ItemsSource = null;
            DoneHeader.Visibility = DoneWarn.Visibility = Visibility.Collapsed;
            return;
        }
        uint crc = _image.Crc32;
        var all = AppLog.Recent(int.MaxValue).Select(r => r.ToDoneRecord()).ToList();
        DoneSummary done = DoneList.Summarize(all, crc, AppLog.KnownAgvTypes(_image.Path));
        DoneFile.Text = System.IO.Path.GetFileName(_image.Path);
        DoneFile.ToolTip = $"{_image.Path}\nCRC32 0x{crc:X8}, 다시 빌드한 파일은 다른 파일로 처리";
        DoneCount.Text = $"AGV {done.Rows.Count}대" + (done.Remaining.Count > 0 ? $", 남은 AGV {done.Remaining.Count}대" : "");
        ShowDoneNote(done.Unknown > 0 ? $"TYPE, ID 미확인 {done.Unknown}건 제외" : "");
        DoneWarn.Visibility = done.Erased.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        DoneWarnText.Text = $"펌웨어 없는 AGV {done.Erased.Count}대, 다시 업데이트 필요";
        // 펌웨어 없는 AGV를 맨 위에, 완료, 남은 AGV 순서
        var rows = done.Erased.Select(r => new DoneRow(r, DoneKind.Erased)).Concat(done.Rows.Select(r => new DoneRow(r))).ToList();
        if (done.Remaining.Count > 0)
        {
            rows.Add(new DoneRow(done.Remaining[0], DoneKind.Header, $"남은 AGV {done.Remaining.Count}대"));
            rows.AddRange(done.Remaining.Select(r => new DoneRow(r, DoneKind.Remaining)));
        }
        DoneItems.ItemsSource = rows;
        DoneHeader.Visibility = rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowDoneNote(string text)
    {
        DoneNote.Text = text;
        DoneNote.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Ctrl+C: 선택한 줄을 보이는 순서대로 복사 (엑셀 붙여넣기용)</summary>
    private void OnDoneListKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.C || Keyboard.Modifiers != ModifierKeys.Control) return;
        e.Handled = true;
        var rows = DoneItems.SelectedItems.OfType<DoneRow>().Where(r => r.Kind != DoneKind.Header).OrderBy(r => DoneItems.Items.IndexOf(r)).ToList();
        if (rows.Count == 0) return;
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, rows.Select(r => string.Create(CultureInfo.InvariantCulture,
                $"{r.Type}\t{r.Id}\t{(r.Kind == DoneKind.Done ? r.Agv.At.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : r.AtText)}\t{r.Agv.Seconds:0.0}"))));
            ShowToast($"{rows.Count}줄 복사됨");
        }
        catch (COMException)
        {
            ShowToast("다른 프로그램이 클립보드 사용 중, 잠시 후 다시 복사");
        }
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
