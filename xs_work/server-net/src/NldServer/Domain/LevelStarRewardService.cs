using System.Globalization;
using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 星级收集奖励：章节星级档位（mid=24 Clt_G_GroupReward）与单关 1/2/3 星奖励（mid=180 Clt_G_LevelStarReward）。
/// <para>
/// 存档为**惰性**键（不进 <see cref="PlayerState.Defaults"/>，否则会破坏 G2/G3 的逐字节存档闸门）：
/// <c>levelGroups[groupId]</c> = 已领章节档位位掩码（bit i = StarList[i]，与客户端
/// <c>LevelGroupInfo.IsGetReward</c> 的 <c>(1 &lt;&lt; i) &amp; flag</c> 一致）；
/// <c>levelStarRewards[levelId]</c> = 已领单关星级位掩码（bit j = 第 j+1 颗星）。
/// </para>
/// </summary>
public static class LevelStarRewardService
{
    // NLDPB.ItemSource：LevelPassStar1..3 = 2..4，ChapterStar = 5。
    public const long SrcStar1 = 2, SrcChapterStar = 5;
    public const long StatusNone = 0, StatusDone = 1, StatusRewarded = 2;

    public sealed record Group(int Id, long[] Stars, (long Id, long Count)[][] Rewards);
    public sealed record LevelCfg(long Id, int GroupId, (long Id, long Count)[][] Rewards);

    private static readonly Dictionary<int, Group> Groups = LoadGroups();
    private static readonly Dictionary<long, LevelCfg> Levels = LoadLevels();
    private static readonly Dictionary<int, List<long>> GroupLevels = Levels.Values
        .GroupBy(l => l.GroupId).ToDictionary(g => g.Key, g => g.Select(l => l.Id).Order().ToList());

    private static (long Id, long Count)[] ParseReward(string text) => text.Length == 0 ? [] : text.Split('+').Select(part =>
    {
        var pair = part.Split('*');
        return (long.Parse(pair[0], CultureInfo.InvariantCulture), long.Parse(pair[1], CultureInfo.InvariantCulture));
    }).ToArray();

    private static Dictionary<int, Group> LoadGroups() => LevelStarRewardData.Groups.Select(line =>
    {
        var p = line.Split(':');
        return new Group(int.Parse(p[0], CultureInfo.InvariantCulture),
            p[1].Split(',').Select(s => long.Parse(s, CultureInfo.InvariantCulture)).ToArray(),
            p[2].Split('|').Select(ParseReward).ToArray());
    }).ToDictionary(g => g.Id);

    private static Dictionary<long, LevelCfg> LoadLevels() => LevelStarRewardData.Levels.Select(line =>
    {
        var p = line.Split(':');
        return new LevelCfg(long.Parse(p[0], CultureInfo.InvariantCulture), int.Parse(p[1], CultureInfo.InvariantCulture),
            p[2].Split('|').Select(ParseReward).ToArray());
    }).ToDictionary(l => l.Id);

    public static bool HasLevel(long levelId) => Levels.ContainsKey(levelId);
    public static Group? GetGroup(long groupId) => groupId is > 0 and <= int.MaxValue ? Groups.GetValueOrDefault((int)groupId) : null;

    private static long Mask(OrderedMap data, string table, long id) =>
        data.Get(table) is OrderedMap map ? J.Int(map.Get(PlayerState.Key(id), 0L)) : 0L;

    private static void SetMask(OrderedMap data, string table, long id, long mask)
    {
        var map = (OrderedMap)data.SetDefault(table, new OrderedMap())!;
        map[PlayerState.Key(id)] = mask;
    }

    public static long GroupMask(OrderedMap data, long groupId) => Mask(data, "levelGroups", groupId);
    public static long LevelMask(OrderedMap data, long levelId) => Mask(data, "levelStarRewards", levelId);

    /// <summary>存档中某关已获得的星（0/1 标志，长度 3）。</summary>
    public static long[] LevelStars(OrderedMap data, long levelId)
    {
        if (data.Map("levels").Get(PlayerState.Key(levelId)) is not List<object?> { Count: > 1 } rec || rec[1] is not List<object?> stars) return new long[3];
        return stars.Select(J.Int).Concat(new long[3]).Take(3).Select(x => x != 0 ? 1L : 0L).ToArray();
    }

    /// <summary>章节累计星数 = 该章节组内所有关卡已获得的星之和（与客户端 LevelGroupInfo.Score 同口径）。</summary>
    public static long GroupScore(OrderedMap data, int groupId) =>
        GroupLevels.TryGetValue(groupId, out var ids) ? ids.Sum(id => LevelStars(data, id).Sum()) : 0L;

    /// <summary>MSG_LevelInfo.totalCollectStartsReward（f8）：0 未达成 / 1 可领取 / 2 已领取。关卡无星级奖励配置时返回 null。</summary>
    public static long[]? CollectState(OrderedMap data, long levelId)
    {
        if (!Levels.TryGetValue(levelId, out var cfg) || cfg.Rewards.All(r => r.Length == 0)) return null;
        var stars = LevelStars(data, levelId); var mask = LevelMask(data, levelId);
        return Enumerable.Range(0, 3).Select(j => stars[j] == 0 ? StatusNone : (mask & (1L << j)) != 0 ? StatusRewarded : StatusDone).ToArray();
    }

    /// <summary>已领取章节档位非 0 的章节，用于 mid=18 的 f5 groups。</summary>
    public static IEnumerable<(long GroupId, long Mask)> ClaimedGroups(OrderedMap data) =>
        data.Get("levelGroups") is OrderedMap map
            ? map.Select(kv => (long.Parse(kv.Key, CultureInfo.InvariantCulture), J.Int(kv.Value))).Where(x => x.Item2 != 0).OrderBy(x => x.Item1).ToList()
            : [];

    public sealed class ClaimResult
    {
        public int ResultCode;
        /// <summary>按 ItemSource 汇总的发放明细（5=章节星级，2..4=单关 1..3 星）。</summary>
        public SortedDictionary<long, SortedDictionary<long, long>> BySource { get; } = [];
        public SortedSet<long> ChangedLevels { get; } = [];
        public SortedSet<long> ChangedGroups { get; } = [];
        public TaskTracker? TaskTracker { get; set; }
        public bool Granted => BySource.Count > 0;
        internal void Add(long source, (long Id, long Count) reward)
        {
            if (!BySource.TryGetValue(source, out var items)) BySource[source] = items = [];
            items[reward.Id] = items.GetValueOrDefault(reward.Id) + reward.Count;
        }
    }

    private static void ClaimTier(OrderedMap data, Group group, int tier, ClaimResult result, long expiry)
    {
        var mask = GroupMask(data, group.Id);
        SetMask(data, "levelGroups", group.Id, mask | (1L << tier));
        var track = TaskService.IsActive(data);
        result.TaskTracker ??= track ? new TaskTracker() : null;
        foreach (var reward in group.Rewards[tier])
        {
            ItemLedger.AddItem(data, reward.Id, reward.Count, track: track, tracker: result.TaskTracker, expiry: expiry);
            result.Add(SrcChapterStar, reward);
        }
        result.ChangedGroups.Add(group.Id);
    }

    private static void ClaimStar(OrderedMap data, LevelCfg cfg, int star, ClaimResult result, long expiry)
    {
        SetMask(data, "levelStarRewards", cfg.Id, LevelMask(data, cfg.Id) | (1L << star));
        var track = TaskService.IsActive(data);
        result.TaskTracker ??= track ? new TaskTracker() : null;
        foreach (var reward in cfg.Rewards[star])
        {
            ItemLedger.AddItem(data, reward.Id, reward.Count, track: track, tracker: result.TaskTracker, expiry: expiry);
            result.Add(SrcStar1 + star, reward);
        }
        result.ChangedLevels.Add(cfg.Id);
    }

    private static bool StarClaimable(OrderedMap data, LevelCfg cfg, int star) =>
        cfg.Rewards[star].Length > 0 && LevelStars(data, cfg.Id)[star] != 0 && (LevelMask(data, cfg.Id) & (1L << star)) == 0;

    /// <summary>mid=24：star&gt;0 领取对应档位；star==0（「全部领取」）领取该章节全部可领的档位与单关星级奖励（兼容仅含单关星级奖励的资源关组）。</summary>
    public static ClaimResult ClaimGroup(OrderedMap data, long groupId, long star, long expiry)
    {
        var result = new ClaimResult { ResultCode = Consts.OP_LEVEL_NO_REWARDS };
        if (groupId is <= 0 or > int.MaxValue) return result;
        var group = GetGroup(groupId);
        var gid = (int)groupId;
        if (star > 0)
        {
            if (group is null) return result;
            var tier = Array.IndexOf(group.Stars, star);
            if (tier < 0 || GroupScore(data, group.Id) < star || (GroupMask(data, group.Id) & (1L << tier)) != 0) return result;
            ClaimTier(data, group, tier, result, expiry);
        }
        else
        {
            if (group is not null)
            {
                var score = GroupScore(data, group.Id);
                for (var tier = 0; tier < group.Stars.Length; tier++)
                    if (score >= group.Stars[tier] && (GroupMask(data, group.Id) & (1L << tier)) == 0) ClaimTier(data, group, tier, result, expiry);
            }
            if (GroupLevels.TryGetValue(gid, out var levelIds))
                foreach (var id in levelIds)
                    for (var j = 0; j < 3; j++)
                        if (StarClaimable(data, Levels[id], j)) ClaimStar(data, Levels[id], j, result, expiry);
        }
        if (result.Granted)
        {
            result.ResultCode = 0;
            if (result.TaskTracker is not null) TaskService.EvaluateAll(data, result.TaskTracker);
        }
        return result;
    }

    /// <summary>mid=180：领取单关第 levelStar（1..3）颗星的奖励。</summary>
    public static ClaimResult ClaimLevel(OrderedMap data, long levelId, long levelStar, long expiry)
    {
        var result = new ClaimResult { ResultCode = Consts.OP_LEVEL_NO_REWARDS };
        if (!Levels.TryGetValue(levelId, out var cfg) || levelStar is < 1 or > 3) return result;
        var j = (int)levelStar - 1;
        if (!StarClaimable(data, cfg, j)) return result;
        ClaimStar(data, cfg, j, result, expiry);
        result.ResultCode = 0;
        if (result.TaskTracker is not null) TaskService.EvaluateAll(data, result.TaskTracker);
        return result;
    }
}
