using NldServer.Json;
using NldServer.Net;

namespace NldServer.Proto;

/// <summary>
/// 官服新手教程的出战单位（编队）配置，**按关卡 id 绑定**。
/// <para>
/// 数据来源：<c>capture/official_tutorial_full.pcap</c>（用户手动走完开场教学），
/// 由 <c>evidence/guide-audit/derive_level_teams.py</c> 把 <c>mid=26</c> 的下发
/// 与 <c>mid=18</c> 的通关记录交错比对推导得出。
/// </para>
/// <para>
/// 关键结论：编队是**跟着关卡走**的，不是跟着引导进度走。
/// 0-5 是唯一的载具关，第 5 格放 <c>300008</c>（全员上车）；
/// 其余四关都只有少量单位。
/// 旧实现按 <c>logic[25]</c> 选阶段，教程完成后进度恒为 999，
/// 于是每一关都拿到满编 + 载具，与官服不符。
/// </para>
/// </summary>
public static class TutorialTeam
{
    /// <summary>载具单位 id（官服第 5 格），只出现在 0-5 这一关。</summary>
    public const long VEHICLE_UNIT = 300008;

    /// <summary>
    /// 关卡 id → 出战单位（5 格槽位，第 5 格为载具位）。
    /// 由官服实测推导，见类注释。
    /// </summary>
    public static IReadOnlyDictionary<long, long[]> ByLevel { get; } = new Dictionary<long, long[]>
    {
        [100001] = [0, 0, 0, 0, 0],                                        // 0-1 空编队
        [100002] = [100005, 0, 0, 0, 0],                                   // 0-2 单兵
        [100003] = [0, 0, 100003, 0, 0],                                   // 0-3 换位单兵
        [100004] = [100005, 0, 100003, 0, 0],                              // 0-4 双兵
        [100005] = [100004, 100002, 100003, 100005, VEHICLE_UNIT],         // 0-5 载具关（全员上车）
    };

    /// <summary>
    /// 关卡 id → <c>MSG_TeamInfo.f6 playerSkills</c>（玩家技能）。
    /// <para>
    /// 官服实测：只有 0-5（载具关）把 f6 从 <c>[0,0,0]</c> 改成 <c>[915, 911, 0]</c>。
    /// 这两个技能就是战斗内右下角的**「全员上车」**等载具技能按钮；
    /// 不写 f6 时客户端不会渲染这些按钮，载具关就变成普通关。
    /// </para>
    /// </summary>
    public static IReadOnlyDictionary<long, long[]> SkillsByLevel { get; } = new Dictionary<long, long[]>
    {
        [100005] = [915, 911, 0],
    };

    /// <summary>关卡对应的编队；非教程关返回 null（保持官方回放原样）。</summary>
    public static long[]? ForLevel(long level) => ByLevel.TryGetValue(level, out var units) ? units : null;

    /// <summary>关卡对应的玩家技能；无特定配置时返回 null（沿用官方回放的 f6）。</summary>
    public static long[]? SkillsForLevel(long level) => SkillsByLevel.TryGetValue(level, out var skills) ? skills : null;

    /// <summary>
    /// 用指定编队替换 <paramref name="teams"/> 中 index=0 那条队伍的出战单位（f5），
    /// 可选同时替换玩家技能（f6）。其余字段保持官方回放原样。
    /// </summary>
    /// <param name="isAll">
    /// 是否写 <c>f1 isAll=1</c>。**进关链的 mid=26 官服不带这个字段**
    /// （实测 48B，直接以 <c>12 2e ...</c> 开头），只有登录全量帧才带。
    /// </param>
    public static byte[] BuildWithUnits(
        IReadOnlyList<Teams.TeamInfo> teams,
        long[] units,
        long[]? skills = null,
        bool isAll = false,
        IReadOnlyList<Teams.TeamInfo>? lbTeams = null)
    {
        var parts = new List<byte[]>();
        if (isAll) parts.Add(Wire.Vi(1, 1));
        foreach (var team in teams.OrderBy(t => t.Index))
        {
            if (team.Index != 0) { parts.Add(Wire.Ld(2, Teams.BuildInner(team))); continue; }
            var inner = new List<byte[]>();
            if (team.Index != 0) inner.Add(Wire.Vi(1, unchecked((ulong)team.Index)));
            if (team.Name.Length > 0) inner.Add(Wire.Ld(2, Utf8.Encode(team.Name)));
            if (team.Icon != 0) inner.Add(Wire.Vi(3, unchecked((ulong)team.Icon)));
            if (team.Commander != 0) inner.Add(Wire.Vi(4, unchecked((ulong)team.Commander)));
            inner.Add(Wire.Ld(5, Wire.Pack(units.Select(x => unchecked((ulong)x)))));
            var effectiveSkills = skills ?? team.PlayerSkills;
            if (effectiveSkills.Length > 0) inner.Add(Wire.Ld(6, Wire.Pack(effectiveSkills.Select(x => unchecked((ulong)x)))));
            parts.Add(Wire.Ld(2, Wire.Cat(inner)));
        }
        if (lbTeams is { Count: > 0 })
            foreach (var lb in lbTeams.OrderBy(t => t.Index))
                parts.Add(Wire.Ld(3, Teams.BuildInner(lb)));
        return Wire.Cat(parts);
    }
}
