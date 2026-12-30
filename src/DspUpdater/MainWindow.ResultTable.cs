using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;

using DspUpdater.Core;

namespace DspUpdater;

/// <summary>결과 기록 표로 보기: AGV별 최신 업데이트 / 전체 기록, 현재 파일(기본) / 모든 파일, 날짜·시간 범위 필터</summary>
public partial class MainWindow
{
    private Window? _tableWindow;
    private Action? _tableFileChanged;   // 표를 열어 둔 채 메인 화면의 파일이 바뀌면 다시 거름

    /// <summary>표 한 줄. 정렬은 DateTime · 숫자 값으로, 표시는 열 형식으로. Seconds는 전체 기록이면 그 기록, AGV별이면 가장 최근에 쓴 기록</summary>
    public sealed record ResultTableRow(DateTime At, string Result, int? AgvType, int? AgvId, string File, DateTime? FileTime,
                                        double? Seconds, double? AvgSeconds = null, string Match = "", string Detail = "")
    {
        public string AtText => At.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        public string FileTimeText => FileTime?.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture) ?? "";
        public string SecondsText => Seconds?.ToString("0.0", CultureInfo.InvariantCulture) ?? "";
        public string AvgSecondsText => AvgSeconds?.ToString("0.0", CultureInfo.InvariantCulture) ?? "";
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
            Owner = this, Title = "결과 표", WindowStartupLocation = WindowStartupLocation.CenterOwner,
            FontFamily = FontFamily, FontSize = 14, UseLayoutRounding = true,
        };
        FitWindow(w, "Table", 960, 600, 640, 400);
        List<ResultEntry> all = AppLog.Recent(int.MaxValue).ToList();

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ── 위: 보기 · 파일 · 기간(오늘 · 7일 · 전체) · 결과 · 검색. 날짜 · 시각 직접 입력은 '기간 지정…'을 눌렀을 때만 ──
        var topPanel = new StackPanel { Margin = new Thickness(16, 16, 16, 0) };
        var top = new WrapPanel();
        var custom = new WrapPanel { Visibility = Visibility.Collapsed };
        topPanel.Children.Add(top);
        topPanel.Children.Add(custom);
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
        // 같은 파일인지는 CRC32로 판단 (같은 이름으로 다시 빌드하면 다른 파일). 연 파일이 없으면 모든 파일만
        var scope = Combo("파일", "현재 파일", "모든 파일");
        scope.Width = 120;
        scope.IsEnabled = _image != null;
        if (_image == null) scope.SelectedIndex = 1;
        var result = Combo("결과", "성공만", "전체 결과");
        result.Width = 120;
        DateTime first = all.Count > 0 ? all.Min(r => r.At) : DateTime.Today;
        var fromDate = new DatePicker { SelectedDate = first.Date, MinHeight = 40, Width = 140, Margin = new Thickness(0, 0, 4, 8), ToolTip = "시작 날짜" };
        var fromTime = new TextBox { Text = "00:00", Width = 64, MinHeight = 40, Margin = gap, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "시작 시각 (HH:mm)" };
        var tilde = new TextBlock { Text = "~", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 8) };
        var toDate = new DatePicker { SelectedDate = DateTime.Today, MinHeight = 40, Width = 140, Margin = new Thickness(0, 0, 4, 8), ToolTip = "끝 날짜" };
        var toTime = new TextBox { Text = "23:59", Width = 64, MinHeight = 40, Margin = gap, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "끝 시각 (HH:mm)" };
        var quick = new List<ToggleButton>();
        ToggleButton Quick(string text, Action a)
        {
            var b = new ToggleButton { Content = text, MinHeight = 40, Padding = new Thickness(12, 4, 12, 4), Margin = gap };
            b.Click += (_, _) =>
            {
                foreach (ToggleButton q in quick) q.IsChecked = q == b;
                a();
            };
            quick.Add(b);
            return b;
        }
        var search = new TextBox { Width = 168, MinHeight = 40, Margin = gap, VerticalContentAlignment = VerticalAlignment.Center, ToolTip = "TYPE, ID, 파일 이름 검색 (Ctrl+F)" };
        top.Children.Add(mode);
        top.Children.Add(scope);
        top.Children.Add(Quick("오늘", () => SetRange(DateTime.Today, DateTime.Today)));
        top.Children.Add(Quick("7일", () => SetRange(DateTime.Today.AddDays(-6), DateTime.Today)));
        ToggleButton allRange = Quick("전체", () => SetRange(first.Date, DateTime.Today));
        allRange.IsChecked = true;
        top.Children.Add(allRange);
        top.Children.Add(Quick("기간 지정…", () => custom.Visibility = Visibility.Visible));
        top.Children.Add(result);
        top.Children.Add(new TextBlock { Text = "검색", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 8) });
        top.Children.Add(search);
        custom.Children.Add(fromDate);
        custom.Children.Add(fromTime);
        custom.Children.Add(tilde);
        custom.Children.Add(toDate);
        custom.Children.Add(toTime);
        root.Children.Add(topPanel);

        void SetRange(DateTime from, DateTime to)
        {
            custom.Visibility = Visibility.Collapsed;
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
            SelectionMode = DataGridSelectionMode.Extended, Margin = new Thickness(16, 0, 16, 0), RowHeight = 32,
        };
        Style? headerBase = grid.TryFindResource(typeof(DataGridColumnHeader)) as Style;
        VirtualizingPanel.SetIsVirtualizing(grid, true);
        VirtualizingPanel.SetVirtualizationMode(grid, VirtualizationMode.Recycling);
        Grid.SetRow(grid, 1);
        root.Children.Add(grid);

        // 제목 칸은 오른쪽에 정렬 화살표 자리(13)가 있어 가운데가 왼쪽으로 치우침: 절반만큼 옮겨 값과 맞춤
        var centeredHeader = new FrameworkElementFactory(typeof(TextBlock));
        centeredHeader.SetBinding(TextBlock.TextProperty, new Binding());
        centeredHeader.SetValue(UIElement.RenderTransformProperty, new TranslateTransform(6.5, 0));
        var centeredTemplate = new DataTemplate { VisualTree = centeredHeader };

        DataGridTextColumn Col(string header, string path, string? sort = null, double width = double.NaN, bool left = false)
        {
            var c = new DataGridTextColumn
            {
                Header = header, Binding = new Binding(path), SortMemberPath = sort ?? path,
                Width = double.IsNaN(width) ? new DataGridLength(1, DataGridLengthUnitType.Star) : new DataGridLength(width),
                // 남는 폭을 채우는 열(파일 이름 · 내용)이 좁은 창에서 사라지지 않게
                MinWidth = double.IsNaN(width) ? 160 : 32,
            };
            var st = new Style(typeof(TextBlock), DataGridTextColumn.DefaultElementStyle);
            st.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center));
            st.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            st.Setters.Add(new Setter(TextBlock.MarginProperty, new Thickness(8, 0, 8, 0)));
            c.ElementStyle = st;
            // 파일 이름만 왼쪽, 나머지는 제목과 값 모두 가운데
            if (!left)
            {
                st.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Center));
                var hs = new Style(typeof(DataGridColumnHeader), headerBase);
                hs.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Center));
                hs.Setters.Add(new Setter(ContentControl.ContentTemplateProperty, centeredTemplate));
                c.HeaderStyle = hs;
            }
            return c;
        }
        bool? shownPerAgv = null;
        string? sortPath = null;
        System.ComponentModel.ListSortDirection? sortDir = null;
        string ViewKey(bool perAgv) => perAgv ? "TableAgv" : "TableAll";
        // 보기별 열 너비 · 순서 · 정렬을 저장하고 다시 열 때 복원. 남는 폭을 채우는 열은 비율(*)로: 숨긴 열이 다시 나와도 창을 넘지 않게
        void SaveColumns()
        {
            if (shownPerAgv is not bool pv) return;
            _settings.Set(ViewKey(pv) + "Cols", string.Join("|", grid.Columns.Select(c =>
                $"{c.SortMemberPath}:{WidthText(c.Width)}:{c.DisplayIndex}")));
            _settings.Set(ViewKey(pv) + "Sort", sortPath != null && sortDir != null ? $"{sortPath}:{sortDir}" : "");
        }
        static string WidthText(DataGridLength l) =>
            l.IsStar ? l.Value.ToString("0.###", CultureInfo.InvariantCulture) + "*" : l.DisplayValue.ToString("0", CultureInfo.InvariantCulture);
        void RestoreColumns(bool perAgv)
        {
            var saved = _settings.Get(ViewKey(perAgv) + "Cols", "").Split('|', StringSplitOptions.RemoveEmptyEntries).Select(p => p.Split(':')).ToList();
            // 열 구성이 다른 버전에서 저장한 값은 순서가 뒤섞이므로 쓰지 않음
            if (!saved.Select(f => f[0]).ToHashSet().SetEquals(grid.Columns.Select(c => c.SortMemberPath))) saved.Clear();
            foreach (string[] f in saved)
            {
                if (f.Length != 3) continue;
                DataGridColumn c = grid.Columns.First(x => x.SortMemberPath == f[0]);
                bool star = f[1].EndsWith('*');
                if (double.TryParse(f[1].TrimEnd('*'), NumberStyles.Float, CultureInfo.InvariantCulture, out double wd) && wd <= 2000 && (star ? wd > 0 : wd >= 32))
                    c.Width = new DataGridLength(wd, star ? DataGridLengthUnitType.Star : DataGridLengthUnitType.Pixel);
                if (int.TryParse(f[2], out int di) && di >= 0 && di < grid.Columns.Count) c.DisplayIndex = di;
            }
            string[] so = _settings.Get(ViewKey(perAgv) + "Sort", "").Split(':');
            sortPath = so.Length == 2 && grid.Columns.Any(c => c.SortMemberPath == so[0]) ? so[0] : null;
            sortDir = sortPath != null && Enum.TryParse(so[1], out System.ComponentModel.ListSortDirection d) ? d : null;
        }
        void ApplySort()
        {
            grid.Items.SortDescriptions.Clear();
            foreach (DataGridColumn c in grid.Columns) c.SortDirection = null;
            if (sortPath == null || sortDir is not System.ComponentModel.ListSortDirection d) return;
            grid.Items.SortDescriptions.Add(new System.ComponentModel.SortDescription(sortPath, d));
            DataGridColumn? col = grid.Columns.FirstOrDefault(c => c.SortMemberPath == sortPath);
            if (col != null) col.SortDirection = d;
        }
        grid.Sorting += (_, e) =>
        {
            // 정렬 방향은 DataGrid가 처리한 뒤에 읽음
            DataGridColumn col = e.Column;
            Dispatcher.BeginInvoke(() =>
            {
                sortPath = col.SortMemberPath;
                sortDir = col.SortDirection;
            });
        };
        void Columns(bool perAgv)
        {
            SaveColumns();
            grid.Columns.Clear();
            // 960 폭 창에 가로 스크롤 없이 들어가게
            if (perAgv)
            {
                grid.Columns.Add(Col("TYPE", "AgvType", width: 80));
                grid.Columns.Add(Col("ID", "AgvId", width: 64));
                grid.Columns.Add(Col("최근 .out 파일", "File", left: true));
                grid.Columns.Add(Col("현재 파일 비교", "Match", width: 128));
                grid.Columns.Add(Col("업데이트 시각", "AtText", "At", 140));
                grid.Columns.Add(Col("결과", "Result", width: 64));
                grid.Columns.Add(Col("최근 소요(초)", "SecondsText", "Seconds", 112));
                grid.Columns.Add(Col("평균 소요(초)", "AvgSecondsText", "AvgSeconds", 112));
            }
            else
            {
                grid.Columns.Add(Col("업데이트 시각", "AtText", "At", 140));
                grid.Columns.Add(Col("결과", "Result", width: 64));
                grid.Columns.Add(Col("TYPE", "AgvType", width: 80));
                grid.Columns.Add(Col("ID", "AgvId", width: 64));
                grid.Columns.Add(Col(".out 파일", "File", left: true));
                grid.Columns.Add(Col("내용", "Detail"));
                grid.Columns.Add(Col("소요(초)", "SecondsText", "Seconds", 88));
                grid.Columns.Add(Col("파일 시각", "FileTimeText", "FileTime", 120));
            }
            shownPerAgv = perAgv;
            RestoreColumns(perAgv);
        }

        // ── 아래: 건수 · 복사 · 닫기 ──
        var bar = new Grid { Margin = new Thickness(16) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var count = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12 };
        count.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        bar.Children.Add(count);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        Grid.SetColumn(buttons, 1);
        var copy = new Button { Content = "보이는 표 복사", MinHeight = 40, Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 8, 0), ToolTip = "엑셀에 붙여넣기 가능" };
        var save = new Button { Content = "CSV로 저장…", MinHeight = 40, Padding = new Thickness(16, 8, 16, 8), Margin = new Thickness(0, 0, 8, 0), ToolTip = "보이는 표만 저장" };
        var close = new Button { Content = "닫기", MinHeight = 40, Padding = new Thickness(16, 8, 16, 8), IsCancel = true };
        close.Click += (_, _) => w.Close();
        buttons.Children.Add(copy);
        buttons.Children.Add(save);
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
                count.Text = "시각 입력 형식: 08:30";
                return;
            }
            DateTime from = (fromDate.SelectedDate ?? DateTime.MinValue.Date) + ft;
            DateTime to = (toDate.SelectedDate ?? DateTime.MaxValue.Date) + tt + TimeSpan.FromSeconds(59);
            bool okOnly = result.SelectedIndex == 0;
            string q = search.Text.Trim();
            uint? crc = scope.SelectedIndex == 0 ? _image?.Crc32 : null;
            var inRange = all.Where(r => (crc == null || r.Crc == crc) && r.At >= from && r.At <= to && (!okOnly || r.Result == "ok")).ToList();
            bool perAgv = mode.SelectedIndex == 0;
            int unknown = 0, erasedCount = 0;
            if (perAgv)
            {
                // 지금 펌웨어가 없는 AGV는 '성공만'이어도 이전 성공 대신 그 기록을 맨 위에 표시
                var erased = DoneList.ErasedNow(all.Select(r => r.ToDoneRecord()));
                var erasedEntry = all.Where(r => r.FlashEmpty && r.AgvType is int t && r.AgvId is int i && erased.TryGetValue((t, i), out DoneRecord? d) && d.At == r.At)
                    .GroupBy(r => (r.AgvType, r.AgvId)).ToDictionary(g => g.Key, g => g.Last());
                inRange.RemoveAll(r => r.ParamsOnly);
                unknown = inRange.Count(r => r.AgvType == null || r.AgvId == null);
                rows = inRange.Where(r => r.AgvType != null && r.AgvId != null)
                    .GroupBy(r => (r.AgvType, r.AgvId))
                    .Select(g =>
                    {
                        ResultEntry last = erasedEntry.GetValueOrDefault(g.Key) ?? g.MaxBy(r => r.At)!;
                        // 최근값과 평균 모두 실제로 쓴 기록만: 건너뛴 기록이 섞이면 짧게 보임
                        var wrote = g.Where(r => r.WriteSeconds != null).OrderBy(r => r.At).ToList();
                        return ToRow(last) with
                        {
                            Seconds = wrote.LastOrDefault()?.WriteSeconds,
                            AvgSeconds = Csv.AverageSeconds(wrote.Select(r => (r.WriteSeconds!.Value, r.WaitExcluded)).ToList()),
                        };
                    })
                    .Concat(erasedEntry.Where(e => (crc == null || e.Value.Crc == crc) && e.Value.At >= from && e.Value.At <= to
                                                   && !inRange.Any(r => (r.AgvType, r.AgvId) == e.Key)).Select(e => ToRow(e.Value) with { Seconds = null }))
                    .OrderBy(r => !erasedEntry.ContainsKey((r.AgvType, r.AgvId))).ThenBy(r => r.AgvType).ThenBy(r => r.AgvId).ToList();
                erasedCount = rows.Count(r => erasedEntry.ContainsKey((r.AgvType, r.AgvId)));
            }
            else
            {
                rows = inRange.OrderByDescending(r => r.At).Select(ToRow).ToList();
            }
            if (q.Length > 0)
                rows = rows.Where(r => $"TYPE {r.AgvType} ID {r.AgvId} {r.AgvType} {r.AgvId} {r.File}".Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
            if (shownPerAgv != perAgv) Columns(perAgv);
            // 현재 파일만 볼 때는 모두 '같음'이라 숨김
            if (grid.Columns.FirstOrDefault(c => c.SortMemberPath == "Match") is DataGridColumn match)
                match.Visibility = crc == null && _image != null ? Visibility.Visible : Visibility.Collapsed;
            grid.ItemsSource = rows;
            ApplySort();
            count.Text = perAgv
                ? $"AGV {rows.Count}대, 기록 {inRange.Count}건" + (unknown > 0 ? $" (TYPE, ID 미확인 {unknown}건 제외)" : "") + (erasedCount > 0 ? $", 펌웨어 없는 AGV {erasedCount}대" : "")
                : $"{rows.Count}건";
            if (crc != null && !all.Any(r => r.Crc == crc)) count.Text = "현재 파일 기록 없음, 이전 기록은 '모든 파일' 선택";
        }

        ResultTableRow ToRow(ResultEntry r) =>
            new(r.At, r.ResultText, r.AgvType, r.AgvId, r.ParamsOnly ? "파라미터만 수정" : (r.FlashEmpty ? "펌웨어 없음, " : "") + System.IO.Path.GetFileName(r.File), r.FileTime, r.Seconds, null,
                _image == null || r.Crc == 0 ? "" : r.Crc == _image.Crc32 ? "같음" : "다름",
                FriendlyDetail(r));

        mode.SelectionChanged += (_, _) => Refresh();
        scope.SelectionChanged += (_, _) => Refresh();
        result.SelectionChanged += (_, _) => Refresh();
        fromDate.SelectedDateChanged += (_, _) => Refresh();
        toDate.SelectedDateChanged += (_, _) => Refresh();
        fromTime.TextChanged += (_, _) => Refresh();
        toTime.TextChanged += (_, _) => Refresh();
        search.TextChanged += (_, _) => Refresh();
        copy.Click += (_, _) => CopyTable(grid, rows);
        save.Click += (_, _) => SaveTableCsv(w, grid);

        // 업데이트가 끝나 새 결과가 생기면 다시 읽음
        void OnNew(object? s, System.Collections.Specialized.NotifyCollectionChangedEventArgs a)
        {
            all = AppLog.Recent(int.MaxValue).ToList();
            Refresh();
        }
        _results.CollectionChanged += OnNew;
        _tableFileChanged = () =>
        {
            if (!scope.IsEnabled)
            {
                scope.IsEnabled = true;
                scope.SelectedIndex = 0;
            }
            Refresh();
        };
        w.InputBindings.Add(new KeyBinding(new RelayCommand(() => search.Focus()), Key.F, ModifierKeys.Control));
        w.Closing += (_, _) =>
        {
            SaveColumns();
            _settings.Save();
        };
        w.Closed += (_, _) =>
        {
            _results.CollectionChanged -= OnNew;
            _tableFileChanged = null;
            _tableWindow = null;
        };
        Refresh();
        _tableWindow = w;
        w.Show();
    }

    /// <summary>history.csv의 내용 열을 현장 말로 (실패 단계 · 이유, 성공이면 바뀐 섹터)</summary>
    private static string FriendlyDetail(ResultEntry r)
    {
        string d = r.Detail;
        string prefix = "";
        if (d.StartsWith(Csv.FlashErased, StringComparison.Ordinal))
        {
            prefix = "장치에 펌웨어 없음, ";
            d = d[Csv.FlashErased.Length..].TrimStart(';', ' ');
        }
        if (d.StartsWith(Csv.ParamsOnly, StringComparison.Ordinal)) d = d[Csv.ParamsOnly.Length..].TrimStart(';', ' ');
        d = d.Replace(Csv.ParamsSkipped, "파라미터 미적용: ").Replace(Csv.ParamsFailed, "파라미터 적용 실패: ");
        int colon = d.IndexOf(": ", StringComparison.Ordinal);
        if (colon > 0 && Enum.TryParse(d[..colon], out UpdateStage st))
            d = $"{StageName(st)}: {d[(colon + 2)..]}";
        d = d.Replace("unchanged", "변경 없음").Replace("rewrite, ", "처음부터 다시 쓰기, ").Replace("erased ", "섹터 ");
        if (d.StartsWith("fallback from ", StringComparison.Ordinal))
            d = d.Replace("fallback from ", "").Replace(";", " bps 실패,");
        return prefix + d;
    }

    /// <summary>보이는 표를 CSV로 저장 (UTF-8 BOM: 엑셀에서 한글이 깨지지 않게)</summary>
    private void SaveTableCsv(Window owner, DataGrid grid)
    {
        var dlg = new SaveFileDialog
        {
            Title = "결과 기록 CSV로 저장", Filter = "CSV (*.csv)|*.csv", FileName = $"DspUpdater-기록-{DateTime.Now:yyyyMMdd-HHmm}.csv",
        };
        if (dlg.ShowDialog(owner) != true) return;
        var cols = grid.Columns.Where(c => c.Visibility == Visibility.Visible).OrderBy(c => c.DisplayIndex).OfType<DataGridTextColumn>().ToList();
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", cols.Select(c => Csv.Field(c.Header?.ToString() ?? ""))));
        foreach (ResultTableRow r in grid.Items.Cast<ResultTableRow>())
            sb.AppendLine(string.Join(",", cols.Select(c =>
                Csv.Field(typeof(ResultTableRow).GetProperty(((Binding)c.Binding).Path.Path)?.GetValue(r)?.ToString() ?? ""))));
        try
        {
            File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
            ShowToast($"{grid.Items.Count}줄 저장됨: {Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast($"저장 실패, 파일이 열려 있으면 닫고 다시 저장 ({ex.Message})");
        }
    }

    /// <summary>보이는 열 순서대로 탭 구분 텍스트 복사 (엑셀 붙여넣기용)</summary>
    private void CopyTable(DataGrid grid, IReadOnlyList<ResultTableRow> rows)
    {
        var cols = grid.Columns.Where(c => c.Visibility == Visibility.Visible).OrderBy(c => c.DisplayIndex).OfType<DataGridTextColumn>().ToList();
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
            ShowToast($"{grid.Items.Count}줄 복사됨");
        }
        catch (System.Runtime.InteropServices.COMException)
        {
            ShowToast("다른 프로그램이 클립보드 사용 중, 잠시 후 다시 복사");
        }
    }
}
