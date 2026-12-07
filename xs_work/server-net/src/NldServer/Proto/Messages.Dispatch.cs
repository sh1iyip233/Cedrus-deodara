using NldServer.Net;

namespace NldServer.Proto;

public static partial class Messages
{
    public sealed record CreateDispatchTeamReq(long RegionId, Teams.TeamInfo[] Teams);

    public sealed record DispatchClaimReq(bool SingleClaim, long RegionId);

    public sealed record DispatchInfoWire(
        long Id,
        int Status,
        Teams.TeamInfo[] Teams,
        long[] BuffIds,
        long EndTime,
        long[] RunTeamsIdx,
        bool IsFirst,
        long StartTime);

    /// <summary>解析 <c>Clt_G_CreateDispatchTeam</c>（mid=172）：<c>f1 repeated MSG_CreateDispatchTeam</c> + <c>f2 uint32 region_id</c>。</summary>
    public static CreateDispatchTeamReq ParseCreateDispatchTeam(byte[] body)
    {
        var teams = new List<Teams.TeamInfo>();
        long regionId = 0;
        foreach (var f in Wire.Walk(body))
        {
            if (f.Number == 1 && f.Type == 2) teams.Add(Teams.Parse(f.Bytes));
            else if (f.Number == 2 && f.Type == 0) regionId = checked((long)f.NumberValue);
        }
        return new CreateDispatchTeamReq(regionId, teams.ToArray());
    }

    /// <summary>解析 <c>Clt_G_DispatchStart/Cancel/Accelerate</c>（mid=165/166/173）：<c>f1 uint32 region_id</c>。</summary>
    public static long ParseDispatchRegionId(byte[] body)
    {
        foreach (var f in Wire.Walk(body))
            if (f.Number == 1 && f.Type == 0) return checked((long)f.NumberValue);
        return 0;
    }

    /// <summary>解析 <c>Clt_G_DispatchClaim</c>（mid=167）：<c>f1 bool single_claim</c> + <c>f2 uint32 region_id</c>。</summary>
    public static DispatchClaimReq ParseDispatchClaim(byte[] body)
    {
        var singleClaim = false;
        long regionId = 0;
        foreach (var f in Wire.Walk(body))
        {
            if (f.Number == 1 && f.Type == 0) singleClaim = f.NumberValue != 0;
            else if (f.Number == 2 && f.Type == 0) regionId = checked((long)f.NumberValue);
        }
        return new DispatchClaimReq(singleClaim, regionId);
    }

    /// <summary>
    /// 编码单条 <c>MSG_DispatchInfo</c>：
    /// <c>f1 id</c>, <c>f2 status</c>（跳过 <c>f3</c>）, <c>f4 repeated teams</c>, <c>f5 packed buffID</c>,
    /// <c>f6 endTime</c>, <c>f7 packed run_teams_idx</c>, <c>f8 isFirst</c>, <c>f9 start_time</c>。
    /// </summary>
    public static byte[] BuildDispatchInfoInner(DispatchInfoWire info)
    {
        var parts = new List<byte[]>();
        if (info.Id != 0) parts.Add(Wire.Vi(1, unchecked((ulong)info.Id)));
        if (info.Status != 0) parts.Add(Wire.Vi(2, unchecked((ulong)info.Status)));
        foreach (var team in info.Teams.OrderBy(t => t.Index))
            parts.Add(Wire.Ld(4, Teams.BuildInner(team)));
        var buffs = info.BuffIds.Where(b => b > 0).Select(b => unchecked((ulong)b)).ToArray();
        if (buffs.Length > 0) parts.Add(Wire.Ld(5, Wire.Pack(buffs)));
        if (info.EndTime > 0) parts.Add(Wire.Vi(6, unchecked((ulong)info.EndTime)));
        if (info.RunTeamsIdx.Length > 0)
            parts.Add(Wire.Ld(7, Wire.Pack(info.RunTeamsIdx.Select(idx => unchecked((ulong)idx)))));
        if (info.IsFirst) parts.Add(Wire.Vi(8, 1));
        if (info.StartTime > 0) parts.Add(Wire.Vi(9, unchecked((ulong)info.StartTime)));
        return Wire.Cat(parts);
    }

    /// <summary>编码 <c>G_Clt_ActorDispatch</c>（mid=164）：<c>f1 repeated MSG_DispatchInfo</c>。</summary>
    public static byte[] BuildMid164(IReadOnlyList<DispatchInfoWire> infos)
    {
        var parts = new List<byte[]>(infos.Count);
        foreach (var info in infos.OrderBy(i => i.Id))
            parts.Add(Wire.Ld(1, BuildDispatchInfoInner(info)));
        return Wire.Cat(parts);
    }
}
