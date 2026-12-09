#nullable enable
using System.Globalization;
using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 军团 PVE（联合讨伐棋盘推演）领域服务：
/// <list type="bullet">
/// <item><c>mid=161 Clt_G_LegionPveStart</c>：地图解锁校验、编队去重与棋子校验、开战并同步 <c>mid=171</c>；</item>
/// <item><c>mid=170 Clt_G_LegionPveBattleData</c>：回合中断线续传快照（棋盘二进制状态与残血同步）；</item>
/// <item><c>mid=163 Clt_G_LegionPveUseResurrectionItem</c>：消耗复活道具（5005 赛季道具优先，其次 5004 常规道具）复活阵亡单位；</item>
/// <item><c>mid=162 Clt_G_LegionPveEnd</c>：结算胜负、记录首通、累加军功积分与等级、发放首通/常规/败北奖励并同步 <c>mid=171</c>。</item>
/// </list>
/// </summary>
public sealed class LegionPveService
{
    public const string RootKey = "legionPve";
    public const int EndTypeWin = 1;
    public const int EndTypeLose = 2;

    public const long FlagManualData = 1;
    public const long FlagAiData = 2;
    public const long FlagRecords = 4;
    public const long FlagUsedData = 8;
    public const long FlagHpData = 16;
    public const long FlagAll = 31;

    public sealed record PveReply(int OpResult, GachaEngine.Message[] Frames, string LogLine);

    private readonly IClock _clock;

    public LegionPveService(IClock clock) => _clock = clock;

    public static bool IsActive(OrderedMap data) =>
        data.ContainsKey(RootKey) && data.Get(RootKey) is OrderedMap;

    public static OrderedMap? Root(OrderedMap data, bool create)
    {
        if (data.Get(RootKey) is OrderedMap existing) return existing;
        if (!create) return null;
        var created = new OrderedMap
        {
            ["season"] = (long)Consts.LEGION_PVE_DEFAULT_SEASON,
            ["manualMapId"] = 0L,
            ["manualTeams"] = new List<object?>(),
            ["manualBattleDataHex"] = "",
            ["resurrectionCount"] = 0L,
            ["resurrectionSeasonCount"] = 0L,
            ["manualTime"] = 0L,
            ["aiMapId"] = 0L,
            ["aiTeams"] = new List<object?>(),
            ["aiStartTime"] = 0L,
            ["aiEndTime"] = 0L,
            ["mapRecords"] = new List<object?>(),
            ["militaryScore"] = 0L,
            ["militaryLevel"] = 0L,
            ["usedCharacters"] = new List<object?>(),
            ["usedVehicles"] = new List<object?>(),
            ["charactersHp"] = new OrderedMap(),
            ["vehiclesHp"] = new OrderedMap(),
        };
        data[RootKey] = created;
        return created;
    }

    public static byte[] BuildMid171(OrderedMap data, long updateFlag = FlagAll)
    {
        var root = Root(data, false);
        if (root is null)
        {
            return Messages.BuildMid171ActorLegionPve(new Messages.ActorLegionPveData(
                Consts.LEGION_PVE_DEFAULT_SEASON, 0, [], [], 0, 0, 0, 0, [], 0, 0, [], 0, 0, [], [], [], [], updateFlag));
        }

        byte[] manualBytes;
        try { manualBytes = Convert.FromHexString(root.Str("manualBattleDataHex")); }
        catch (FormatException) { manualBytes = []; }
        return Messages.BuildMid171ActorLegionPve(new Messages.ActorLegionPveData(
            Season: root.Int("season", Consts.LEGION_PVE_DEFAULT_SEASON),
            ManualMapId: root.Int("manualMapId"),
            ManualTeams: LoadTeams(root.Get("manualTeams") as List<object?>),
            ManualBattleData: manualBytes,
            ResurrectionCount: root.Int("resurrectionCount"),
            ResurrectionSeasonCount: root.Int("resurrectionSeasonCount"),
            ManualTime: root.Int("manualTime"),
            AiMapId: root.Int("aiMapId"),
            AiTeams: LoadTeams(root.Get("aiTeams") as List<object?>),
            AiStartTime: root.Int("aiStartTime"),
            AiEndTime: root.Int("aiEndTime"),
            MapRecords: ReadLongList(root.Get("mapRecords") as List<object?>),
            MilitaryScore: root.Int("militaryScore"),
            MilitaryLevel: root.Int("militaryLevel"),
            UsedCharacters: ReadLongList(root.Get("usedCharacters") as List<object?>),
            UsedVehicles: ReadLongList(root.Get("usedVehicles") as List<object?>),
            CharactersHp: ReadHpMap(root.Get("charactersHp") as OrderedMap),
            VehiclesHp: ReadHpMap(root.Get("vehiclesHp") as OrderedMap),
            UpdateFlag: updateFlag));
    }

    /// <summary><c>mid=161 Clt_G_LegionPveStart</c>：开启一场军团 PVE 地图战斗。</summary>
    public PveReply Start(PlayerState state, Messages.LegionPveStartReq req, bool saveEnabled)
    {
        if (!LegionPveData.MapsById.TryGetValue(req.MapId, out var map))
            return Fail(161, Consts.OP_LEGION_PVE_MAP_ID_ERROR, $"[legion-pve] start unknown map={req.MapId}");
        if (req.Teams.Length == 0 || req.Teams.Length > map.MaxTeams)
            return Fail(161, Consts.OP_LEGION_PVE_TEAM_COUNT_ERROR, $"[legion-pve] start map={req.MapId} teams={req.Teams.Length} max={map.MaxTeams}");

        var seenAcrossTeams = new HashSet<long>();
        foreach (var team in req.Teams)
        {
            if (!LegionPveData.IsValidChessman(map, team.ChessMan))
                return Fail(161, Consts.OP_LEGION_PVE_CHESSMAN_ERROR, $"[legion-pve] start invalid chess={team.ChessMan}");
            var teamUnitSet = new HashSet<long>();
            foreach (var u in team.UnitIds)
            {
                if (u <= 0) continue;
                if (!teamUnitSet.Add(u))
                    return Fail(161, Consts.OP_LEGION_PVE_UNIT_DUP, $"[legion-pve] start dup unit={u} in team");
            }
            if (team.Commander > 0) teamUnitSet.Add(team.Commander);
            if (teamUnitSet.Count == 0)
                return Fail(161, Consts.OP_LEGION_PVE_TEAM_COUNT_ERROR, "[legion-pve] start with an empty team");
            foreach (var u in teamUnitSet)
            {
                if (!seenAcrossTeams.Add(u))
                    return Fail(161, Consts.OP_LEGION_PVE_UNIT_DUP, $"[legion-pve] start dup unit={u} across teams");
            }
        }

        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var rootRO = Root(data, false);
            if (rootRO is not null && rootRO.Int("manualMapId") != 0)
                return Fail(161, Consts.OP_LEGION_PVE_BATTLE_EXIST, $"[legion-pve] start battle already active map={rootRO.Int("manualMapId")}");

            var records = ReadLongList(rootRO?.Get("mapRecords") as List<object?>);
            if (map.PrerequisiteMapId != 0 && !records.Contains(map.PrerequisiteMapId))
                return Fail(161, Consts.OP_LEGION_PVE_MAP_NOT_UNLOCK, $"[legion-pve] start map={map.Id} requires pass {map.PrerequisiteMapId}");

            if (map.CostItemId > 0 && PlayerState.ItemCount(data, map.CostItemId) < 1)
                return Fail(161, Consts.OP_LEGION_PVE_COST_NOT_ENOUGH, $"[legion-pve] start missing cost item={map.CostItemId}");

            foreach (var id in seenAcrossTeams)
            {
                if (TeamData.IsVehicleId(id))
                {
                    if (!TeamData.IsKnownVehicle(id) || !PlayerState.HasVehicle(data, id))
                        return Fail(161, Consts.OP_LEGION_PVE_VEHICLE_ERROR, $"[legion-pve] start unowned vehicle={id}");
                }
                else if (!data.Map("chars").ContainsKey(PlayerState.Key(id)))
                {
                    return Fail(161, Consts.OP_LEGION_PVE_CHAR_ERROR, $"[legion-pve] start unowned char={id}");
                }
            }

            // 校验出战单位未阵亡（hp <= 0 需先复活）
            if (rootRO is not null)
            {
                var curCharsHp = rootRO.Get("charactersHp") as OrderedMap;
                var curVehHp = rootRO.Get("vehiclesHp") as OrderedMap;
                foreach (var t in req.Teams)
                {
                    var allUnits = t.UnitIds.Where(u => u > 0).ToList();
                    if (t.Commander > 0 && !allUnits.Contains(t.Commander)) allUnits.Insert(0, t.Commander);
                    foreach (var uid in allUnits)
                    {
                        var k = PlayerState.Key(uid);
                        if (TeamData.IsVehicleId(uid))
                        {
                            if (curVehHp is not null && curVehHp.ContainsKey(k) && ReadFloat(curVehHp.Get(k)) <= 0f)
                                return Fail(161, Consts.OP_LEGION_PVE_VEHICLE_ERROR, $"[legion-pve] start dead vehicle={uid}");
                        }
                        else
                        {
                            if (curCharsHp is not null && curCharsHp.ContainsKey(k) && ReadFloat(curCharsHp.Get(k)) <= 0f)
                                return Fail(161, Consts.OP_LEGION_PVE_CHAR_ERROR, $"[legion-pve] start dead char={uid}");
                        }
                    }
                }
            }

            var nowSec = _clock.UnixSeconds;
            if (saveEnabled)
            {
                var root = Root(data, true)!;
                if (map.CostItemId > 0) PlayerState.AddItem(data, map.CostItemId, -1, 0);
                root["manualMapId"] = map.Id;
                root["manualTime"] = nowSec;
                root["manualBattleDataHex"] = "";

                var charsHp = root.Map("charactersHp");
                var vehHp = root.Map("vehiclesHp");
                var usedChars = new HashSet<long>(ReadLongList(root.Get("usedCharacters") as List<object?>));
                var usedVehs = new HashSet<long>(ReadLongList(root.Get("usedVehicles") as List<object?>));
                var teamObjs = new List<object?>();

                foreach (var t in req.Teams)
                {
                    var allUnits = t.UnitIds.Where(u => u > 0).ToList();
                    if (t.Commander > 0 && !allUnits.Contains(t.Commander)) allUnits.Insert(0, t.Commander);
                    foreach (var uid in allUnits)
                    {
                        var k = PlayerState.Key(uid);
                        if (TeamData.IsVehicleId(uid))
                        {
                            usedVehs.Add(uid);
                            if (!vehHp.ContainsKey(k)) vehHp[k] = 1.0;
                        }
                        else
                        {
                            usedChars.Add(uid);
                            if (!charsHp.ContainsKey(k)) charsHp[k] = 1.0;
                        }
                    }
                    teamObjs.Add(new OrderedMap
                    {
                        ["commander"] = t.Commander,
                        ["unitIds"] = t.UnitIds.Select(u => (object?)u).ToList(),
                        ["chessMan"] = t.ChessMan,
                    });
                }

                root["manualTeams"] = teamObjs;
                root["usedCharacters"] = usedChars.OrderBy(x => x).Select(x => (object?)x).ToList();
                root["usedVehicles"] = usedVehs.OrderBy(x => x).Select(x => (object?)x).ToList();
                state.SaveUnderLock();
            }

            var startFrames = new List<GachaEngine.Message>();
            if (saveEnabled && map.CostItemId > 0)
                startFrames.Add(new(12, Messages.BuildMid12ForState(data)));
            startFrames.Add(new(171, BuildMid171(data, FlagManualData | FlagUsedData | FlagHpData)));
            startFrames.Add(new(10, Messages.BuildMid10(161, Consts.OP_OK)));
            return new PveReply(Consts.OP_OK, startFrames.ToArray(),
                $"[legion-pve] start ok map={map.Id} teams={req.Teams.Length}");
        });
    }

    /// <summary><c>mid=170 Clt_G_LegionPveBattleData</c>：保存棋盘战斗中间快照与单位血量。</summary>
    public PveReply SaveBattleData(PlayerState state, Messages.LegionPveBattleDataReq req, bool saveEnabled)
    {
        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var root = Root(data, false);
            if (root is null || root.Int("manualMapId") == 0)
                return Fail(170, Consts.OP_LEGION_PVE_BATTLE_NOT_EXIST, "[legion-pve] battle_data rejected: no active battle");

            if (saveEnabled)
            {
                ApplyHpUpdates(root, req.CharactersHp, req.VehiclesHp);
                root["manualBattleDataHex"] = Convert.ToHexString(req.Datas).ToLowerInvariant();
                state.SaveUnderLock();
            }

            return new PveReply(Consts.OP_OK,
                [new(171, BuildMid171(data, FlagManualData | FlagHpData)), new(10, Messages.BuildMid10(170, Consts.OP_OK))],
                $"[legion-pve] battle_data saved map={root.Int("manualMapId")} bytes={req.Datas.Length}");
        });
    }

    /// <summary><c>mid=163 Clt_G_LegionPveUseResurrectionItem</c>：消耗复活道具复活阵亡角色或载具。</summary>
    public PveReply UseResurrectionItem(PlayerState state, Messages.LegionPveResurrectReq req, bool saveEnabled)
    {
        if (req.CharacterId <= 0 && req.VehicleId <= 0)
            return Fail(163, Consts.OP_LEGION_PVE_RESURRECT_PARAM_ERROR, "[legion-pve] resurrect invalid params");

        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var root = Root(data, false);
            if (root is null)
                return Fail(163, Consts.OP_LEGION_PVE_RESURRECT_NOT_EXIST, "[legion-pve] resurrect no pve state");

            var isVehicle = req.VehicleId > 0 && req.CharacterId <= 0;
            var targetId = isVehicle ? req.VehicleId : req.CharacterId;
            var hpMap = root.Map(isVehicle ? "vehiclesHp" : "charactersHp");
            var key = PlayerState.Key(targetId);
            if (!hpMap.ContainsKey(key))
                return Fail(163, Consts.OP_LEGION_PVE_RESURRECT_NOT_EXIST, $"[legion-pve] resurrect target={targetId} not found");
            if (ReadFloat(hpMap.Get(key)) > 0f)
                return Fail(163, Consts.OP_LEGION_PVE_RESURRECT_NOT_DEAD, $"[legion-pve] resurrect target={targetId} still alive");

            var seasonUsed = root.Int("resurrectionSeasonCount");
            long costItemId;
            var usedSeasonItem = false;
            if (seasonUsed < Consts.LEGION_PVE_SEASON_RESURRECT_MAX && PlayerState.ItemCount(data, Consts.ITEM_LEGION_PVE_SEASON_RESURRECTION) >= 1)
            {
                costItemId = Consts.ITEM_LEGION_PVE_SEASON_RESURRECTION;
                usedSeasonItem = true;
            }
            else if (PlayerState.ItemCount(data, Consts.ITEM_LEGION_PVE_RESURRECTION) >= 1)
            {
                costItemId = Consts.ITEM_LEGION_PVE_RESURRECTION;
            }
            else
            {
                return Fail(163, Consts.OP_LEGION_PVE_RESURRECT_ITEM_NOT_ENOUGH, $"[legion-pve] resurrect target={targetId} item not enough");
            }

            if (saveEnabled)
            {
                PlayerState.AddItem(data, costItemId, -1, 0);
                hpMap[key] = 1.0;
                root["resurrectionCount"] = root.Int("resurrectionCount") + 1;
                if (usedSeasonItem) root["resurrectionSeasonCount"] = seasonUsed + 1;
                state.SaveUnderLock();
            }

            return new PveReply(Consts.OP_OK,
                [
                    new(12, Messages.BuildMid12ForState(data)),
                    new(171, BuildMid171(data, FlagManualData | FlagHpData)),
                    new(10, Messages.BuildMid10(163, Consts.OP_OK)),
                ],
                $"[legion-pve] resurrected target={targetId} costItem={costItemId}");
        });
    }

    /// <summary><c>mid=162 Clt_G_LegionPveEnd</c>：结束军团 PVE 战斗、结算首通/常规奖励与军功值。</summary>
    public PveReply End(PlayerState state, Messages.LegionPveEndReq req, bool saveEnabled)
    {
        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var root = Root(data, false);
            var mapId = root?.Int("manualMapId") ?? 0L;
            if (root is null || mapId == 0)
                return Fail(162, Consts.OP_LEGION_PVE_BATTLE_NOT_EXIST, "[legion-pve] end rejected: no active battle");

            var isWin = req.EndType == EndTypeWin;
            var records = new HashSet<long>(ReadLongList(root.Get("mapRecords") as List<object?>));
            var isFirstClear = isWin && !records.Contains(mapId);

            var rewards = new List<(long Id, long Count)>();
            long rewardSrc;
            if (isWin)
            {
                if (isFirstClear)
                {
                    rewards.Add((ActorLevelTable.ItemDiamond, 100L));
                    rewards.Add((ActorLevelTable.ItemGold, 50000L));
                    rewardSrc = Consts.SRC_LEGION_PVE_FIRST;
                }
                else
                {
                    rewards.Add((ActorLevelTable.ItemGold, 20000L));
                    rewardSrc = Consts.SRC_LEGION_PVE_NORMAL;
                }
            }
            else
            {
                rewards.Add((ActorLevelTable.ItemGold, 5000L));
                rewardSrc = Consts.SRC_LEGION_PVE_LOSE;
            }

            if (saveEnabled)
            {
                ApplyHpUpdates(root, req.CharactersHp, req.VehiclesHp);
                root["manualMapId"] = 0L;
                root["manualTeams"] = new List<object?>();
                root["manualBattleDataHex"] = "";
                if (isWin)
                {
                    records.Add(mapId);
                    root["mapRecords"] = records.OrderBy(x => x).Select(x => (object?)x).ToList();
                    var nextScore = root.Int("militaryScore") + (isFirstClear ? 200L : 100L);
                    root["militaryScore"] = nextScore;
                    root["militaryLevel"] = nextScore / 200L;
                }
                foreach (var (rid, rcnt) in rewards)
                    PlayerState.AddItem(data, rid, rcnt, 0);
                state.SaveUnderLock();
            }

            var frames = new List<GachaEngine.Message>
            {
                new(23, Messages.BuildMid23(rewards.ToArray(), rewardSrc, mapId)),
                new(12, Messages.BuildMid12ForState(data)),
                new(171, BuildMid171(data, FlagAll)),
                new(10, Messages.BuildMid10(162, Consts.OP_OK)),
            };
            return new PveReply(Consts.OP_OK, frames.ToArray(),
                $"[legion-pve] end map={mapId} win={PyFormat.Bool(isWin)} first={PyFormat.Bool(isFirstClear)} score={root.Int("militaryScore")}");
        });
    }

    private static PveReply Fail(int reqMid, int opResult, string logLine) =>
        new(opResult, [new(10, Messages.BuildMid10(reqMid, opResult))], logLine);

    private static void ApplyHpUpdates(OrderedMap root, Messages.LegionPveHpEntry[] charsHp, Messages.LegionPveHpEntry[] vehHp)
    {
        var cm = root.Map("charactersHp");
        foreach (var c in charsHp)
        {
            var key = PlayerState.Key(c.Id);
            if (float.IsFinite(c.Hp) && cm.ContainsKey(key)) cm[key] = (double)Math.Clamp(c.Hp, 0f, 1f);
        }
        var vm = root.Map("vehiclesHp");
        foreach (var v in vehHp)
        {
            var key = PlayerState.Key(v.Id);
            if (float.IsFinite(v.Hp) && vm.ContainsKey(key)) vm[key] = (double)Math.Clamp(v.Hp, 0f, 1f);
        }
    }

    private static long[] ReadLongList(List<object?>? raw) =>
        raw is null ? [] : raw.Select(J.Int).Where(x => x > 0).ToArray();

    private static Messages.LegionPveHpEntry[] ReadHpMap(OrderedMap? map)
    {
        if (map is null) return [];
        var list = new List<Messages.LegionPveHpEntry>(map.Count);
        foreach (var (k, v) in map)
            if (long.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) && id > 0)
                list.Add(new(id, ReadFloat(v)));
        return list.ToArray();
    }

    private static Messages.LegionPveTeamSnapshot[] LoadTeams(List<object?>? raw)
    {
        if (raw is null) return [];
        var list = new List<Messages.LegionPveTeamSnapshot>(raw.Count);
        foreach (var item in raw)
        {
            if (item is not OrderedMap m) continue;
            var units = ReadLongList(m.Get("unitIds") as List<object?>);
            list.Add(new(m.Int("commander"), units, [], []));
        }
        return list.ToArray();
    }

    private static float ReadFloat(object? value) => value switch
    {
        double d => (float)d,
        float f => f,
        long l => l,
        int i => i,
        _ => 0f,
    };
}
