using System.Globalization;
using NldServer.Json;
using NldServer.Proto;
using NldServer.Random;

namespace NldServer.Domain;

public sealed class GachaEngine
{
    private OrderedMap config;
    private readonly GachaRoller roller;
    private readonly IClock clock;
    private readonly HotConfig hot;
    private CultivationConfig? cultivation;
    public string FilePath { get; }
    public sealed record Message(int Mid, byte[] Body);
    public sealed record Reply(int ReturnCode, Message[] Frames, long[] Drawn, long[] NewCharacters, OrderedMap Variants);
    private GachaEngine(string path, OrderedMap config, PythonRandom random, IClock clock, HotConfig hot, CultivationConfig? cultivation)
    { FilePath = path; this.config = config; roller = new(random); this.clock = clock; this.hot = hot; this.cultivation = cultivation; }

    public void Reload(CultivationConfig? nextCultivation = null) => StateAccess.Run(() =>
    {
        if (File.Exists(FilePath))
        {
            try
            {
                if (ReadConfig(FilePath) is { } cfg)
                    config = cfg;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or System.Text.DecoderFallbackException) { }
        }
        if (nextCultivation is not null) cultivation = nextCultivation;
    });
    public static GachaEngine Load(string dataDir, PythonRandom random, IClock clock, HotConfig? hot = null, CultivationConfig? cultivation = null)
    {
        var path = Path.GetFullPath(Path.Combine(dataDir, "gacha.json")); OrderedMap cfg;
        if (!File.Exists(path)) { cfg = Consts.CreateDefaultGacha(); StateAccess.WriteAtomic(path, cfg); }
        else
        {
            try { cfg = ReadConfig(path) ?? Consts.CreateDefaultGacha(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or System.Text.DecoderFallbackException)
            { cfg = Consts.CreateDefaultGacha(); }
        }
        return new(path, cfg, random, clock, hot ?? new HotConfig(dataDir), cultivation);
    }
    private static OrderedMap? ReadConfig(string path) =>
        PyJson.ReadFile(path) is OrderedMap cfg && cfg.Get("pools") is OrderedMap ? cfg : null;
    public OrderedMap SnapshotConfig() => StateAccess.IsHeldByCurrentFlow
        ? StateAccess.Clone(config)
        : StateAccess.Run(() => StateAccess.Clone(config));
    public bool SaveActivePools(IReadOnlyList<long> poolIds) => StateAccess.Run(() =>
    {
        var valid = poolIds.Where(id => Pool(id) is not null).Distinct().ToList();
        if (valid.Count == 0) return false;
        config["active_pools"] = valid.Select(id => (object?)id).ToList();
        StateAccess.WriteAtomic(FilePath, config, 2);
        return true;
    });
    private OrderedMap Pools => config.Get("pools") as OrderedMap ?? new();
    private OrderedMap? Pool(long id) => Pools.Get(PlayerState.Key(id)) as OrderedMap;
    public OrderedMap? GetPool(long id) => StateAccess.IsHeldByCurrentFlow
        ? (Pool(id) is { } p ? StateAccess.Clone(p) : null)
        : StateAccess.Run(() => Pool(id) is { } pool ? StateAccess.Clone(pool) : null);
    private long[] Active(OrderedMap? data)
    {
        var active = config.Get("active_pools") as List<object?>;
        var raw = active is { Count: > 0 } ? active.Select(J.Int).ToArray() : Pools.Keys.Select(k => long.Parse(k, CultureInfo.InvariantCulture)).ToArray();
        if (data is null || data.Count == 0) return raw;
        var pity = data.Get("rafflePity") as OrderedMap ?? new();
        return raw.Where(id => { var pool = Pool(id); var max = pool?.Int("maxCount") ?? 0;
            return max <= 0 || ((pity.Get(PlayerState.Key(id)) as OrderedMap)?.Int("totalDraws") ?? 0) < max; }).ToArray();
    }
    public long[] GetActivePools(PlayerState? state = null) => StateAccess.Run(() => Active(state?.Data));
    private OrderedMap Counts(OrderedMap data, long[] pools)
    {
        var pity = (OrderedMap)data.SetDefault("rafflePity", new OrderedMap())!; var counts = new OrderedMap();
        foreach (var id in pools)
        {
            var key = PlayerState.Key(id); var pool = Pool(id); var limit = pool?.Int("pityLimit", 60) ?? 60;
            var first = pool?.Int("firstPityLimit", limit) ?? limit; var group = pool?.Int("gachaGroup") ?? 0;
            if (pity.Get(key) is null)
            {
                var groupKey = $"_group_{group}_pityLeft";
                var inherited = group is 2 or 3 or 5 && J.IsInteger(pity.Get(groupKey));
                pity[key] = new OrderedMap { ["pityLeft"] = inherited ? J.Int(pity[groupKey]) : first,
                    ["guaranteedUp"] = false, ["totalDraws"] = 0L, ["firstPityDone"] = first == limit };
            }
            counts[key] = pity.Map(key).Int("pityLeft", limit);
        }
        return counts;
    }
    public OrderedMap GetPityCounts(PlayerState state, long[] pools) => StateAccess.Run(() => Counts(state.Data, pools));
    public void SyncGroupPity(PlayerState state, long id, long left, bool resetOtherUp = false) =>
        StateAccess.Run(() => GachaRoller.SyncGroupPity(config, state.Data, id, left, resetOtherUp));
    public GachaRoller.Result RollWithPity(PlayerState state, long id, int count) => StateAccess.Run(() =>
        roller.RollWithPity(Pool(id) ?? throw new ArgumentException("Unknown pool", nameof(id)), id, count, state.Data, config));
    private byte[] PoolFrame(OrderedMap data)
    {
        var pools = Active(data); var counts = Counts(data, pools);
        return Messages.BuildMid21(pools, counts, new long[pools.Length], Enumerable.Repeat(clock.UnixSeconds + 7 * 86400, pools.Length).ToArray(), 5);
    }
    public byte[] BuildMid21(PlayerState state) => StateAccess.Run(() => PoolFrame(state.Data));
    internal byte[] BuildMid21UnderLock(PlayerState state) => PoolFrame(state.Data);
    private static Message Ack(int mid, long rc = 0) => new(10, Wire.Cat(Wire.Vi(1, (ulong)mid), rc == 0 ? [] : Wire.Vi(2, (ulong)rc)));
    private void Force(OrderedMap data, OrderedMap pool, long gid, int count, ref long[] drawn)
    {
        try
        {
            foreach (var token in hot.ReadRawVariants().Trim().Split(','))
            {
                if (!token.Trim().StartsWith("force=", StringComparison.Ordinal)) continue;
                var forced = long.Parse(token.Split('=', 2)[1], CultureInfo.InvariantCulture);
                drawn = Enumerable.Repeat(forced, Math.Max(0, count)).ToArray();
                var five = pool.Get("five_star") as List<object?> ?? [];
                var fiveIds = five.Select(row => J.Int(((List<object?>)row!)[0])).ToList();
                var up = pool.Int("up_character"); if (up != 0) fiveIds.Add(up);
                var limit = pool.Int("pityLimit", 60); var pity = (OrderedMap)data.SetDefault("rafflePity", new OrderedMap())!;
                var state = (OrderedMap)pity.SetDefault(PlayerState.Key(gid), new OrderedMap { ["pityLeft"] = limit, ["guaranteedUp"] = false })!;
                if (fiveIds.Contains(forced)) { state["pityLeft"] = limit; state["firstPityDone"] = true; state["guaranteedUp"] = up != 0 && forced != up; }
                else state["pityLeft"] = Math.Max(1, state.Int("pityLeft", limit) - count);
                var group = pool.Int("gachaGroup");
                if (group is 2 or 3 or 5) GachaRoller.SyncGroupPity(config, data, gid, state.Int("pityLeft"), group is 2 or 3);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or OverflowException or System.Text.DecoderFallbackException) { }
    }
    public Reply Draw(PlayerState state, long gid, int count = 1, bool enabled = true, Action<string>? auditLog = null,
        bool isFree = false, bool isDiscount = false, ActivityService? activities = null) => StateAccess.Run(() =>
    {
        if (count == 0) count = 1;
        var strict = cultivation is { Strict: true };
        var data = state.Data; var pool = enabled ? Pool(gid) : null; var rc = 0;
        long[] drawn = []; var newChars = new List<long>(); var itemIds = new List<long>(); var itemCounts = new List<long>();
        if (enabled && (pool is null || pool.Count == 0)) rc = strict ? Consts.OP_RAFFLE_POOL_NOT_EXIST : 115;
        else if (enabled && (strict ? data.Get("chars") is not OrderedMap : !J.Truth(data.Get("chars")))) rc = strict ? Consts.OP_RAFFLE_SCHEMA_ERROR : 118;
        else if (enabled && J.Truth(pool!.Get("onlyTenDraw")) && count != 10) rc = strict ? Consts.OP_RAFFLE_DRAW_TYPE_ERROR : 119;
        else if (enabled)
        {
            var max = pool!.Int("maxCount");
            var previous = (data.Map("rafflePity").Get(PlayerState.Key(gid)) as OrderedMap)?.Int("totalDraws") ?? 0;
            if (max > 0 && previous + count > max) rc = strict ? Consts.OP_RAFFLE_COUNT_LIMIT : 115;
            else
            {
                var usedItem = 0L; var usedCount = 0L; List<object?> current = [0L, 0L];
                var usedCurrencyItem = 0L; var usedCurrencyCount = 0L; List<object?> currencyCurrent = [0L, 0L];
                if (isDiscount)
                {
                    if (activities is null) rc = Consts.OP_RAFFLE_DISCOUNT_NOT_OPEN;
                    else if (!activities.TryResolveGachaDiscount(data, gid, clock.UnixSeconds, out var discountDef, out var discErr))
                        rc = discErr;
                    else
                    {
                        usedItem = discountDef!.CostItemId;
                        usedCount = checked(discountDef.CostItemCount * count);
                        current = PlayerState.Item(data, usedItem);
                        if (J.Int(current[0]) < usedCount) rc = Consts.OP_ITEM_NOT_ENOUGH;
                    }
                }
                else
                {
                    var ticket = pool.Int("ticketItemID", pool.Int("costItem", Consts.TICKET_ITEM)); var ten = pool.Int("tenTicketItemID");
                    var needed = pool.Int("costCount", 1) * count; usedItem = ticket; usedCount = needed;
                    var tenItem = ten > 0 ? PlayerState.Item(data, ten) : new List<object?> { 0L, 0L };
                    var single = PlayerState.Item(data, ticket); var legacy = PlayerState.Item(data, Consts.LEGACY_TICKET_ITEM);
                    if (count == 10 && ten > 0 && J.Int(tenItem[0]) >= 1) { usedItem = ten; usedCount = 1; current = tenItem; }
                    else if (J.Int(single[0]) >= needed) current = single;
                    else if (!strict && J.Int(legacy[0]) >= needed) { usedItem = Consts.LEGACY_TICKET_ITEM; current = legacy; }
                    else
                    {
                        var haveTickets = Math.Max(0L, J.Int(single[0]));
                        var shortage = needed - haveTickets;
                        var singleCostItem = pool.Int("singleCostItem", Consts.DIAMOND_ITEM);
                        var singleCostCount = pool.Int("singleCostCount", Consts.DEFAULT_SINGLE_COST_COUNT);
                        var currencyNeeded = singleCostItem > 0 && singleCostCount > 0 ? checked(shortage * singleCostCount) : 0L;
                        var currencyBal = singleCostItem > 0 ? PlayerState.Item(data, singleCostItem) : new List<object?> { 0L, 0L };
                        if (currencyNeeded > 0 && J.Int(currencyBal[0]) >= currencyNeeded)
                        {
                            usedItem = ticket;
                            usedCount = haveTickets;
                            current = single;
                            usedCurrencyItem = singleCostItem;
                            usedCurrencyCount = currencyNeeded;
                            currencyCurrent = currencyBal;
                        }
                        else { rc = strict ? Consts.OP_RAFFLE_COST_NOT_ENOUGH : 117; }
                    }
                }
                _ = isFree;
                if (rc == 0)
                {
                    if (usedCount > 0)
                        data.Map("items")[PlayerState.Key(usedItem)] = new List<object?> { J.Int(current[0]) - usedCount, current[1] };
                    if (usedCurrencyCount > 0)
                        data.Map("items")[PlayerState.Key(usedCurrencyItem)] = new List<object?> { J.Int(currencyCurrent[0]) - usedCurrencyCount, currencyCurrent[1] };
                    drawn = roller.RollWithPity(pool, gid, count, data, config).Ids;
                    Force(data, pool, gid, count, ref drawn);
                    foreach (var id in drawn)
                        if (data.Map("chars").ContainsKey(PlayerState.Key(id)))
                        {
                            var (item, quantity) = ResolveDupReward(pool, data, id);
                            var index = itemIds.IndexOf(item);
                            if (index >= 0) itemCounts[index] += quantity; else { itemIds.Add(item); itemCounts.Add(quantity); }
                        }
                        else
                        {
                            data.Map("chars")[PlayerState.Key(id)] = PlayerState.NewCharacter();
                            if (cultivation is { Strict: true })
                            {
                                var defaultSkinId = id * 100 + 1;
                                if (PlayerState.ItemCount(data, defaultSkinId) == 0) PlayerState.AddItem(data, defaultSkinId, 1);
                            }
                            newChars.Add(id);
                        }
                    for (var i = 0; i < itemIds.Count; i++) PlayerState.AddItem(data, itemIds[i], itemCounts[i]);
                    var point = pool.Int("patioCoin", Consts.PATIO_COIN_ITEM);
                    var addition = pool.Int("patioPerDraw", point > 0 ? Consts.PATIO_PER_DRAW : 0) * count;
                    if (point > 0 && addition > 0) PlayerState.AddItem(data, point, addition);
                    var no = data.Int("raffleNo", 1);
                    if (data.Get("raffleLogs") is not List<object?>) data["raffleLogs"] = new List<object?>();
                    foreach (var id in drawn) data.List("raffleLogs").Add(new OrderedMap { ["itemId"] = id, ["time"] = clock.UnixSeconds, ["no"] = no++, ["gachaId"] = gid });
                    data["raffleNo"] = no; state.SaveUnderLock();
                    var duplicates = "[" + string.Join(", ",itemIds.Select((id,i)=>$"({id}, {itemCounts[i]})")) + "]";
                    var pointValue = point > 0 ? J.Int(PlayerState.Item(data,point)[0]) : 0;
                    var ticketLeft = J.Int(PlayerState.Item(data, usedItem)[0]);
                    var currencyNote = usedCurrencyCount > 0
                        ? $" currency({usedCurrencyItem})={J.Int(PlayerState.Item(data, usedCurrencyItem)[0])}(-{usedCurrencyCount})"
                        : "";
                    auditLog?.Invoke($"  [raffle] drawn={PyFormat.List(drawn)} new={PyFormat.List(newChars)} dup_items={duplicates} ticket({usedItem})={ticketLeft}{currencyNote} point({point})={pointValue} logs_tot={data.List("raffleLogs").Count}");
                }
            }
        }
        if (rc != 0) return new Reply(rc, [Ack(22, rc)], [], [], new());
        var vv = hot.ReadRaffleVariants(); var frames = new List<Message>();
        auditLog?.Invoke($"  [raffle] variant={PyFormat.Value(vv)}");
        var raffleNo = data.Int("raffleNo", 1); var indexValue = J.Str(vv.Get("idx", "no")) switch { "0" => 0L, "1" => 1L, _ => raffleNo };
        var source = long.Parse(J.Str(vv.Get("src", Consts.SRC_RAFFLE)), CultureInfo.InvariantCulture); var ack = J.Str(vv.Get("ack", "first"));
        if (ack == "first") frames.Add(Ack(22));
        var ilIds = J.Str(vv.Get("dupil", "0")) == "0" ? new List<long>() : new List<long>(itemIds);
        var ilCounts = J.Str(vv.Get("dupil", "0")) == "0" ? new List<long>() : new List<long>(itemCounts);
        if (J.Str(vv.Get("il", "all")) == "all") foreach (var id in drawn) { ilIds.Insert(0, id); ilCounts.Insert(0, 1); }
        if (ilIds.Count > 0) frames.Add(new(23, Messages.BuildMid23(source, gid, ilIds.ToArray(), ilCounts.ToArray(), indexValue)));
        var vehicles = PlayerState.AllVehiclesRaw(data);
        if (J.Str(vv.Get("isall")) == "1") frames.Add(new(13, Messages.BuildMid13(data.Map("chars"), vehicles, 1)));
        else if (newChars.Count > 0) frames.Add(new(13, Messages.BuildMid13(data.Map("chars"), vehicles, 0, newChars.ToArray())));
        frames.Add(new(12, Messages.BuildMid12ForState(data))); frames.Add(new(21, PoolFrame(data)));
        if (ack == "last") frames.Add(Ack(22));
        return new Reply(0, frames.ToArray(), drawn, newChars.ToArray(), vv);
    });
    public Reply Exchange(PlayerState state, long gid, long index = 0, bool enabled = true, Action<string>? auditLog = null) => StateAccess.Run(() =>
    {
        var strict = cultivation is { Strict: true };
        var data = state.Data; var pool = enabled ? Pool(gid) : null; var rc = 0; var target = 0L; var isNew = false;
        var targets = pool?.Get("patioItemList", Consts.PATIO_ITEM_LIST.Cast<object?>().ToList()) as List<object?> ?? [];
        var coin = pool?.Int("patioCoin", Consts.PATIO_COIN_ITEM) ?? 0; var price = pool?.Int("patioPrice", Consts.PATIO_PRICE) ?? 0;
        if (enabled && (pool is null || pool.Count == 0)) rc = strict ? Consts.OP_RAFFLE_POOL_NOT_EXIST : 115;
        else if (enabled && (coin <= 0 || price <= 0 || targets.Count == 0)) rc = strict ? Consts.OP_RAFFLE_NO_PATIO_TARGET : 118;
        else if (enabled && (index < 0 || index >= targets.Count)) rc = strict ? Consts.OP_RAFFLE_PATIO_INDEX_ERROR : 118;
        else if (enabled)
        {
            target = J.Int(targets[(int)index]); var current = PlayerState.Item(data, coin);
            if (J.Int(current[0]) < price) rc = strict ? Consts.OP_RAFFLE_PATIO_NOT_ENOUGH : 117;
            else
            {
                data.Map("items")[PlayerState.Key(coin)] = new List<object?> { J.Int(current[0]) - price, J.Truth(current[1]) ? current[1] : 1796559095L };
                isNew = !data.Map("chars").ContainsKey(PlayerState.Key(target));
                if (isNew)
                {
                    data.Map("chars")[PlayerState.Key(target)] = PlayerState.NewCharacter();
                    if (cultivation is { Strict: true })
                    {
                        var defaultSkinId = target * 100 + 1;
                        if (PlayerState.ItemCount(data, defaultSkinId) == 0) PlayerState.AddItem(data, defaultSkinId, 1);
                    }
                    auditLog?.Invoke($"  [patio] new character {target} granted (cost={price} of {coin})");
                }
                else
                {
                    var (dupItem, dupQty) = ResolveDupReward(pool!, data, target);
                    PlayerState.AddItem(data, dupItem, dupQty);
                    auditLog?.Invoke($"  [patio] dup character {target} converted to item {dupItem} x{dupQty} (cost={price} of {coin})");
                }
                data["raffleNo"] = data.Int("raffleNo", 1) + 1; state.SaveUnderLock();
            }
        }
        if (rc != 0) return new Reply(rc, [Ack(55, rc)], [], [], new());
        var frames = new List<Message> { Ack(55), new(23, Messages.BuildMid23(Consts.SRC_PATIO_EXCHANGE, gid, [target], [1], data.Int("raffleNo", 1))) };
        if (isNew) frames.Add(new(13, Messages.BuildMid13(data.Map("chars"), Convert.FromHexString((string)(data.Get("vehicles") ?? "")), 0, [target])));
        frames.Add(new(12, Messages.BuildMid12ForState(data))); frames.Add(new(21, PoolFrame(data)));
        return new Reply(0, frames.ToArray(), [target], isNew ? [target] : [], new());
    });

    private (long ItemId, long Quantity) ResolveDupReward(OrderedMap pool, OrderedMap data, long roleId)
    {
        var custom = pool.Get("dupItem") as List<object?>;
        var hasCustomOverride = custom is { Count: >= 2 } && !(J.Int(custom[0]) == 1L && J.Int(custom[1]) == 500L);
        if (cultivation is { Strict: true } && !hasCustomOverride)
            return cultivation.ResolveDuplicateReward(data, roleId);
        return custom is { Count: >= 2 } ? (J.Int(custom[0]), J.Int(custom[1])) : (1L, 500L);
    }
}
