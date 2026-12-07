using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 编队系统权威领域服务：
/// <list type="bullet">
/// <item>常规编队（<c>mid=27 page=0</c>，槽位 <c>0..4</c>）与军团战专用编队（<c>mid=27 page=1</c>，槽位 <c>0..2</c>）。</item>
/// <item>进关多队伍选择与服务端校验（<c>mid=19 Clt_G_EnterLevel</c> → 进关链 <c>mid=26</c>）。</item>
/// <item>PVP 攻防专用编队（<c>mid=46 Clt_G_SetDefenceTeamForPvp</c> / <c>mid=190 Clt_G_SetAtkTeamForPvp</c> → <c>mid=51</c>）。</item>
/// <item>助战载具设置（<c>mid=198 Clt_G_SetAssistVehicle</c> → <c>props[24]</c> &amp; 名片 <c>mid=196 f12</c>）。</item>
/// </list>
/// </summary>
public static class TeamService
{
    public const string KeyLegionTeams = "legionTeams";
    public const string KeyPvpDefenceTeam = "pvpDefenceTeam";
    public const string KeyPvpAtkTeam = "pvpAtkTeam";

    public sealed record SaveTeamOutcome(int ResultCode, long Page, GachaEngine.Message[] Frames);
    public sealed record PvpTeamOutcome(int ResultCode, GachaEngine.Message[] Frames);

    /// <summary>
    /// 校验并保存常规/军团战编队（<c>mid=27 Clt_G_CreateTeam</c>）。
    /// 调用方须持有 <see cref="StateAccess.Gate"/>。
    /// </summary>
    public static SaveTeamOutcome SaveTeam(
        OrderedMap data,
        Teams.TeamInfo team,
        long page,
        bool strictValidate,
        bool saveEnabled,
        Func<List<Teams.TeamInfo>>? replayBaseline = null)
    {
        if (strictValidate)
        {
            var err = ValidateCreateTeam(data, team, page);
            if (err != Consts.OP_OK)
                return new(err, page, [new(10, Messages.BuildMid10(27, err))]);
        }

        if (!saveEnabled)
            return new(Consts.OP_OK, page, [new(10, Messages.BuildMid10(27))]);

        if (page == TeamData.PageLegionBattle)
        {
            var map = (OrderedMap)data.SetDefault(KeyLegionTeams, new OrderedMap())!;
            map[PlayerState.Key(team.Index)] = Teams.ToRecord(team);
            var body = Teams.BuildMid26([], isAll: false, lbTeams: [team]);
            return new(Consts.OP_OK, page,
            [
                new(26, body),
                new(10, Messages.BuildMid10(27))
            ]);
        }

        var teamsMap = (OrderedMap)data.SetDefault("teams", new OrderedMap())!;
        if (team.Index > 0 && !teamsMap.ContainsKey("0") && replayBaseline is not null)
        {
            var baseTeams = replayBaseline();
            if (baseTeams.Count > 0)
                teamsMap["0"] = Teams.ToRecord(baseTeams[0]);
        }
        teamsMap[PlayerState.Key(team.Index)] = Teams.ToRecord(team);
        var allPve = Teams.Load(data);
        var allLb = Teams.LoadLegion(data);
        var fullBody = Teams.BuildMid26(allPve, isAll: true, lbTeams: allLb);
        return new(Consts.OP_OK, page,
        [
            new(26, fullBody),
            new(10, Messages.BuildMid10(27))
        ]);
    }

    /// <summary>
    /// 校验常规/军团战编队创建或修改参数（<c>mid=27</c>）。
    /// </summary>
    public static int ValidateCreateTeam(OrderedMap data, Teams.TeamInfo team, long page)
    {
        if (page is not (TeamData.PagePve or TeamData.PageLegionBattle))
            return Consts.OP_TEAM_CREATE_INDEX_ERROR;

        var maxCount = page == TeamData.PagePve ? TeamData.MaxTeamCount : TeamData.MaxLegionTeamCount;
        if (team.Index < 0 || team.Index >= maxCount)
            return Consts.OP_TEAM_CREATE_INDEX_ERROR;

        if (Utf8.Encode(team.Name).Length > TeamData.MaxTeamNameBytes)
            return Consts.OP_TEAM_NAME_TOO_LONG;

        if (team.Icon != 0 && !TeamData.IsValidTeamMark(team.Icon))
            return Consts.OP_TEAM_MARK_NOT_EXIST;

        var skillErr = ValidatePlayerSkills(data, team.PlayerSkills, Consts.OP_TEAM_PLAYER_SKILL_ID_ERROR, Consts.OP_TEAM_PLAYER_SKILL_INVALID, requireUnlocked: true);
        if (skillErr != Consts.OP_OK)
            return skillErr;

        var hasAnyUnit = team.Commander > 0 || team.UnitIds.Any(id => id > 0);
        if (!hasAnyUnit)
            return page == TeamData.PagePve && team.Index == 0 ? Consts.OP_TEAM_MEMBER_EMPTY : Consts.OP_OK;

        if (team.UnitIds.Length > TeamData.MaxTeamMember)
            return Consts.OP_TEAM_CHARACTER_COUNT_ERROR;

        var chars = data.Map("chars");
        var checkOwnership = chars.Count > 0;
        var seenUnits = new HashSet<long>();

        if (team.Commander > 0)
        {
            if (!StageData.TryGetCharacterJob(team.Commander, out var cmdJob))
                return Consts.OP_TEAM_CHARACTER_ID_ERROR;
            if (cmdJob != 0)
                return Consts.OP_TEAM_CHARACTER_NOT_COMMANDER;
            if (checkOwnership && !chars.ContainsKey(PlayerState.Key(team.Commander)))
                return Consts.OP_TEAM_CHARACTER_NOT_EXIST;
            seenUnits.Add(team.Commander);
        }

        var charCount = 0;
        var vehicleCount = 0;
        foreach (var uid in team.UnitIds)
        {
            if (uid < 0) return Consts.OP_TEAM_CHARACTER_ID_ERROR;
            if (uid == 0) continue;
            if (!seenUnits.Add(uid))
                return Consts.OP_LEVEL_UNIT_REPEAT;

            if (TeamData.IsVehicleId(uid))
            {
                if (!TeamData.IsKnownVehicle(uid) || !PlayerState.HasVehicle(data, uid))
                    return Consts.OP_TEAM_VEHICLE_NOT_EXIST;
                vehicleCount++;
                if (vehicleCount > TeamData.MaxNormalVehicles)
                    return Consts.OP_TEAM_VEHICLE_COUNT_ERROR;
            }
            else
            {
                if (!StageData.TryGetCharacterJob(uid, out var job))
                    return Consts.OP_TEAM_CHARACTER_ID_ERROR;
                if (job == 0)
                    return Consts.OP_TEAM_CHARACTER_JOB_ERROR;
                if (checkOwnership && !chars.ContainsKey(PlayerState.Key(uid)))
                    return Consts.OP_TEAM_CHARACTER_NOT_EXIST;
                charCount++;
                if (charCount > TeamData.MaxNormalCharacters)
                    return Consts.OP_TEAM_CHARACTER_COUNT_ERROR;
            }
        }

        if (page == TeamData.PageLegionBattle)
        {
            foreach (var other in Teams.LoadLegion(data))
            {
                if (other.Index == team.Index) continue;
                if (other.Commander > 0 && seenUnits.Contains(other.Commander))
                    return Consts.OP_LEVEL_UNIT_REPEAT;
                foreach (var otherUnit in other.UnitIds)
                    if (otherUnit > 0 && seenUnits.Contains(otherUnit))
                        return Consts.OP_LEVEL_UNIT_REPEAT;
            }
        }

        return Consts.OP_OK;
    }

    /// <summary>
    /// 校验进关请求（<c>mid=19</c>）所选编队及助战载具合法性，并返回应随进关链下发的目标队伍。
    /// 调用方须持有 <see cref="StateAccess.Gate"/>。
    /// </summary>
    public static bool ValidateEnterTeam(
        OrderedMap data,
        long levelId,
        long teamIndex,
        bool tutorialTeamEnabled,
        out Teams.TeamInfo? resolvedTeam,
        out int opResult)
    {
        resolvedTeam = null;
        opResult = Consts.OP_OK;

        if (tutorialTeamEnabled && TutorialTeam.ForLevel(levelId) is not null)
            return true;

        if (teamIndex < 0 || teamIndex >= TeamData.MaxTeamCount)
        {
            opResult = Consts.OP_TEAM_NOT_EXIST;
            return false;
        }

        // 剧情纯演出关（Gameplay=1/8）、角色试用关（Gameplay=7）以及配置了固定试用编队（RoleTestTeamId>0）的关卡无需校验玩家自有战斗编队。
        if (StageData.TryGetLevel(levelId, out var lv) && (lv.Gameplay is 1 or 7 or 8 || lv.RoleTestTeamId > 0))
            return true;

        var teamsMap = data.Get("teams") as OrderedMap;
        var key = PlayerState.Key(teamIndex);
        if (teamsMap is null || !teamsMap.ContainsKey(key))
        {
            // 未保存过任何编队且请求默认主队(0)时放行，兼容无 teams 键存档回落官方基线队伍。
            if (teamIndex == 0 && (teamsMap is null || teamsMap.Count == 0))
                return true;
            opResult = Consts.OP_TEAM_NOT_EXIST;
            return false;
        }

        var team = Teams.FromRecord((OrderedMap)teamsMap.Get(key)!);
        var hasAny = team.Commander > 0 || team.UnitIds.Any(id => id > 0);
        if (!hasAny)
        {
            opResult = Consts.OP_TEAM_MEMBER_EMPTY;
            return false;
        }

        var chars = data.Map("chars");
        var checkOwnership = chars.Count > 0;
        if (team.Commander > 0 && checkOwnership && !chars.ContainsKey(PlayerState.Key(team.Commander)))
        {
            opResult = Consts.OP_TEAM_CHARACTER_NOT_EXIST;
            return false;
        }

        foreach (var uid in team.UnitIds)
        {
            if (uid <= 0) continue;
            if (TeamData.IsVehicleId(uid))
            {
                if (!PlayerState.HasVehicle(data, uid))
                {
                    opResult = Consts.OP_TEAM_VEHICLE_NOT_EXIST;
                    return false;
                }
            }
            else if (checkOwnership && !chars.ContainsKey(PlayerState.Key(uid)))
            {
                opResult = Consts.OP_TEAM_CHARACTER_NOT_EXIST;
                return false;
            }
        }

        // 若玩家设置了助战载具，核验该助战载具当前仍有效持有。
        var assistVehicleId = data.Map("props").Int(PlayerState.Key(Consts.PROP_ASSIST_VEHICLE_ID));
        if (assistVehicleId > 0 && !PlayerState.HasVehicle(data, assistVehicleId))
        {
            opResult = Consts.OP_TEAM_VEHICLE_NOT_EXIST;
            return false;
        }

        resolvedTeam = team;
        return true;
    }

    /// <summary>
    /// 校验并设置 PVP 防守编队（<c>mid=46 Clt_G_SetDefenceTeamForPvp</c>）。
    /// 调用方须持有 <see cref="StateAccess.Gate"/>。
    /// </summary>
    public static PvpTeamOutcome SetDefenceTeamForPvp(
        OrderedMap data,
        Messages.SetPvpTeamReq req,
        byte[]? replayMid51Body,
        bool saveEnabled)
    {
        var err = ValidatePvpTeam(data, req);
        if (err != Consts.OP_OK)
            return new(err, [new(10, Messages.BuildMid10(46, err))]);

        if (!saveEnabled)
            return new(Consts.OP_OK, [new(10, Messages.BuildMid10(46))]);

        data[KeyPvpDefenceTeam] = ToPvpRecord(req);
        var mid51 = PvpService.BuildLoginMid51(data, replayMid51Body ?? []);
        return new(Consts.OP_OK,
        [
            new(51, mid51),
            new(10, Messages.BuildMid10(46))
        ]);
    }

    /// <summary>
    /// 校验并设置 PVP 进攻编队（<c>mid=190 Clt_G_SetAtkTeamForPvp</c>）。
    /// 调用方须持有 <see cref="StateAccess.Gate"/>。
    /// </summary>
    public static PvpTeamOutcome SetAtkTeamForPvp(
        OrderedMap data,
        Messages.SetPvpTeamReq req,
        byte[]? replayMid51Body,
        bool saveEnabled)
    {
        var err = ValidatePvpTeam(data, req);
        if (err != Consts.OP_OK)
            return new(err, [new(10, Messages.BuildMid10(190, err))]);

        if (!saveEnabled)
            return new(Consts.OP_OK, [new(10, Messages.BuildMid10(190))]);

        data[KeyPvpAtkTeam] = ToPvpRecord(req);
        var mid51 = PvpService.BuildLoginMid51(data, replayMid51Body ?? []);
        return new(Consts.OP_OK,
        [
            new(51, mid51),
            new(10, Messages.BuildMid10(190))
        ]);
    }

    /// <summary>
    /// 校验并设置个人名片助战载具（<c>mid=198 Clt_G_SetAssistVehicle</c>）。
    /// 调用方须持有 <see cref="StateAccess.Gate"/>。
    /// </summary>
    public static PvpTeamOutcome SetAssistVehicle(OrderedMap data, long vehicleId, bool saveEnabled)
    {
        if (vehicleId < 0 || (vehicleId > 0 && (!TeamData.IsKnownVehicle(vehicleId) || !PlayerState.HasVehicle(data, vehicleId))))
            return new(Consts.OP_VEHICLE_NOT_EXIST, [new(10, Messages.BuildMid10(198, Consts.OP_VEHICLE_NOT_EXIST))]);

        if (!saveEnabled)
            return new(Consts.OP_OK, [new(10, Messages.BuildMid10(198))]);

        var key = PlayerState.Key(Consts.PROP_ASSIST_VEHICLE_ID);
        data.Map("props")[key] = vehicleId;
        var deltaProps = new OrderedMap { [key] = vehicleId };
        return new(Consts.OP_OK,
        [
            new(11, Messages.BuildMid11(deltaProps, new OrderedMap(), isAll: 0)),
            new(10, Messages.BuildMid10(198))
        ]);
    }

    /// <summary>
    /// 为登录全量或实时下发构造 <c>mid=51 G_Clt_ActorPvp</c>：
    /// 仅当存档包含 <c>pvpDefenceTeam</c> 或 <c>pvpAtkTeam</c> 时补写 <c>f1 datas</c> / <c>f15 atk_data</c>，否则原样返回。
    /// </summary>
    public static byte[] BuildLoginActorPvp(OrderedMap data, byte[] replayBody)
    {
        byte[]? defenceBytes = null;
        if (data.Get(KeyPvpDefenceTeam) is OrderedMap defRec)
        {
            var d = FromPvpRecord(defRec);
            defenceBytes = Messages.BuildPvpDefenceData(data, d.Commander, d.UnitIds, d.PlayerSkills, d.TeamDataRaw);
        }

        byte[]? atkBytes = null;
        if (data.Get(KeyPvpAtkTeam) is OrderedMap atkRec)
        {
            var a = FromPvpRecord(atkRec);
            atkBytes = Messages.BuildPvpAtkData(a.Commander, a.UnitIds, a.PlayerSkills, a.TeamDataRaw);
        }

        if (defenceBytes is null && atkBytes is null)
            return replayBody;

        return Messages.BuildMid51ActorPvp(replayBody, defenceBytes, atkBytes);
    }

    public static int ValidatePvpTeam(OrderedMap data, Messages.SetPvpTeamReq req)
    {
        var actorLevel = data.Map("props").Int("8", ActorLevelTable.MinLevel);
        if (actorLevel < TeamData.PvpMinLevel)
            return Consts.OP_PVP_LEVEL_ERROR;

        var hasAnyUnit = req.Commander > 0 || req.UnitIds.Any(id => id > 0);
        if (!hasAnyUnit)
            return Consts.OP_PVP_NEED_CHARACTER_OR_VEHICLE;

        var skillErr = ValidatePlayerSkills(data, req.PlayerSkills, Consts.OP_TEAM_PLAYER_SKILL_ID_ERROR, Consts.OP_TEAM_PLAYER_SKILL_INVALID, requireUnlocked: true);
        if (skillErr != Consts.OP_OK)
            return skillErr;

        if (req.TeamDataRaw.Length > 0)
        {
            try
            {
                var td = Messages.ParsePvpTeamData(req.TeamDataRaw);
                if (td.UnitsIds.Length != td.UnitsCell.Length)
                    return Consts.OP_PVP_TEAM_DATA_NOT_EXIST;
            }
            catch (FormatException)
            {
                return Consts.OP_PVP_TEAM_DATA_NOT_EXIST;
            }
        }

        var chars = data.Map("chars");
        var checkOwnership = chars.Count > 0;
        var seenChars = new HashSet<long>();
        var seenVehicles = new HashSet<long>();

        if (req.Commander > 0)
        {
            if (!StageData.TryGetCharacterJob(req.Commander, out var cmdJob))
                return Consts.OP_PVP_CHARACTER_NOT_EXIST;
            if (cmdJob != 0)
                return Consts.OP_TEAM_CHARACTER_NOT_COMMANDER;
            if (checkOwnership && !chars.ContainsKey(PlayerState.Key(req.Commander)))
                return Consts.OP_PVP_CHARACTER_NOT_EXIST;
            seenChars.Add(req.Commander);
        }

        var charCount = 0;
        var vehicleCount = 0;
        foreach (var uid in req.UnitIds)
        {
            if (uid < 0) return Consts.OP_PVP_CHARACTER_NOT_EXIST;
            if (uid == 0) continue;

            if (TeamData.IsVehicleId(uid))
            {
                if (!seenVehicles.Add(uid))
                    return Consts.OP_PVP_VEHICLE_DUPLICATE;
                if (!TeamData.IsKnownVehicle(uid) || !PlayerState.HasVehicle(data, uid))
                    return Consts.OP_PVP_VEHICLE_NOT_EXIST;
                vehicleCount++;
                if (vehicleCount > TeamData.PvpMaxVehicles)
                    return Consts.OP_PVP_VEHICLE_COUNT_ERROR;
            }
            else
            {
                if (!seenChars.Add(uid))
                    return Consts.OP_PVP_CHARACTER_DUPLICATE;
                if (!StageData.TryGetCharacterJob(uid, out var job))
                    return Consts.OP_PVP_CHARACTER_NOT_EXIST;
                if (job == 0)
                    return Consts.OP_TEAM_CHARACTER_JOB_ERROR;
                if (checkOwnership && !chars.ContainsKey(PlayerState.Key(uid)))
                    return Consts.OP_PVP_CHARACTER_NOT_EXIST;
                charCount++;
                if (charCount > TeamData.PvpMaxCharacters)
                    return Consts.OP_PVP_CHARACTER_COUNT_ERROR;
            }
        }

        return Consts.OP_OK;
    }

    internal static int ValidatePlayerSkills(IReadOnlyList<long> skills, int idErrorCode, int dupErrorCode) =>
        ValidatePlayerSkills(null, skills, idErrorCode, dupErrorCode, requireUnlocked: false);

    internal static int ValidatePlayerSkills(
        OrderedMap? data,
        IReadOnlyList<long> skills,
        int idErrorCode,
        int dupErrorCode,
        bool requireUnlocked)
    {
        if (skills.Count > TeamData.MaxTeamPlayerSkill)
            return idErrorCode;
        var seen = new HashSet<long>();
        foreach (var sid in skills)
        {
            if (sid < 0) return idErrorCode;
            if (sid == 0) continue;
            if (!TeamData.IsValidPlayerSkill(sid))
                return idErrorCode;
            if (!seen.Add(sid))
                return dupErrorCode;
            if (requireUnlocked && data is not null && !PlayerSkillState.IsUnlocked(data, sid))
                return dupErrorCode;
        }
        return Consts.OP_OK;
    }

    private static OrderedMap ToPvpRecord(Messages.SetPvpTeamReq req) => new()
    {
        ["commander"] = req.Commander,
        ["unitIds"] = req.UnitIds.Cast<object?>().ToList(),
        ["playerSkills"] = req.PlayerSkills.Cast<object?>().ToList(),
        ["teamDataHex"] = req.TeamDataRaw.Length > 0 ? Convert.ToHexString(req.TeamDataRaw).ToLowerInvariant() : ""
    };

    private static Messages.SetPvpTeamReq FromPvpRecord(OrderedMap rec)
    {
        static long[] Numbers(object? value) => value is List<object?> list ? list.Select(J.Int).ToArray() : [];
        var hex = J.Str(rec.Get("teamDataHex", ""));
        byte[] teamData = [];
        if (hex.Length > 0)
        {
            try { teamData = Convert.FromHexString(hex); }
            catch (FormatException) { }
        }
        return new(rec.Int("commander"), Numbers(rec.Get("unitIds")), Numbers(rec.Get("playerSkills")), teamData);
    }
}
