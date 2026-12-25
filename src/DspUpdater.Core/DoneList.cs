namespace DspUpdater.Core;

/// <summary>업데이트를 끝낸 AGV 한 대. Seconds는 At에 끝난 그 업데이트의 소요 시간</summary>
public sealed record DoneAgv(int Id, int Type, DateTime At, double? Seconds);

/// <summary>작업 완료 리스트: 한 펌웨어의 성공 기록에서 AGV마다 한 줄, ID 오름차순</summary>
public static class DoneList
{
    /// <param name="ok">성공 기록. Wrote는 실제로 썼는지 (같은 펌웨어라 건너뛰었으면 false)</param>
    /// <returns>TYPE이나 ID를 모르는 기록은 줄로 만들 수 없어 건수만 셈</returns>
    public static (IReadOnlyList<DoneAgv> Rows, int Unknown) Build(IEnumerable<(DateTime At, int? Type, int? Id, double? Seconds, bool Wrote)> ok)
    {
        var all = ok.ToList();
        var known = all.Where(r => r.Type != null && r.Id != null).ToList();
        // 다시 연결해 확인만 한 기록(몇 초)이 완료 시각과 소요 시간을 덮지 않게, 실제로 쓴 기록 중 최신을 먼저 고름
        var rows = known.GroupBy(r => (Id: r.Id!.Value, Type: r.Type!.Value))
            .Select(g =>
            {
                var last = g.OrderBy(r => r.Wrote).ThenBy(r => r.At).Last();
                return new DoneAgv(g.Key.Id, g.Key.Type, last.At, last.Seconds);
            })
            .OrderBy(r => r.Id).ThenBy(r => r.Type).ToList();
        return (rows, all.Count - known.Count);
    }
}
