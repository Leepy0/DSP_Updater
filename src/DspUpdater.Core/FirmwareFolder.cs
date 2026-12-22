namespace DspUpdater.Core;

/// <summary>펌웨어 폴더 안의 .out 파일 하나</summary>
public sealed record FirmwareFile(string Path, DateTime Created, DateTime Written)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

/// <summary>펌웨어 폴더의 .out 목록 (하위 폴더 제외, 생성시간 내림차순)</summary>
public static class FirmwareFolder
{
    public const string Extension = ".out";

    /// <summary>폴더가 없거나 읽을 수 없으면 IOException · UnauthorizedAccessException</summary>
    public static IReadOnlyList<FirmwareFile> List(string folder) =>
        Sort(new DirectoryInfo(folder)
            .EnumerateFiles("*" + Extension, new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive, IgnoreInaccessible = false })
            .Select(f => new FirmwareFile(f.FullName, f.CreationTime, f.LastWriteTime)));

    /// <summary>생성시간 내림차순. 같으면 수정시간 내림차순, 그다음 이름순</summary>
    public static IReadOnlyList<FirmwareFile> Sort(IEnumerable<FirmwareFile> files) =>
        files.OrderByDescending(f => f.Created)
             .ThenByDescending(f => f.Written)
             .ThenBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
             .ToList();
}
