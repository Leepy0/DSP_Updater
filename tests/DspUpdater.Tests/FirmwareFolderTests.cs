using DspUpdater.Core;

namespace DspUpdater.Tests;

public class FirmwareFolderTests
{
    private static readonly DateTime T = new(2026, 12, 22, 9, 0, 0);

    [Fact]
    public void Sort_WrittenDescending_NotCreated()
    {
        // 생성시간은 반대 순서: 수정시간이 기준인지 확인
        var files = new[]
        {
            new FirmwareFile("old.out", T, T.AddDays(-2)),
            new FirmwareFile("new.out", T.AddDays(-9), T),
            new FirmwareFile("mid.out", T.AddDays(-1), T.AddDays(-1)),
        };
        Assert.Equal(["new.out", "mid.out", "old.out"], FirmwareFolder.Sort(files).Select(f => f.Name));
    }

    [Fact]
    public void Sort_SameWritten_CreatedThenName()
    {
        var files = new[]
        {
            new FirmwareFile("b.out", T, T),
            new FirmwareFile("a.out", T, T),
            new FirmwareFile("c.out", T.AddHours(1), T),
        };
        Assert.Equal(["c.out", "a.out", "b.out"], FirmwareFolder.Sort(files).Select(f => f.Name));
    }

    [Fact]
    public void List_OnlyOutFiles_TopFolderOnly()
    {
        string dir = Directory.CreateTempSubdirectory("dspu").FullName;
        try
        {
            File.WriteAllText(Path.Combine(dir, "a.out"), "");
            File.WriteAllText(Path.Combine(dir, "B.OUT"), "");
            File.WriteAllText(Path.Combine(dir, "a.map"), "");
            File.WriteAllText(Path.Combine(dir, "a.out.bak"), "");
            Directory.CreateDirectory(Path.Combine(dir, "Debug"));
            File.WriteAllText(Path.Combine(dir, "Debug", "c.out"), "");
            Assert.Equal(["a.out", "B.OUT"], FirmwareFolder.List(dir).Select(f => f.Name).Order(StringComparer.OrdinalIgnoreCase));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void List_MissingFolder_Throws() =>
        Assert.ThrowsAny<IOException>(() => FirmwareFolder.List(Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))));
}
