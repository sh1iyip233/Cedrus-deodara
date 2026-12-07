#nullable enable
using NldServer.Net;

namespace NldServer.Proto;

public static partial class Messages
{
    public sealed record PvpStartReq(long RivalId);
    public sealed record PvpResultReq(long Key, bool IsWin, string Guid);
    public sealed record PvpOrderListReq(int Offset, int Count);

    public sealed record PvpActorInfo(
        long ActorId,
        string Nickname,
        long Score,
        long Order,
        long Level,
        byte[] DefenceData,
        long PowerScore,
        long HeadIcon,
        long MedalGold,
        long MedalSilver,
        long MedalCopper,
        long Avatar);

    public sealed record PvpRecordInfo(
        long ActorId,
        string Nickname,
        long HeadIcon,
        long Level,
        long Win,
        int ScoreChange,
        long Time,
        long MedalGold,
        long MedalSilver,
        long MedalCopper,
        long SelfFightPower,
        int RankChange,
        long IsAttack);

    public sealed record PvpOrderInfo(
        long ActorId,
        string Nickname,
        long Score,
        long Level,
        byte[] DefenceData,
        long HeadIcon,
        long MedalGold,
        long MedalSilver,
        long MedalCopper);

    public sealed record ActorPvpFields(
        byte[]? DefenceData,
        long Season,
        long Count,
        long WinStreak,
        long LastEnemyPower,
        long LastSeason,
        long LastWinCount,
        long LastDefenceWinCount,
        long LastMedalGold,
        long LastMedalSilver,
        long LastMedalCopper,
        long LastSeasonOrder,
        long LastSeasonScore,
        long SeasonView,
        byte[]? AtkData);

    /// <summary><c>mid=49 Clt_G_PvpStart</c>：<c>f2 uint32 rival_id</c>（兼容 f1 兜底）。</summary>
    public static PvpStartReq ParsePvpStart(byte[] body)
    {
        var f = ParsePairs(body);
        var rivalId = Number(f, 2);
        if (rivalId == 0) rivalId = Number(f, 1);
        return new((long)rivalId);
    }

    /// <summary><c>mid=50 Clt_G_PvpResult</c>：<c>f1 uint32 key</c>、<c>f2 bool is_win</c>、<c>f3 string guid</c>。</summary>
    public static PvpResultReq ParsePvpResult(byte[] body)
    {
        long key = 0;
        var isWin = false;
        var guid = "";
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                if (f.Number == 1 && f.Type == 0) key = unchecked((long)f.NumberValue);
                else if (f.Number == 2 && f.Type == 0) isWin = f.NumberValue != 0;
                else if (f.Number == 3 && f.Type == 2) guid = Utf8.DecodeReplace(f.Bytes);
            }
        }
        catch (FormatException) { }
        return new(key, isWin, guid);
    }

    /// <summary><c>mid=53 Clt_Mg_PvpOrderList</c>：<c>f1 uint32 offset</c>、<c>f2 uint32 count</c>。</summary>
    public static PvpOrderListReq ParsePvpOrderList(byte[] body)
    {
        var f = ParsePairs(body);
        var offset = (int)Math.Min(int.MaxValue, Number(f, 1));
        var count = (int)Math.Min(int.MaxValue, Number(f, 2, 50));
        return new(offset, count > 0 ? count : 50);
    }

    /// <summary><c>mid=48 G_Clt_PvpInformation</c>。</summary>
    public static byte[] BuildMid48PvpInformation(
        long score,
        long order,
        IReadOnlyList<PvpActorInfo> rivals,
        long defenceWinScore = 0,
        long defenceLossScore = 0,
        bool defenceRemoved = false)
    {
        var parts = new List<byte[]>();
        if (score != 0) parts.Add(Vi(1, score));
        if (order != 0) parts.Add(Vi(2, order));
        foreach (var r in rivals)
        {
            var inner = new List<byte[]>();
            if (r.ActorId != 0) inner.Add(Vi(1, r.ActorId));
            if (r.Nickname.Length > 0) inner.Add(Wire.Ld(2, Utf8.Encode(r.Nickname)));
            if (r.Score != 0) inner.Add(Vi(3, r.Score));
            if (r.Order != 0) inner.Add(Vi(4, r.Order));
            if (r.Level != 0) inner.Add(Vi(5, r.Level));
            if (r.DefenceData.Length > 0) inner.Add(Wire.Ld(6, r.DefenceData));
            if (r.PowerScore != 0) inner.Add(Vi(7, r.PowerScore));
            if (r.HeadIcon != 0) inner.Add(Vi(8, r.HeadIcon));
            if (r.MedalGold != 0) inner.Add(Vi(9, r.MedalGold));
            if (r.MedalSilver != 0) inner.Add(Vi(10, r.MedalSilver));
            if (r.MedalCopper != 0) inner.Add(Vi(11, r.MedalCopper));
            if (r.Avatar != 0) inner.Add(Vi(12, r.Avatar));
            parts.Add(Wire.Ld(3, Wire.Cat(inner)));
        }
        if (defenceWinScore != 0) parts.Add(Vi(4, defenceWinScore));
        if (defenceLossScore != 0) parts.Add(Vi(5, defenceLossScore));
        if (defenceRemoved) parts.Add(Vi(6, 1));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=51 G_Clt_ActorPvp</c> 完整构造（含赛季/次数/连胜/上赛季结算/攻防编队）。</summary>
    public static byte[] BuildMid51ActorPvpFull(ActorPvpFields pvp)
    {
        var parts = new List<byte[]>();
        if (pvp.DefenceData is { Length: > 0 }) parts.Add(Wire.Ld(1, pvp.DefenceData));
        if (pvp.Season != 0) parts.Add(Vi(2, pvp.Season));
        if (pvp.Count != 0) parts.Add(Vi(3, pvp.Count));
        if (pvp.WinStreak != 0) parts.Add(Vi(4, pvp.WinStreak));
        if (pvp.LastEnemyPower != 0) parts.Add(Vi(5, pvp.LastEnemyPower));
        if (pvp.LastSeason != 0) parts.Add(Vi(6, pvp.LastSeason));
        if (pvp.LastWinCount != 0) parts.Add(Vi(7, pvp.LastWinCount));
        if (pvp.LastDefenceWinCount != 0) parts.Add(Vi(8, pvp.LastDefenceWinCount));
        if (pvp.LastMedalGold != 0) parts.Add(Vi(9, pvp.LastMedalGold));
        if (pvp.LastMedalSilver != 0) parts.Add(Vi(10, pvp.LastMedalSilver));
        if (pvp.LastMedalCopper != 0) parts.Add(Vi(11, pvp.LastMedalCopper));
        if (pvp.LastSeasonOrder != 0) parts.Add(Vi(12, pvp.LastSeasonOrder));
        if (pvp.LastSeasonScore != 0) parts.Add(Vi(13, pvp.LastSeasonScore));
        if (pvp.SeasonView != 0) parts.Add(Vi(14, pvp.SeasonView));
        if (pvp.AtkData is { Length: > 0 }) parts.Add(Wire.Ld(15, pvp.AtkData));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=90 G_Clt_PvpRecords</c>。</summary>
    public static byte[] BuildMid90PvpRecords(IReadOnlyList<PvpRecordInfo> records)
    {
        var parts = new List<byte[]>(records.Count);
        foreach (var r in records)
        {
            var inner = new List<byte[]>();
            if (r.ActorId != 0) inner.Add(Vi(1, r.ActorId));
            if (r.Nickname.Length > 0) inner.Add(Wire.Ld(2, Utf8.Encode(r.Nickname)));
            if (r.HeadIcon != 0) inner.Add(Vi(3, r.HeadIcon));
            if (r.Level != 0) inner.Add(Vi(4, r.Level));
            if (r.Win != 0) inner.Add(Vi(5, r.Win));
            if (r.ScoreChange != 0) inner.Add(Wire.Vi(6, unchecked((ulong)(long)r.ScoreChange)));
            if (r.Time != 0) inner.Add(Vi(7, r.Time));
            if (r.MedalGold != 0) inner.Add(Vi(8, r.MedalGold));
            if (r.MedalSilver != 0) inner.Add(Vi(9, r.MedalSilver));
            if (r.MedalCopper != 0) inner.Add(Vi(10, r.MedalCopper));
            if (r.SelfFightPower != 0) inner.Add(Vi(11, r.SelfFightPower));
            if (r.RankChange != 0) inner.Add(Wire.Vi(12, unchecked((ulong)(long)r.RankChange)));
            if (r.IsAttack != 0) inner.Add(Vi(13, r.IsAttack));
            parts.Add(Wire.Ld(1, Wire.Cat(inner)));
        }
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=54 Mg_Clt_PvpOrderListData</c>。</summary>
    public static byte[] BuildMid54PvpOrderList(IReadOnlyList<PvpOrderInfo> entries, long myScore, long myRank)
    {
        var parts = new List<byte[]>();
        foreach (var e in entries)
        {
            var inner = new List<byte[]>();
            if (e.ActorId != 0) inner.Add(Vi(1, e.ActorId));
            if (e.Nickname.Length > 0) inner.Add(Wire.Ld(2, Utf8.Encode(e.Nickname)));
            if (e.Score != 0) inner.Add(Vi(3, e.Score));
            if (e.Level != 0) inner.Add(Vi(4, e.Level));
            if (e.DefenceData.Length > 0) inner.Add(Wire.Ld(5, e.DefenceData));
            if (e.HeadIcon != 0) inner.Add(Vi(6, e.HeadIcon));
            if (e.MedalGold != 0) inner.Add(Vi(7, e.MedalGold));
            if (e.MedalSilver != 0) inner.Add(Vi(8, e.MedalSilver));
            if (e.MedalCopper != 0) inner.Add(Vi(9, e.MedalCopper));
            parts.Add(Wire.Ld(1, Wire.Cat(inner)));
        }
        if (myScore != 0) parts.Add(Vi(2, myScore));
        if (myRank != 0) parts.Add(Vi(3, myRank));
        return Wire.Cat(parts);
    }
}
