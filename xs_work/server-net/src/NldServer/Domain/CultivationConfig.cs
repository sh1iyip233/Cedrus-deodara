using System.Collections.Frozen;
using System.Globalization;
using NldServer.Json;

namespace NldServer.Domain;

public sealed class CultivationConfig
{
    public sealed record LevelCost(long Exp, long Gold);
    public sealed record ItemCount(long Id, long Count);
    public sealed record BreakRule(int LevelLimit, ItemCount[] Cost);
    public sealed record LikabilityRule(long ExpReq, ItemCount[] Rewards);
    public sealed record SkinTarget(long RoleId, long SkinId);
    public sealed record SkinBuyRule(long CostCount, long SkinItemId);

    public string FilePath { get; }
    public bool Strict { get; }
    public long GoldItemId { get; }
    public long HeroExpItemId { get; }
    public long PieceExchangeId { get; }
    public long StarryTokenId { get; }
    public int CharacterLevelOffset { get; }
    public int CharacterMaxLevel { get; }

    private readonly FrozenDictionary<long, long> charTemplates;
    private readonly FrozenDictionary<long, int> charStars;
    private readonly FrozenDictionary<(long TemplateId, int Level), LevelCost> levelUp;
    private readonly FrozenDictionary<(long RoleId, int BreakLevel), BreakRule> breaks;
    private readonly FrozenDictionary<long, int> maxBreakByRole;
    private readonly FrozenDictionary<(long RoleId, int AwakeLevel), ItemCount[]> awakes;
    private readonly FrozenDictionary<long, int> maxAwakeByRole;
    private readonly FrozenDictionary<(long RoleId, int SkillIndex, int SkillLevel), ItemCount[]> skills;
    private readonly FrozenDictionary<(long RoleId, int SkillIndex), int> maxSkillByRole;
    private readonly FrozenDictionary<(long RoleId, int Level), LikabilityRule> likability;
    private readonly FrozenDictionary<long, int> maxLikelyByRole;
    private readonly FrozenDictionary<long, long> favorItems;
    private readonly FrozenDictionary<long, FrozenDictionary<long, long>> selectableBoxes;
    private readonly FrozenDictionary<(long SrcId, long TargetId), long> exchanges;
    private readonly FrozenDictionary<long, ItemCount> disassemble;
    private readonly FrozenDictionary<long, SkinTarget> skinItems;
    private readonly FrozenDictionary<(long CostItemId, long SkinCfgId), SkinBuyRule> skinBuys;

    private CultivationConfig(
        string filePath,
        bool strict,
        long goldItemId,
        long heroExpItemId,
        long pieceExchangeId,
        long starryTokenId,
        int characterLevelOffset,
        int characterMaxLevel,
        Dictionary<long, long> charTemplates,
        Dictionary<long, int> charStars,
        Dictionary<(long, int), LevelCost> levelUp,
        Dictionary<(long, int), BreakRule> breaks,
        Dictionary<long, int> maxBreakByRole,
        Dictionary<(long, int), ItemCount[]> awakes,
        Dictionary<long, int> maxAwakeByRole,
        Dictionary<(long, int, int), ItemCount[]> skills,
        Dictionary<(long, int), int> maxSkillByRole,
        Dictionary<(long, int), LikabilityRule> likability,
        Dictionary<long, int> maxLikelyByRole,
        Dictionary<long, long> favorItems,
        Dictionary<long, FrozenDictionary<long, long>> selectableBoxes,
        Dictionary<(long, long), long> exchanges,
        Dictionary<long, ItemCount> disassemble,
        Dictionary<long, SkinTarget> skinItems,
        Dictionary<(long, long), SkinBuyRule> skinBuys)
    {
        FilePath = filePath;
        Strict = strict;
        GoldItemId = goldItemId;
        HeroExpItemId = heroExpItemId;
        PieceExchangeId = pieceExchangeId;
        StarryTokenId = starryTokenId;
        CharacterLevelOffset = characterLevelOffset;
        CharacterMaxLevel = characterMaxLevel;
        this.charTemplates = charTemplates.ToFrozenDictionary();
        this.charStars = charStars.ToFrozenDictionary();
        this.levelUp = levelUp.ToFrozenDictionary();
        this.breaks = breaks.ToFrozenDictionary();
        this.maxBreakByRole = maxBreakByRole.ToFrozenDictionary();
        this.awakes = awakes.ToFrozenDictionary();
        this.maxAwakeByRole = maxAwakeByRole.ToFrozenDictionary();
        this.skills = skills.ToFrozenDictionary();
        this.maxSkillByRole = maxSkillByRole.ToFrozenDictionary();
        this.likability = likability.ToFrozenDictionary();
        this.maxLikelyByRole = maxLikelyByRole.ToFrozenDictionary();
        this.favorItems = favorItems.ToFrozenDictionary();
        this.selectableBoxes = selectableBoxes.ToFrozenDictionary();
        this.exchanges = exchanges.ToFrozenDictionary();
        this.disassemble = disassemble.ToFrozenDictionary();
        this.skinItems = skinItems.ToFrozenDictionary();
        this.skinBuys = skinBuys.ToFrozenDictionary();
    }

    public static CultivationConfig Empty(string dataDir = ".") => new(
        Path.GetFullPath(Path.Combine(dataDir, "cultivation.json")),
        strict: false,
        goldItemId: 1,
        heroExpItemId: 3,
        pieceExchangeId: 10,
        starryTokenId: 118,
        characterLevelOffset: ActorLevelTable.CharacterLevelOffset,
        characterMaxLevel: ActorLevelTable.CharacterMaxLevel,
        new(), new(), new(), new(), new(), new(), new(), new(), new(), new(), new(), new(), new(), new(), new(), new(), new());

    public static CultivationConfig Load(string dataDir)
    {
        var path = Path.GetFullPath(Path.Combine(dataDir, "cultivation.json"));
        if (!File.Exists(path)) return Empty(dataDir);
        OrderedMap? root;
        try { root = PyJson.ReadFile(path) as OrderedMap; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or System.Text.DecoderFallbackException)
        {
            return Empty(dataDir);
        }
        if (root is null) return Empty(dataDir);

        var global = root.Get("global") as OrderedMap ?? new();
        var strict = J.Truth(root.Get("strict"));
        var goldItemId = global.Int("heroCostItem", global.Int("goldItemId", 1));
        var heroExpItemId = global.Int("heroExpItem", 3);
        var pieceExchangeId = global.Int("pieceExchangeId", 10);
        var starryTokenId = global.Int("starryTokenId", 118);
        var offset = (int)global.Int("characterLevelOffset", ActorLevelTable.CharacterLevelOffset);
        var maxLv = (int)global.Int("characterMaxLevel", ActorLevelTable.CharacterMaxLevel);

        var charTemplates = new Dictionary<long, long>();
        if (root.Get("charTemplates") is OrderedMap tmplMap)
            foreach (var (k, v) in tmplMap)
                if (TryKey(k, out var rid)) charTemplates[rid] = J.Int(v);

        var charStars = new Dictionary<long, int>();
        if (root.Get("charStars") is OrderedMap starMap)
            foreach (var (k, v) in starMap)
                if (TryKey(k, out var rid)) charStars[rid] = (int)J.Int(v);

        var levelUp = new Dictionary<(long, int), LevelCost>();
        if (root.Get("levelUp") is OrderedMap luMap)
            foreach (var (tk, lvObj) in luMap)
                if (TryKey(tk, out var tid) && lvObj is OrderedMap rows)
                    foreach (var (lk, pairObj) in rows)
                        if (int.TryParse(lk, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lv) && pairObj is List<object?> { Count: >= 2 } pair)
                            levelUp[(tid, lv)] = new(J.Int(pair[0]), J.Int(pair[1]));

        var breaks = new Dictionary<(long, int), BreakRule>();
        var maxBreakByRole = new Dictionary<long, int>();
        if (root.Get("breaks") is OrderedMap brMap)
            foreach (var (rk, bObj) in brMap)
                if (TryKey(rk, out var rid) && bObj is OrderedMap bMap)
                    foreach (var (bk, rowObj) in bMap)
                        if (int.TryParse(bk, NumberStyles.Integer, CultureInfo.InvariantCulture, out var blv) && rowObj is List<object?> { Count: >= 2 } row)
                        {
                            breaks[(rid, blv)] = new((int)J.Int(row[0]), ParseCosts(row[1]));
                            maxBreakByRole[rid] = Math.Max(maxBreakByRole.GetValueOrDefault(rid), blv);
                        }

        var awakes = new Dictionary<(long, int), ItemCount[]>();
        var maxAwakeByRole = new Dictionary<long, int>();
        if (root.Get("awakes") is OrderedMap awMap)
            foreach (var (rk, aObj) in awMap)
                if (TryKey(rk, out var rid) && aObj is OrderedMap aMap)
                    foreach (var (ak, rowObj) in aMap)
                        if (int.TryParse(ak, NumberStyles.Integer, CultureInfo.InvariantCulture, out var alv))
                        {
                            awakes[(rid, alv)] = ParseCosts(rowObj);
                            maxAwakeByRole[rid] = Math.Max(maxAwakeByRole.GetValueOrDefault(rid), alv);
                        }

        var skills = new Dictionary<(long, int, int), ItemCount[]>();
        var maxSkillByRole = new Dictionary<(long, int), int>();
        if (root.Get("skills") is OrderedMap skMap)
            foreach (var (rk, idxObj) in skMap)
                if (TryKey(rk, out var rid) && idxObj is OrderedMap idxMap)
                    foreach (var (ik, lvObj) in idxMap)
                        if (int.TryParse(ik, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sidx) && lvObj is OrderedMap lvMap)
                            foreach (var (lk, costObj) in lvMap)
                                if (int.TryParse(lk, NumberStyles.Integer, CultureInfo.InvariantCulture, out var slv))
                                {
                                    skills[(rid, sidx, slv)] = ParseCosts(costObj);
                                    maxSkillByRole[(rid, sidx)] = Math.Max(maxSkillByRole.GetValueOrDefault((rid, sidx), 1), slv);
                                }

        var likability = new Dictionary<(long, int), LikabilityRule>();
        var maxLikelyByRole = new Dictionary<long, int>();
        if (root.Get("likability") is OrderedMap lkMap)
            foreach (var (rk, lvObj) in lkMap)
                if (TryKey(rk, out var rid) && lvObj is OrderedMap lvMap)
                    foreach (var (lk, rowObj) in lvMap)
                        if (int.TryParse(lk, NumberStyles.Integer, CultureInfo.InvariantCulture, out var llv) && rowObj is List<object?> { Count: >= 2 } row)
                        {
                            likability[(rid, llv)] = new(J.Int(row[0]), ParseCosts(row[1]));
                            maxLikelyByRole[rid] = Math.Max(maxLikelyByRole.GetValueOrDefault(rid, 1), llv);
                        }

        var favorItems = new Dictionary<long, long>();
        if (root.Get("favorItems") is OrderedMap fvMap)
            foreach (var (k, v) in fvMap)
                if (TryKey(k, out var iid)) favorItems[iid] = J.Int(v);

        var selectableBoxes = new Dictionary<long, FrozenDictionary<long, long>>();
        if (root.Get("selectableBoxes") is OrderedMap boxMap)
            foreach (var (k, v) in boxMap)
                if (TryKey(k, out var bid))
                {
                    var choices = new Dictionary<long, long>();
                    foreach (var item in ParseCosts(v)) choices[item.Id] = item.Count;
                    selectableBoxes[bid] = choices.ToFrozenDictionary();
                }

        var exchanges = new Dictionary<(long, long), long>();
        if (root.Get("exchanges") is OrderedMap exMap)
            foreach (var (sk, targetsObj) in exMap)
                if (TryKey(sk, out var sid) && targetsObj is OrderedMap tMap)
                    foreach (var (tk, rateObj) in tMap)
                        if (TryKey(tk, out var tid)) exchanges[(sid, tid)] = J.Int(rateObj);

        var disassemble = new Dictionary<long, ItemCount>();
        if (root.Get("disassemble") is OrderedMap disMap)
            foreach (var (k, v) in disMap)
                if (TryKey(k, out var iid) && v is List<object?> { Count: >= 2 } pair)
                    disassemble[iid] = new(J.Int(pair[0]), J.Int(pair[1]));

        var skinItems = new Dictionary<long, SkinTarget>();
        if (root.Get("skinItems") is OrderedMap siMap)
            foreach (var (k, v) in siMap)
                if (TryKey(k, out var iid) && v is List<object?> { Count: >= 2 } pair)
                    skinItems[iid] = new(J.Int(pair[0]), J.Int(pair[1]));

        var skinBuys = new Dictionary<(long, long), SkinBuyRule>();
        if (root.Get("skinBuys") is OrderedMap sbMap)
            foreach (var (ck, skinsObj) in sbMap)
                if (TryKey(ck, out var costId) && skinsObj is OrderedMap sMap)
                    foreach (var (sk, pairObj) in sMap)
                        if (TryKey(sk, out var skinCfgId) && pairObj is List<object?> { Count: >= 2 } pair)
                            skinBuys[(costId, skinCfgId)] = new(J.Int(pair[0]), J.Int(pair[1]));

        return new(path, strict, goldItemId, heroExpItemId, pieceExchangeId, starryTokenId, offset, maxLv,
            charTemplates, charStars, levelUp, breaks, maxBreakByRole, awakes, maxAwakeByRole, skills, maxSkillByRole,
            likability, maxLikelyByRole, favorItems, selectableBoxes, exchanges, disassemble, skinItems, skinBuys);
    }

    public bool HasCharacter(long roleId) => charTemplates.ContainsKey(roleId);
    public IReadOnlyList<long> AllCharacterIds => charTemplates.Keys.Order().ToArray();
    public int GetCharStar(long roleId) => charStars.GetValueOrDefault(roleId, 3);
    public IReadOnlyList<(long ItemId, long SkinId)> GetSkinsForRole(long roleId) =>
        skinItems.Where(kv => kv.Value.RoleId == roleId)
            .OrderBy(kv => kv.Value.SkinId)
            .Select(kv => (kv.Key, kv.Value.SkinId))
            .ToArray();
    public int GetCharacterStartStar(long roleId) => charStars.GetValueOrDefault(roleId, 3);
    public ItemCount? GetDisassembleRule(long itemId) => disassemble.TryGetValue(itemId, out var rule) ? rule : null;

    /// <summary>满进修重复角色兑换的星空纪念币（118）数量：5★=40、4★=4、3★=1。</summary>
    public long GetDuplicateStarryCoinCount(long roleId)
    {
        if (charStars.TryGetValue(roleId, out var star))
            return star >= 5 ? 40L : star == 4 ? 4L : 1L;
        if (disassemble.TryGetValue(roleId + 1000L, out var dis) && dis.Id == StarryTokenId && dis.Count > 0)
            return dis.Count;
        return 1L;
    }

    /// <summary>
    /// 解析重复角色的官方转化产物：未满进修（<c>AwakeLevel &lt; MaxAwake</c>）转为角色结业证书（<c>roleId + 1000</c> x1）；
    /// 已满进修则按初始星级转为星空纪念币（<see cref="StarryTokenId"/>：5★=40、4★=4、3★=1）。
    /// </summary>
    public (long ItemId, long Count) ResolveDuplicateReward(OrderedMap data, long roleId)
    {
        var key = PlayerState.Key(roleId);
        var awake = data.Map("chars").Get(key) is List<object?> { Count: >= 4 } rec ? J.Int(rec[3]) : 0L;
        if (awake < GetMaxAwakeLevel(roleId))
            return (roleId + 1000L, 1L);
        return (StarryTokenId, GetDuplicateStarryCoinCount(roleId));
    }

    /// <summary>
    /// 统一发放 <paramref name="count"/> 份角色卡：首次解锁写入角色与默认涂装（可选），其余份数按官方规则转为结业证书或星空纪念币。
    /// </summary>
    public List<(long Id, long Count)> GrantCharacterCopies(OrderedMap data, long roleId, long count,
        bool grantDefaultSkin, Action<long, long> addItem, out bool unlockedNew)
    {
        unlockedNew = false;
        var rewards = new List<(long Id, long Count)>();
        if (count <= 0) return rewards;

        var remaining = count;
        var chars = data.Map("chars");
        var key = PlayerState.Key(roleId);
        if (!chars.ContainsKey(key))
        {
            chars[key] = PlayerState.NewCharacter();
            if (grantDefaultSkin)
            {
                var defaultSkinId = roleId * 100 + 1;
                if (PlayerState.ItemCount(data, defaultSkinId) == 0)
                    PlayerState.AddItem(data, defaultSkinId, 1);
            }
            unlockedNew = true;
            rewards.Add((roleId, 1L));
            remaining--;
        }

        if (remaining > 0)
        {
            var (dupId, dupPerCopy) = ResolveDuplicateReward(data, roleId);
            var total = checked(remaining * dupPerCopy);
            addItem(dupId, total);
            rewards.Add((dupId, total));
        }

        return rewards;
    }
    public LevelCost? GetLevelStep(long roleId, int toLevel)
    {
        var tmpl = charTemplates.TryGetValue(roleId, out var t) ? t : 1L;
        return levelUp.TryGetValue((tmpl, toLevel), out var step) ? step : null;
    }
    public BreakRule? GetBreakRule(long roleId, int breakLevel) => breaks.TryGetValue((roleId, breakLevel), out var rule) ? rule : null;
    public int GetMaxBreakLevel(long roleId) => maxBreakByRole.GetValueOrDefault(roleId, 4);
    public ItemCount[]? GetAwakeCost(long roleId, int awakeLevel) => awakes.TryGetValue((roleId, awakeLevel), out var cost) ? cost : null;
    public int GetMaxAwakeLevel(long roleId) => maxAwakeByRole.GetValueOrDefault(roleId, 4);
    public ItemCount[]? GetSkillCost(long roleId, int skillIndex, int skillLevel) =>
        skills.TryGetValue((roleId, skillIndex, skillLevel), out var cost) ? cost : null;
    public int GetMaxSkillLevel(long roleId, int skillIndex) => maxSkillByRole.GetValueOrDefault((roleId, skillIndex), 8);
    public LikabilityRule? GetLikabilityLevel(long roleId, int level) => likability.TryGetValue((roleId, level), out var rule) ? rule : null;
    public int GetMaxLikabilityLevel(long roleId) => maxLikelyByRole.GetValueOrDefault(roleId, 10);
    public long GetFavorItemExp(long itemId) => favorItems.GetValueOrDefault(itemId, 0L);
    public FrozenDictionary<long, long>? GetSelectableBox(long boxItemId) => selectableBoxes.GetValueOrDefault(boxItemId);
    public long? GetExchangeRate(long srcId, long targetId) => exchanges.TryGetValue((srcId, targetId), out var rate) ? rate : null;
    public SkinTarget? GetSkinItemTarget(long skinItemId) => skinItems.TryGetValue(skinItemId, out var target) ? target : null;
    public SkinBuyRule? GetSkinBuyRule(long costItemId, long skinCfgId) => skinBuys.TryGetValue((costItemId, skinCfgId), out var rule) ? rule : null;
    public long? GetSkinItemByCostItem(long costItemId)
    {
        foreach (var kv in skinBuys)
            if (kv.Key.CostItemId == costItemId) return kv.Value.SkinItemId;
        return null;
    }

    /// <summary>
    /// 精力道具的单体恢复量。取值来自 <c>actorcfg_item</c>：<c>Type=5</c>（体力道具）且
    /// <c>Param1</c> 给出恢复点数的那些行。目前确认的两件是
    /// <c>8</c>（军用单兵口粮，100 点）与 <c>7</c>（淡海糖果，100 点）；
    /// 未知道具返回 <c>null</c>，调用方据此走原有分支，不会把普通道具当体力药水用掉。
    /// </summary>
    public long? GetStaminaRestore(long itemId) => StaminaItems.TryGetValue(itemId, out var restore) ? restore : null;

    /// <summary>精力道具 → 每单位恢复的指挥点数。</summary>
    public static System.Collections.Frozen.FrozenDictionary<long, long> StaminaItems { get; } =
        new Dictionary<long, long> { [7L] = 100L, [8L] = 100L }.ToFrozenDictionary();

    private static bool TryKey(string text, out long id) => long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out id);

    private static ItemCount[] ParseCosts(object? raw)
    {
        if (raw is not List<object?> list) return [];
        var result = new List<ItemCount>(list.Count);
        foreach (var entry in list)
            if (entry is List<object?> { Count: >= 2 } pair)
                result.Add(new(J.Int(pair[0]), J.Int(pair[1])));
        return result.ToArray();
    }
}
