using DspUpdater.Core;

namespace DspUpdater.Tests;

public class DoneListTests
{
    private static DateTime T(int minute) => new(2026, 12, 25, 9, minute, 0);

    [Fact]
    public void Build_OneRowPerAgv_SortedByIdThenType()
    {
        var (rows, unknown) = DoneList.Build([
            (T(1), 181, 12, 30, true), (T(2), 181, 3, 31, true), (T(3), 83, 12, 32, true), (T(4), 181, 3, 28, true)]);
        Assert.Equal([new DoneAgv(3, 181, T(4), 28), new DoneAgv(12, 83, T(3), 32), new DoneAgv(12, 181, T(1), 30)], rows);
        Assert.Equal(0, unknown);
    }

    [Fact]
    public void Build_SkippedRecordDoesNotReplaceRealWrite()
    {
        var (rows, _) = DoneList.Build([
            (T(1), 181, 3, 30, true), (T(5), 181, 3, 2.8, false),       // 쓴 뒤 다시 확인
            (T(2), 181, 4, 2.9, false), (T(6), 181, 4, 2.7, false)]);   // 이미 같은 펌웨어였던 장치
        Assert.Equal([new DoneAgv(3, 181, T(1), 30), new DoneAgv(4, 181, T(6), 2.7)], rows);
    }

    [Fact]
    public void Build_CountsRecordsWithoutAgv()
    {
        var (rows, unknown) = DoneList.Build([(T(1), null, null, 30, true), (T(2), 181, null, 30, true), (T(3), 181, 0, null, true)]);
        Assert.Equal([new DoneAgv(0, 181, T(3), null)], rows);
        Assert.Equal(2, unknown);
    }
}
