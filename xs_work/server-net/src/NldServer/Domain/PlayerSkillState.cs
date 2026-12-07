using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 指挥官技能持久化状态存取（懒创建于 <c>savestate.json["playerSkills"]</c>，不改动 <see cref="PlayerState.Defaults"/> 以保证 G1/G2/G3 oracle 逐字节等价）。
/// </summary>
public static class PlayerSkillState
{
    public const string KeyPlayerSkills = "playerSkills";

    public static bool IsActive(OrderedMap data) => data.Get(KeyPlayerSkills) is OrderedMap;

    public static OrderedMap? SkillsMap(OrderedMap data, bool create) =>
        create
            ? (OrderedMap)data.SetDefault(KeyPlayerSkills, new OrderedMap())!
            : data.Get(KeyPlayerSkills) as OrderedMap;

    public static long GetStoredLevel(OrderedMap data, long skillId) =>
        SkillsMap(data, false) is { } map ? map.Int(PlayerState.Key(skillId)) : 0L;

    public static void SetLevel(OrderedMap data, long skillId, long level)
    {
        if (level <= 0)
        {
            if (SkillsMap(data, false) is { } existing)
                existing.Remove(PlayerState.Key(skillId));
            return;
        }
        SkillsMap(data, true)![PlayerState.Key(skillId)] = level;
    }

    public static long GetEffectiveLevel(OrderedMap data, long skillId)
    {
        if (!PlayerSkillData.TryGet(skillId, out var def)) return 0L;
        var stored = GetStoredLevel(data, skillId);
        if (stored > 0) return stored;
        var actorLevel = Math.Max(ActorLevelTable.MinLevel, data.Map("props").Int("8", ActorLevelTable.MinLevel));
        return actorLevel >= def.UnlockActorLevel ? 1L : 0L;
    }

    public static bool IsUnlocked(OrderedMap data, long skillId) => GetEffectiveLevel(data, skillId) > 0;

    public static List<(long Id, long Level)> GetEffectiveLevels(OrderedMap data)
    {
        var actorLevel = Math.Max(ActorLevelTable.MinLevel, data.Map("props").Int("8", ActorLevelTable.MinLevel));
        var stored = SkillsMap(data, false);
        var result = new List<(long Id, long Level)>(PlayerSkillData.All.Count);
        foreach (var def in PlayerSkillData.All)
        {
            var level = stored?.Int(PlayerState.Key(def.Id)) ?? 0L;
            if (level <= 0 && actorLevel >= def.UnlockActorLevel)
                level = 1L;
            if (level > 0)
                result.Add((def.Id, level));
        }
        return result;
    }

    public static long GetSumLevel(OrderedMap data)
    {
        long sum = 0;
        foreach (var (_, level) in GetEffectiveLevels(data))
            sum += level;
        return sum;
    }
}
