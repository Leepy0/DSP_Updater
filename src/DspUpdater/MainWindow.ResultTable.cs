using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;

using DspUpdater.Core;

namespace DspUpdater;

/// <summary>결과 기록 표로 보기: AGV별 최신 업데이트 / 전체 기록, 날짜·시간 범위 필터</summary>
public partial class MainWindow
{
    private Window? _tableWindow;

    /// <summary>표 한 줄. 정렬은 DateTime · int 값으로, 표시는 열 형식으로</summary>
    public sealed record ResultTableRow(DateTime At, string Result, int? AgvType, int? AgvId, string File, DateTime? FileTime,
                                        string Crc, string Path, int Count)
    {
        public string AtText => At.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        public string FileTimeText => FileTime?.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "";
    }

    private void OnShowTable(object sender, RoutedEventArgs e)
    {
        if (_tableWindow != null)
        {
            if (_tableWindow.WindowState == WindowState.Minimized) _tableWindow.WindowState = WindowState.Normal;
            _tableWindow.Activate();
            return;
        }
        var w = new Window
        {
            Owner = this, Title = "결과 기록 · 표", Width = 960, Height = 600, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = FontFamily, FontSize = 14, UseLayoutRounding = true,
        };
        List<ResultEntry> all = AppLog.Recent(int.MaxValue).ToList();

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ── 위: 보기 · 기간 · 결과 · 검색 ──
        var top = new WrapPanel { Margin = new Thickness(12, 12, 12, 4) };
        Thickness gap = new(0, 0, 8, 8);
        ComboBox Combo(string tip, params string[] items)
        {
            var c = new ComboBox { MinHeight = 40, Margin = gap, ToolTip = tip, VerticalContentAlignment = VerticalAlignment.Center };
            foreach (string i in items) c.Items.Add(i);
            c.SelectedIndex = 0;
            return c;
        }
        var mode = Combo("보기", "AGV별 최신", "전체 기록");
        mode.Width = 140;
        var result = Combo("결과", "성공만", "전체 결과");
        result.Width = 120;
        DateTime first = all.Count > 0 ? all.Min(r => r.At) : DateTime.Today;
        var fromDate = new DatePicker { SelectedDate = first.Date, MinHeight = 40, Width = 140, Margin = new Thickness(0, 0, 4, 8), ToolTip = "시작 날짜" };
        var fromTime = new TextBox { Text = "00:00", Width = 64, MinHeight = 40, Margin = gap, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "시작 시각 (HH:mm)" };
        var tilde = new TextBlock { Text = "~", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 8) };
        var toDate = new DatePicker { SelectedDate = DateTime.Today, MinHeight = 40, Width = 140, Margin = new Thickness(0, 0, 4, 8), ToolTip = "끝 날짜" };
        var toTime = new TextBox { Text = "23:59", Width = 64, MinHeight = 40, Margin = gap, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "끝 시각 (HH:mm)" };
        Button Quick(string text, Action a)
        {
            var b = new Button { Content = text, MinHeight = 40, Padding = new Thickness(12, 4, 12, 4), Margin = gap };
            b.Click += (_, _) => a();
            return b;
        }
        var search = new TextBox { Width = 180, MinHeight = 40, Margin = gap, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "검색: TYPE · ID · 파일 이름 (Ctrl+F)" };
        top.Children.Add(mode);
        top.Children.Add(fromDate);
        top.Children.Add(fromTime);
        top.Children.Add(tilde);
        top.Children.Add(toDate);
        top.Children.Add(toTime);
        top.Children.Add(Quick("오늘", () => SetRange(DateTime.Today, DateTime.Today)));
        top.Children.Add(Quick("7일", () => SetRange(DateTime.Today.AddDays(-6), DateTime.Today)));
        top.Children.Add(Quick("전체", () => SetRange(first.Date, DateTime.Today)));
        top.Children.Add(result);
        top.Children.Add(new TextBlock { Text = "검색", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 8) });
        top.Children.Add(search);
        root.Children.Add(top);

        void SetRange(DateTime from, DateTime to)
        {
            fromDate.SelectedDate = from;
            toDate.SelectedDate = to;
            fromTime.Text = "00:00";
            toTime.Text = "23:59";
        }

        // ── 가운데: 표 ──
        var grid = new DataGrid
        {
            IsReadOnly = true, AutoGenerateColumns = false, CanUserAddRows = false, CanUserDeleteRows = false,
            HeadersVisibility = DataGridHeadersVisibility.Column, GridLinesVisibility = DataGridGridLinesVisibility.Horizontal,
            SelectionMode = DataGridSelectionMode.Extended, Margin = new Thickness(12, 0, 12, 0), RowHeight = 32,
        };
        VirtualizingPanel.SetIsVirtualizing(grid, true);
        VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
        Grid.SetRow(grid, 1);
        root.Children.Add(grid);

        DataGridTextColumn Col(string header, string path, string? sort = null, double width = double.NaN, bool right = false)
        {
            var c = new DataGridTextColumn
            {
                Header = header, Binding = new Binding(path), SortMemberPath = sort ?? path,
                Width = double.IsNaN(width) ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(width),
            };
            var st = new Style(typeof(TextBlock));
            st.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));
            st.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            st.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(8, 0, 12, 0)));
            if (right) st.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
            c.ElementStyle = st;
            return c;
        }
        void Columns(bool perAgv)
        {
            grid.Columns.Clear();
            if (perAgv)
            {
                grid.Columns.Add(Col("AGV TYPE", "AgvType", width: 96, right: true));
                grid.Columns.Add(Col("AGV ID", "AgvId", width: 80, right: true));
                grid.Columns.Add(Col("최근 .out 파일", "File"));
                grid.Columns.Add(Col("파일 시각", "FileTimeText", "FileTime", 150));
                grid.Columns.Add(Col("업데이트 시각", "AtText", "At", 170));
                grid.Columns.Add(Col("결과", "Result", width: 64));
                grid.Columns.Add(Col("기간 내 횟수", "Count", width: 104, right: true));
            }
            else
            {
                grid.Columns.Add(Col("업데이트 시각", "AtText", "At", 170));
                grid.Columns.Add(Col("결과", "Result", width: 64));
                grid.Columns.Add(Col("AGV TYPE", "AgvType", width: 96, right: true));
                grid.Columns.Add(Col("AGV ID", "AgvId", width: 80, right: true));
                grid.Columns.Add(Col(".out 파일", "File"));
                grid.Columns.Add(Col("파일 시각", "FileTimeText", "FileTime", 150));
                grid.Columns.Add(Col("CRC32", "Crc", width: 110));
            }
        }

        // ── 아래: 건수 · 복사 · 닫기 ──
        var bar = new Grid { Margin = new Thickness(12) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var count = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        count.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        bar.Children.Add(count);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        Grid.SetColumn(buttons, 1);
        var copy = new Button { Content = "보이는 표 복사", MinHeight = 40, Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 8, 0), ToolTip = "탭 구분 · 엑셀에 붙여넣기 가능" };
        var close = new Button { Content = "닫기", MinHeight = 40, Padding = new Thickness(16, 8, 16, 8), IsCancel = true };
        close.Click += (_, _) => w.Close();
        buttons.Children.Add(copy);
        buttons.Children.Add(close);
        bar.Children.Add(buttons);
        Grid.SetRow(bar, 2);
        root.Children.Add(bar);
        w.Content = root;

        static bool TryTime(TextBox box, out TimeSpan t)
        {
            bool ok = TimeSpan.TryParseExact(box.Text.Trim(), [@"hh\:mm", @"h\:mm", @"hh\:mm\:ss"], CultureInfo.InvariantCulture, out t)
                      && t < TimeSpan.FromDays(1);
            if (ok) box.ClearValue(Control.BorderBrushProperty);
            else box.SetResourceReference(Control.BorderBrushProperty, "SystemFillColorCriticalBrush");
            return ok;
        }

        List<ResultTableRow> rows = [];
        void Refresh()
        {
            if (!TryTime(fromTime, out TimeSpan ft) | !TryTime(toTime, out TimeSpan tt))
            {
                count.Text = "시각 형식 오류 · HH:mm (예: 08:30)";
                return;
            }
            DateTime from = (fromDate.SelectedDate ?? DateTime.MinValue.Date) + ft;
            DateTime to = (toDate.SelectedDate ?? DateTime.MaxValue.Date) + tt + TimeSpan.FromSeconds(59);
            bool okOnly = result.SelectedIndex == 0;
            string q = search.Text.Trim();
            var inRange = all.Where(r => r.At >= from && r.At <= to && (!okOnly || r.Result == "ok")).ToList();
            bool perAgv = mode.SelectedIndex == 0;
            int unknown = 0;
            if (perAgv)
            {
                unknown = inRange.Count(r => r.AgvType == null || r.AgvId == null);
                rows = inRange.Where(r => r.AgvType != null && r.AgvId != null)
                    .GroupBy(r => (r.AgvType, r.AgvId))
                    .Select(g =>
                    {
                        ResultEntry last = g.MaxBy(r => r.At)!;
                        return ToRow(last, g.Count());
                    })
                    .OrderBy(r => r.AgvType).ThenBy(r => r.AgvId).ToList();
            }
            else
            {
                rows = inRange.OrderByDescending(r => r.At).Select(r => ToRow(r, 1)).ToList();
            }
            if (q.Length > 0)
                rows = rows.Where(r => $"TYPE {r.AgvType} ID {r.AgvId} {r.AgvType} {r.AgvId} {r.File}".Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
            if (grid.Columns.Count == 0 || (string)grid.Columns[0].Header != (perAgv ? "AGV TYPE" : "업데이트 시각")) Columns(perAgv);
            grid.ItemsSource = rows;
            count.Text = perAgv
                ? $"AGV {rows.Count}대 · 기간 내 {inRange.Count}건" + (unknown > 0 ? $" · TYPE·ID 미확인 {unknown}건 제외" : "")
                : $"{rows.Count}건";
        }

        static ResultTableRow ToRow(ResultEntry r, int n) =>
            new(r.At, r.ResultText, r.AgvType, r.AgvId, System.IO.Path.GetFileName(r.File), r.FileTime, $"0x{r.Crc:X8}", r.File, n);

        mode.SelectionChanged += (_, _) => Refresh();
        result.SelectionChanged += (_, _) => Refresh();
        fromDate.SelectedDateChanged += (_, _) => Refresh();
        toDate.SelectedDateChanged += (_, _) => Refresh();
        fromTime.TextChanged += (_, _) => Refresh();
        toTime.TextChanged += (_, _) => Refresh();
        search.TextChanged += (_, _) => Refresh();
        copy.Click += (_, _) => CopyTable(grid, rows);

        // 업데이트가 끝나 새 결과가 생기면 다시 읽음
        void OnNew(object? s, System.Collections.Specialized.NotifyCollectionChangedEventArgs a)
        {
            all = AppLog.Recent(int.MaxValue).ToList();
            Refresh();
        }
        _results.CollectionChanged += OnNew;
        w.InputBindings.Add(new KeyBinding(new RelayCommand(() => search.Focus()), Key.F, ModifierKeys.Control));
        w.Closed += (_, _) =>
        {
            _results.CollectionChanged -= OnNew;
            _tableWindow = null;
        };
        Refresh();
        _tableWindow = w;
        w.Show();
    }

    /// <summary>보이는 열 순서대로 탭 구분 텍스트 복사 (엑셀 붙여넣기용)</summary>
    private void CopyTable(DataGrid grid, IReadOnlyList<ResultTableRow> rows)
    {
        var cols = grid.Columns.OrderBy(c => c.DisplayIndex).OfType<DataGridTextColumn>().ToList();
        var sb = new StringBuilder();
        sb.AppendLine(string.Join("\t", cols.Select(c => c.Header)));
        IEnumerable<ResultTableRow> view = grid.Items.Cast<ResultTableRow>();
        foreach (ResultTableRow r in view)
        {
            sb.AppendLine(string.Join("\t", cols.Select(c =>
            {
                string path = ((Binding)c.Binding).Path.Path;
                return Csv.TabField(typeof(ResultTableRow).GetProperty(path)?.GetValue(r)?.ToString() ?? "");
            })));
        }
        try
        {
            Clipboard.SetText(sb.ToString());
            ShowToast($"표 {grid.Items.Count}줄 복사됨");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            ShowToast("클립보드 사용 중 (다른 프로그램) · 잠시 후 다시 복사");
        }
    }
}
