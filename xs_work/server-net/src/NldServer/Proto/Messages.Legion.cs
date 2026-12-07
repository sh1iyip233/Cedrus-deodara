#nullable enable
using System.Buffers.Binary;
using NldServer.Net;

namespace NldServer.Proto;

public static partial class Messages
{
    // ===================== 军团核心（mid=72..88, 96, 97） =====================

    public sealed record LegionDataInfo(
        long Id,
        long IconId,
        long Level,
        string Name,
        long[] TagIds,
        long MemberCount,
        long MinActorLevel,
        long ExamineType,
        long ManifestoId);

    public sealed record LegionActorInfo(
        long ActorId,
        string Nickname,
        long Level,
        long LastLogoutTime,
        long WeekContribution,
        long MonthContribution,
        long Position,
        long IsOnline,
        long IsDelete,
        long ExamineStatus,
        long LastLoginTime);

    public sealed record LegionLogInfo(long LogType, string Message, long Time);
    public sealed record LegionApplyRecord(long LegionId, long Status, long OpTime);

    public sealed record LegionListReq(int Page, string SearchKey);
    public sealed record LegionExamineReq(long ActorId, int Status);
    public sealed record LegionUpdateMemberReq(long ActorId, int Position);

    public static LegionListReq ParseLegionList(byte[] body)
    {
        var page = 0;
        var key = "";
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                if (f.Number == 1 && f.Type == 0) page = (int)Math.Min(int.MaxValue, f.NumberValue);
                else if (f.Number == 2 && f.Type == 2) key = Utf8.DecodeReplace(f.Bytes);
            }
        }
        catch (FormatException) { }
        return new(page, key);
    }

    public static LegionDataInfo ParseLegionDataWrapper(byte[] body)
    {
        byte[] inner = [];
        try
        {
            foreach (var f in Wire.Walk(body))
                if (f.Number == 1 && f.Type == 2) inner = f.Bytes;
        }
        catch (FormatException) { }
        return ParseLegionData(inner);
    }

    public static LegionDataInfo ParseLegionData(byte[] body)
    {
        long id = 0, icon = 0, level = 1, memberCount = 0, minLv = 1, examineType = 1, manifesto = 0;
        var name = "";
        var tags = new List<long>();
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                switch (f.Number)
                {
                    case 1 when f.Type == 0: id = unchecked((long)f.NumberValue); break;
                    case 2 when f.Type == 0: icon = unchecked((long)f.NumberValue); break;
                    case 3 when f.Type == 0: level = unchecked((long)f.NumberValue); break;
                    case 4 when f.Type == 2: name = Utf8.DecodeReplace(f.Bytes); break;
                    case 5 when f.Type == 2: tags.AddRange(Wire.Unpack(f.Bytes).Select(v => unchecked((long)v))); break;
                    case 5 when f.Type == 0: tags.Add(unchecked((long)f.NumberValue)); break;
                    case 6 when f.Type == 0: memberCount = unchecked((long)f.NumberValue); break;
                    case 7 when f.Type == 0: minLv = unchecked((long)f.NumberValue); break;
                    case 8 when f.Type == 0: examineType = unchecked((long)f.NumberValue); break;
                    case 9 when f.Type == 0: manifesto = unchecked((long)f.NumberValue); break;
                }
            }
        }
        catch (FormatException) { }
        return new(id, icon, level, name, tags.ToArray(), memberCount, minLv, examineType, manifesto);
    }

    public static LegionExamineReq ParseLegionExamine(byte[] body)
    {
        var f = ParsePairs(body);
        return new((long)Number(f, 1), (int)Number(f, 2));
    }

    public static LegionUpdateMemberReq ParseLegionUpdateMember(byte[] body)
    {
        var f = ParsePairs(body);
        return new((long)Number(f, 1), (int)Number(f, 2));
    }

    public static byte[] BuildLegionData(LegionDataInfo info)
    {
        var parts = new List<byte[]>();
        if (info.Id != 0) parts.Add(Vi(1, info.Id));
        if (info.IconId != 0) parts.Add(Vi(2, info.IconId));
        if (info.Level != 0) parts.Add(Vi(3, info.Level));
        if (info.Name.Length > 0) parts.Add(Wire.Ld(4, Utf8.Encode(info.Name)));
        if (info.TagIds.Length > 0) parts.Add(Wire.Ld(5, Wire.Pack(info.TagIds.Select(t => (ulong)t))));
        if (info.MemberCount != 0) parts.Add(Vi(6, info.MemberCount));
        if (info.MinActorLevel != 0) parts.Add(Vi(7, info.MinActorLevel));
        if (info.ExamineType != 0) parts.Add(Vi(8, info.ExamineType));
        if (info.ManifestoId != 0) parts.Add(Vi(9, info.ManifestoId));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=73 Lg_Clt_LegionListData</c>。</summary>
    public static byte[] BuildMid73LegionList(IReadOnlyList<LegionDataInfo> list, int total)
    {
        var parts = new List<byte[]>(list.Count + 1);
        foreach (var item in list)
            parts.Add(Wire.Ld(1, BuildLegionData(item)));
        if (total != 0) parts.Add(Vi(2, total));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=82 Lg_Clt_LegionBase</c>。</summary>
    public static byte[] BuildMid82LegionBase(
        long id, string name, long level, long createTime, long iconId,
        long[] tagIds, long minActorLevel, long examineType, long manifestoId,
        long commanderId, long battleSignStatus)
    {
        var parts = new List<byte[]>();
        if (id != 0) parts.Add(Vi(2, id));
        if (name.Length > 0) parts.Add(Wire.Ld(3, Utf8.Encode(name)));
        if (level != 0) parts.Add(Vi(4, level));
        if (createTime != 0) parts.Add(Vi(5, createTime));
        if (iconId != 0) parts.Add(Vi(6, iconId));
        if (tagIds.Length > 0) parts.Add(Wire.Ld(7, Wire.Pack(tagIds.Select(t => (ulong)t))));
        if (minActorLevel != 0) parts.Add(Vi(8, minActorLevel));
        if (examineType != 0) parts.Add(Vi(9, examineType));
        if (manifestoId != 0) parts.Add(Vi(10, manifestoId));
        if (commanderId != 0) parts.Add(Vi(11, commanderId));
        if (battleSignStatus != 0) parts.Add(Vi(12, battleSignStatus));
        return Wire.Cat(parts);
    }

    private static byte[] BuildLegionActor(LegionActorInfo a)
    {
        var parts = new List<byte[]>();
        if (a.ActorId != 0) parts.Add(Vi(1, a.ActorId));
        if (a.Nickname.Length > 0) parts.Add(Wire.Ld(2, Utf8.Encode(a.Nickname)));
        if (a.Level != 0) parts.Add(Vi(3, a.Level));
        if (a.LastLogoutTime != 0) parts.Add(Vi(4, a.LastLogoutTime));
        if (a.WeekContribution != 0) parts.Add(Vi(5, a.WeekContribution));
        if (a.MonthContribution != 0) parts.Add(Vi(6, a.MonthContribution));
        if (a.Position != 0) parts.Add(Vi(7, a.Position));
        if (a.IsOnline != 0) parts.Add(Vi(8, a.IsOnline));
        if (a.IsDelete != 0) parts.Add(Vi(9, a.IsDelete));
        if (a.ExamineStatus != 0) parts.Add(Vi(10, a.ExamineStatus));
        if (a.LastLoginTime != 0) parts.Add(Vi(11, a.LastLoginTime));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=83 Lg_Clt_LegionMember</c>。</summary>
    public static byte[] BuildMid83LegionMember(bool isAll, IReadOnlyList<LegionActorInfo> members)
    {
        var parts = new List<byte[]>(members.Count + 1);
        if (isAll) parts.Add(Vi(1, 1));
        foreach (var m in members) parts.Add(Wire.Ld(2, BuildLegionActor(m)));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=84 Lg_Clt_LegionLog</c>。</summary>
    public static byte[] BuildMid84LegionLog(bool isAll, IReadOnlyList<LegionLogInfo> logs)
    {
        var parts = new List<byte[]>(logs.Count + 1);
        if (isAll) parts.Add(Vi(1, 1));
        foreach (var l in logs)
        {
            var inner = new List<byte[]>(3);
            if (l.LogType != 0) inner.Add(Vi(1, l.LogType));
            if (l.Message.Length > 0) inner.Add(Wire.Ld(2, Utf8.Encode(l.Message)));
            if (l.Time != 0) inner.Add(Vi(3, l.Time));
            parts.Add(Wire.Ld(2, Wire.Cat(inner)));
        }
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=85 Lg_Clt_LegionApply</c>。</summary>
    public static byte[] BuildMid85LegionApply(bool isAll, IReadOnlyList<LegionActorInfo> applies)
    {
        var parts = new List<byte[]>(applies.Count + 1);
        if (isAll) parts.Add(Vi(1, 1));
        foreach (var a in applies) parts.Add(Wire.Ld(2, BuildLegionActor(a)));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=88 G_Clt_ActorLegion</c>。</summary>
    public static byte[] BuildMid88ActorLegion(bool isAll, IReadOnlyList<LegionApplyRecord> applies)
    {
        var parts = new List<byte[]>(applies.Count + 1);
        if (isAll) parts.Add(Vi(1, 1));
        foreach (var ap in applies)
        {
            var inner = new List<byte[]>(3);
            if (ap.LegionId != 0) inner.Add(Vi(1, ap.LegionId));
            if (ap.Status != 0) inner.Add(Vi(2, ap.Status));
            if (ap.OpTime != 0) inner.Add(Vi(3, ap.OpTime));
            parts.Add(Wire.Ld(2, Wire.Cat(inner)));
        }
        return Wire.Cat(parts);
    }

    // ===================== 军团 PVE（mid=161..163, 170, 171） =====================

    public sealed record LegionPveTeamReq(long Commander, long[] UnitIds, long ChessMan);
    public sealed record LegionPveStartReq(long MapId, LegionPveTeamReq[] Teams);
    public sealed record LegionPveHpEntry(long Id, float Hp);
    public sealed record LegionPveEndReq(int EndType, LegionPveHpEntry[] CharactersHp, LegionPveHpEntry[] VehiclesHp);
    public sealed record LegionPveResurrectReq(bool IsInBattle, long CharacterId, long VehicleId);
    public sealed record LegionPveBattleDataReq(LegionPveHpEntry[] CharactersHp, LegionPveHpEntry[] VehiclesHp, byte[] Datas);

    public sealed record LegionPveTeamSnapshot(
        long Commander,
        long[] UnitIds,
        LegionPveHpEntry[] Characters,
        LegionPveHpEntry[] Vehicles);

    public sealed record ActorLegionPveData(
        long Season,
        long ManualMapId,
        LegionPveTeamSnapshot[] ManualTeams,
        byte[] ManualBattleData,
        long ResurrectionCount,
        long ResurrectionSeasonCount,
        long ManualTime,
        long AiMapId,
        LegionPveTeamSnapshot[] AiTeams,
        long AiStartTime,
        long AiEndTime,
        long[] MapRecords,
        long MilitaryScore,
        long MilitaryLevel,
        long[] UsedCharacters,
        long[] UsedVehicles,
        LegionPveHpEntry[] CharactersHp,
        LegionPveHpEntry[] VehiclesHp,
        long UpdateFlag);

    private static byte[] FloatField(int fieldNum, float value)
    {
        var buf = new byte[4];
        BinaryPrimitives.WriteSingleLittleEndian(buf, value);
        return Wire.Cat(Wire.Varint((ulong)((fieldNum << 3) | 5)), buf);
    }

    private static byte[] DoubleField(int fieldNum, double value)
    {
        var buf = new byte[8];
        BinaryPrimitives.WriteDoubleLittleEndian(buf, value);
        return Wire.Cat(Wire.Varint((ulong)((fieldNum << 3) | 1)), buf);
    }

    private static LegionPveHpEntry ParsePveHp(byte[] raw)
    {
        long id = 0;
        var hp = 0f;
        foreach (var f in Wire.Walk(raw))
        {
            if (f.Number == 1 && f.Type == 0) id = unchecked((long)f.NumberValue);
            else if (f.Number == 2 && f.Type == 5 && f.Bytes.Length == 4)
                hp = BinaryPrimitives.ReadSingleLittleEndian(f.Bytes);
        }
        return new(id, hp);
    }

    private static byte[] BuildPveHp(LegionPveHpEntry hp)
    {
        var parts = new List<byte[]>(2);
        if (hp.Id != 0) parts.Add(Vi(1, hp.Id));
        if (hp.Hp != 0f) parts.Add(FloatField(2, hp.Hp));
        return Wire.Cat(parts);
    }

    public static LegionPveStartReq ParseLegionPveStart(byte[] body)
    {
        long mapId = 0;
        var teams = new List<LegionPveTeamReq>();
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                if (f.Number == 1 && f.Type == 0) mapId = unchecked((long)f.NumberValue);
                else if (f.Number == 2 && f.Type == 2)
                {
                    long cmd = 0, chess = 0;
                    var units = new List<long>();
                    foreach (var tf in Wire.Walk(f.Bytes))
                    {
                        if (tf.Number == 1 && tf.Type == 0) cmd = unchecked((long)tf.NumberValue);
                        else if (tf.Number == 2 && tf.Type == 2) units.AddRange(Wire.Unpack(tf.Bytes).Select(v => unchecked((long)v)));
                        else if (tf.Number == 2 && tf.Type == 0) units.Add(unchecked((long)tf.NumberValue));
                        else if (tf.Number == 3 && tf.Type == 0) chess = unchecked((long)tf.NumberValue);
                    }
                    teams.Add(new(cmd, units.ToArray(), chess));
                }
            }
        }
        catch (FormatException) { }
        return new(mapId, teams.ToArray());
    }

    public static LegionPveEndReq ParseLegionPveEnd(byte[] body)
    {
        var endType = 0;
        var charsHp = new List<LegionPveHpEntry>();
        var vehHp = new List<LegionPveHpEntry>();
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                if (f.Number == 1 && f.Type == 0) endType = unchecked((int)f.NumberValue);
                else if (f.Number == 2 && f.Type == 2) charsHp.Add(ParsePveHp(f.Bytes));
                else if (f.Number == 3 && f.Type == 2) vehHp.Add(ParsePveHp(f.Bytes));
            }
        }
        catch (FormatException) { }
        return new(endType, charsHp.ToArray(), vehHp.ToArray());
    }

    public static LegionPveResurrectReq ParseLegionPveResurrect(byte[] body)
    {
        var f = ParsePairs(body);
        return new(Number(f, 1) != 0, (long)Number(f, 2), (long)Number(f, 3));
    }

    public static LegionPveBattleDataReq ParseLegionPveBattleData(byte[] body)
    {
        var charsHp = new List<LegionPveHpEntry>();
        var vehHp = new List<LegionPveHpEntry>();
        byte[] datas = [];
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                if (f.Number == 1 && f.Type == 2) charsHp.Add(ParsePveHp(f.Bytes));
                else if (f.Number == 2 && f.Type == 2) vehHp.Add(ParsePveHp(f.Bytes));
                else if (f.Number == 3 && f.Type == 2) datas = f.Bytes;
            }
        }
        catch (FormatException) { }
        return new(charsHp.ToArray(), vehHp.ToArray(), datas);
    }

    /// <summary><c>mid=171 G_Clt_ActorLegionPve</c>。</summary>
    public static byte[] BuildMid171ActorLegionPve(ActorLegionPveData pve)
    {
        static byte[] BuildTeamSnap(LegionPveTeamSnapshot t)
        {
            var p = new List<byte[]>();
            if (t.Commander != 0) p.Add(Vi(1, t.Commander));
            if (t.UnitIds.Length > 0) p.Add(Wire.Ld(2, Wire.Pack(t.UnitIds.Select(x => (ulong)x))));
            foreach (var c in t.Characters) p.Add(Wire.Ld(3, BuildPveHp(c)));
            foreach (var v in t.Vehicles) p.Add(Wire.Ld(4, BuildPveHp(v)));
            return Wire.Cat(p);
        }

        var parts = new List<byte[]>();
        if (pve.Season != 0) parts.Add(Vi(1, pve.Season));
        if (pve.ManualMapId != 0) parts.Add(Vi(2, pve.ManualMapId));
        foreach (var t in pve.ManualTeams) parts.Add(Wire.Ld(3, BuildTeamSnap(t)));
        if (pve.ManualBattleData.Length > 0) parts.Add(Wire.Ld(4, pve.ManualBattleData));
        if (pve.ResurrectionCount != 0) parts.Add(Vi(5, pve.ResurrectionCount));
        if (pve.ResurrectionSeasonCount != 0) parts.Add(Vi(6, pve.ResurrectionSeasonCount));
        if (pve.ManualTime != 0) parts.Add(Vi(7, pve.ManualTime));
        if (pve.AiMapId != 0) parts.Add(Vi(8, pve.AiMapId));
        foreach (var t in pve.AiTeams) parts.Add(Wire.Ld(9, BuildTeamSnap(t)));
        if (pve.AiStartTime != 0) parts.Add(Vi(10, pve.AiStartTime));
        if (pve.AiEndTime != 0) parts.Add(Vi(11, pve.AiEndTime));
        if (pve.MapRecords.Length > 0) parts.Add(Wire.Ld(12, Wire.Pack(pve.MapRecords.Select(x => (ulong)x))));
        if (pve.MilitaryScore != 0) parts.Add(Vi(13, pve.MilitaryScore));
        if (pve.MilitaryLevel != 0) parts.Add(Vi(14, pve.MilitaryLevel));
        if (pve.UsedCharacters.Length > 0) parts.Add(Wire.Ld(15, Wire.Pack(pve.UsedCharacters.Select(x => (ulong)x))));
        if (pve.UsedVehicles.Length > 0) parts.Add(Wire.Ld(16, Wire.Pack(pve.UsedVehicles.Select(x => (ulong)x))));
        foreach (var c in pve.CharactersHp) parts.Add(Wire.Ld(17, BuildPveHp(c)));
        foreach (var v in pve.VehiclesHp) parts.Add(Wire.Ld(18, BuildPveHp(v)));
        if (pve.UpdateFlag != 0) parts.Add(Vi(19, pve.UpdateFlag));
        return Wire.Cat(parts);
    }

    // ===================== 军团雇佣兵（mid=112..120, 125..127, 131..132） =====================

    public sealed record LegionPostHiringReq(int Count, int Level, long Cost, bool AutoApprove);
    public sealed record LegionMercenaryApproveReq(long ActorId, bool Accept);
    public sealed record LegionMercenaryPageReq(int Page, int SortType);

    public sealed record MercenaryHireItem(long LegionId, string Name, long Level, long MinLevel, long Total, long Current, long HireCost);
    public sealed record MercenarySignUpItem(long ActorId, string Name, long Level, long KillNum, long Cost, long Status);
    public sealed record MercenaryMemberItem(long ActorId, string Name, long Level, long Cost);

    public static LegionPostHiringReq ParseLegionPostHiring(byte[] body)
    {
        var f = ParsePairs(body);
        return new((int)Number(f, 1), (int)Number(f, 2), (long)Number(f, 3), Number(f, 4) != 0);
    }

    public static LegionMercenaryApproveReq ParseMercenaryApprove(byte[] body)
    {
        var f = ParsePairs(body);
        return new((long)Number(f, 1), Number(f, 2) != 0);
    }

    public static LegionMercenaryPageReq ParseMercenaryPage(byte[] body)
    {
        var f = ParsePairs(body);
        return new((int)Number(f, 1), (int)Number(f, 2));
    }

    /// <summary><c>mid=118 Lg_Clt_LegionMercenaryHireDatas</c>。</summary>
    public static byte[] BuildMid118MercenaryHireDatas(int sortType, IReadOnlyList<MercenaryHireItem> items)
    {
        var parts = new List<byte[]>();
        if (sortType != 0) parts.Add(Vi(1, sortType));
        foreach (var d in items)
        {
            var inner = new List<byte[]>();
            if (d.LegionId != 0) inner.Add(Vi(1, d.LegionId));
            if (d.Name.Length > 0) inner.Add(Wire.Ld(2, Utf8.Encode(d.Name)));
            if (d.Level != 0) inner.Add(Vi(3, d.Level));
            if (d.MinLevel != 0) inner.Add(Vi(4, d.MinLevel));
            if (d.Total != 0) inner.Add(Vi(5, d.Total));
            if (d.Current != 0) inner.Add(Vi(6, d.Current));
            if (d.HireCost != 0) inner.Add(Vi(7, d.HireCost));
            parts.Add(Wire.Ld(2, Wire.Cat(inner)));
        }
        return Wire.Cat(parts);
    }

    private static byte[] BuildMercenarySignUpData(MercenarySignUpItem d)
    {
        var inner = new List<byte[]>();
        if (d.ActorId != 0) inner.Add(Vi(1, d.ActorId));
        if (d.Name.Length > 0) inner.Add(Wire.Ld(2, Utf8.Encode(d.Name)));
        if (d.Level != 0) inner.Add(Vi(3, d.Level));
        if (d.KillNum != 0) inner.Add(Vi(4, d.KillNum));
        if (d.Cost != 0) inner.Add(Vi(5, d.Cost));
        if (d.Status != 0) inner.Add(Vi(6, d.Status));
        return Wire.Cat(inner);
    }

    /// <summary><c>mid=120 Lg_Clt_LegionMercenarySignUpDatas</c>。</summary>
    public static byte[] BuildMid120MercenarySignUpDatas(int sortType, IReadOnlyList<MercenarySignUpItem> items)
    {
        var parts = new List<byte[]>();
        if (sortType != 0) parts.Add(Vi(1, sortType));
        foreach (var d in items) parts.Add(Wire.Ld(2, BuildMercenarySignUpData(d)));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=126 Lg_Clt_LegionMercenarySearch</c>。</summary>
    public static byte[] BuildMid126MercenarySearch(MercenarySignUpItem? item) =>
        item is not null ? Wire.Ld(1, BuildMercenarySignUpData(item)) : [];

    /// <summary><c>mid=127 Lg_Clt_LegionMercenaryActor</c>。</summary>
    public static byte[] BuildMid127MercenaryActor(long signUpCost, long signUpStatus, long hireLegionId, long hireLegionLevel, long hireLegionIcon, string hireLegionName)
    {
        var parts = new List<byte[]>();
        if (signUpCost != 0) parts.Add(Vi(1, signUpCost));
        if (signUpStatus != 0) parts.Add(Vi(2, signUpStatus));
        if (hireLegionId != 0) parts.Add(Vi(3, hireLegionId));
        if (hireLegionLevel != 0) parts.Add(Vi(4, hireLegionLevel));
        if (hireLegionIcon != 0) parts.Add(Vi(5, hireLegionIcon));
        if (hireLegionName.Length > 0) parts.Add(Wire.Ld(6, Utf8.Encode(hireLegionName)));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=132 Lg_Clt_LegionMercenaryDatas</c>。</summary>
    public static byte[] BuildMid132MercenaryDatas(long hireCost, long total, IReadOnlyList<MercenaryMemberItem> mercenaries, IReadOnlyList<MercenaryMemberItem> applies)
    {
        static byte[] BuildMember(MercenaryMemberItem m)
        {
            var inner = new List<byte[]>(4);
            if (m.ActorId != 0) inner.Add(Vi(1, m.ActorId));
            if (m.Name.Length > 0) inner.Add(Wire.Ld(2, Utf8.Encode(m.Name)));
            if (m.Level != 0) inner.Add(Vi(3, m.Level));
            if (m.Cost != 0) inner.Add(Vi(4, m.Cost));
            return Wire.Cat(inner);
        }

        var parts = new List<byte[]>();
        if (hireCost != 0) parts.Add(Vi(1, hireCost));
        if (total != 0) parts.Add(Vi(2, total));
        foreach (var m in mercenaries) parts.Add(Wire.Ld(3, BuildMember(m)));
        foreach (var a in applies) parts.Add(Wire.Ld(4, BuildMember(a)));
        return Wire.Cat(parts);
    }

    // ===================== 军团战沙盘（mid=89, 92, 94..95, 99..111, 121..124, 129, 133..134, 137..139） =====================

    public sealed record LegionBattleCommandReq(int Command, int Nx, int Nz, long TargetActorId);
    public sealed record LegionBattleCaptainOrderReq(int X, int Z, int OrderType);
    public sealed record LegionBattleSelectTeamReq(long ActorId, bool IsSelect);

    public sealed record LbTeamInfo(string Name, long Commander, long[] Units);
    public sealed record LbMemberInfo(
        long ActorId, long HeadIcon, string Name, long Level,
        LbTeamInfo[] Teams, (long Id, long Level)[] Characters,
        long HpMax, long Attack, long Defence, long MoveTime, long TeamStatus, long Position);
    public sealed record LbLegionInfo(long Id, string Name, long Icon, LbMemberInfo[] Members, LbMemberInfo[] Mercenaries);
    public sealed record LbBuildingInfo(long Index, long Id, long Nx, long Nz, long[] Actors);
    public sealed record LbActorInfo(
        long Id, long Hunger, long HpMax, long HpCurrent, long Attack, double Speed,
        long Command, double Wx, double Wz, long[] PathX, long[] PathZ, long ReliveTime,
        long Defence, long Status, long BaseAttack, long BaseDefence);
    public sealed record LbActorUpdateInfo(long Id, long Attack, long Hp, long HpMax, long Hunger, float HpRecover, long Defence);
    public sealed record LbLogInfo(
        long BattlefieldId, long StartTime,
        long IdA, string NameA, long IconA, long ScoreA, long ScoreTimeA,
        long IdB, string NameB, long IconB, long ScoreB, long ScoreTimeB,
        long WinCamp);
    public sealed record LbCombatRecordInfo(
        long Attack, long Defence, float Result, long[] AttackIds, long[] DefenceIds,
        long X, long Z, long AttackCamp, long DefenceCamp,
        bool IsAttackLiving, bool IsDefenceLiving, bool IsAttackEscape, bool IsDefenceEscape, long Time);
    public sealed record LbEndActorInfo(long Id, long Score, long Dead, long Kill, long ScoreTime, bool IsValid);

    public static LegionBattleCommandReq ParseLegionBattleCommand(byte[] body)
    {
        var f = ParsePairs(body);
        return new((int)Number(f, 1), (int)Number(f, 2), (int)Number(f, 3), (long)Number(f, 4));
    }

    public static LegionBattleCaptainOrderReq ParseLegionBattleCaptainOrder(byte[] body)
    {
        var f = ParsePairs(body);
        return new((int)Number(f, 1), (int)Number(f, 2), (int)Number(f, 3));
    }

    public static LegionBattleSelectTeamReq ParseLegionBattleSelectTeam(byte[] body)
    {
        var f = ParsePairs(body);
        return new((long)Number(f, 1), Number(f, 2) != 0);
    }

    private static byte[] BuildLbMember(LbMemberInfo m)
    {
        var parts = new List<byte[]>();
        if (m.ActorId != 0) parts.Add(Vi(1, m.ActorId));
        if (m.HeadIcon != 0) parts.Add(Vi(2, m.HeadIcon));
        if (m.Name.Length > 0) parts.Add(Wire.Ld(3, Utf8.Encode(m.Name)));
        if (m.Level != 0) parts.Add(Vi(4, m.Level));
        foreach (var t in m.Teams)
        {
            var tp = new List<byte[]>();
            if (t.Name.Length > 0) tp.Add(Wire.Ld(1, Utf8.Encode(t.Name)));
            if (t.Commander != 0) tp.Add(Vi(2, t.Commander));
            if (t.Units.Length > 0) tp.Add(Wire.Ld(3, Wire.Pack(t.Units.Select(u => (ulong)u))));
            parts.Add(Wire.Ld(5, Wire.Cat(tp)));
        }
        foreach (var (cid, clv) in m.Characters)
        {
            var cp = new List<byte[]>(2);
            if (cid != 0) cp.Add(Vi(1, cid));
            if (clv != 0) cp.Add(Vi(2, clv));
            parts.Add(Wire.Ld(6, Wire.Cat(cp)));
        }
        if (m.HpMax != 0) parts.Add(Vi(7, m.HpMax));
        if (m.Attack != 0) parts.Add(Vi(8, m.Attack));
        if (m.Defence != 0) parts.Add(Vi(9, m.Defence));
        if (m.MoveTime != 0) parts.Add(Vi(10, m.MoveTime));
        if (m.TeamStatus != 0) parts.Add(Vi(11, m.TeamStatus));
        if (m.Position != 0) parts.Add(Vi(12, m.Position));
        return Wire.Cat(parts);
    }

    private static byte[] BuildLbLegion(LbLegionInfo l)
    {
        var parts = new List<byte[]>();
        if (l.Id != 0) parts.Add(Vi(1, l.Id));
        if (l.Name.Length > 0) parts.Add(Wire.Ld(2, Utf8.Encode(l.Name)));
        if (l.Icon != 0) parts.Add(Vi(3, l.Icon));
        foreach (var m in l.Members) parts.Add(Wire.Ld(4, BuildLbMember(m)));
        foreach (var m in l.Mercenaries) parts.Add(Wire.Ld(5, BuildLbMember(m)));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=94 B_Clt_LegionBattlefieldInfo</c>。</summary>
    public static byte[] BuildMid94BattlefieldInfo(long scoreA, long scoreB)
    {
        var parts = new List<byte[]>(2);
        if (scoreA != 0) parts.Add(Vi(2, scoreA));
        if (scoreB != 0) parts.Add(Vi(3, scoreB));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=95 B_Clt_LegionBattlefield</c>。</summary>
    public static byte[] BuildMid95Battlefield(long mapId, long startTime, LbLegionInfo legionA, LbLegionInfo legionB, long timeLength)
    {
        var parts = new List<byte[]>();
        if (mapId != 0) parts.Add(Vi(1, mapId));
        if (startTime != 0) parts.Add(Vi(2, startTime));
        parts.Add(Wire.Ld(3, BuildLbLegion(legionA)));
        parts.Add(Wire.Ld(4, BuildLbLegion(legionB)));
        if (timeLength != 0) parts.Add(Vi(5, timeLength));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=101 B_Clt_LegionBattlefieldBuilding</c>。</summary>
    public static byte[] BuildMid101BattlefieldBuilding(IReadOnlyList<LbBuildingInfo> buildings)
    {
        var parts = new List<byte[]>(buildings.Count);
        foreach (var b in buildings)
        {
            var inner = new List<byte[]>();
            if (b.Index != 0) inner.Add(Vi(1, b.Index));
            if (b.Id != 0) inner.Add(Vi(2, b.Id));
            if (b.Nx != 0) inner.Add(Vi(3, b.Nx));
            if (b.Nz != 0) inner.Add(Vi(4, b.Nz));
            if (b.Actors.Length > 0) inner.Add(Wire.Ld(5, Wire.Pack(b.Actors.Select(a => (ulong)a))));
            parts.Add(Wire.Ld(1, Wire.Cat(inner)));
        }
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=102 B_Clt_LegionBattlefieldActor</c>。</summary>
    public static byte[] BuildMid102BattlefieldActor(IReadOnlyList<LbActorInfo> actors)
    {
        var parts = new List<byte[]>(actors.Count);
        foreach (var a in actors)
        {
            var inner = new List<byte[]>();
            if (a.Id != 0) inner.Add(Vi(1, a.Id));
            if (a.Hunger != 0) inner.Add(Vi(2, a.Hunger));
            if (a.HpMax != 0) inner.Add(Vi(3, a.HpMax));
            if (a.HpCurrent != 0) inner.Add(Vi(4, a.HpCurrent));
            if (a.Attack != 0) inner.Add(Vi(5, a.Attack));
            if (a.Speed != 0.0) inner.Add(DoubleField(6, a.Speed));
            if (a.Command != 0) inner.Add(Vi(7, a.Command));
            if (a.Wx != 0.0) inner.Add(DoubleField(8, a.Wx));
            if (a.Wz != 0.0) inner.Add(DoubleField(9, a.Wz));
            if (a.PathX.Length > 0) inner.Add(Wire.Ld(10, Wire.Pack(a.PathX.Select(x => (ulong)x))));
            if (a.PathZ.Length > 0) inner.Add(Wire.Ld(11, Wire.Pack(a.PathZ.Select(z => (ulong)z))));
            if (a.ReliveTime != 0) inner.Add(Vi(12, a.ReliveTime));
            if (a.Defence != 0) inner.Add(Vi(13, a.Defence));
            if (a.Status != 0) inner.Add(Vi(14, a.Status));
            if (a.BaseAttack != 0) inner.Add(Vi(15, a.BaseAttack));
            if (a.BaseDefence != 0) inner.Add(Vi(16, a.BaseDefence));
            parts.Add(Wire.Ld(1, Wire.Cat(inner)));
        }
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=103 B_Clt_LegionBattlefieldActorUpdate</c>。</summary>
    public static byte[] BuildMid103BattlefieldActorUpdate(IReadOnlyList<LbActorUpdateInfo> updates)
    {
        var parts = new List<byte[]>(updates.Count);
        foreach (var u in updates)
        {
            var inner = new List<byte[]>();
            if (u.Id != 0) inner.Add(Vi(1, u.Id));
            if (u.Attack != 0) inner.Add(Vi(2, u.Attack));
            if (u.Hp != 0) inner.Add(Vi(3, u.Hp));
            if (u.HpMax != 0) inner.Add(Vi(4, u.HpMax));
            if (u.Hunger != 0) inner.Add(Vi(5, u.Hunger));
            if (u.HpRecover != 0f) inner.Add(FloatField(6, u.HpRecover));
            if (u.Defence != 0) inner.Add(Vi(7, u.Defence));
            parts.Add(Wire.Ld(1, Wire.Cat(inner)));
        }
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=104 B_Clt_LegionBattlefieldActorCommand</c>。</summary>
    public static byte[] BuildMid104BattlefieldActorCommand(long id, int command, double wx, double wz, long[] pathX, long[] pathZ, long reliveTime = 0)
    {
        var parts = new List<byte[]>();
        if (id != 0) parts.Add(Vi(1, id));
        if (command != 0) parts.Add(Vi(2, command));
        if (wx != 0.0) parts.Add(DoubleField(3, wx));
        if (wz != 0.0) parts.Add(DoubleField(4, wz));
        if (pathX.Length > 0) parts.Add(Wire.Ld(5, Wire.Pack(pathX.Select(x => (ulong)x))));
        if (pathZ.Length > 0) parts.Add(Wire.Ld(6, Wire.Pack(pathZ.Select(z => (ulong)z))));
        if (reliveTime != 0) parts.Add(Vi(7, reliveTime));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=105 B_Clt_LegionBattlefieldCombatStart</c>。</summary>
    public static byte[] BuildMid105CombatStart(long combatId, long timePass, long[] attackIds, long[] defenceIds, int bx, int bz)
    {
        var parts = new List<byte[]>();
        if (combatId != 0) parts.Add(Vi(1, combatId));
        if (timePass != 0) parts.Add(Vi(2, timePass));
        if (attackIds.Length > 0) parts.Add(Wire.Ld(3, Wire.Pack(attackIds.Select(x => (ulong)x))));
        if (defenceIds.Length > 0) parts.Add(Wire.Ld(4, Wire.Pack(defenceIds.Select(x => (ulong)x))));
        if (bx != 0) parts.Add(Vi(5, bx));
        if (bz != 0) parts.Add(Vi(6, bz));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=106 B_Clt_LegionBattlefieldCombatEnd</c>。</summary>
    public static byte[] BuildMid106CombatEnd(long combatId, LbCombatRecordInfo rec, bool isCancel = false)
    {
        var parts = new List<byte[]>();
        if (combatId != 0) parts.Add(Vi(1, combatId));
        if (rec.Attack != 0) parts.Add(Vi(2, rec.Attack));
        if (rec.Defence != 0) parts.Add(Vi(3, rec.Defence));
        if (rec.Result != 0f) parts.Add(FloatField(4, rec.Result));
        if (rec.AttackIds.Length > 0) parts.Add(Wire.Ld(5, Wire.Pack(rec.AttackIds.Select(x => (ulong)x))));
        if (rec.DefenceIds.Length > 0) parts.Add(Wire.Ld(6, Wire.Pack(rec.DefenceIds.Select(x => (ulong)x))));
        if (rec.X != 0) parts.Add(Vi(7, rec.X));
        if (rec.Z != 0) parts.Add(Vi(8, rec.Z));
        if (rec.AttackCamp != 0) parts.Add(Vi(9, rec.AttackCamp));
        if (rec.DefenceCamp != 0) parts.Add(Vi(10, rec.DefenceCamp));
        if (rec.IsAttackLiving) parts.Add(Vi(11, 1));
        if (rec.IsDefenceLiving) parts.Add(Vi(12, 1));
        if (rec.Time != 0) parts.Add(Vi(14, rec.Time));
        if (rec.IsAttackEscape) parts.Add(Vi(15, 1));
        if (rec.IsDefenceEscape) parts.Add(Vi(16, 1));
        if (isCancel) parts.Add(Vi(17, 1));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=108 B_Clt_LegionBattleCaptainOrder</c>。</summary>
    public static byte[] BuildMid108CaptainOrder(int x, int z, int camp, int orderType)
    {
        var parts = new List<byte[]>(4);
        if (x != 0) parts.Add(Vi(1, x));
        if (z != 0) parts.Add(Vi(2, z));
        if (camp != 0) parts.Add(Vi(3, camp));
        if (orderType != 0) parts.Add(Vi(4, orderType));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=109 B_Clt_LegionBattlefieldBuildingUpdate</c>。</summary>
    public static byte[] BuildMid109BuildingUpdate(long index, int camp, long defenceCount, long totalCount, long[] actorIds)
    {
        var parts = new List<byte[]>();
        if (index != 0) parts.Add(Vi(1, index));
        if (camp != 0) parts.Add(Vi(2, camp));
        if (defenceCount != 0) parts.Add(Vi(3, defenceCount));
        if (totalCount != 0) parts.Add(Vi(4, totalCount));
        if (actorIds.Length > 0) parts.Add(Wire.Ld(5, Wire.Pack(actorIds.Select(x => (ulong)x))));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=111 B_Clt_LegionBattleLog</c>。</summary>
    public static byte[] BuildMid111BattleLog(IReadOnlyList<LbLogInfo> logs)
    {
        var parts = new List<byte[]>(logs.Count);
        foreach (var l in logs)
        {
            var inner = new List<byte[]>();
            if (l.BattlefieldId != 0) inner.Add(Vi(1, l.BattlefieldId));
            if (l.StartTime != 0) inner.Add(Vi(2, l.StartTime));
            if (l.IdA != 0) inner.Add(Vi(3, l.IdA));
            if (l.NameA.Length > 0) inner.Add(Wire.Ld(4, Utf8.Encode(l.NameA)));
            if (l.IconA != 0) inner.Add(Vi(5, l.IconA));
            if (l.ScoreA != 0) inner.Add(Vi(6, l.ScoreA));
            if (l.ScoreTimeA != 0) inner.Add(Vi(7, l.ScoreTimeA));
            if (l.IdB != 0) inner.Add(Vi(8, l.IdB));
            if (l.NameB.Length > 0) inner.Add(Wire.Ld(9, Utf8.Encode(l.NameB)));
            if (l.IconB != 0) inner.Add(Vi(10, l.IconB));
            if (l.ScoreB != 0) inner.Add(Vi(11, l.ScoreB));
            if (l.ScoreTimeB != 0) inner.Add(Vi(12, l.ScoreTimeB));
            if (l.WinCamp != 0) inner.Add(Vi(13, l.WinCamp));
            parts.Add(Wire.Ld(1, Wire.Cat(inner)));
        }
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=121 B_Clt_LegionBattleStatus</c>。</summary>
    public static byte[] BuildMid121BattleStatus(int status) => status != 0 ? Vi(1, status) : [];

    /// <summary><c>mid=124 B_Clt_GetLegionBattleTeams</c>。</summary>
    public static byte[] BuildMid124BattleTeams(long mapId, IReadOnlyList<LbMemberInfo> members, IReadOnlyList<LbMemberInfo> mercenaries, int camp)
    {
        var parts = new List<byte[]>();
        if (mapId != 0) parts.Add(Vi(1, mapId));
        foreach (var m in members) parts.Add(Wire.Ld(2, BuildLbMember(m)));
        foreach (var m in mercenaries) parts.Add(Wire.Ld(3, BuildLbMember(m)));
        if (camp != 0) parts.Add(Vi(4, camp));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=129 B_Clt_LegionBattleEnd</c>。</summary>
    public static byte[] BuildMid129BattleEnd(int winCamp, int prizeType, IReadOnlyList<LbEndActorInfo> legionA, IReadOnlyList<LbEndActorInfo> legionB)
    {
        static byte[] BuildEndActor(LbEndActorInfo a)
        {
            var p = new List<byte[]>();
            if (a.Id != 0) p.Add(Vi(1, a.Id));
            if (a.Score != 0) p.Add(Vi(2, a.Score));
            if (a.Dead != 0) p.Add(Vi(3, a.Dead));
            if (a.Kill != 0) p.Add(Vi(4, a.Kill));
            if (a.ScoreTime != 0) p.Add(Vi(5, a.ScoreTime));
            if (a.IsValid) p.Add(Vi(6, 1));
            return Wire.Cat(p);
        }

        var parts = new List<byte[]>();
        if (winCamp != 0) parts.Add(Vi(1, winCamp));
        if (prizeType != 0) parts.Add(Vi(2, prizeType));
        foreach (var a in legionA) parts.Add(Wire.Ld(3, BuildEndActor(a)));
        foreach (var b in legionB) parts.Add(Wire.Ld(4, BuildEndActor(b)));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=133 B_Clt_LegionBattlefieldHexes</c>。</summary>
    public static byte[] BuildMid133BattlefieldHexes(int[] xs, int[] zs, int[] camps)
    {
        var parts = new List<byte[]>(3);
        if (xs.Length > 0) parts.Add(Wire.Ld(1, Wire.Pack(xs.Select(v => unchecked((ulong)(long)v)))));
        if (zs.Length > 0) parts.Add(Wire.Ld(2, Wire.Pack(zs.Select(v => unchecked((ulong)(long)v)))));
        if (camps.Length > 0) parts.Add(Wire.Ld(3, Wire.Pack(camps.Select(v => unchecked((ulong)(long)v)))));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=134 B_Clt_LegionCombatRecords</c>。</summary>
    public static byte[] BuildMid134CombatRecords(IReadOnlyList<LbCombatRecordInfo> records)
    {
        var parts = new List<byte[]>(records.Count);
        foreach (var rec in records)
        {
            var inner = new List<byte[]>();
            if (rec.Attack != 0) inner.Add(Vi(1, rec.Attack));
            if (rec.Defence != 0) inner.Add(Vi(2, rec.Defence));
            if (rec.Result != 0f) inner.Add(FloatField(3, rec.Result));
            if (rec.AttackIds.Length > 0) inner.Add(Wire.Ld(4, Wire.Pack(rec.AttackIds.Select(x => (ulong)x))));
            if (rec.DefenceIds.Length > 0) inner.Add(Wire.Ld(5, Wire.Pack(rec.DefenceIds.Select(x => (ulong)x))));
            if (rec.X != 0) inner.Add(Vi(6, rec.X));
            if (rec.Z != 0) inner.Add(Vi(7, rec.Z));
            if (rec.AttackCamp != 0) inner.Add(Vi(8, rec.AttackCamp));
            if (rec.DefenceCamp != 0) inner.Add(Vi(9, rec.DefenceCamp));
            if (rec.IsAttackLiving) inner.Add(Vi(10, 1));
            if (rec.IsDefenceLiving) inner.Add(Vi(11, 1));
            if (rec.IsAttackEscape) inner.Add(Vi(12, 1));
            if (rec.IsDefenceEscape) inner.Add(Vi(13, 1));
            if (rec.Time != 0) inner.Add(Vi(14, rec.Time));
            parts.Add(Wire.Ld(1, Wire.Cat(inner)));
        }
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=139 B_Clt_LegionBattlefieldBuildingScore</c>。</summary>
    public static byte[] BuildMid139BuildingScore(int camp, int x, int z, long score)
    {
        var parts = new List<byte[]>(4);
        if (camp != 0) parts.Add(Vi(1, camp));
        if (x != 0) parts.Add(Vi(2, x));
        if (z != 0) parts.Add(Vi(3, z));
        if (score != 0) parts.Add(Vi(4, score));
        return Wire.Cat(parts);
    }
}
