using System.Collections.Frozen;

namespace NldServer.Domain;

public sealed record ActorLevelEntry(int Level, long Exp, int MaxEnergy, int RewardEnergy, int MaxFriend);

public sealed record ActorExpGainResult(int OldLevel, long OldExp, int NewLevel, long NewExp, long ExpGained, long RewardEnergy);

/// <summary>
/// 指挥官等级经验表（Lv 1..60）及各关卡指挥官经验配置（来自官方客户端配置数据）。
/// </summary>
public static class ActorLevelTable
{
    public const int MinLevel = 1;
    public const int MaxLevel = 60;
    public const int CharacterLevelOffset = 10;
    public const int CharacterMaxLevel = 60;

    public const long ItemGold = 1;
    public const long ItemDiamond = 2;
    public const long ItemHeroExp = 3;
    public const long ItemStamina = 4;
    public const long ItemActorExp = 1000;

    public static IReadOnlyList<ActorLevelEntry> Entries { get; } =
    [
        new(1, 0L, 200, 0, 25),
        new(2, 100L, 205, 60, 25),
        new(3, 200L, 210, 60, 25),
        new(4, 290L, 215, 60, 25),
        new(5, 390L, 220, 60, 25),
        new(6, 480L, 225, 60, 25),
        new(7, 580L, 230, 60, 25),
        new(8, 670L, 235, 60, 25),
        new(9, 770L, 240, 60, 25),
        new(10, 860L, 245, 60, 25),
        new(11, 960L, 250, 60, 30),
        new(12, 1050L, 255, 60, 30),
        new(13, 1210L, 260, 60, 30),
        new(14, 1340L, 265, 60, 30),
        new(15, 1480L, 270, 60, 30),
        new(16, 1610L, 275, 60, 30),
        new(17, 1740L, 280, 60, 30),
        new(18, 1880L, 285, 60, 30),
        new(19, 2010L, 290, 60, 30),
        new(20, 2140L, 295, 60, 30),
        new(21, 2280L, 300, 60, 35),
        new(22, 2410L, 305, 60, 35),
        new(23, 2570L, 310, 60, 35),
        new(24, 2730L, 315, 60, 35),
        new(25, 2890L, 320, 60, 35),
        new(26, 3050L, 325, 60, 35),
        new(27, 3210L, 330, 60, 35),
        new(28, 3370L, 335, 60, 35),
        new(29, 3530L, 340, 60, 35),
        new(30, 3690L, 345, 60, 35),
        new(31, 3850L, 350, 60, 40),
        new(32, 4010L, 355, 60, 40),
        new(33, 5280L, 360, 60, 40),
        new(34, 6550L, 365, 60, 40),
        new(35, 7820L, 370, 60, 40),
        new(36, 9090L, 375, 60, 40),
        new(37, 10360L, 380, 60, 40),
        new(38, 11630L, 385, 60, 40),
        new(39, 12900L, 390, 60, 40),
        new(40, 14170L, 395, 60, 40),
        new(41, 15440L, 400, 60, 45),
        new(42, 16710L, 405, 60, 45),
        new(43, 18670L, 410, 60, 45),
        new(44, 20620L, 415, 60, 45),
        new(45, 22580L, 420, 60, 45),
        new(46, 24540L, 425, 60, 45),
        new(47, 26490L, 430, 60, 45),
        new(48, 28450L, 435, 60, 45),
        new(49, 30410L, 440, 60, 45),
        new(50, 32370L, 445, 60, 45),
        new(51, 34320L, 450, 60, 50),
        new(52, 36280L, 455, 60, 50),
        new(53, 39010L, 460, 60, 50),
        new(54, 41730L, 465, 60, 50),
        new(55, 44450L, 470, 60, 50),
        new(56, 47180L, 475, 60, 50),
        new(57, 49900L, 480, 60, 50),
        new(58, 52630L, 485, 60, 50),
        new(59, 55350L, 490, 60, 50),
        new(60, 58070L, 500, 60, 50),
    ];

    private readonly record struct StageRule(long Exp, int StaminaCost, int MaxSweep);

    private static StageRule S(int cost, int maxSweep = 10) => new(cost * 10L, cost, maxSweep);

    // 源自客户端 cfg.LevelCfg.DataLevel（hit_1.bin + levelcfg_level.merged.json）：
    // 含全部 318 个消耗/经验关卡、4 个 0 消耗 3 次扫荡 Boss 关及 340001；其余剧情/训练关见 TaskCfg.LevelDifficulty（均为 0 消耗、不可扫荡）。
    private static readonly FrozenDictionary<long, StageRule> StageRules = new Dictionary<long, StageRule>
    {
        [100001L] = S(20), [100002L] = S(20), [100003L] = S(20), [100004L] = S(20), [100005L] = S(20), [100101L] = S(20),
        [100102L] = S(20), [100103L] = S(20), [100104L] = S(20), [100105L] = S(20), [100106L] = S(20), [100107L] = S(20),
        [100108L] = S(20), [100109L] = S(20), [100110L] = S(20), [100201L] = S(20), [100202L] = S(20), [100203L] = S(20),
        [100204L] = S(20), [100205L] = S(20), [100206L] = S(20), [100207L] = S(20), [100208L] = S(20), [100209L] = S(20),
        [100210L] = S(20), [100301L] = S(20), [100302L] = S(20), [100303L] = S(20), [100304L] = S(20), [100305L] = S(20),
        [100306L] = S(20), [100307L] = S(20), [100308L] = S(20), [100309L] = S(20), [100310L] = S(20), [100401L] = S(20),
        [100402L] = S(20), [100403L] = S(20), [100404L] = S(20), [100405L] = S(20), [100406L] = S(20), [100407L] = S(20),
        [100408L] = S(20), [100409L] = S(20), [100410L] = S(20), [100501L] = S(20), [100502L] = S(20), [100503L] = S(20),
        [100504L] = S(20), [100505L] = S(20), [100506L] = S(20), [100507L] = S(20), [100508L] = S(20), [100509L] = S(20),
        [100510L] = S(20), [100601L] = S(20), [100602L] = S(20), [100603L] = S(20), [100604L] = S(20), [100605L] = S(20),
        [100606L] = S(20), [100607L] = S(20), [100608L] = S(20), [100609L] = S(20), [100610L] = S(20), [100701L] = S(20),
        [100702L] = S(20), [100703L] = S(20), [100704L] = S(20), [100705L] = S(20), [100706L] = S(20), [100707L] = S(20),
        [100708L] = S(20), [100709L] = S(20), [100710L] = S(20), [100801L] = S(20), [100802L] = S(20), [100803L] = S(20),
        [100804L] = S(20), [100805L] = S(20), [100806L] = S(20), [100807L] = S(20), [100808L] = S(20), [100809L] = S(20),
        [100810L] = S(20), [100901L] = S(20), [100902L] = S(20), [100903L] = S(20), [100904L] = S(20), [100905L] = S(20),
        [100906L] = S(20), [100907L] = S(20), [100908L] = S(20), [100909L] = S(20), [100910L] = S(20), [101001L] = S(20),
        [101002L] = S(20), [101003L] = S(20), [101004L] = S(20), [101005L] = S(20), [101006L] = S(20), [101007L] = S(20),
        [101008L] = S(20), [101009L] = S(20), [101010L] = S(20), [101101L] = S(20), [101102L] = S(20), [101103L] = S(20),
        [101104L] = S(20), [101105L] = S(20), [101106L] = S(20), [101107L] = S(20), [101108L] = S(20), [101109L] = S(20),
        [101110L] = S(20), [101201L] = S(20), [101202L] = S(20), [101203L] = S(20), [101204L] = S(20), [101205L] = S(20),
        [101206L] = S(20), [101207L] = S(20), [101208L] = S(20), [101209L] = S(20), [101210L] = S(20), [110101L] = S(20),
        [110102L] = S(20), [110103L] = S(20), [110104L] = S(20), [110105L] = S(20), [110106L] = S(20), [110107L] = S(20),
        [110108L] = S(20), [110109L] = S(20), [110110L] = S(20), [110201L] = S(20), [110202L] = S(20), [110203L] = S(20),
        [110204L] = S(20), [110205L] = S(20), [110206L] = S(20), [110207L] = S(20), [110208L] = S(20), [110209L] = S(20),
        [110210L] = S(20), [110301L] = S(20), [110302L] = S(20), [110303L] = S(20), [110304L] = S(20), [110305L] = S(20),
        [110306L] = S(20), [110307L] = S(20), [110308L] = S(20), [110309L] = S(20), [110310L] = S(20), [110401L] = S(20),
        [110402L] = S(20), [110403L] = S(20), [110404L] = S(20), [110405L] = S(20), [110406L] = S(20), [110407L] = S(20),
        [110408L] = S(20), [110409L] = S(20), [110410L] = S(20), [110501L] = S(20), [110502L] = S(20), [110503L] = S(20),
        [110504L] = S(20), [110505L] = S(20), [110506L] = S(20), [110507L] = S(20), [110508L] = S(20), [110509L] = S(20),
        [110510L] = S(20), [110601L] = S(20), [110602L] = S(20), [110603L] = S(20), [110604L] = S(20), [110605L] = S(20),
        [110606L] = S(20), [110607L] = S(20), [110608L] = S(20), [110609L] = S(20), [110610L] = S(20), [110701L] = S(20),
        [110702L] = S(20), [110703L] = S(20), [110704L] = S(20), [110705L] = S(20), [110706L] = S(20), [110707L] = S(20),
        [110708L] = S(20), [110709L] = S(20), [110710L] = S(20), [110801L] = S(20), [110802L] = S(20), [110803L] = S(20),
        [110804L] = S(20), [110805L] = S(20), [110806L] = S(20), [110807L] = S(20), [110808L] = S(20), [110809L] = S(20),
        [110810L] = S(20), [110901L] = S(20), [110902L] = S(20), [110903L] = S(20), [110904L] = S(20), [110905L] = S(20),
        [110906L] = S(20), [110907L] = S(20), [110908L] = S(20), [110909L] = S(20), [110910L] = S(20), [111001L] = S(20),
        [111002L] = S(20), [111003L] = S(20), [111004L] = S(20), [111005L] = S(20), [111006L] = S(20), [111007L] = S(20),
        [111008L] = S(20), [111009L] = S(20), [111010L] = S(20), [111101L] = S(20), [111102L] = S(20), [111103L] = S(20),
        [111104L] = S(20), [111105L] = S(20), [111106L] = S(20), [111107L] = S(20), [111108L] = S(20), [111109L] = S(20),
        [111110L] = S(20), [111201L] = S(20), [111202L] = S(20), [111203L] = S(20), [111204L] = S(20), [111205L] = S(20),
        [111206L] = S(20), [111207L] = S(20), [111208L] = S(20), [111209L] = S(20), [111210L] = S(20), [120101L] = S(20),
        [120102L] = S(20), [120201L] = S(20), [120202L] = S(20), [120301L] = S(20), [120302L] = S(20), [120401L] = S(20),
        [120402L] = S(20), [120501L] = S(20), [120502L] = S(20), [120601L] = S(20), [120602L] = S(20), [120701L] = S(20),
        [120702L] = S(20), [120801L] = S(20), [120802L] = S(20), [120901L] = S(20), [120902L] = S(20), [121001L] = S(20),
        [121002L] = S(20), [121101L] = S(20), [121102L] = S(20), [121201L] = S(20), [121202L] = S(20),
        [200101L] = S(20, 6), [200102L] = S(30, 6), [200103L] = S(40, 6), [200104L] = S(50, 6), [200105L] = S(60, 6),
        [200201L] = S(20, 6), [200202L] = S(30, 6), [200203L] = S(45, 6), [200204L] = S(60, 6),
        [200301L] = S(20, 6), [200302L] = S(30, 6), [200303L] = S(45, 6), [200304L] = S(60, 6),
        [200401L] = S(20, 6), [200402L] = S(30, 6), [200403L] = S(40, 6), [200404L] = S(50, 6), [200405L] = S(60, 6),
        [210101L] = S(20, 6), [210102L] = S(35, 6), [210103L] = S(50, 6),
        [220101L] = S(60, 6), [220102L] = S(90, 6), [220103L] = S(120, 6),
        [340001L] = new(0L, 0, 0),
        [610101L] = S(10), [610102L] = S(10), [610103L] = S(10), [610104L] = S(10),
        [610201L] = S(10), [610202L] = S(10), [610203L] = S(10), [610204L] = S(10),
        [610205L] = S(10), [610206L] = S(10), [610207L] = S(10), [610208L] = new(0L, 0, 3), [610209L] = new(0L, 0, 3),
        [610301L] = S(10), [610302L] = S(10), [610303L] = S(10), [610304L] = S(10),
        [610305L] = S(10), [610306L] = S(10), [610307L] = S(10), [610308L] = new(0L, 0, 3),
        [610401L] = S(10), [610402L] = S(10), [610403L] = S(10), [610404L] = S(10),
        [610405L] = S(10), [610406L] = S(10), [610407L] = S(10), [610408L] = new(0L, 0, 3),
    }.ToFrozenDictionary();

    public static bool TryGet(int level, out ActorLevelEntry entry)
    {
        if (level >= MinLevel && level <= Entries.Count)
        {
            entry = Entries[level - 1];
            return true;
        }
        entry = Entries[0];
        return false;
    }

    public static ActorLevelEntry Get(int level) => Entries[Math.Clamp(level, MinLevel, Entries.Count) - 1];

    /// <summary>
    /// 返回从 <paramref name="currentLevel"/> 升到下一级所需的经验阈值；满级时返回 0。
    /// 对齐客户端 ActorLevelTableHelper.GetLevelUpExp(lv)（读取 lv + 1 行）。
    /// </summary>
    public static long GetExpToNextLevel(int currentLevel)
    {
        if (currentLevel < MinLevel) return Entries[1].Exp;
        if (currentLevel >= MaxLevel) return 0;
        return Entries[currentLevel].Exp;
    }

    public static int GetMaxEnergy(int level) => Get(level).MaxEnergy;

    public static int GetMaxFriend(int level) => Get(level).MaxFriend;

    /// <summary>
    /// 战斗员最高等级上限：min(指挥官等级 + 10, 60)，对应提示“战斗员等级不可超过指挥官等级十级”。
    /// </summary>
    public static int GetCharacterLevelLimit(int commanderLevel) =>
        Math.Clamp(commanderLevel + CharacterLevelOffset, MinLevel, CharacterMaxLevel);

    /// <summary>
    /// 返回关卡单次通关/扫荡的指挥官经验（道具 1000 数量），无经验关卡返回 0。
    /// </summary>
    public static long GetLevelExp(long levelId) => StageRules.TryGetValue(levelId, out var rule) ? rule.Exp : 0;

    /// <summary>
    /// 返回关卡单次挑战/扫荡消耗的指挥点数（道具 4 数量），无消耗关卡返回 0。
    /// </summary>
    public static long GetLevelStaminaCost(long levelId) => StageRules.TryGetValue(levelId, out var rule) ? rule.StaminaCost : 0;

    /// <summary>
    /// 返回关卡配置的最大单次扫荡次数（MaxSweepingNumbert）；已知不可扫荡关返回 0，表外关卡返回 null。
    /// </summary>
    public static int? GetMaxSweepCount(long levelId) =>
        StageRules.TryGetValue(levelId, out var rule) ? rule.MaxSweep :
        TaskCfg.LevelDifficulty.ContainsKey(levelId) ? 0 : null;

    /// <summary>
    /// 校验关卡是否允许扫荡及请求次数是否合法，失败时返回对应 NLDPB.OpResult 错误码。
    /// </summary>
    public static bool TryValidateSweep(long levelId, long count, out int opResult)
    {
        var maxSweep = GetMaxSweepCount(levelId);
        if (maxSweep is 0) { opResult = Consts.OP_LEVEL_SWEEP_NOT_OPEN; return false; }
        if (count <= 0 || (maxSweep is > 0 && count > maxSweep)) { opResult = Consts.OP_LEVEL_SWEEP_COUNT_ERROR; return false; }
        opResult = Consts.OP_OK;
        return true;
    }

    /// <summary>
    /// 结算指挥官经验并计算连续升级与累计体力奖励（RewardEnergy）。
    /// </summary>
    public static ActorExpGainResult ApplyExp(int currentLevel, long currentExp, long expGain)
    {
        var startLevel = Math.Clamp(currentLevel, MinLevel, MaxLevel);
        var startExp = Math.Max(0L, currentExp);
        var level = startLevel;
        var exp = startExp + Math.Max(0L, expGain);
        var rewardEnergy = 0L;
        while (level < MaxLevel)
        {
            var need = GetExpToNextLevel(level);
            if (need <= 0 || exp < need) break;
            exp -= need;
            level++;
            rewardEnergy += Get(level).RewardEnergy;
        }
        if (level >= MaxLevel)
        {
            level = MaxLevel;
            exp = 0;
        }
        return new ActorExpGainResult(startLevel, startExp, level, exp, Math.Max(0L, expGain), rewardEnergy);
    }
}
