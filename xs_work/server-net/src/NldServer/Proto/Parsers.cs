using System.Globalization;
using NldServer.Json;
using NldServer.Net;

namespace NldServer.Proto;

public static partial class Messages
{
    public static Dictionary<int, ulong> ParsePairs(byte[] body)
    {
        var result = new Dictionary<int, ulong>();
        foreach (var field in Wire.Walk(body)) if (field.Type == 0 && field.Value is ulong value) result[field.Number] = value;
        return result;
    }
    public static ulong Number(IReadOnlyDictionary<int, ulong> fields, int field, ulong fallback = 0) => fields.TryGetValue(field, out var value) ? value : fallback;
    private static List<object?> Unpacked(byte[] bytes) => Wire.Unpack(bytes).Select(x => (object?)x).ToList();
    public static OrderedMap ParseMid11(byte[] body)
    {
        var props = new OrderedMap(); var strings = new OrderedMap(); var result = new OrderedMap { ["props"] = props, ["sprops"] = strings, ["isAll"] = 1L };
        ulong[] ids = [], values = [], sids = []; var svalues = new List<string>();
        foreach (var f in Wire.Walk(body))
            if (f.Number == 1 && f.Type == 0) result["isAll"] = f.Value;
            else if (f.Type == 2) switch (f.Number)
            {
                case 2: ids = Wire.Unpack(f.Bytes); break;
                case 3: values = Wire.Unpack(f.Bytes); break;
                case 4: sids = Wire.Unpack(f.Bytes); break;
                case 5: svalues.Add(Utf8.DecodeReplace(f.Bytes)); break;
            }
        for (var i = 0; i < ids.Length; i++) props[ids[i].ToString(CultureInfo.InvariantCulture)] = i < values.Length ? values[i] : 0UL;
        for (var i = 0; i < sids.Length; i++) strings[sids[i].ToString(CultureInfo.InvariantCulture)] = i < svalues.Count ? svalues[i] : "";
        return result;
    }
    public static OrderedMap ParseMid12(byte[] body)
    {
        var items = new OrderedMap();
        foreach (var f in Wire.Walk(body)) if (f.Number == 2 && f.Type == 2)
        { var inner = ParsePairs(f.Bytes); items[Number(inner, 1).ToString(CultureInfo.InvariantCulture)] = new List<object?> { Number(inner, 2), Number(inner, 3) }; }
        return new() { ["items"] = items };
    }
    public static OrderedMap ParseMid15(byte[] body)
    {
        var logic = new OrderedMap(); var result = new OrderedMap { ["logic"] = logic, ["isAll"] = 1L };
        foreach (var f in Wire.Walk(body))
            if (f.Number == 1 && f.Type == 0) result["isAll"] = f.Value;
            else if (f.Number == 2 && f.Type == 2) { var inner = ParsePairs(f.Bytes); logic[Number(inner, 1).ToString(CultureInfo.InvariantCulture)] = Number(inner, 2); }
        return result;
    }
    public static OrderedMap ParseMid18(byte[] body)
    {
        var levels = new OrderedMap(); var result = new OrderedMap { ["levels"] = levels, ["isAll"] = 1L, ["f7"] = 19L, ["f8"] = 0L, ["lastEnterId"] = 0L, ["lastEnterTime"] = 0L };
        foreach (var f in Wire.Walk(body))
            if (f.Type == 0)
            {
                var key = f.Number switch { 1 => "isAll", 2 => "lastEnterId", 3 => "lastEnterTime", 7 => "f7", 8 => "f8", _ => null };
                if (key is not null) result[key] = f.Value;
            }
            else if (f.Number == 4 && f.Type == 2)
            {
                var pairs = ParsePairs(f.Bytes); List<object?> stars = [], units = []; long surge = 0;
                foreach (var item in Wire.Walk(f.Bytes)) if (item.Type == 2)
                    switch (item.Number) { case 3: stars = Unpacked(item.Bytes); break; case 4: units = Unpacked(item.Bytes); break; case 6: surge = item.Bytes.Length; break; }
                levels[Number(pairs, 1).ToString(CultureInfo.InvariantCulture)] = new List<object?> { Number(pairs, 2), stars, units, Number(pairs, 5), surge, Number(pairs, 7) };
            }
        return result;
    }
    public static OrderedMap ParseMid13(byte[] body)
    {
        var chars = new OrderedMap(); var result = new OrderedMap { ["chars"] = chars, ["isAll"] = 1L, ["vehicles_raw"] = Array.Empty<byte>() };
        foreach (var f in Wire.Walk(body))
            if (f.Number == 1 && f.Type == 0) result["isAll"] = f.Value;
            else if (f.Number == 2 && f.Type == 2)
            {
                var fields = ParsePairs(f.Bytes); List<object?> skills = [];
                foreach (var skill in Wire.Walk(f.Bytes)) if (skill.Number == 8 && skill.Type == 2) skills = Unpacked(skill.Bytes);
                chars[Number(fields, 1).ToString(CultureInfo.InvariantCulture)] = new List<object?> { Number(fields, 2), Number(fields, 3), Number(fields, 4), Number(fields, 5), Number(fields, 6), Number(fields, 7), skills, Number(fields, 9), Number(fields, 10) };
            }
            else if (f.Number == 3 && f.Type == 2) result["vehicles_raw"] = f.Bytes;
        return result;
    }
    public sealed record UpgradeCharacterRequest(long CharacterId, int UpgradeType, long TargetLevel, int SkillIndex);
    public sealed record UseItemRequest(long Id, long Count, long Param, bool IsPushItemList);
    public sealed record UseItemsRequest(long Id, long[] TargetIds, long[] Counts, bool IsPushItemList);
    public sealed record ExchangeItemRequest(long Id, long Count, long TargetId);
    public sealed record DisassembleItemRequest(long Id, long Count, long SysModule, long SubModule, long NestedSubModule);
    public static DisassembleItemRequest ParseDisassembleItem(byte[] body)
    {
        var f = ParsePairs(body);
        return new((long)Number(f, 1), (long)Number(f, 2), (long)Number(f, 3), (long)Number(f, 4), (long)Number(f, 5));
    }
    public static UpgradeCharacterRequest ParseUpgradeCharacter(byte[] body)
    {
        var f = ParsePairs(body);
        return new((long)Number(f, 1), (int)Number(f, 2), (long)Number(f, 3), (int)Number(f, 4));
    }
    public static UseItemRequest ParseUseItem(byte[] body)
    {
        var f = ParsePairs(body);
        return new((long)Number(f, 1), (long)Number(f, 2), (long)Number(f, 3), Number(f, 4) != 0);
    }
    public static UseItemsRequest ParseUseItems(byte[] body)
    {
        long id = 0; var isPush = false;
        var ids = new List<long>(); var counts = new List<long>();
        foreach (var f in Wire.Walk(body))
            switch (f.Number)
            {
                case 1 when f.Type == 0: id = (long)f.NumberValue; break;
                case 2 when f.Type == 2: ids.AddRange(Wire.Unpack(f.Bytes).Select(x => (long)x)); break;
                case 2 when f.Type == 0: ids.Add((long)f.NumberValue); break;
                case 3 when f.Type == 2: counts.AddRange(Wire.Unpack(f.Bytes).Select(x => (long)x)); break;
                case 3 when f.Type == 0: counts.Add((long)f.NumberValue); break;
                case 4 when f.Type == 0: isPush = f.NumberValue != 0; break;
            }
        return new(id, ids.ToArray(), counts.ToArray(), isPush);
    }
    public static ExchangeItemRequest ParseExchangeItem(byte[] body)
    {
        var f = ParsePairs(body);
        return new((long)Number(f, 1), (long)Number(f, 2), (long)Number(f, 3));
    }
    public static long ParseCheckCharacter(byte[] body) => (long)Number(ParsePairs(body), 1);

    /// <summary><c>mid=40</c>：只带 <c>f1 task_id</c>。</summary>
    public static long ParseTaskClaim(byte[] body) => (long)Number(ParsePairs(body), 1);

    /// <summary>
    /// <c>mid=136</c>：<c>f1 task_type</c>、<c>f2 activity_id</c>、<c>f3 repeated task_types</c>。
    /// <c>f3</c> 可能是 packed（tag 26）也可能是逐个 varint，两种都要收。
    /// </summary>
    public static (long TaskType, long ActivityId, long[] TaskTypes) ParseTaskClaimAll(byte[] body)
    {
        long taskType = 0, activityId = 0;
        var types = new List<long>();
        foreach (var f in Wire.Walk(body))
            switch (f.Number)
            {
                case 1 when f.Type == 0: taskType = (long)f.NumberValue; break;
                case 2 when f.Type == 0: activityId = (long)f.NumberValue; break;
                case 3 when f.Type == 2: types.AddRange(Wire.Unpack(f.Bytes).Select(x => (long)x)); break;
                case 3 when f.Type == 0: types.Add((long)f.NumberValue); break;
            }
        return (taskType, activityId, types.ToArray());
    }

    /// <summary>只带一个 <c>f1</c> 整数的请求：<c>mid=146/159/195/197</c>。</summary>
    public static long ParseFirstUInt(byte[] body) => (long)Number(ParsePairs(body), 1);

    /// <summary>只带两个 <c>f1/f2</c> 整数的请求：<c>mid=179/184/142/93</c>。</summary>
    public static (long First, long Second) ParseTwoUInt(byte[] body)
    {
        var f = ParsePairs(body);
        return ((long)Number(f, 1), (long)Number(f, 2));
    }

    /// <summary><c>mid=160</c>：<c>f1 is_success</c>、<c>f2 repeated star_index</c>、<c>f3 guid</c>。</summary>
    public static (bool Success, long[] Stars, string Guid) ParseExitTrainingLevel(byte[] body)
    {
        var ok = false;
        var stars = new List<long>();
        var guid = "";
        foreach (var f in Wire.Walk(body))
            switch (f.Number)
            {
                case 1 when f.Type == 0: ok = f.NumberValue != 0; break;
                case 2 when f.Type == 2: stars.AddRange(Wire.Unpack(f.Bytes).Select(x => (long)x)); break;
                case 2 when f.Type == 0: stars.Add((long)f.NumberValue); break;
                case 3 when f.Type == 2: guid = Utf8.DecodeReplace(f.Bytes); break;
            }
        return (ok, stars.ToArray(), guid);
    }

    /// <summary><c>mid=60 Clt_G_SetHeadicon</c>：<c>f1 opt uint32 id</c>。</summary>
    public static long ParseSetHeadicon(byte[] body) => (long)Number(ParsePairs(body), 1);

    /// <summary><c>mid=65 Clt_G_SetActorBase</c>：<c>f1 opt uint32 birthday</c>、<c>f2 opt string desc</c>。</summary>
    public static (bool HasBirthday, long Birthday, bool HasDesc, string Desc) ParseSetActorBase(byte[] body)
    {
        var hasBirthday = false;
        long birthday = 0;
        var hasDesc = false;
        var desc = "";
        foreach (var f in Wire.Walk(body))
            switch (f.Number)
            {
                case 1 when f.Type == 0:
                    hasBirthday = true;
                    birthday = (long)f.NumberValue;
                    break;
                case 2 when f.Type == 2:
                    hasDesc = true;
                    desc = Utf8.DecodeReplace(f.Bytes);
                    break;
            }
        return (hasBirthday, birthday, hasDesc, desc);
    }

    /// <summary><c>mid=175 Clt_G_CheckItem</c>：<c>f1 opt uint32 item_id</c>。</summary>
    public static long ParseCheckItem(byte[] body) => (long)Number(ParsePairs(body), 1);

    /// <summary><c>mid=39 Clt_Ml_DeleteMail</c>：<c>f1 uint64 mail_id</c>（0 或空体表示一键删除所有已领/可删邮件）。</summary>
    public static ulong ParseDeleteMail(byte[] body) => Number(ParsePairs(body), 1);

    /// <summary><c>mid=191 Clt_G_SetStorage</c>：<c>f1 repeated MapEntry(string key, string value)</c>。</summary>
    public static List<(string Key, string Value)> ParseSetStorage(byte[] body)
    {
        var entries = new List<(string Key, string Value)>();
        foreach (var f in Wire.Walk(body))
        {
            if (f.Number != 1 || f.Type != 2) continue;
            var key = "";
            var val = "";
            foreach (var sub in Wire.Walk(f.Bytes))
                switch (sub.Number)
                {
                    case 1 when sub.Type == 2: key = Utf8.DecodeReplace(sub.Bytes); break;
                    case 2 when sub.Type == 2: val = Utf8.DecodeReplace(sub.Bytes); break;
                }
            if (key.Length > 0) entries.Add((key, val));
        }
        return entries;
    }

    public sealed record EnterLevelReq(long LevelId, long TeamIndex, long TaskTotal);
    public sealed record ExitLevelReq(bool Success, long[] Stars, long KillCount, string Guid, Dictionary<long, long> KillCountByJob);
    public sealed record FightUnitInfo(long Id, int Type, int Attack, int Defence, int Hp, int Shield, int UnitId);
    public sealed record FightInputInfo(int Type, int Time, int[] Args);
    public sealed record PostFightDataReq(FightUnitInfo[] Units, FightInputInfo[] Inputs);
    public sealed record CreateTrainingTeamReq(long TrainingId, (int Type, long UnitId)[] Units, long[] PlayerSkillIds);

    /// <summary><c>mid=19 Clt_G_EnterLevel</c>：<c>f1 level_id</c>、<c>f2 team_index</c>、<c>f3 task_total</c>。</summary>
    public static EnterLevelReq ParseEnterLevel(byte[] body)
    {
        var f = ParsePairs(body);
        return new((long)Number(f, 1), (long)Number(f, 2), (long)Number(f, 3));
    }

    /// <summary>
    /// <c>mid=20 Clt_G_ExitLevel</c>：<c>f1 is_success</c>、<c>f2 repeated star_index</c>、
    /// <c>f3 kill_count</c>、<c>f4 guid</c>、<c>f5 map&lt;uint32,uint32&gt; kill_count_by_job</c>。
    /// </summary>
    public static ExitLevelReq ParseExitLevel(byte[] body)
    {
        var ok = false;
        long kill = 0;
        var guid = "";
        var stars = new List<long>();
        var killByJob = new Dictionary<long, long>();
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                switch (f.Number)
                {
                    case 1 when f.Type == 0: ok = f.NumberValue != 0; break;
                    case 2 when f.Type == 2: stars.AddRange(Wire.Unpack(f.Bytes).Select(x => unchecked((long)x))); break;
                    case 2 when f.Type == 0: stars.Add(unchecked((long)f.NumberValue)); break;
                    case 3 when f.Type == 0: kill = (long)Math.Min(f.NumberValue, (ulong)long.MaxValue); break;
                    case 4 when f.Type == 2: guid = Utf8.DecodeReplace(f.Bytes); break;
                    case 5 when f.Type == 2:
                        var entry = ParsePairs(f.Bytes);
                        var rawJob = Number(entry, 1);
                        var rawCnt = Number(entry, 2);
                        if (rawJob <= int.MaxValue && rawCnt > 0)
                        {
                            var job = (long)rawJob;
                            var cnt = (long)Math.Min(rawCnt, (ulong)int.MaxValue);
                            var cur = killByJob.GetValueOrDefault(job);
                            killByJob[job] = cur > long.MaxValue - cnt ? long.MaxValue : cur + cnt;
                        }
                        break;
                }
            }
        }
        catch (FormatException) { }
        return new(ok, stars.ToArray(), kill, guid, killByJob);
    }

    /// <summary><c>mid=151 Clt_G_PostFightData</c>：<c>f1 repeated MSG_UnitInfo</c>、<c>f2 repeated MSG_InputInfo</c>。</summary>
    public static PostFightDataReq ParsePostFightData(byte[] body)
    {
        var units = new List<FightUnitInfo>();
        var inputs = new List<FightInputInfo>();
        foreach (var f in Wire.Walk(body))
        {
            if (f.Number == 1 && f.Type == 2)
            {
                long id = 0;
                int type = 0, atk = 0, def = 0, hp = 0, shield = 0, unitId = 0;
                foreach (var sub in Wire.Walk(f.Bytes))
                {
                    if (sub.Type != 0) continue;
                    switch (sub.Number)
                    {
                        case 1: id = unchecked((long)sub.NumberValue); break;
                        case 2: type = unchecked((int)sub.NumberValue); break;
                        case 3: atk = unchecked((int)sub.NumberValue); break;
                        case 4: def = unchecked((int)sub.NumberValue); break;
                        case 5: hp = unchecked((int)sub.NumberValue); break;
                        case 6: shield = unchecked((int)sub.NumberValue); break;
                        case 7: unitId = unchecked((int)sub.NumberValue); break;
                    }
                }
                units.Add(new(id, type, atk, def, hp, shield, unitId));
            }
            else if (f.Number == 2 && f.Type == 2)
            {
                int type = 0, time = 0;
                var args = new List<int>();
                foreach (var sub in Wire.Walk(f.Bytes))
                {
                    switch (sub.Number)
                    {
                        case 1 when sub.Type == 0: type = unchecked((int)sub.NumberValue); break;
                        case 2 when sub.Type == 0: time = unchecked((int)sub.NumberValue); break;
                        case 3 when sub.Type == 2: args.AddRange(Wire.Unpack(sub.Bytes).Select(x => unchecked((int)x))); break;
                        case 3 when sub.Type == 0: args.Add(unchecked((int)sub.NumberValue)); break;
                    }
                }
                inputs.Add(new(type, time, args.ToArray()));
            }
        }
        return new(units.ToArray(), inputs.ToArray());
    }

    /// <summary><c>mid=154 Clt_G_PostTask</c>：<c>f1 int32 taskId</c>。</summary>
    public static long ParsePostTask(byte[] body) => unchecked((int)Number(ParsePairs(body), 1));

    /// <summary>
    /// <c>mid=168 Clt_G_CreateTrainingTeam</c>：<c>f1 training_id</c>、
    /// <c>f2 repeated MSG_TeamsUnitInfo(f1 type, f2 UnitID)</c>、<c>f3 repeated player_skill_id</c>。
    /// </summary>
    public static CreateTrainingTeamReq ParseCreateTrainingTeam(byte[] body)
    {
        long trainingId = 0;
        var units = new List<(int, long)>();
        var skills = new List<long>();
        foreach (var f in Wire.Walk(body))
        {
            switch (f.Number)
            {
                case 1 when f.Type == 0: trainingId = unchecked((long)f.NumberValue); break;
                case 2 when f.Type == 2:
                    var sub = ParsePairs(f.Bytes);
                    units.Add((unchecked((int)Number(sub, 1)), unchecked((long)Number(sub, 2))));
                    break;
                case 3 when f.Type == 2: skills.AddRange(Wire.Unpack(f.Bytes).Select(x => unchecked((long)x))); break;
                case 3 when f.Type == 0: skills.Add(unchecked((long)f.NumberValue)); break;
            }
        }
        return new(trainingId, units.ToArray(), skills.ToArray());
    }

    public sealed record ActivityRankReq(long ActivityId, long Offset, long Count);
    public sealed record RaffleReq(long GachaId, bool IsFree, int Count, bool IsDiscount, bool IsTest);

    /// <summary><c>mid=193 Clt_Mg_ActivityRank</c>：<c>f1 activity_id</c>、<c>f2 offset</c>、<c>f3 count</c>。</summary>
    public static ActivityRankReq ParseActivityRank(byte[] body)
    {
        var f = ParsePairs(body);
        return new((long)Number(f, 1), (long)Number(f, 2), (long)Number(f, 3));
    }

    /// <summary><c>mid=22 Clt_G_Raffle</c>：<c>f1 id</c>、<c>f2 is_free</c>、<c>f3 count</c>、<c>f4 is_discount</c>、<c>f5 is_test</c>。</summary>
    public static RaffleReq ParseRaffle(byte[] body)
    {
        var f = ParsePairs(body);
        var rawCount = Number(f, 3, 1);
        var count = rawCount == 0 ? 1 : (int)Math.Min(rawCount, 100);
        return new((long)Number(f, 1), Number(f, 2) != 0, count, Number(f, 4) != 0, Number(f, 5) != 0);
    }

    /// <summary><c>mid=199 Clt_Mg_FriendList</c>：<c>f1 FriendListType list_type</c>。</summary>
    public static long ParseFriendListReq(byte[] body) => unchecked((long)Number(ParsePairs(body), 1));

    public sealed record FriendSearchReq(long ActorId, string Nickname);
    public sealed record FriendRequestOperateReq(long ActorId, bool Accept, bool AddToBlacklist);

    /// <summary><c>mid=201 Clt_Mg_FriendSearch</c>：<c>f1 uint32 actor_id</c>、<c>f2 string nickname</c>。</summary>
    public static FriendSearchReq ParseFriendSearch(byte[] body)
    {
        long actorId = 0;
        var nick = "";
        foreach (var f in Wire.Walk(body))
        {
            if (f.Number == 1 && f.Type == 0) actorId = unchecked((long)f.NumberValue);
            else if (f.Number == 2 && f.Type == 2) nick = Utf8.DecodeReplace(f.Bytes);
        }
        return new(actorId, nick);
    }

    /// <summary><c>mid=206 Clt_Mg_FriendRequestOperate</c>：<c>f1 actor_id</c>、<c>f2 accept</c>、<c>f3 add_to_blacklist</c>。</summary>
    public static FriendRequestOperateReq ParseFriendRequestOperate(byte[] body)
    {
        var f = ParsePairs(body);
        return new(unchecked((long)Number(f, 1)), Number(f, 2) != 0, Number(f, 3) != 0);
    }

    /// <summary><c>mid=211 Clt_Mg_FriendDoNotDisturb</c>：<c>f1 bool enabled</c>。</summary>
    public static bool ParseFriendDoNotDisturb(byte[] body) => Number(ParsePairs(body), 1) != 0;

    /// <summary><c>mid=214 Clt_G_FriendPointLog</c>：<c>f1 FriendPointLogType log_type</c>。</summary>
    public static long ParseFriendPointLogReq(byte[] body) => unchecked((long)Number(ParsePairs(body), 1));

    public sealed record PvpTeamData(long CommanderCell, long[] UnitsIds, long[] UnitsCell);
    public sealed record SetPvpTeamReq(long Commander, long[] UnitIds, long[] PlayerSkills, byte[] TeamDataRaw);

    public sealed record VehicleUpgradeReq(long VehicleId, long[] UpgradeTypes, long[] UpgradeCounts);
    public sealed record VehicleDevelopmentReq(long[] VehicleIds, long[] ComponentIds, long FirstNodeType);
    public sealed record VehiclePaintReq(long VehicleId, long PaintId);

    /// <summary><c>mid=25 Clt_G_VehicleUpgrade</c>：<c>f1 vehicle_id</c>、<c>f2 repeated upgrade_type</c>、<c>f3 repeated upgrade_count</c>。</summary>
    public static VehicleUpgradeReq ParseVehicleUpgrade(byte[] body)
    {
        long vehicleId = 0;
        var types = new List<long>();
        var counts = new List<long>();
        foreach (var f in Wire.Walk(body))
        {
            switch (f.Number)
            {
                case 1 when f.Type == 0: vehicleId = unchecked((long)f.NumberValue); break;
                case 2 when f.Type == 2: types.AddRange(Wire.Unpack(f.Bytes).Select(x => unchecked((long)x))); break;
                case 2 when f.Type == 0: types.Add(unchecked((long)f.NumberValue)); break;
                case 3 when f.Type == 2: counts.AddRange(Wire.Unpack(f.Bytes).Select(x => unchecked((long)x))); break;
                case 3 when f.Type == 0: counts.Add(unchecked((long)f.NumberValue)); break;
            }
        }
        return new(vehicleId, types.ToArray(), counts.ToArray());
    }

    /// <summary><c>mid=68 Clt_G_VehicleDevelopment</c>：<c>f1 repeated int64 vehicle_ids</c>、<c>f2 repeated int64 component_ids</c>、<c>f3 uint32 first_node_type</c>。</summary>
    public static VehicleDevelopmentReq ParseVehicleDevelopment(byte[] body)
    {
        var vehicleIds = new List<long>();
        var componentIds = new List<long>();
        long firstNodeType = 0;
        foreach (var f in Wire.Walk(body))
        {
            switch (f.Number)
            {
                case 1 when f.Type == 2: vehicleIds.AddRange(Wire.Unpack(f.Bytes).Select(x => unchecked((long)x))); break;
                case 1 when f.Type == 0: vehicleIds.Add(unchecked((long)f.NumberValue)); break;
                case 2 when f.Type == 2: componentIds.AddRange(Wire.Unpack(f.Bytes).Select(x => unchecked((long)x))); break;
                case 2 when f.Type == 0: componentIds.Add(unchecked((long)f.NumberValue)); break;
                case 3 when f.Type == 0: firstNodeType = unchecked((long)f.NumberValue); break;
            }
        }
        return new(vehicleIds.ToArray(), componentIds.ToArray(), firstNodeType);
    }

    /// <summary><c>mid=69 Clt_G_VehicleBuyPaint</c> / <c>mid=70 Clt_G_VehicleSetPaint</c>：<c>f1 vehicle_id</c>、<c>f2 paint_id</c>。</summary>
    public static VehiclePaintReq ParseVehiclePaint(byte[] body)
    {
        var f = ParsePairs(body);
        return new(unchecked((long)Number(f, 1)), unchecked((long)Number(f, 2)));
    }

    /// <summary><c>mid=198 Clt_G_SetAssistVehicle</c>：<c>f1 uint32 vehicle_id</c>。</summary>
    public static long ParseSetAssistVehicle(byte[] body) => unchecked((long)Number(ParsePairs(body), 1));

    /// <summary><c>mid=46 Clt_G_SetDefenceTeamForPvp</c>：<c>f1 commander</c>、<c>f2 unit_ids</c>、<c>f3 player_skills</c>、<c>f4 team_data</c>。</summary>
    public static SetPvpTeamReq ParseSetDefenceTeamForPvp(byte[] body)
    {
        long commander = 0;
        var unitIds = new List<long>();
        var skills = new List<long>();
        byte[] teamData = [];
        foreach (var f in Wire.Walk(body))
        {
            switch (f.Number)
            {
                case 1 when f.Type == 0: commander = unchecked((long)f.NumberValue); break;
                case 2 when f.Type == 2: unitIds.AddRange(Wire.Unpack(f.Bytes).Select(x => unchecked((long)x))); break;
                case 2 when f.Type == 0: unitIds.Add(unchecked((long)f.NumberValue)); break;
                case 3 when f.Type == 2: skills.AddRange(Wire.Unpack(f.Bytes).Select(x => unchecked((long)x))); break;
                case 3 when f.Type == 0: skills.Add(unchecked((long)f.NumberValue)); break;
                case 4 when f.Type == 2: teamData = f.Bytes; break;
            }
        }
        return new(commander, unitIds.ToArray(), skills.ToArray(), teamData);
    }

    /// <summary><c>mid=190 Clt_G_SetAtkTeamForPvp</c>：<c>f1 MSG_PvpAtkData(commander, unit_ids, player_skills, team_data)</c>。</summary>
    public static SetPvpTeamReq ParseSetAtkTeamForPvp(byte[] body)
    {
        foreach (var f in Wire.Walk(body))
            if (f.Number == 1 && f.Type == 2)
                return ParseSetDefenceTeamForPvp(f.Bytes);
        return new(0, [], [], []);
    }

    /// <summary><c>NLDPB.MSG_PvpTeamData</c>：<c>f1 commander_cell</c>、<c>f2 units_ids</c>、<c>f3 units_cell</c>。</summary>
    public static PvpTeamData ParsePvpTeamData(byte[] raw)
    {
        long commanderCell = 0;
        var unitIds = new List<long>();
        var unitCells = new List<long>();
        foreach (var f in Wire.Walk(raw))
        {
            switch (f.Number)
            {
                case 1 when f.Type == 0: commanderCell = unchecked((long)f.NumberValue); break;
                case 2 when f.Type == 2: unitIds.AddRange(Wire.Unpack(f.Bytes).Select(x => unchecked((long)x))); break;
                case 2 when f.Type == 0: unitIds.Add(unchecked((long)f.NumberValue)); break;
                case 3 when f.Type == 2: unitCells.AddRange(Wire.Unpack(f.Bytes).Select(x => unchecked((long)x))); break;
                case 3 when f.Type == 0: unitCells.Add(unchecked((long)f.NumberValue)); break;
            }
        }
        return new(commanderCell, unitIds.ToArray(), unitCells.ToArray());
    }

    public sealed record HandshakeReq(uint ServerId, ulong ClientPublicKey);
    public sealed record LoginReq(
        uint LoginType,
        string[] LoginDatas,
        string LoginKey,
        string Ip,
        uint Platform,
        string IdentityKey,
        string Channel,
        string AndroidId,
        string ThinkdataDistinctId);
    public sealed record ReloginReq(long ActorId, string LoginKey);
    public sealed record BindMailReq(string Mail, string Code, string CodeToken, string Password);

    /// <summary><c>mid=1 Clt_Gt_Handshake</c>：<c>f1 server_id</c>、<c>f2 client_public_key</c>。</summary>
    public static HandshakeReq ParseHandshake(byte[] body)
    {
        uint serverId = 0;
        ulong clientPub = 0;
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                if (f.Type != 0) continue;
                if (f.Number == 1) serverId = unchecked((uint)f.NumberValue);
                else if (f.Number == 2) clientPub = f.NumberValue;
            }
        }
        catch (FormatException) { }
        return new(serverId, clientPub);
    }

    /// <summary><c>mid=6 Clt_L_Login</c>：解析登录渠道、凭据数组、客户端 IP、渠道号等字段。</summary>
    public static LoginReq ParseLogin(byte[] body)
    {
        uint loginType = 0, platform = 0;
        var loginDatas = new List<string>();
        string loginKey = "", ip = "", identityKey = "", channel = "", androidId = "", tdId = "";
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                switch (f.Number)
                {
                    case 1 when f.Type == 0: loginType = unchecked((uint)f.NumberValue); break;
                    case 2 when f.Type == 2: loginDatas.Add(Utf8.DecodeReplace(f.Bytes)); break;
                    case 3 when f.Type == 2: loginKey = Utf8.DecodeReplace(f.Bytes); break;
                    case 4 when f.Type == 2: ip = Utf8.DecodeReplace(f.Bytes); break;
                    case 5 when f.Type == 0: platform = unchecked((uint)f.NumberValue); break;
                    case 6 when f.Type == 2: identityKey = Utf8.DecodeReplace(f.Bytes); break;
                    case 7 when f.Type == 2: channel = Utf8.DecodeReplace(f.Bytes); break;
                    case 14 when f.Type == 2: androidId = Utf8.DecodeReplace(f.Bytes); break;
                    case 15 when f.Type == 2: tdId = Utf8.DecodeReplace(f.Bytes); break;
                }
            }
        }
        catch (FormatException) { }
        return new(loginType, loginDatas.ToArray(), loginKey, ip, platform, identityKey, channel, androidId, tdId);
    }

    /// <summary><c>mid=37 Clt_G_Relogin</c>：<c>f1 actor_id</c>、<c>f2 login_key</c>。</summary>
    public static ReloginReq ParseRelogin(byte[] body)
    {
        long actorId = 0;
        var loginKey = "";
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                if (f.Number == 1 && f.Type == 0) actorId = unchecked((long)f.NumberValue);
                else if (f.Number == 2 && f.Type == 2) loginKey = Utf8.DecodeReplace(f.Bytes);
            }
        }
        catch (FormatException) { }
        return new(actorId, loginKey);
    }

    /// <summary><c>mid=157 Clt_G_BindMail</c>：<c>f1 mail</c>、<c>f2 code</c>、<c>f3 code_token</c>、<c>f4 password</c>。</summary>
    public static BindMailReq ParseBindMail(byte[] body)
    {
        string mail = "", code = "", codeToken = "", password = "";
        try
        {
            foreach (var f in Wire.Walk(body))
            {
                if (f.Type != 2) continue;
                switch (f.Number)
                {
                    case 1: mail = Utf8.DecodeReplace(f.Bytes); break;
                    case 2: code = Utf8.DecodeReplace(f.Bytes); break;
                    case 3: codeToken = Utf8.DecodeReplace(f.Bytes); break;
                    case 4: password = Utf8.DecodeReplace(f.Bytes); break;
                }
            }
        }
        catch (FormatException) { }
        return new(mail, code, codeToken, password);
    }

    public sealed record PlayerSkillUpgradeReq(long SkillId, long Level);
    public sealed record ActorPlayerSkillData(bool Clear, (long Id, long Level)[] Skills);

    /// <summary><c>mid=45 Clt_G_PlayerSkillUpgrade</c>：<c>f1 uint32 skill_id</c>、<c>f2 uint32 level</c>。</summary>
    public static PlayerSkillUpgradeReq ParsePlayerSkillUpgrade(byte[] body)
    {
        var f = ParsePairs(body);
        return new((long)Number(f, 1), (long)Number(f, 2));
    }

    /// <summary>解析 <c>mid=44 G_Clt_ActorPlayerSkill</c>：<c>f1 clear</c>、<c>f2 repeated MSG_SkillLevel</c>。</summary>
    public static ActorPlayerSkillData ParseMid44ActorPlayerSkill(byte[] body)
    {
        var clear = false;
        var skills = new List<(long Id, long Level)>();
        foreach (var f in Wire.Walk(body))
        {
            if (f.Number == 1 && f.Type == 0)
            {
                clear = f.NumberValue != 0;
            }
            else if (f.Number == 2 && f.Type == 2)
            {
                var inner = ParsePairs(f.Bytes);
                skills.Add(((long)Number(inner, 1), (long)Number(inner, 2)));
            }
        }
        return new(clear, skills.ToArray());
    }
}
