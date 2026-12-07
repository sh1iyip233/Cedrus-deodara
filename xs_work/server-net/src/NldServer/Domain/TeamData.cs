using System.Collections.Frozen;

namespace NldServer.Domain;

/// <summary>
/// 编队系统静态配置（来源于客户端 <c>DataGlobal</c> / <c>DataTeamMark</c> / <c>DataPlayerSkill</c> / <c>DataVehicle</c>）。
/// </summary>
public static class TeamData
{
    public const int PagePve = 0;
    public const int PageLegionBattle = 1;

    public const int MaxTeamCount = 5;
    public const int MaxLegionTeamCount = 3;
    public const int MaxTeamMember = 7;
    public const int MaxTeamNameBytes = 24;
    public const int MaxTeamPlayerSkill = 3;

    public const int MaxNormalCharacters = 6;
    public const int MaxNormalVehicles = 1;
    public const int TrainingMaxCharacters = 6;
    public const int TrainingMaxVehicles = 1;
    public const int PvpMinLevel = 10;
    public const int PvpMaxCharacters = 6;
    public const int PvpMaxVehicles = 1;

    public const long DefaultTeamIcon = 510010;
    public const string DefaultTeamName = "默认队伍";

    /// <summary>
    /// 合法队标集合（<c>DataTeamMark</c> 全部 15 条配置）。
    /// </summary>
    public static FrozenSet<long> ValidTeamMarks { get; } = new long[]
    {
        510001L, 510002L, 510003L, 510004L, 510005L, 510006L, 510008L,
        510010L, 510011L, 510012L, 510013L, 510015L, 510016L, 510020L, 510021L
    }.ToFrozenSet();

    /// <summary>
    /// 合法指挥官玩家技能集合（<c>DataPlayerSkill</c> 911..919）。
    /// </summary>
    public static FrozenSet<long> ValidPlayerSkills => PlayerSkillData.ValidSkillIds;

    public static bool IsVehicleId(long unitId) => unitId >= 300000L;

    public static bool IsKnownVehicle(long vehicleId) => DispatchData.VehicleFactions.ContainsKey(vehicleId);

    public static bool IsValidTeamMark(long iconId) => ValidTeamMarks.Contains(iconId);

    public static bool IsValidPlayerSkill(long skillId) => PlayerSkillData.IsValidSkill(skillId);

    public static bool IsCommander(long characterId) =>
        StageData.TryGetCharacterJob(characterId, out var job) && job == 0;

    public static bool IsNonCommanderCharacter(long characterId) =>
        StageData.TryGetCharacterJob(characterId, out var job) && job > 0;
}
