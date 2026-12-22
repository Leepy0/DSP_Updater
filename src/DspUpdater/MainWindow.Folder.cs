using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading.Tasks;
using System.Windows;
using DspUpdater.Core;
using Microsoft.Win32;

namespace DspUpdater;

/// <summary>펌웨어 폴더: 한 번 선택해 두면 켤 때마다 그 폴더의 .out 목록을 생성시간 내림차순으로 보여 줌</summary>
public partial class MainWindow
{
    private const int FolderListMax = 50;

    private IReadOnlyList<FirmwareFile> _folderFiles = [];
    private int _folderGen;
    private string? _folderLoading;     // 지금 읽고 있는 폴더 (같은 폴더를 겹쳐 읽지 않음)

    private string FirmwareDir => _settings.Get("FirmwareFolder", "");

    private void OnChooseFolder(object sender, RoutedEventArgs e) => ChooseFolder();

    private void OnRefreshFolder(object sender, RoutedEventArgs e) => _ = RefreshFolderAsync();

    private void ChooseFolder()
    {
        if (_running) return;
        var dlg = new OpenFolderDialog { Title = "펌웨어 .out 파일이 있는 폴더 선택" };
        string start = FirmwareDir.Length > 0 ? FirmwareDir : Path.GetDirectoryName(_settings.Get("LastFile", "")) ?? "";
        if (start.Length > 0 && Directory.Exists(start)) dlg.InitialDirectory = start;
        if (dlg.ShowDialog(this) != true) return;
        _settings.Set("FirmwareFolder", dlg.FolderName);
        _settings.Save();
        AddLog(LogLevel.Info, $"펌웨어 폴더 선택: {dlg.FolderName}");
        _folderFiles = [];
        FolderList.ItemsSource = null;
        RefreshRecent();
        if (_image == null) SetIdle();
        _ = RefreshFolderAsync();
    }

    /// <summary>
    /// 폴더를 다시 읽는다 (네트워크 폴더가 느려도 화면이 멈추지 않게 UI 스레드 밖).
    /// 켤 때, 다른 창에서 돌아올 때, 새로 고침 버튼에서 호출
    /// </summary>
    private async Task RefreshFolderAsync()
    {
        string dir = FirmwareDir;
        FolderPath.Text = dir.Length > 0 ? dir : "한 번 선택해 두면 켤 때마다 .out 목록 표시";
        FolderPath.ToolTip = dir.Length > 0 ? dir : null;
        FolderButton.Content = dir.Length > 0 ? "폴더 변경…" : "폴더 선택…";
        FolderRefresh.Visibility = dir.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (dir.Length == 0)
        {
            ShowFolderNote("");
            return;
        }
        if (_folderLoading == dir) return;
        _folderLoading = dir;
        int gen = ++_folderGen;
        if (_folderFiles.Count == 0) ShowFolderNote("폴더 읽는 중…");

        IReadOnlyList<FirmwareFile> files = [];
        string error = "";
        try
        {
            files = await Task.Run(() => FirmwareFolder.List(dir));
        }
        catch (DirectoryNotFoundException)
        {
            error = "폴더 없음 · 이동 또는 삭제됐거나 USB · 네트워크 드라이브 연결 안 됨 · 연결 후 새로 고침 또는 폴더 변경";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException)
        {
            error = "폴더를 읽을 수 없음 · 드라이브 연결과 접근 권한 확인 후 새로 고침";
        }
        if (gen != _folderGen) return;
        _folderLoading = null;

        // 바뀐 것이 있을 때만 교체: 창을 다시 활성화하는 클릭이 목록 교체로 사라지거나 키보드 포커스를 잃지 않게
        if (!files.SequenceEqual(_folderFiles) || FolderList.ItemsSource == null)
        {
            _folderFiles = files;
            FolderList.ItemsSource = files.Take(FolderListMax).Select(f => new FolderItem(f)).ToList();
            MarkCurrentInFolder();
        }
        ShowFolderNote(error.Length > 0 ? error
            : files.Count == 0 ? "이 폴더에 .out 파일 없음 (하위 폴더는 보지 않음) · 파일을 넣거나 폴더 변경"
            : files.Count > FolderListMax ? $"전체 {files.Count}개 중 최신 {FolderListMax}개 표시 · 나머지는 위 열기 버튼으로 선택"
            : "");
    }

    private void ShowFolderNote(string text)
    {
        FolderNote.Text = text;
        FolderNote.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        FolderScroll.Visibility = _folderFiles.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>지금 열린 펌웨어를 목록에 표시</summary>
    private void MarkCurrentInFolder()
    {
        if (FolderList.ItemsSource is not IEnumerable<FolderItem> items) return;
        foreach (FolderItem i in items)
            i.IsCurrent = string.Equals(i.Path, _image?.Path, StringComparison.OrdinalIgnoreCase);
    }

    private void OnFolderFileClick(object sender, RoutedEventArgs e)
    {
        if (_running || sender is not FrameworkElement { Tag: string path }) return;
        if (!File.Exists(path))
        {
            ShowNotice("파일 없음", path, "이동 또는 삭제됨 · 폴더 목록 다시 읽음");
            _ = RefreshFolderAsync();
            return;
        }
        LoadImage(path, quiet: false);
    }
}

/// <summary>폴더 목록 한 줄: 이름 · 생성시간 · 지금 열린 파일인지</summary>
public sealed class FolderItem(FirmwareFile file) : INotifyPropertyChanged
{
    private bool _isCurrent;

    public string Path => file.Path;
    public string Name => file.Name;
    public string When => file.Created.ToString(file.Created.Year == DateTime.Now.Year ? "MM-dd HH:mm" : "yyyy-MM-dd");
    public string Tip => $"{file.Path}\n생성 {file.Created:yyyy-MM-dd HH:mm:ss} · 수정 {file.Written:yyyy-MM-dd HH:mm:ss}";
    public string AccessibleName => $"{Name}, 생성 {When}{(IsCurrent ? ", 선택됨" : "")}";

    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value) return;
            _isCurrent = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
