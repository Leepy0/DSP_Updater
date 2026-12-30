namespace DspUpdater.Core;

/// <summary>업데이트를 끝낸 AGV 한 대. Seconds는 At에 끝난 그 업데이트의 소요 시간</summary>
public sealed record DoneAgv(int Id, int Type, DateTime At, double? Seconds);

/// <summary>작업 완료 리스트를 만들 때 쓰는 기록 한 건</summary>
public sealed record DoneRecord(DateTime At, int? Type, int? Id, uint Crc, string Result, string Detail, double? Seconds, bool ChecksumOk = true)
{
    /// <summary>지운 뒤 멈춰 장치에 펌웨어가 없음</summary>
    public bool Erased => Detail.StartsWith(Csv.FlashErased, StringComparison.Ordinal);

    /// <summary>펌웨어가 온전히 써짐 (파라미터 적용만 실패한 기록 포함)</summary>
    public bool FirmwareOk => !Detail.StartsWith(Csv.ParamsOnly, StringComparison.Ordinal)
                              && (Result == "ok" || Detail.Contains(Csv.ParamsFailed, StringComparison.Ordinal));
}

/// <param name="Rows">이 파일로 완료한 AGV (ID 순서)</param>
/// <param name="Unknown">TYPE이나 ID를 몰라 뺀 완료 기록 수</param>
/// <param name="Erased">마지막 작업이 지운 뒤 멈춰 펌웨어가 없는 AGV</param>
/// <param name="Remaining">기록에 있는 같은 TYPE 가운데 이 파일을 아직 쓰지 않은 AGV. At은 마지막 업데이트 시각</param>
public sealed record DoneSummary(IReadOnlyList<DoneAgv> Rows, int Unknown, IReadOnlyList<DoneAgv> Erased, IReadOnlyList<DoneAgv> Remaining);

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

    /// <summary>
    /// 펌웨어가 없는 AGV: 플래시를 바꾼 마지막 기록이 '지운 뒤 멈춤'. 그 뒤의 연결 실패나 파라미터 수정은 상태를 바꾸지 않음
    /// </summary>
    public static IReadOnlyDictionary<(int Type, int Id), DoneRecord> ErasedNow(IEnumerable<DoneRecord> all) =>
        all.Where(r => r.Type != null && r.Id != null && (r.Erased || r.FirmwareOk))
            .GroupBy(r => (r.Type!.Value, r.Id!.Value))
            .Select(g => (g.Key, Last: g.OrderBy(r => r.At).Last()))
            .Where(g => g.Last.Erased)
            .ToDictionary(g => g.Key, g => g.Last);

    /// <param name="knownTypes">이 파일(경로)로 성공했던 TYPE: 다시 빌드해 아직 기록이 없는 파일도 남은 AGV를 알 수 있게</param>
    public static DoneSummary Summarize(IReadOnlyCollection<DoneRecord> all, uint crc, IEnumerable<int> knownTypes)
    {
        var erasedNow = ErasedNow(all);
        var (done, unknown) = Build(all.Where(r => r.Crc == crc && r.Result == "ok" && r.FirmwareOk)
            .Select(r => (r.At, r.Type, r.Id, r.Seconds, !Csv.SkippedWrite(r.Detail))));
        var rows = done.Where(r => !erasedNow.ContainsKey((r.Type, r.Id))).ToList();
        var types = done.Select(r => r.Type).Concat(knownTypes).ToHashSet();
        var erased = erasedNow.Where(e => types.Contains(e.Key.Type) || e.Value.Crc == crc)
            .Select(e => new DoneAgv(e.Key.Id, e.Key.Type, e.Value.At, null)).OrderBy(r => r.Id).ThenBy(r => r.Type).ToList();
        var seen = rows.Concat(erased).Select(r => (r.Type, r.Id)).ToHashSet();
        // 체크섬이 틀린 기록의 ID는 믿을 수 없음: 없는 AGV가 '남음'으로 나오지 않게
        var remaining = all.Where(r => r.Type is int t && r.Id != null && types.Contains(t) && r.ChecksumOk && r.FirmwareOk && !seen.Contains((t, r.Id.Value)))
            .GroupBy(r => (Type: r.Type!.Value, Id: r.Id!.Value))
            .Select(g => new DoneAgv(g.Key.Id, g.Key.Type, g.Max(r => r.At), null)).OrderBy(r => r.Id).ThenBy(r => r.Type).ToList();
        return new DoneSummary(rows, unknown, erased, remaining);
    }
}
