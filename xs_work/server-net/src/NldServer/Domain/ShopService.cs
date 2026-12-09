using System.Globalization;
using NldServer.Json;
using NldServer.Proto;
using NldServer.Random;

namespace NldServer.Domain;

/// <summary>
/// 商店模块核心服务：处理周期重置（日/周/月）、商店列表（<c>mid=143/144</c>）、
/// 商店详情（<c>mid=41/42</c>）、商店购买（<c>mid=43</c>）、手动刷新（<c>mid=128</c>）与免费商品红点（<c>mid=150</c>）。
/// </summary>
public sealed class ShopService
{
    public const int OP_OK = 0;
    public const int OP_SHOP_SCHEMA_NOT_EXIST = 31000;
    public const int OP_SHOP_GOOD_SCHEMA_NOT_EXIST = 31001;
    public const int OP_SHOP_NOT_EXIST = 31002;
    public const int OP_SHOP_PARAM_ERROR = 31003;
    public const int OP_SHOP_PURCHASE_COUNT_NOT_ENOUGH = 31004;
    public const int OP_SHOP_ITEM_NOT_ENOUGH = 31005;
    public const int OP_SHOP_CANNOT_PAY = 31006;
    public const int OP_SHOP_CANNOT_HAND_REFRESH = 31009;
    public const int OP_SHOP_REFRESH_COUNT_LIMIT = 31010;
    public const int OP_SHOP_REFRESH_PARAM_ERROR = 31011;
    public const int OP_SHOP_PURCHASE_CONDITION_NOT_ENOUGH = 31012;
    public const int OP_SHOP_CHECK_NOT_UNLOCK = 31014;

    public const long SRC_SHOP_PURCHASE = 10;
    public const long SRC_CURRENCY_SHOP = 12;
    public const long SRC_USE_ITEM_CHEST = 14;
    public const long SRC_BUY_MONTHLY_PASS = 21;
    public const long SRC_MONTHLY_PASS_REWARD = 22;
    public const long SRC_IN_APP_PURCHASE_TEST = 33;
    public const long SRC_REFRESH_SHOP = 44;
    public const long SRC_BUY_BATTLE_PASS = 65;
    public const long SRC_BUY_UPGRADE_BATTLE_PASS = 66;
    public const long SRC_BUY_LEVEL_PASS_PREMIUM = 71;

    private readonly PlayerState _state;
    private readonly ShopConfig _config;
    private readonly CultivationConfig _cultivation;
    private readonly IMailSink _mail;
    private readonly IClock _clock;
    private readonly PythonRandom _random;
    private readonly long _battlePassSeason;

    public ShopService(
        PlayerState state,
        ShopConfig config,
        CultivationConfig cultivation,
        IMailSink mail,
        IClock clock,
        PythonRandom? random = null,
        long battlePassSeason = BattlePassService.CurrentSeason)
    {
        _state = state;
        _config = config;
        _cultivation = cultivation;
        _mail = mail;
        _clock = clock;
        _random = random ?? new PythonRandom(null);
        _battlePassSeason = battlePassSeason;
    }

    public ShopConfig Config => _config;
    internal IMailSink Mail => _mail;

    public sealed record OpReply(int OpResult, GachaEngine.Message[] Frames, string LogLine);

    public sealed class GrantOutcome
    {
        public List<(long Id, long Count)> DisplayRewards { get; } = [];
        public List<long> AddedCharacters { get; } = [];
        public List<byte[]> AddedVehicles { get; } = [];
        public OrderedMap LogicDelta { get; } = new();
    }

    // =====================================================================
    // 登录与周期重置（05:00 UTC+8 日 / 周一 05:00 周 / 1 日 05:00 月）
    // =====================================================================

    /// <summary>显式启用商店持久化状态（首次收到商店/充值协议时调用）。</summary>
    public static void Activate(OrderedMap data, ShopConfig config, DateTimeOffset utcNow)
    {
        if (!ShopState.IsActive(data))
        {
            ShopState.SetPeriods(data, GameClock.DayKey(utcNow), GameClock.WeekKey(utcNow), GameClock.MonthKey(utcNow));
            if (ShopState.GetRolledGoods(data, 90201) is null)
                ShopState.SetRolledGoods(data, 90201, ShopConfig.InitialSupplyRoll);
        }
        EnsureActivityStarts(data, config, utcNow);
    }

    /// <summary>为已配置但尚未记录开启日的活动商店（如 Flare 20004）锚定当前游戏日 05:00 UTC+8。</summary>
    public static void EnsureActivityStarts(OrderedMap data, ShopConfig config, DateTimeOffset utcNow)
    {
        if (!config.IsLoaded || config.ActivityShops.Count == 0) return;
        var dayStart = GameClock.DayWindowUnix(utcNow).Start;
        foreach (var actId in config.ActivityShops.Keys)
        {
            if (ShopState.ActivityStartTime(data, actId) <= 0)
                ShopState.SetActivityStartTime(data, actId, dayStart);
        }
    }

    /// <summary>
    /// 惰性检查跨日/跨周/跨月重置、月卡每日未领补发、月卡与高级账号到期提醒邮件。
    /// 调用方必须已持有 <see cref="StateAccess.Gate"/>。
    /// </summary>
    public static bool EnsureReset(
        OrderedMap data,
        ShopConfig config,
        IMailSink? mail,
        PythonRandom? random,
        DateTimeOffset utcNow,
        long nowSec)
    {
        var dayKey = GameClock.DayKey(utcNow);
        var weekKey = GameClock.WeekKey(utcNow);
        var monthKey = GameClock.MonthKey(utcNow);

        if (!ShopState.IsActive(data))
        {
            Activate(data, config, utcNow);
            return false;
        }

        var prevDay = ShopState.Day(data);
        var prevWeek = ShopState.Week(data);
        var prevMonth = ShopState.Month(data);
        var reset = false;

        if (prevDay == 0 && prevWeek == 0 && prevMonth == 0)
        {
            ShopState.SetPeriods(data, dayKey, weekKey, monthKey);
            if (ShopState.GetRolledGoods(data, 90201) is null)
                ShopState.SetRolledGoods(data, 90201, ShopConfig.InitialSupplyRoll);
            EnsureActivityStarts(data, config, utcNow);
            return false;
        }

        var logic = data.Map("logic");

        if (prevDay != 0 && prevDay != dayKey)
        {
            foreach (var g in config.Goods.Values)
                if (g.RefreshType == 2 || (config.GetShop(g.ShopId)?.RefreshType == 2 && g.RefreshType == 0))
                    ShopState.ResetPurchasedCount(data, g.Id);

            ShopState.ClearAllHandRefresh(data);
            foreach (var s in config.Shops.Values)
                if (s.PickCount > 0 && s.RefreshType == 2)
                    ShopState.SetRolledGoods(data, s.Id, RollShopGoods(config, s.Id, random, ShopState.GetRolledGoods(data, s.Id)));

            // 月卡跨日处理：若昨日在有效期内且未领取（logic[23] == 0），通过邮件 3000008 补发。
            var mpValidity = logic.Int("22");
            var mpId = logic.Int("21");
            var mpClaimed = logic.Int("23") != 0;
            var prevDayStart = ParseDayKeyUnix(prevDay);
            if (mpId != 0 && mpValidity > prevDayStart && !mpClaimed && mail is not null)
            {
                mail.AddSystemMail(
                    config.Global.MonthlyRewardMailId,
                    "空月补给每日奖励补发",
                    "亲爱的准将同志：\n您在上一个游戏日有未领取的空月补给每日奖励，已通过本邮件补发。",
                    config.MonthlyPass.DailyRewards,
                    nowSec);
            }

            if (mpValidity > nowSec)
            {
                logic["23"] = 0L;
                if (mpValidity - nowSec <= config.Global.MonthlyMailDays * 86400L && logic.Int("30") == 0)
                {
                    mail?.AddSystemMail(
                        config.Global.MonthlyMailId,
                        "空月补给即将到期提醒",
                        "亲爱的准将同志：\n您的空月补给将在2天内到期，请留意续期。",
                        [],
                        nowSec);
                    logic["30"] = 1L;
                }
            }
            else if (mpId != 0 || mpValidity != 0)
            {
                logic["21"] = 0L;
                logic["23"] = 0L;
            }

            // 高级账号跨日处理：刷新每日竞技场保护次数 logic[28]，并在距到期 <= 2 天时发提醒邮件 3000006。
            var premiumEnd = logic.Int("27");
            if (premiumEnd > nowSec)
            {
                logic["28"] = 1L;
                var root = ShopState.Root(data, create: true);
                if (premiumEnd - nowSec <= config.Global.PremiumMailDays * 86400L && root.Int(ShopState.KEY_PREMIUM_MAIL_SENT) == 0)
                {
                    mail?.AddSystemMail(
                        config.Global.PremiumMailId,
                        "高级账号即将到期提醒",
                        "亲爱的准将同志：\n您的高级账号特权将在2天内到期，请留意续期。",
                        [],
                        nowSec);
                    root[ShopState.KEY_PREMIUM_MAIL_SENT] = 1L;
                }
            }
            else if (logic.ContainsKey("28"))
            {
                logic["28"] = 0L;
            }

            reset = true;
        }

        if (prevWeek != 0 && prevWeek != weekKey)
        {
            foreach (var g in config.Goods.Values)
                if (g.RefreshType == 3 || (config.GetShop(g.ShopId)?.RefreshType == 3 && g.RefreshType == 0))
                    ShopState.ResetPurchasedCount(data, g.Id);
            reset = true;
        }

        if (prevMonth != 0 && prevMonth != monthKey)
        {
            foreach (var g in config.Goods.Values)
                if (g.RefreshType == 4 || (config.GetShop(g.ShopId)?.RefreshType == 4 && g.RefreshType == 0))
                    ShopState.ResetPurchasedCount(data, g.Id);
            reset = true;
        }

        ShopState.SetPeriods(data, dayKey, weekKey, monthKey);
        EnsureActivityStarts(data, config, utcNow);
        return reset;
    }

    public static bool PrepareLogin(
        OrderedMap data,
        ShopConfig config,
        IMailSink? mail,
        PythonRandom? random,
        DateTimeOffset utcNow,
        long nowSec)
    {
        if (!ShopState.IsActive(data) || !config.IsLoaded) return false;
        return EnsureReset(data, config, mail, random, utcNow, nowSec);
    }

    // =====================================================================
    // mid=143 获取商店列表 / mid=41 获取单店内容
    // =====================================================================

    /// <summary><c>mid=143 Clt_G_GetShopList</c>：返回 <c>mid=144</c> + <c>mid=10(143)</c>。</summary>
    public OpReply GetShopList(bool saveEnabled)
    {
        if (!saveEnabled)
            return new(0, [new(144, BuildGetShopListWire(_state.Snapshot(), _config)), new(10, Messages.BuildMid10(143))],
                "[shop] get_list no-save");

        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            EnsureFreshUnderLock(data);
            _state.SaveUnderLock();
            var (effList, effDatas) = GetEffectiveShopOrder(data, _config);
            var body = BuildGetShopListWire(data, _config);
            return new OpReply(0,
                [new(144, body), new(10, Messages.BuildMid10(143))],
                $"[shop] get_list shops={effList.Count} datas={effDatas.Count} len={body.Length}");
        });
    }

    /// <summary><c>mid=41 Clt_G_GetShopContent</c>：返回 <c>mid=42</c> + <c>mid=10(41)</c>。</summary>
    public OpReply GetShopContent(long shopId, bool saveEnabled)
    {
        if (_config.GetShop(shopId) is null)
            return Error(41, OP_SHOP_NOT_EXIST, $"[shop] get_content rejected unknown shop={shopId}");

        if (!saveEnabled)
            return new(0, [new(42, BuildShopDataWire(_state.Snapshot(), _config, shopId)), new(10, Messages.BuildMid10(41))],
                $"[shop] get_content no-save shop={shopId}");

        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            EnsureFreshUnderLock(data);
            _state.SaveUnderLock();
            var body = BuildShopDataWire(data, _config, shopId);
            return new OpReply(0,
                [new(42, body), new(10, Messages.BuildMid10(41))],
                $"[shop] get_content shop={shopId} len={body.Length}");
        });
    }

    // =====================================================================
    // mid=43 商店购买
    // =====================================================================

    /// <summary><c>mid=43 Clt_G_ShopPurchase</c>：代币/钻石/信用点购买与免费每日领取。</summary>
    public OpReply Purchase(Messages.ShopPurchaseRequest req, bool saveEnabled)
    {
        if (req.Count <= 0)
            return Error(43, OP_SHOP_PARAM_ERROR, $"[shop] purchase rejected count={req.Count}");

        if (!saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(43))], $"[shop] purchase no-save shop={req.ShopId} idx={req.Index} item={req.ItemId}");

        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            EnsureFreshUnderLock(data);

            var shop = _config.GetShop(req.ShopId);
            if (shop is null)
                return Error(43, OP_SHOP_NOT_EXIST, $"[shop] purchase rejected unknown shop={req.ShopId}");

            var goods = ResolveTargetGoods(data, req.ShopId, req.Index, req.ItemId);
            if (goods is null)
                return Error(43, OP_SHOP_GOOD_SCHEMA_NOT_EXIST,
                    $"[shop] purchase rejected missing goods shop={req.ShopId} idx={req.Index} item={req.ItemId}");

            if (goods.PurchaseType == 2 && goods.PriceCount == 0 && goods.CurrencyShopId != 0)
                return Error(43, OP_SHOP_CANNOT_PAY,
                    $"[shop] purchase rejected rmb-only goods={goods.Id} cshop={goods.CurrencyShopId}");

            var nowSec = _clock.UnixSeconds;
            if (goods.LimitType == 2 && goods.BornDays > 0)
            {
                var createTime = BornAnchorUnix(data);
                if (nowSec > createTime + goods.BornDays * 86400L)
                    return Error(43, OP_SHOP_PURCHASE_CONDITION_NOT_ENOUGH,
                        $"[shop] purchase rejected expired born-limit goods={goods.Id}");
            }

            if (!IsGoodsUnlocked(data, goods.Unlocks, nowSec))
                return Error(43, OP_SHOP_CHECK_NOT_UNLOCK,
                    $"[shop] purchase rejected locked goods={goods.Id} cond={goods.Unlocks}");

            var itemDef = _config.GetItem(goods.ItemId);
            // 时装（StorageType=6）与名片背景（StorageType=13）不可重复持有。
            if (itemDef is { StorageType: 6 or 13 } && (PlayerState.ItemCount(data, goods.ItemId) >= 1 || req.Count > 1))
                return Error(43, OP_SHOP_PURCHASE_COUNT_NOT_ENOUGH,
                    $"[shop] purchase rejected already owned unique item={goods.ItemId}");

            var purchased = ShopState.PurchasedCount(data, goods.Id);
            if (goods.MaxPurchaseCount > 0 && req.Count > goods.MaxPurchaseCount - purchased)
                return Error(43, OP_SHOP_PURCHASE_COUNT_NOT_ENOUGH,
                    $"[shop] purchase rejected limit goods={goods.Id} bought={purchased} req={req.Count} max={goods.MaxPurchaseCount}");

            long totalCost, totalGrantCount;
            try
            {
                totalCost = checked(goods.PriceCount * req.Count);
                totalGrantCount = checked(goods.ItemCount * req.Count);
            }
            catch (OverflowException)
            {
                return Error(43, OP_SHOP_PURCHASE_COUNT_NOT_ENOUGH,
                    $"[shop] purchase rejected overflow goods={goods.Id} req={req.Count}");
            }

            if (totalCost > 0 && PlayerState.ItemCount(data, goods.PriceId) < totalCost)
                return Error(43, OP_SHOP_ITEM_NOT_ENOUGH,
                    $"[shop] purchase rejected insufficient priceId={goods.PriceId} need={totalCost}");

            var tracker = new TaskTracker();
            var trackTasks = TaskService.IsActive(data);
            var fullSync = trackTasks && TaskService.EnsureSynced(data, _mail, _clock.UtcNow, nowSec, tracker, _battlePassSeason, evaluate: false).FullSyncNeeded;
            if (totalCost > 0)
            {
                if (!ItemLedger.ConsumeItem(data, goods.PriceId, totalCost, track: trackTasks, tracker: tracker))
                    return Error(43, OP_SHOP_ITEM_NOT_ENOUGH,
                        $"[shop] purchase rejected insufficient priceId={goods.PriceId} need={totalCost}");
            }

            ShopState.AddPurchasedCount(data, goods.Id, req.Count);
            var isAutoOpenPack = itemDef is { Type: 5, StorageType: 2, Param1: 2, ShowInStorage: false }
                && _config.GetRewards(itemDef.Param2).Count > 0;
            var grant = GrantItemOrPack(data, _config, _cultivation, goods.ItemId, totalGrantCount, nowSec, trackTasks ? tracker : null, _battlePassSeason);

            if (trackTasks)
            {
                tracker.OnShopPurchase(data, req.ShopId, shop.ActivityId, req.Count);
                TaskService.EvaluateAll(data, tracker, _battlePassSeason);
            }

            _state.SaveUnderLock();

            var mergedRewards = TaskService.Merge(grant.DisplayRewards);
            var frames = new List<GachaEngine.Message>();
            frames.Add(new(12, Messages.BuildMid12ForState(data)));
            if (grant.AddedCharacters.Count > 0)
                frames.Add(new(13, Messages.BuildMid13(data.Map("chars"), Vehicles(data), 0, grant.AddedCharacters.ToArray())));
            if (grant.AddedVehicles.Count > 0)
                frames.Add(new(13, Messages.BuildMid13(new OrderedMap(), grant.AddedVehicles, isAll: 0)));
            if (grant.LogicDelta.Count > 0)
                frames.Add(new(15, Messages.BuildMid15(grant.LogicDelta, isAll: 0)));

            frames.Add(new(42, BuildShopDataWire(data, _config, req.ShopId)));
            AppendTaskDeltaFrame(frames, data, tracker, fullSync);
            // 自动拆包礼包（Type=5, StorageType=2, Param1=2, ShowInStorage=false）必须以
            // ItemSource=14 (UseItemChest) 下发拆包奖励：客户端 UI_GiftShopPurchaseController
            // 下单时会置 ShopManager.PurchaseGift=true，MSG_G_Clt_ItemList 会主动忽略 ItemSource=10。
            // 同时 mid=23 放在 mid=12/13/15/42/16 之后下发，确保弹窗时背包、高账时长与商店限购状态已更新。
            if (mergedRewards.Count > 0)
                frames.Add(new(23, Messages.BuildMid23(
                    isAutoOpenPack ? SRC_USE_ITEM_CHEST : SRC_SHOP_PURCHASE,
                    isAutoOpenPack ? goods.ItemId : goods.Id,
                    mergedRewards.Select(r => r.Id).ToArray(),
                    mergedRewards.Select(r => r.Count).ToArray())));
            frames.Add(new(10, Messages.BuildMid10(43)));

            return new OpReply(0, frames.ToArray(),
                $"[shop] purchase ok shop={req.ShopId} goods={goods.Id} x{req.Count} cost={goods.PriceId}x{totalCost} bought={purchased + req.Count}");
        });
    }

    // =====================================================================
    // mid=128 手动刷新商店
    // =====================================================================

    /// <summary><c>mid=128 Clt_G_RefreshShop</c>：手动刷新每日军需处（<c>90201</c>）。</summary>
    public OpReply RefreshShop(Messages.RefreshShopRequest req, bool saveEnabled)
    {
        if (!saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(128))], $"[shop] refresh no-save shop={req.ShopId}");

        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            EnsureFreshUnderLock(data);

            var shop = _config.GetShop(req.ShopId);
            if (shop is null)
                return Error(128, OP_SHOP_NOT_EXIST, $"[shop] refresh rejected unknown shop={req.ShopId}");
            if (shop.HandRefresh == 0 || shop.RefreshCosts.Count == 0)
                return Error(128, OP_SHOP_CANNOT_HAND_REFRESH, $"[shop] refresh rejected cannot hand-refresh shop={req.ShopId}");

            var handCount = ShopState.HandRefreshCount(data, req.ShopId);
            if (handCount >= shop.RefreshCosts.Count)
                return Error(128, OP_SHOP_REFRESH_COUNT_LIMIT,
                    $"[shop] refresh rejected limit shop={req.ShopId} count={handCount}/{shop.RefreshCosts.Count}");

            var price = shop.RefreshCosts[(int)handCount];
            var costItemId = shop.RefreshItemId != 0 ? shop.RefreshItemId : ActorLevelTable.ItemDiamond;
            var tracker = new TaskTracker();
            var trackTasks = TaskService.IsActive(data);
            var fullSync = trackTasks && TaskService.EnsureSynced(data, _mail, _clock.UtcNow, _clock.UnixSeconds, tracker, _battlePassSeason, evaluate: false).FullSyncNeeded;

            if (price > 0 && !ItemLedger.ConsumeItem(data, costItemId, price, track: trackTasks, tracker: tracker))
                return Error(128, OP_SHOP_ITEM_NOT_ENOUGH,
                    $"[shop] refresh rejected insufficient item={costItemId} need={price}");

            var previousRoll = ShopState.GetRolledGoods(data, req.ShopId);
            var nextRoll = RollShopGoods(_config, req.ShopId, _random, previousRoll);
            ShopState.SetRolledGoods(data, req.ShopId, nextRoll);
            foreach (var gid in nextRoll)
                ShopState.ResetPurchasedCount(data, gid);
            ShopState.SetHandRefreshCount(data, req.ShopId, handCount + 1);

            if (trackTasks) TaskService.EvaluateAll(data, tracker, _battlePassSeason);
            _state.SaveUnderLock();

            var frames = new List<GachaEngine.Message>
            {
                new(12, Messages.BuildMid12ForState(data)),
                new(42, BuildShopDataWire(data, _config, req.ShopId))
            };
            AppendTaskDeltaFrame(frames, data, tracker, fullSync);
            frames.Add(new(10, Messages.BuildMid10(128)));

            return new OpReply(0, frames.ToArray(),
                $"[shop] refresh ok shop={req.ShopId} count={handCount}->{handCount + 1} cost={costItemId}x{price} items=[{string.Join(",", nextRoll)}]");
        });
    }

    // =====================================================================
    // 奖励拆包与发放公共工具
    // =====================================================================

    /// <summary>
    /// 发放单个商店商品或充值项：自动拆包 <c>ShowInStorage=false</c> 的礼包（<c>40001..40510</c>），
    /// 自动生效月卡（<c>1230001</c>）、高级账号时长（<c>1230002..1230007</c>）、战令解锁（<c>1220002..1220004</c>）、
    /// 角色解锁/重复转碎片（<c>100xxx</c>），其余道具进入背包。
    /// </summary>
    public static GrantOutcome GrantItemOrPack(
        OrderedMap data,
        ShopConfig config,
        CultivationConfig? cultivation,
        long itemId,
        long count,
        long nowSec,
        TaskTracker? tracker = null,
        long battlePassSeason = BattlePassService.CurrentSeason)
    {
        var outcome = new GrantOutcome();
        GrantRecursive(data, config, cultivation, itemId, count, nowSec, tracker, outcome, battlePassSeason);
        return outcome;
    }

    private static void GrantRecursive(
        OrderedMap data,
        ShopConfig config,
        CultivationConfig? cultivation,
        long itemId,
        long count,
        long nowSec,
        TaskTracker? tracker,
        GrantOutcome outcome,
        long battlePassSeason)
    {
        if (count <= 0) return;
        var itemDef = config.GetItem(itemId);
        var logic = data.Map("logic");
        var track = tracker is not null && TaskService.IsActive(data);

        // 1. 不进背包的固定奖励礼包（40001..40510，Type=5, StorageType=2, Param1=2, ShowInStorage=false）
        if (itemDef is { Type: 5, StorageType: 2, Param1: 2, ShowInStorage: false })
        {
            var rewards = config.GetRewards(itemDef.Param2);
            if (rewards.Count > 0)
            {
                foreach (var entry in rewards)
                    GrantRecursive(data, config, cultivation, entry.ItemId, checked(entry.MinCount * count), nowSec, tracker, outcome, battlePassSeason);
                return;
            }
        }

        // 2. 月卡激活道具（1230001，Type=2, Param1=6）
        if (itemId == 1230001 || itemDef is { Type: 2, Param1: 6 })
        {
            var baseTime = Math.Max(nowSec, logic.Int("22"));
            var maxEnd = nowSec + config.Global.MonthlyMaxDays * 86400L;
            var addSec = Math.Min(config.Global.MonthlyMaxDays * 86400L, 30L * 86400L * Math.Min(count, 100L));
            var nextValidity = Math.Min(maxEnd, baseTime + addSec);
            logic["21"] = config.MonthlyPass.Id;
            logic["22"] = nextValidity;
            logic["30"] = 0L;
            if (!logic.ContainsKey("23")) logic["23"] = 0L;
            outcome.LogicDelta["21"] = config.MonthlyPass.Id;
            outcome.LogicDelta["22"] = nextValidity;
            outcome.LogicDelta["23"] = logic.Int("23");
            outcome.LogicDelta["30"] = 0L;

            foreach (var (rid, rcount) in config.MonthlyPass.DirectRewards)
            {
                var qty = checked(rcount * count);
                ItemLedger.AddItem(data, rid, qty, track: track, tracker: tracker);
                outcome.DisplayRewards.Add((rid, qty));
            }
            return;
        }

        // 3. 高级账号时长道具（1230002..1230007，Type=2, StorageType=9, Param1=7, Param2=days）
        if (itemDef is { Type: 2, StorageType: 9, Param1: 7 } || itemId is >= 1230002 and <= 1230007)
        {
            var daysPerUnit = itemDef?.Param2 > 0 ? itemDef.Param2 : itemId switch
            {
                1230002 => 1L,
                1230003 => 3L,
                1230004 => 7L,
                1230005 => 30L,
                1230006 => 90L,
                1230007 => 180L,
                _ => 1L
            };
            var addSeconds = checked(daysPerUnit * count * 86400L);
            var baseTime = Math.Max(nowSec, logic.Int("27"));
            var maxEnd = nowSec + config.Global.PremiumMaxDays * 86400L;
            var nextEnd = Math.Min(maxEnd, baseTime + addSeconds);
            logic["27"] = nextEnd;
            logic["28"] = 1L;
            ShopState.Root(data, create: true)[ShopState.KEY_PREMIUM_MAIL_SENT] = 0L;
            outcome.LogicDelta["27"] = nextEnd;
            outcome.LogicDelta["28"] = 1L;
            outcome.DisplayRewards.Add((itemId, count));
            return;
        }

        // 4. 战令解锁/升级道具（1220002=高级战令, 1220003=豪华战令, 1220004=升级豪华战令）
        if (BattlePassService.IsPassUnlockItem(itemId) || itemDef is { Type: 2, Param1: 3 or 4 or 5 })
        {
            var season = BattlePassService.ActiveSeason(data, battlePassSeason);
            if (logic.Int(PlayerState.Key(BattlePassService.L_SEASON)) != season)
            {
                logic[PlayerState.Key(BattlePassService.L_SEASON)] = season;
                outcome.LogicDelta[PlayerState.Key(BattlePassService.L_SEASON)] = season;
            }
            var tierIdx = (itemId == BattlePassService.ITEM_PASS_ADVANCED || itemDef?.Param1 == 3) ? 0
                : (itemId == BattlePassService.ITEM_PASS_DELUXE || itemDef?.Param1 == 4) ? 1 : 2;
            var nextAdv = tierIdx == 0 ? Math.Max(1L, logic.Int(PlayerState.Key(BattlePassService.L_PREMIUM))) : 2L;
            logic[PlayerState.Key(BattlePassService.L_PREMIUM)] = nextAdv;
            outcome.LogicDelta[PlayerState.Key(BattlePassService.L_PREMIUM)] = nextAdv;
            outcome.DisplayRewards.Add((itemId, count));

            if (TaskCfg.BattlePasses.TryGetValue(season, out var bpDef) && tierIdx < bpDef.ExtraRewards.Length)
            {
                foreach (var (rid, rcount) in TaskCfg.RewardGroup(bpDef.ExtraRewards[tierIdx]))
                    GrantRecursive(data, config, cultivation, rid, checked(rcount * count), nowSec, tracker, outcome, battlePassSeason);
            }
            return;
        }

        // 5. 战令经验道具（1220001 直购/豪华经验 + 1220005..1220007 任务经验，均为 1:1）
        if (BattlePassService.IsExpItem(itemId))
        {
            var (gained, _, newLevel) = BattlePassService.ConsumeExpItems(data, itemId, count);
            if (gained > 0 || logic.Int(PlayerState.Key(BattlePassService.L_LEVEL)) >= BattlePassService.MaxLevel)
            {
                outcome.LogicDelta[PlayerState.Key(BattlePassService.L_WEEK_EXP)] = logic.Int(PlayerState.Key(BattlePassService.L_WEEK_EXP));
                outcome.LogicDelta[PlayerState.Key(BattlePassService.L_SEASON)] = BattlePassService.ActiveSeason(data, battlePassSeason);
                outcome.LogicDelta[PlayerState.Key(BattlePassService.L_LEVEL)] = newLevel;
                outcome.LogicDelta[PlayerState.Key(BattlePassService.L_LEVEL_EXP)] = logic.Int(PlayerState.Key(BattlePassService.L_LEVEL_EXP));
            }
            outcome.DisplayRewards.Add((itemId, count));
            return;
        }

        // 6. 载具解锁道具（Type=4, StorageType=8）：写入 vehicles/extraVehicles，不进背包
        if (TaskCfg.IsVehicleItem(itemId) || itemDef is { Type: 4, StorageType: 8 })
        {
            var vid = itemDef is { Param1: > 0 } ? itemDef.Param1 : itemId;
            if (PlayerState.AddVehicle(data, vid, out var vRaw))
                outcome.AddedVehicles.Add(vRaw);
            outcome.DisplayRewards.Add((itemId, 1));
            return;
        }

        // 7. 角色卡（Type=3, StorageType=7 或在 CultivationConfig 中登记的角色 ID）
        var isChar = itemDef is { Type: 3, StorageType: 7 } || (cultivation?.HasCharacter(itemId) ?? false);
        if (isChar)
        {
            var cid = itemDef is { Param1: > 0 } ? itemDef.Param1 : itemId;
            var converter = cultivation ?? CultivationConfig.Empty();
            var granted = converter.GrantCharacterCopies(
                data,
                cid,
                count,
                grantDefaultSkin: true,
                (dupId, dupCount) => ItemLedger.AddItem(data, dupId, dupCount, track: track, tracker: tracker),
                out var unlockedNew);
            if (unlockedNew) outcome.AddedCharacters.Add(cid);
            outcome.DisplayRewards.AddRange(granted);
            return;
        }

        // 8. 常规道具、货币、时装、背景、随机材料箱等进入背包
        ItemLedger.AddItem(data, itemId, count, track: track, tracker: tracker);
        outcome.DisplayRewards.Add((itemId, count));
    }

    // =====================================================================
    // 协议组帧与条件判定
    // =====================================================================

    public static IReadOnlyList<Messages.ShopItemWire> GetShopItemsWire(OrderedMap data, ShopConfig config, long shopId)
    {
        var createTime = BornAnchorUnix(data);
        var shop = config.GetShop(shopId);
        IReadOnlyList<ShopConfig.ShopGoodsDef> goodsList;

        if (shopId == 90201 || (shop?.PickCount ?? 0) > 0)
        {
            var rolled = ShopState.GetRolledGoods(data, shopId) ?? ShopConfig.InitialSupplyRoll;
            goodsList = rolled.Select(config.GetGoods).Where(g => g is not null).Cast<ShopConfig.ShopGoodsDef>().ToArray();
        }
        else
        {
            goodsList = config.GetShopGoods(shopId).Where(g => g.LimitType != 1).ToArray();
        }

        var result = new List<Messages.ShopItemWire>(goodsList.Count);
        foreach (var g in goodsList)
        {
            var purchased = ShopState.PurchasedCount(data, g.Id);
            if (g.LimitType == 2 && g.BornDays > 0)
            {
                result.Add(new Messages.ShopItemWire(
                    Id: g.Id,
                    PurchasedCount: purchased,
                    MaxPurchaseCount: g.MaxPurchaseCount,
                    EndTime: createTime + g.BornDays * 86400L,
                    StartTime: createTime));
            }
            else
            {
                result.Add(new Messages.ShopItemWire(
                    Id: g.Id,
                    PurchasedCount: purchased));
            }
        }
        return result;
    }

    public static byte[] BuildShopDataWire(OrderedMap data, ShopConfig config, long shopId)
    {
        var shop = config.GetShop(shopId);
        var items = GetShopItemsWire(data, config, shopId);
        var actId = shop?.ActivityId ?? 0;
        var actStart = actId > 0 ? ShopState.ActivityStartTime(data, actId) : 0;
        if (actStart <= 0 && shopId == 90305L && ShopState.IsActive(data))
            actStart = ShopState.ActivityStartTime(data, 20004L);
        var startTime = actStart > 0 ? actStart : config.DefaultShopStartTime(shopId);
        var endTime = actStart > 0 ? actStart + 30L * 86400 : 0L;
        var handRefresh = ShopState.HandRefreshCount(data, shopId);
        return Messages.BuildMid42(shopId, items, startTime, endTime, handRefreshCount: handRefresh, weight: 1);
    }

    /// <summary>
    /// 组装 <c>mid=144</c> 返回的商店清单与详情顺序。未启用持久化时与冻结抓包逐字节一致（25/13），
    /// 启用后补充配置文件中的耀斑活动商店（<c>90701/90702</c>）及耀斑礼包（<c>90305</c>）。
    /// </summary>
    public static (IReadOnlyList<long> ShopList, IReadOnlyList<long> ShopDataOrder) GetEffectiveShopOrder(
        OrderedMap data, ShopConfig config)
    {
        if (!ShopState.IsActive(data) || !config.IsLoaded)
            return (config.ShopList, config.ShopDataOrder);

        var list = config.ShopList.ToList();
        var listSet = list.ToHashSet();
        var datas = config.ShopDataOrder.ToList();
        var dataSet = datas.ToHashSet();

        void AppendShop(long sid)
        {
            if (config.GetShop(sid) is null) return;
            if (listSet.Add(sid)) list.Add(sid);
            if (dataSet.Add(sid)) datas.Add(sid);
        }

        if (config.ActivityShops.TryGetValue(20004L, out var flareShops))
            foreach (var sid in flareShops)
                AppendShop(sid);
        AppendShop(90305L);
        return (list, datas);
    }

    public static byte[] BuildGetShopListWire(OrderedMap data, ShopConfig config)
    {
        var (shopList, shopDataOrder) = GetEffectiveShopOrder(data, config);
        var datas = shopDataOrder.Select(sid => BuildShopDataWire(data, config, sid));
        return Messages.BuildMid144(shopList, datas);
    }

    /// <summary>计算当前拥有免费可领商品的商店红点列表（如高级账号专属商店 <c>90602</c>）。</summary>
    public static long[] ComputeRedDotShops(OrderedMap data, ShopConfig config, long nowSec)
    {
        var result = new List<long>();
        var premiumActive = data.Map("logic").Int("27") > nowSec;
        if (premiumActive)
        {
            var freeRemaining = config.GetShopGoods(90602)
                .Any(g => g.PriceCount == 0 && g.MaxPurchaseCount > 0 && ShopState.PurchasedCount(data, g.Id) < g.MaxPurchaseCount);
            if (freeRemaining) result.Add(90602);
        }
        return result.ToArray();
    }

    public static bool IsGoodsUnlocked(OrderedMap data, string unlocks) =>
        IsGoodsUnlocked(data, unlocks, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    public static bool IsGoodsUnlocked(OrderedMap data, string unlocks, long nowSec)
    {
        if (string.IsNullOrWhiteSpace(unlocks)) return true;
        foreach (var raw in unlocks.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var expr = raw.Trim();
            if (expr.StartsWith("ActorLevel(", StringComparison.Ordinal) && expr.EndsWith(')'))
            {
                var inner = expr["ActorLevel(".Length..^1];
                if (long.TryParse(inner, NumberStyles.Integer, CultureInfo.InvariantCulture, out var needLv))
                {
                    var curLv = data.Map("props").Int("8", ActorLevelTable.MinLevel);
                    if (curLv < needLv) return false;
                }
            }
            else if (expr.StartsWith("GoodsPurchaseCount(", StringComparison.Ordinal) && expr.EndsWith(')'))
            {
                var parts = expr["GoodsPurchaseCount(".Length..^1].Split(',');
                if (parts.Length >= 3 &&
                    long.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var preGoodsId) &&
                    long.TryParse(parts[2].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var needCount))
                {
                    if (ShopState.PurchasedCount(data, preGoodsId) < needCount) return false;
                }
            }
            else if (expr.StartsWith("LevelPass(", StringComparison.Ordinal) && expr.EndsWith(')'))
            {
                var inner = expr["LevelPass(".Length..^1];
                if (long.TryParse(inner, NumberStyles.Integer, CultureInfo.InvariantCulture, out var levelId))
                {
                    if (!TaskEvaluator.IsLevelPassed(data, levelId)) return false;
                }
            }
            else if (expr.StartsWith("ActivityDay(", StringComparison.Ordinal) && expr.EndsWith(')'))
            {
                var parts = expr["ActivityDay(".Length..^1].Split(',');
                if (parts.Length >= 2 &&
                    long.TryParse(parts[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var actId) &&
                    long.TryParse(parts[1].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var needDay) &&
                    needDay > 0)
                {
                    var start = ShopState.ActivityStartTime(data, actId);
                    if (start <= 0 || nowSec < checked(start + (needDay - 1) * 86400L))
                        return false;
                }
            }
        }
        return true;
    }

    internal ShopConfig.ShopGoodsDef? ResolveTargetGoods(OrderedMap data, long shopId, long index, long itemId)
    {
        var shop = _config.GetShop(shopId);
        List<ShopConfig.ShopGoodsDef> active;
        if (shopId == 90201 || (shop?.PickCount ?? 0) > 0)
        {
            var rolled = ShopState.GetRolledGoods(data, shopId) ?? ShopConfig.InitialSupplyRoll;
            active = rolled.Select(_config.GetGoods).Where(g => g is not null).Cast<ShopConfig.ShopGoodsDef>().ToList();
        }
        else
        {
            active = _config.GetShopGoods(shopId).Where(g => g.LimitType != 1).ToList();
        }

        // 1. itemId 直接就是该店的商品 ID（DataShopContent.Id，如 9020103）
        if (itemId != 0)
        {
            var byGoodsId = active.FirstOrDefault(g => g.Id == itemId);
            if (byGoodsId is not null) return byGoodsId;
            if (_config.GetGoods(itemId) is { } direct && direct.ShopId == shopId && shopId != 90201)
                return direct;
        }

        // 2. 按 index 定位（兼容 0-based 与 1-based，若同时传了 itemId 则校验匹配）
        if (index >= 0 && index < active.Count)
        {
            var g0 = active[(int)index];
            if (itemId == 0 || g0.ItemId == itemId || g0.Id == itemId) return g0;
        }
        if (index >= 1 && index <= active.Count)
        {
            var g1 = active[(int)index - 1];
            if (itemId == 0 || g1.ItemId == itemId || g1.Id == itemId) return g1;
        }

        // 3. 按道具 ID（DataShopContent.ItemID）在当前商品列表里匹配
        if (itemId != 0)
        {
            var byItemId = active.FirstOrDefault(g => g.ItemId == itemId);
            if (byItemId is not null) return byItemId;
        }

        // 4. 若 itemId == 0 且 index 在范围内，兜底返回对应槽位
        if (index >= 0 && index < active.Count) return active[(int)index];
        if (index >= 1 && index <= active.Count) return active[(int)index - 1];
        return null;
    }

    internal static long[] RollShopGoods(
        ShopConfig config,
        long shopId,
        PythonRandom? random,
        IReadOnlyList<long>? previousRoll = null)
    {
        var shop = config.GetShop(shopId);
        var pick = shop?.PickCount > 0 ? shop.PickCount : 8;
        var pool = config.GetShopGoods(shopId).Where(g => g.LimitType != 1).Select(g => g.Id).ToList();
        if (pool.Count <= pick) return pool.ToArray();

        var rng = random ?? new PythonRandom(null);
        var selected = new List<long>(pick);
        var candidates = new List<long>(pool);
        for (var i = 0; i < pick && candidates.Count > 0; i++)
        {
            var idx = (int)(rng.GetRandBits(32) % (ulong)candidates.Count);
            selected.Add(candidates[idx]);
            candidates.RemoveAt(idx);
        }

        // 若恰好与上一轮完全相同则旋转一位，确保每次刷新面板都有可见变化。
        if (previousRoll is not null && selected.SequenceEqual(previousRoll) && candidates.Count > 0)
            selected[0] = candidates[0];

        return selected.ToArray();
    }

    internal void EnsureFreshUnderLock(OrderedMap data)
    {
        if (!ShopState.IsActive(data))
            Activate(data, _config, _clock.UtcNow);
        else
            EnsureReset(data, _config, _mail, _random, _clock.UtcNow, _clock.UnixSeconds);
    }

    internal static void AppendTaskDeltaFrame(List<GachaEngine.Message> frames, OrderedMap data, TaskTracker tracker, bool fullSync = false)
    {
        if (TaskService.BuildMid16Frame(data, tracker, fullSync) is { } body)
            frames.Add(new(16, body));
    }

    private static long BornAnchorUnix(OrderedMap data)
    {
        var createTime = data.Map("props").Int("4", 1793967095L);
        return createTime > 0 ? createTime : 1793967095L;
    }

    private static long ParseDayKeyUnix(int dayKey)
    {
        var year = dayKey / 10000;
        var month = (dayKey / 100) % 100;
        var day = dayKey % 100;
        if (year < 2000 || month is < 1 or > 12 || day is < 1 or > 31) return 0;
        return GameClock.StartOfGameDayUnix(new DateTime(year, month, day));
    }

    private static byte[] Vehicles(OrderedMap data) => Convert.FromHexString((string)(data.Get("vehicles") ?? ""));
    private static OpReply Error(int mid, int rc, string log) => new(rc, [new(10, Messages.BuildMid10(mid, rc))], log);
}
