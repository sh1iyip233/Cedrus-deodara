using System.Globalization;
using NldServer.Json;
using NldServer.Net;

namespace NldServer.Proto;

public static partial class Messages
{
    /// <summary>mid=147 的一条活动记录。</summary>
    public sealed record ActorActivityInfo(
        long Id,
        long StartTime,
        long EndTime,
        long Status,
        long Sign,
        long RewardIndex,
        bool HasSign = false,
        long SignDay = 0,
        long LoginDay = 0,
        bool HasTask = false);

    /// <summary>mid=194 活动排行榜单条记录。</summary>
    public sealed record ActivityRankEntry(
        long ActorId,
        string Nickname,
        long Score,
        long Rank,
        long HeadIcon,
        long Avatar,
        long Level);

    /// <summary>mid=196 的名片快照。</summary>
    public sealed record PlayerCardInfo(long Result, long ActorId, string Nickname, long Level, long HeadIcon,
        long Avatar, bool IsOnline, long BackgroundId, long MaxMainLevelId, long CollectedMedalCount,
        IReadOnlyList<long> MedalWall, byte[]? AssistVehicle = null, long CollectedVehicleCount = 0,
        long MedalGold = 0, long MedalSilver = 0, long MedalCopper = 0,
        long MaxStoryLevelId = 0, long CollectedCharacterCount = 0, long CollectedSkinCount = 0,
        long LastLogout = 0, long AbyssMedal = 0);

    /// <summary><c>NLDPB.MSG_FriendPointLog</c>：友情点收支流水条目。</summary>
    public sealed record FriendPointLogEntry(string PlayerName, string Source, long FriendPoint,
        long AcquiredAt, long RelatedActorId = 0, string RelatedPlayerName = "");

    private static byte[] Vi(int field, object? value) => Wire.Vi(field, J.UInt(value));
    private static byte[] Packed(object? value) => value is IEnumerable<object?> list ? Wire.Pack(list.Select(J.UInt)) : [];
    private static long[] Ids(OrderedMap map) => map.Keys.Select(k => long.Parse(k, CultureInfo.InvariantCulture)).ToArray();
    private static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);
    public static byte[] BuildCharMsg(long id, List<object?> record)
    {
        var rec = record.Concat(Enumerable.Repeat<object?>(0L, 9)).Take(9).ToArray();
        var parts = new List<byte[]> { Vi(1, id) };
        for (var i = 0; i < 6; i++) if (J.Truth(rec[i])) parts.Add(Vi(i + 2, rec[i]));
        if (J.Truth(rec[6])) parts.Add(Wire.Ld(8, Packed(rec[6])));
        if (J.Truth(rec[7])) parts.Add(Vi(9, rec[7]));
        if (J.Truth(rec[8])) parts.Add(Vi(10, rec[8]));
        return Wire.Ld(2, Wire.Cat(parts));
    }
    public static byte[] BuildMid13(OrderedMap chars, byte[]? vehicles = null, int isAll = 1, long[]? only = null) =>
        BuildMid13(chars, vehicles is { Length: > 0 } ? [vehicles] : Array.Empty<byte[]>(), isAll, only);

    public static byte[] BuildMid13(OrderedMap chars, IReadOnlyList<byte[]> vehicles, int isAll = 1, long[]? only = null)
    {
        var parts = new List<byte[]> { Vi(1, isAll) };
        var ids = only is { Length: > 0 } ? only.Order().ToArray() : Ids(chars).Order().ToArray();
        foreach (var id in ids) if (chars.ContainsKey(Key(id))) parts.Add(BuildCharMsg(id, chars.List(Key(id))));
        if (vehicles.Count > 0 && only is not { Length: > 0 })
            foreach (var v in vehicles)
                if (v is { Length: > 0 }) parts.Add(Wire.Ld(3, v));
        return Wire.Cat(parts);
    }
    public static byte[] BuildMid23(long source, long sourceId, long[] ids, long[] counts, long index = 0)
    {
        var parts = new List<byte[]> { Vi(1, source) };
        if (sourceId != 0) parts.Add(Vi(2, sourceId));
        if (ids.Length > 0) parts.Add(Wire.Ld(3, Wire.Pack(ids.Select(x => unchecked((ulong)x)))));
        if (counts.Length > 0) parts.Add(Wire.Ld(4, Wire.Pack(counts.Select(x => unchecked((ulong)x)))));
        if (index != 0) parts.Add(Vi(5, index));
        return Wire.Cat(parts);
    }
    public static byte[] BuildMid11(OrderedMap props, OrderedMap sprops, int isAll = 1)
    {
        var ids = Ids(props).Order().ToArray(); var sids = Ids(sprops).Order().ToArray();
        var parts = new List<byte[]> { Vi(1, isAll), Wire.Ld(2, Wire.Pack(ids.Select(x => (ulong)x))),
            Wire.Ld(3, Wire.Pack(ids.Select(id => J.UInt(props[Key(id)])))), Wire.Ld(4, Wire.Pack(sids.Select(x => (ulong)x))) };
        parts.AddRange(sids.Select(id => Wire.Ld(5, Utf8.Encode(J.Str(sprops[Key(id)])))));
        return Wire.Cat(parts);
    }
    /// <summary>构建仅更新指挥官等级(8)与当前经验(9)的增量 mid=11。</summary>
    public static byte[] BuildMid11ActorProgress(int level, long exp) =>
        BuildMid11(new OrderedMap { ["8"] = (long)level, ["9"] = exp }, new OrderedMap(), isAll: 0);
    public static byte[] BuildMid12(OrderedMap items, long[]? prefix = null) => BuildMid12(items, prefix, null);

    /// <summary>
    /// <c>G_Clt_ActorItem</c>：<c>MSG_ItemInfo</c> 为 <c>f1 id</c>/<c>f2 count</c>/<c>f3 expireTime</c>，
    /// 加装勋章时还需要 <c>f4 pos</c>（槽位 1..20）。
    /// <para>
    /// <paramref name="medalPos"/> 为 null 时字节与既有 oracle 完全一致（既有测试逐字节比对），
    /// 只有真正装备了勋章才会多出 <c>f4</c>。
    /// </para>
    /// </summary>
    public static byte[] BuildMid12(OrderedMap items, long[]? prefix, Func<long, long>? medalPos) =>
        BuildMid12(items, prefix, medalPos, null, isAll: 1, onlyIds: null);

    public static byte[] BuildMid12(
        OrderedMap items,
        long[]? prefix,
        Func<long, long>? medalPos,
        Func<long, long>? isCheck,
        int isAll = 1,
        long[]? onlyIds = null)
    {
        var parts = new List<byte[]>();
        if (isAll != 0) parts.Add(Vi(1, isAll));
        IEnumerable<long> order = onlyIds is not null
            ? onlyIds
            : (prefix ?? []).Concat(Ids(items).Where(id => prefix is null || !prefix.Contains(id)));
        foreach (var id in order)
        {
            if (!items.ContainsKey(Key(id))) continue;
            var rec = items.List(Key(id));
            var pos = medalPos?.Invoke(id) ?? 0;
            var chk = isCheck?.Invoke(id) ?? 0;
            parts.Add(Wire.Ld(2, Wire.Cat(
                Vi(1, id),
                Vi(2, rec[0]),
                J.Truth(rec[1]) ? Vi(3, rec[1]) : [],
                pos > 0 ? Vi(4, pos) : [],
                chk > 0 ? Vi(5, chk) : [])));
        }
        return Wire.Cat(parts);
    }

    /// <summary>结合存档的勋章槽位与物品红点状态构造 <c>mid=12</c>。</summary>
    public static byte[] BuildMid12ForState(OrderedMap data, int isAll = 1, long[]? onlyIds = null) =>
        BuildMid12(
            data.Map("items"),
            null,
            id => Domain.TaskState.MedalPos(data, id),
            id => Domain.PlayerProfileState.IsItemChecked(data, id),
            isAll,
            onlyIds);

    /// <summary>
    /// <c>G_Clt_ActorTask</c>（mid=16）。
    /// <para>
    /// <c>f1 isAll</c>；<c>f2 MSG_TaskInfo(id,status)</c>；<c>f3 MSG_TaskCount(id,count)</c>；
    /// <c>f4 MSG_TaskActivity(id,done)</c>。增量帧用 <c>isAll=0</c> 并只带变化项。
    /// </para>
    /// </summary>
    public static byte[] BuildMid16(bool isAll, IEnumerable<(long Id, long Status)> infos,
        IEnumerable<(long Id, long Count)> counts, IEnumerable<(long Id, bool Done)> activitys)
    {
        var parts = new List<byte[]> { Vi(1, isAll ? 1UL : 0UL) };
        foreach (var (id, status) in infos)
            parts.Add(Wire.Ld(2, Wire.Cat(Vi(1, id), Vi(2, status))));
        foreach (var (id, count) in counts)
            parts.Add(Wire.Ld(3, Wire.Cat(Vi(1, id), Vi(2, count))));
        foreach (var (id, done) in activitys)
            parts.Add(Wire.Ld(4, Wire.Cat(Vi(1, id), Vi(2, done ? 1UL : 0UL))));
        return Wire.Cat(parts);
    }

    /// <summary>
    /// <c>G_Clt_ActorActivity</c>（mid=147）。
    /// <para>
    /// <c>f1 isAll</c>；<c>f2 MSG_ActorActivity(id,startTime,endTime,status,sign,task{rewardIndex})</c>。
    /// 战令赛季与七日挑战都靠这帧下发时间窗与已领档位，所以续期时要重发。
    /// </para>
    /// </summary>
    public static byte[] BuildMid147(bool isAll, IEnumerable<Messages.ActorActivityInfo> activities)
    {
        var parts = new List<byte[]> { Vi(1, isAll ? 1UL : 0UL) };
        foreach (var a in activities)
        {
            var inner = new List<byte[]>
            {
                Vi(1, a.Id), Vi(2, a.StartTime), Vi(3, a.EndTime), Vi(4, a.Status)
            };
            if (a.HasSign)
            {
                inner.Add(Wire.Ld(5, Wire.Cat(
                    a.SignDay > 0 ? Vi(1, a.SignDay) : [],
                    a.LoginDay > 0 ? Vi(2, a.LoginDay) : [])));
            }
            else if (a.Sign != 0)
            {
                inner.Add(Wire.Ld(5, Vi(2, a.Sign)));
            }
            if (a.HasTask || a.RewardIndex > 0)
                inner.Add(Wire.Ld(6, a.RewardIndex > 0 ? Vi(1, a.RewardIndex) : []));
            parts.Add(Wire.Ld(2, Wire.Cat(inner)));
        }
        return Wire.Cat(parts);
    }

    /// <summary>
    /// <c>G_Clt_PlayerCard</c>（mid=196）：个人名片 + 勋章展示墙。
    /// 字段号与客户端 <c>NLDPB.G_Clt_PlayerCard</c> 对齐；只填有值的项，避免下发 0 覆盖客户端缓存。
    /// </summary>
    public static byte[] BuildMid196(Messages.PlayerCardInfo card)
    {
        var parts = new List<byte[]> { Vi(1, card.Result), Vi(2, card.ActorId) };
        if (card.Nickname.Length > 0) parts.Add(Wire.Ld(3, Utf8.Encode(card.Nickname)));
        if (card.HeadIcon != 0) parts.Add(Vi(4, card.HeadIcon));
        if (card.Level != 0) parts.Add(Vi(5, card.Level));
        if (card.MedalGold != 0) parts.Add(Vi(6, card.MedalGold));
        if (card.MedalSilver != 0) parts.Add(Vi(7, card.MedalSilver));
        if (card.MedalCopper != 0) parts.Add(Vi(8, card.MedalCopper));
        if (card.Avatar != 0) parts.Add(Vi(9, card.Avatar));
        parts.Add(Vi(10, card.IsOnline ? 1UL : 0UL));
        if (card.BackgroundId != 0) parts.Add(Vi(11, card.BackgroundId));
        if (card.AssistVehicle is { Length: > 0 }) parts.Add(Wire.Ld(12, card.AssistVehicle));
        if (card.MaxMainLevelId != 0) parts.Add(Vi(13, card.MaxMainLevelId));
        if (card.MaxStoryLevelId != 0) parts.Add(Vi(14, card.MaxStoryLevelId));
        if (card.CollectedCharacterCount != 0) parts.Add(Vi(15, card.CollectedCharacterCount));
        if (card.CollectedSkinCount != 0) parts.Add(Vi(16, card.CollectedSkinCount));
        if (card.CollectedVehicleCount != 0) parts.Add(Vi(17, card.CollectedVehicleCount));
        if (card.CollectedMedalCount != 0) parts.Add(Vi(18, card.CollectedMedalCount));
        if (card.MedalWall.Count > 0) parts.Add(Wire.Ld(19, Wire.Pack(card.MedalWall.Select(x => J.UInt(x)))));
        if (card.LastLogout != 0) parts.Add(Vi(20, card.LastLogout));
        if (card.AbyssMedal != 0) parts.Add(Vi(21, card.AbyssMedal));
        return Wire.Cat(parts);
    }

    /// <summary>
    /// 构造 <c>NLDPB.MSG_PvpDefenceData</c>：f1 characters(MSG_CharacterInfo)、f2 vehicle(MSG_VehicleInfo)、
    /// f3 player_skills、f4 commander、f5 unit_ids、f6 team_data。
    /// </summary>
    public static byte[] BuildPvpDefenceData(
        OrderedMap data,
        long commander,
        long[] unitIds,
        long[] playerSkills,
        byte[] teamData)
    {
        var parts = new List<byte[]>();
        var chars = data.Map("chars");
        var seenChars = new HashSet<long>();
        void AddChar(long cid)
        {
            if (cid <= 0 || cid >= 300000L || !seenChars.Add(cid)) return;
            var k = Key(cid);
            if (chars.ContainsKey(k))
            {
                var charWithField2 = BuildCharMsg(cid, chars.List(k));
                // BuildCharMsg wraps in field 2; unwrap inner payload and re-wrap under field 1 (MSG_PvpDefenceData.characters)
                var inner = Wire.Walk(charWithField2).First().Bytes;
                parts.Add(Wire.Ld(1, inner));
            }
        }
        AddChar(commander);
        foreach (var uid in unitIds)
        {
            if (uid <= 0) continue;
            if (uid >= 300000L)
            {
                var vRaw = Domain.PlayerState.FindVehicleRaw(data, uid);
                if (vRaw is { Length: > 0 }) parts.Add(Wire.Ld(2, vRaw));
            }
            else
            {
                AddChar(uid);
            }
        }
        if (playerSkills.Length > 0) parts.Add(Wire.Ld(3, Wire.Pack(playerSkills.Select(x => unchecked((ulong)x)))));
        if (commander != 0) parts.Add(Vi(4, commander));
        if (unitIds.Length > 0) parts.Add(Wire.Ld(5, Wire.Pack(unitIds.Select(x => unchecked((ulong)x)))));
        if (teamData.Length > 0) parts.Add(Wire.Ld(6, teamData));
        return Wire.Cat(parts);
    }

    /// <summary>构造 <c>NLDPB.MSG_PvpAtkData</c>：f1 commander、f2 unit_ids、f3 player_skills、f4 team_data。</summary>
    public static byte[] BuildPvpAtkData(long commander, long[] unitIds, long[] playerSkills, byte[] teamData)
    {
        var parts = new List<byte[]>();
        if (commander != 0) parts.Add(Vi(1, commander));
        if (unitIds.Length > 0) parts.Add(Wire.Ld(2, Wire.Pack(unitIds.Select(x => unchecked((ulong)x)))));
        if (playerSkills.Length > 0) parts.Add(Wire.Ld(3, Wire.Pack(playerSkills.Select(x => unchecked((ulong)x)))));
        if (teamData.Length > 0) parts.Add(Wire.Ld(4, teamData));
        return Wire.Cat(parts);
    }

    /// <summary>
    /// 构造或补全 <c>mid=51 G_Clt_ActorPvp</c>：保留基础字段（如 f2 season），按需替换/追加 <c>f1 datas</c> 与 <c>f15 atk_data</c>。
    /// </summary>
    public static byte[] BuildMid51ActorPvp(byte[]? baseBody, byte[]? defenceData, byte[]? atkData, long defaultSeason = 105)
    {
        var parts = new List<byte[]>();
        var hasSeason = false;
        if (baseBody is { Length: > 0 })
        {
            foreach (var f in Wire.Walk(baseBody))
            {
                if (f.Number == 1 && defenceData is not null) continue;
                if (f.Number == 15 && atkData is not null) continue;
                if (f.Number == 2) hasSeason = true;
                parts.Add(baseBody[f.Start..Math.Min(f.End, baseBody.Length)]);
            }
        }
        if (defenceData is { Length: > 0 }) parts.Add(Wire.Ld(1, defenceData));
        if (!hasSeason && defaultSeason > 0) parts.Add(Vi(2, defaultSeason));
        if (atkData is { Length: > 0 }) parts.Add(Wire.Ld(15, atkData));
        return Wire.Cat(parts);
    }

    /// <summary><c>G_Clt_ActorAvatar</c>（mid=185）：已解锁头像框列表。</summary>
    public static byte[] BuildMid185(IEnumerable<long> headIds, bool isAll = true)
    {
        var parts = new List<byte[]> { Vi(1, isAll ? 1UL : 0UL) };
        foreach (var id in headIds)
            parts.Add(Wire.Ld(2, Vi(1, id)));
        return Wire.Cat(parts);
    }

    /// <summary><c>G_Clt_UnlockHeadIDList</c>（mid=187）：已到解锁时间的限时头像框 id 列表（packed varints）。</summary>
    public static byte[] BuildMid187(IEnumerable<long> headIds)
    {
        var list = headIds as IReadOnlyCollection<long> ?? headIds.ToArray();
        return list.Count == 0 ? [] : Wire.Ld(1, Wire.Pack(list.Select(x => (ulong)x)));
    }

    /// <summary><c>G_Clt_ActorStorage</c>（mid=192）：客户端云存储 key-value 映射。</summary>
    public static byte[] BuildMid192(IEnumerable<KeyValuePair<string, object?>> entries)
    {
        var parts = new List<byte[]>();
        foreach (var (k, v) in entries)
        {
            var val = J.Str(v);
            parts.Add(Wire.Ld(1, Wire.Cat(Wire.Ld(1, Utf8.Encode(k)), Wire.Ld(2, Utf8.Encode(val)))));
        }
        return Wire.Cat(parts);
    }

    public static byte[] BuildMid15(OrderedMap logic, int isAll = 0, long[]? order = null)
    {
        var parts = new List<byte[]>(); if (isAll != 0) parts.Add(Vi(1, isAll));
        foreach (var id in (order ?? []).Concat(Ids(logic).Where(id => order is null || !order.Contains(id))))
        {
            if (!logic.ContainsKey(Key(id))) continue;
            parts.Add(Wire.Ld(2, Wire.Cat(id != 0 ? Vi(1, id) : [], J.Truth(logic[Key(id)]) ? Vi(2, logic[Key(id)]) : [])));
        }
        return Wire.Cat(parts);
    }
    /// <summary>
    /// MSG_LevelInfo（mid=18 的 f4 元素）。
    /// 可选字段 <paramref name="dayPassCount"/>（f7）、<paramref name="collectState"/>（f8）、
    /// <paramref name="sweepDayPassCount"/>（f9）为空或 0 时完全不写入，保持冻结 oracle 字节不变。
    /// </summary>
    private static byte[] BuildLevelInfo(long id, List<object?> record, long[]? collectState, long dayPassCount = 0, long sweepDayPassCount = 0)
    {
        var rec = record.Concat(Enumerable.Repeat<object?>(0L, 6)).Take(6).ToArray();
        var inner = new List<byte[]> { Vi(1, id), Vi(2, rec[0]) };
        if (J.Truth(rec[1])) inner.Add(Wire.Ld(3, Packed(rec[1])));
        if (J.Truth(rec[2])) inner.Add(Wire.Ld(4, Packed(rec[2])));
        if (J.Truth(rec[3])) inner.Add(Vi(5, rec[3]));
        if (J.Truth(rec[4])) inner.Add(Wire.Ld(6, new byte[checked((int)J.Int(rec[4]))]));
        var effectiveDayCount = dayPassCount > 0 ? dayPassCount : J.Int(rec[5]);
        if (effectiveDayCount > 0) inner.Add(Vi(7, effectiveDayCount));
        if (collectState is not null) inner.Add(Wire.Ld(8, Wire.Pack(collectState.Select(x => unchecked((ulong)x)))));
        if (sweepDayPassCount > 0) inner.Add(Vi(9, sweepDayPassCount));
        return Wire.Ld(4, Wire.Cat(inner));
    }
    /// <summary>MSG_GroupInfo（mid=18 的 f5 元素）：f1=章节组 id，f2=已领档位位掩码。</summary>
    public static byte[] BuildGroupInfo(long groupId, long rewardMask) => Wire.Ld(5, Wire.Cat(Vi(1, groupId), Vi(2, rewardMask)));
    /// <summary>MSG_ChapterCount（mid=18 的 f6 元素）：f1=章节 id，f2=当日通关次数，f3=周精力加成次数。</summary>
    public static byte[] BuildChapterCount(long chapterId, long dayCount, long weeklyEnergyCount)
    {
        var inner = new List<byte[]> { Vi(1, chapterId) };
        if (dayCount > 0) inner.Add(Vi(2, dayCount));
        if (weeklyEnergyCount > 0) inner.Add(Vi(3, weeklyEnergyCount));
        return Wire.Ld(6, Wire.Cat(inner));
    }
    /// <summary>
    /// <paramref name="collectState"/>：每关的星级收集奖励状态（f8）；<paramref name="groups"/>：章节已领档位（f5）；
    /// <paramref name="dayPassCount"/>/<paramref name="sweepDayPassCount"/>/<paramref name="chapterCounts"/>：每日/周次数（f7/f9/f6）。
    /// 全部缺省时字节与冻结 oracle 完全一致。
    /// </summary>
    public static byte[] BuildMid18(OrderedMap levels, int isAll = 1, long lastEnterId = 0, long lastEnterTime = 0, long f7 = 19, long f8 = 0,
        Func<long, long[]?>? collectState = null, IEnumerable<(long GroupId, long Mask)>? groups = null,
        Func<long, long>? dayPassCount = null, Func<long, long>? sweepDayPassCount = null,
        IEnumerable<(long ChapterId, long DayCount, long WeeklyEnergyCount)>? chapterCounts = null)
    {
        var parts = new List<byte[]> { Vi(1, isAll) };
        if (lastEnterId != 0) parts.Add(Vi(2, lastEnterId));
        if (lastEnterTime != 0) parts.Add(Vi(3, lastEnterTime));
        foreach (var id in Ids(levels).Order())
            parts.Add(BuildLevelInfo(id, levels.List(Key(id)), collectState?.Invoke(id), dayPassCount?.Invoke(id) ?? 0, sweepDayPassCount?.Invoke(id) ?? 0));
        if (groups is not null) foreach (var (groupId, mask) in groups) parts.Add(BuildGroupInfo(groupId, mask));
        if (chapterCounts is not null) foreach (var (cid, dc, wc) in chapterCounts) parts.Add(BuildChapterCount(cid, dc, wc));
        parts.Add(Vi(7, f7)); if (f8 != 0) parts.Add(Vi(8, f8));
        return Wire.Cat(parts);
    }
    /// <summary>领取星级奖励或通关/扫荡计数变更后的增量 mid=18（isAll=0）：只带状态变化的关卡与章节。</summary>
    public static byte[] BuildMid18Delta(OrderedMap levels, IEnumerable<long> levelIds, Func<long, long[]?>? collectState, IEnumerable<(long GroupId, long Mask)> groups,
        Func<long, long>? dayPassCount = null, Func<long, long>? sweepDayPassCount = null,
        IEnumerable<(long ChapterId, long DayCount, long WeeklyEnergyCount)>? chapterCounts = null)
    {
        var parts = new List<byte[]>();
        foreach (var id in levelIds)
            if (levels.Get(Key(id)) is List<object?> rec)
                parts.Add(BuildLevelInfo(id, rec, collectState?.Invoke(id), dayPassCount?.Invoke(id) ?? 0, sweepDayPassCount?.Invoke(id) ?? 0));
        foreach (var (groupId, mask) in groups) parts.Add(BuildGroupInfo(groupId, mask));
        if (chapterCounts is not null) foreach (var (cid, dc, wc) in chapterCounts) parts.Add(BuildChapterCount(cid, dc, wc));
        return Wire.Cat(parts);
    }
    /// <summary><c>mid=194 Mg_Clt_ActivityRankData</c>：活动排行榜数据。</summary>
    public static byte[] BuildMid194ActivityRankData(
        long activityId,
        IReadOnlyList<ActivityRankEntry> entries,
        long myScore,
        long myRank,
        long total)
    {
        var parts = new List<byte[]>();
        if (activityId != 0) parts.Add(Vi(1, activityId));
        foreach (var e in entries)
        {
            var inner = new List<byte[]>();
            if (e.ActorId != 0) inner.Add(Vi(1, e.ActorId));
            if (e.Nickname.Length > 0) inner.Add(Wire.Ld(2, Utf8.Encode(e.Nickname)));
            if (e.Score != 0) inner.Add(Vi(3, e.Score));
            if (e.Rank != 0) inner.Add(Vi(4, e.Rank));
            if (e.HeadIcon != 0) inner.Add(Vi(5, e.HeadIcon));
            if (e.Avatar != 0) inner.Add(Vi(6, e.Avatar));
            if (e.Level != 0) inner.Add(Vi(7, e.Level));
            parts.Add(Wire.Ld(2, Wire.Cat(inner)));
        }
        if (myScore != 0) parts.Add(Vi(3, myScore));
        if (myRank != 0) parts.Add(Vi(4, myRank));
        if (total != 0) parts.Add(Vi(5, total));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=200 Mg_Clt_FriendList</c>：<c>f1 result(0 省略)</c>、<c>f2 list_type</c>、<c>f3 cards</c>、<c>f4 gift_sent_actor_ids</c>、<c>f5 join_times</c>。</summary>
    public static byte[] BuildMid200FriendList(long listType, long result = 0,
        IReadOnlyList<PlayerCardInfo>? cards = null,
        IReadOnlyList<long>? giftSentActorIds = null,
        IReadOnlyDictionary<long, long>? joinTimes = null)
    {
        var parts = new List<byte[]>();
        if (result != 0) parts.Add(Vi(1, result));
        if (listType != 0) parts.Add(Vi(2, listType));
        if (cards is { Count: > 0 })
        {
            foreach (var c in cards)
                parts.Add(Wire.Ld(3, BuildMid196(c)));
        }
        if (giftSentActorIds is { Count: > 0 })
            parts.Add(Wire.Ld(4, Wire.Pack(giftSentActorIds.Select(x => J.UInt(x)))));
        if (joinTimes is { Count: > 0 })
        {
            foreach (var (actorId, ts) in joinTimes.OrderBy(kv => kv.Key))
                parts.Add(Wire.Ld(5, Wire.Cat(Vi(1, actorId), Vi(2, ts))));
        }
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=202 Mg_Clt_FriendSearch</c>：<c>f1 result</c>、<c>f2 repeated G_Clt_PlayerCard cards</c>。</summary>
    public static byte[] BuildMid202FriendSearch(long result, IReadOnlyList<PlayerCardInfo>? cards = null)
    {
        var parts = new List<byte[]> { Vi(1, result) };
        if (cards is { Count: > 0 })
        {
            foreach (var c in cards)
                parts.Add(Wire.Ld(2, BuildMid196(c)));
        }
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=204 Mg_Clt_FriendRecommend</c>：<c>f1 result</c>、<c>f2 repeated G_Clt_PlayerCard cards</c>。</summary>
    public static byte[] BuildMid204FriendRecommend(long result, IReadOnlyList<PlayerCardInfo>? cards = null)
        => BuildMid202FriendSearch(result, cards);

    /// <summary><c>mid=210 G_Clt_FriendGift</c>：<c>f1 result</c>、<c>f2 sender_actor_id</c>、<c>f3 item_id</c>、<c>f4 count</c>、<c>f5 receiver_actor_id</c>。</summary>
    public static byte[] BuildMid210FriendGift(long result, long senderActorId = 0, long itemId = 0,
        long count = 0, long receiverActorId = 0)
    {
        var parts = new List<byte[]> { Vi(1, result) };
        if (senderActorId != 0) parts.Add(Vi(2, senderActorId));
        if (itemId != 0) parts.Add(Vi(3, itemId));
        if (count != 0) parts.Add(Vi(4, count));
        if (receiverActorId != 0) parts.Add(Vi(5, receiverActorId));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=215 G_Clt_FriendPointLog</c>：<c>f1 result</c>、<c>f2 records</c>、<c>f3 daily_friend_point</c>、<c>f4 log_type</c>。</summary>
    public static byte[] BuildMid215FriendPointLog(long result, IReadOnlyList<FriendPointLogEntry>? records,
        long dailyFriendPoint, long logType)
    {
        var parts = new List<byte[]> { Vi(1, result) };
        if (records is { Count: > 0 })
        {
            foreach (var r in records)
            {
                var inner = new List<byte[]>();
                if (r.PlayerName.Length > 0) inner.Add(Wire.Ld(1, Utf8.Encode(r.PlayerName)));
                if (r.Source.Length > 0) inner.Add(Wire.Ld(2, Utf8.Encode(r.Source)));
                if (r.FriendPoint != 0) inner.Add(Vi(3, r.FriendPoint));
                if (r.AcquiredAt != 0) inner.Add(Vi(4, r.AcquiredAt));
                if (r.RelatedActorId != 0) inner.Add(Vi(5, r.RelatedActorId));
                if (r.RelatedPlayerName.Length > 0) inner.Add(Wire.Ld(6, Utf8.Encode(r.RelatedPlayerName)));
                parts.Add(Wire.Ld(2, Wire.Cat(inner)));
            }
        }
        if (dailyFriendPoint != 0) parts.Add(Vi(3, dailyFriendPoint));
        if (logType != 0) parts.Add(Vi(4, logType));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=217 Mg_Clt_FriendDoNotDisturbStatus</c>：<c>f1 result</c>、<c>f2 enabled</c>。</summary>
    public static byte[] BuildMid217DoNotDisturbStatus(long result, bool enabled)
    {
        var parts = new List<byte[]> { Vi(1, result) };
        if (enabled) parts.Add(Vi(2, 1));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=218 Mg_Clt_FriendApply</c>：<c>f1 uint32 actor_id</c>。</summary>
    public static byte[] BuildMid218FriendApplyNotify(long actorId) => Vi(1, actorId);

    /// <summary><c>mid=220 G_Clt_FriendGiftAll</c>：<c>f1 result</c>、<c>f2 repeated uint32 gifted_actor_ids</c>。</summary>
    public static byte[] BuildMid220FriendGiftAll(long result, IReadOnlyList<long>? giftedActorIds = null)
    {
        var parts = new List<byte[]> { Vi(1, result) };
        if (giftedActorIds is { Count: > 0 })
            parts.Add(Wire.Ld(2, Wire.Pack(giftedActorIds.Select(x => J.UInt(x)))));
        return Wire.Cat(parts);
    }
    public static byte[] BuildMid21(long[] pools, OrderedMap counts, long[] start, long[] end, long modifyId = 5)
    {
        var parts = new List<byte[]> { Vi(1, 1) };
        foreach (var id in pools) parts.Add(Wire.Ld(2, Wire.Cat(Vi(1, id), Vi(6, counts.Get(Key(id), 60L) ?? 0L))));
        parts.Add(Wire.Ld(3, Wire.Pack(pools.Select(x => (ulong)x))));
        parts.Add(Wire.Ld(4, Wire.Pack(start.Select(x => (ulong)x))));
        parts.Add(Wire.Ld(5, Wire.Pack(end.Select(x => (ulong)x)))); parts.Add(Vi(6, modifyId));
        return Wire.Cat(parts);
    }
    public static byte[] BuildRaffleData(long itemId, long time, long no) => Wire.Cat(Vi(1, itemId), Vi(2, time), Vi(3, no));
    public static byte[] BuildMidRaffleLog(List<object?> records) => Wire.Cat(records.Select(record =>
    {
        var rec = record as OrderedMap;
        return Wire.Ld(1, rec is not null ? BuildRaffleData(rec.Int("itemId"), rec.Int("time"), rec.Int("no")) :
            BuildRaffleData(J.Int(((List<object?>)record!)[0]), J.Int(((List<object?>)record!)[1]), J.Int(((List<object?>)record!)[2])));
    }));
    public static byte[] BuildAttach(List<object?> items)
    {
        var parts = items.Select(item =>
        {
            var rec = item as OrderedMap;
            return Wire.Ld(1, rec is not null ? Wire.Cat(Vi(1, rec.Int("id")), Vi(2, rec.Int("count", 1))) :
                Wire.Cat(Vi(1, ((List<object?>)item!)[0]), Vi(2, ((List<object?>)item!)[1])));
        }).ToList();
        parts.Add(Vi(3, 28)); return Wire.Cat(parts);
    }
    public static byte[] BuildMail(OrderedMap mail, IClock clock, int seq = 0)
    {
        object? DefaultIfFalse(string key, object fallback) => J.Truth(mail.Get(key)) ? mail[key] : fallback;
        // Keep the frozen oracle default until the explicitly authorized terminology stage.
        var parts = new List<byte[]> { Vi(1, DefaultIfFalse("id", 73783979411358700L + seq)),
            Vi(2, DefaultIfFalse("sendTime", clock.UnixSeconds)), Vi(3, DefaultIfFalse("mailId", 3000201L)),
            Wire.Ld(4, BuildAttach(mail.Get("items") is List<object?> items ? items : [])),
            Wire.Ld(5, Utf8.Encode(J.Str(mail.Get("title", "本地网关邮件")))),
            Wire.Ld(6, Utf8.Encode(J.Str(mail.Get("body", "祝你在雪松的世界里玩得开心。")))) };
        if (mail.Int("status") != 0) parts.Add(Vi(7, mail.Int("status")));
        parts.Add(Vi(8, DefaultIfFalse("expireTime", clock.UnixSeconds + 30 * 86400)));
        return Wire.Cat(parts);
    }
    public static byte[] BuildMid10(int msgId, int result = 0, int param = 0)
    {
        var parts = new List<byte[]> { Vi(1, msgId) };
        if (result != 0) parts.Add(Vi(2, result));
        if (param != 0) parts.Add(Vi(3, param));
        return Wire.Cat(parts);
    }
    /// <summary><c>Ml_Clt_MailInfo</c>（mid=31）：未读邮件数量；为 0 时按 proto3 省略字段返回空体。</summary>
    public static byte[] BuildMid31(int unreadCount) =>
        unreadCount > 0 ? Vi(1, unreadCount) : [];
    public static byte[] BuildMid33(List<object?> mails, IClock clock, bool clean = true) =>
        Wire.Cat(new[] { Vi(1, clean ? 1 : 0) }.Concat(mails.Select((mail, i) => Wire.Ld(2, BuildMail((OrderedMap)mail!, clock, i)))));

    /// <summary><c>mid=5 Gt_Clt_Disconnect</c>：<c>f1 int32 reason</c>。</summary>
    public static byte[] BuildMid5Disconnect(int reason) =>
        reason != 0 ? Wire.Vi(1, unchecked((ulong)(long)reason)) : [];

    /// <summary><c>mid=7 L_Clt_LoginResult</c>：<c>f1 uint32 result</c>。</summary>
    public static byte[] BuildMid7LoginResult(int result) =>
        result != 0 ? Wire.Vi(1, unchecked((ulong)(uint)result)) : [];

    /// <summary><c>mid=9 G_Clt_LoginResult</c>：<c>f1 uint32 result</c>。</summary>
    public static byte[] BuildMid9GameLoginResult(int result) =>
        result != 0 ? Wire.Vi(1, unchecked((ulong)(uint)result)) : [];

    /// <summary><c>mid=36 G_Clt_LoginKey</c>：<c>f1 string key_str</c>、<c>f2 uint32 server_id</c>。</summary>
    public static byte[] BuildMid36LoginKey(string keyStr, uint serverId)
    {
        var parts = new List<byte[]>();
        if (keyStr.Length > 0) parts.Add(Wire.Ld(1, Utf8.Encode(keyStr)));
        if (serverId != 0) parts.Add(Wire.Vi(2, serverId));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=64 G_Clt_HorseLight</c>：<c>f1 string content</c>。</summary>
    public static byte[] BuildMid64HorseLight(string content) =>
        content.Length > 0 ? Wire.Ld(1, Utf8.Encode(content)) : [];

    /// <summary><c>mid=71 L_Clt_NldToken</c>：<c>f1 string nld_token</c>、<c>f2 int64 expires</c>。</summary>
    public static byte[] BuildMid71NldToken(string nldToken, long expires)
    {
        var parts = new List<byte[]>();
        if (nldToken.Length > 0) parts.Add(Wire.Ld(1, Utf8.Encode(nldToken)));
        if (expires != 0) parts.Add(Wire.Vi(2, unchecked((ulong)expires)));
        return Wire.Cat(parts);
    }

    /// <summary><c>mid=155 G_Clt_DayChange</c>：空消息。</summary>
    public static byte[] BuildMid155DayChange() => [];

    /// <summary>
    /// 构造 <c>mid=44 G_Clt_ActorPlayerSkill</c>：<c>f1 bool clear</c>、<c>f2 repeated MSG_SkillLevel(f1 id, f2 level)</c>。
    /// </summary>
    public static byte[] BuildMid44ActorPlayerSkill(bool clear, IEnumerable<(long Id, long Level)> skills)
    {
        var parts = new List<byte[]>();
        if (clear) parts.Add(Vi(1, 1));
        foreach (var (id, level) in skills)
        {
            var entry = new List<byte[]>(2);
            if (id != 0) entry.Add(Vi(1, id));
            if (level != 0) entry.Add(Vi(2, level));
            parts.Add(Wire.Ld(2, Wire.Cat(entry)));
        }
        return Wire.Cat(parts);
    }
}
