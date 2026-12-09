using System.Globalization;
using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 离线充值与月卡领奖服务：处理 <c>mid=174 Clt_G_InAppPrePurchase</c>、
/// <c>mid=56 Clt_G_InAppPurchase</c>、<c>mid=67 Clt_G_InAppPurchaseTest</c> 及
/// <c>mid=130 Clt_G_ClaimMonthlyPassReward</c>。
/// </summary>
public sealed class BillingService
{
    public const int OP_OK = 0;
    public const int OP_PURCHASE_FAILED = 40003;
    public const int OP_PURCHASE_PRODUCT_ID_ERROR = 40006;
    public const int OP_PURCHASE_MAX_COUNT_LIMIT = 40012;
    public const int OP_MONTHLY_PASS_CFG_NOT_EXIST = 510061;
    public const int OP_MONTHLY_PASS_NOT_QUALIFIED = 510062;
    public const int OP_MONTHLY_PASS_CLAIM_PARAM_ERROR = 510063;
    public const int OP_MONTHLY_PASS_AWARD_CLAIMED = 510064;
    public const int OP_MONTHLY_PASS_PURCHASE_MAX_TIME_ERROR = 510065;
    public const int OP_PREMIUM_PURCHASE_MAX_TIME_ERROR = 560000;

    private readonly PlayerState _state;
    private readonly ShopService _shopService;
    private readonly ShopConfig _config;
    private readonly CultivationConfig _cultivation;
    private readonly IClock _clock;
    private readonly long _battlePassSeason;
    private readonly IMailSink _mail;

    public BillingService(
        PlayerState state,
        ShopService shopService,
        ShopConfig config,
        CultivationConfig cultivation,
        IClock clock,
        long battlePassSeason = BattlePassService.CurrentSeason,
        IMailSink? mail = null)
    {
        _state = state;
        _shopService = shopService;
        _config = config;
        _cultivation = cultivation;
        _clock = clock;
        _battlePassSeason = battlePassSeason;
        _mail = mail ?? shopService.Mail;
    }

    // =====================================================================
    // mid=174 充值预下单（离线直充结算，避免触发客户端 Event 411 拉起 B 站 SDK 支付页）
    // mid=56  正式充值完成 / mid=67 测试充值
    // =====================================================================

    /// <summary>
    /// <c>mid=174 Clt_G_InAppPrePurchase</c>：客户端所有人民币直购入口（月卡、信用点、高级账号、直购礼包、
    /// 直购时装、首充、战令、载具直购）点击购买时首先发送此消息。
    /// 若服务端返回 <c>OpResult(174, 0)</c>，客户端 <c>MSG_G_Clt_OpResult</c> 会派发 <c>Event 411</c>
    /// 调用 <c>IAPManager.PrePurchaseSuccess -> TryPurchase -> BilibiliServiceImpl.BuyGoods</c> 跳转 B 站支付页。
    /// 因此在离线模拟模式下，直接在 <c>mid=174</c> 内完成校验、记账与道具发放，并以 <c>OpResult(43, 0)</c>
    /// 触发客户端 <c>Event 313 (ShopPurchaseSuccess)</c> 关闭购买确认弹窗、刷新商店界面，彻底绕过 B 站 SDK 支付。
    /// </summary>
    public ShopService.OpReply PrePurchase(Messages.InAppPrePurchaseRequest req, bool saveEnabled) =>
        SettleIap(174, req.ProductId, req.GoodsId, req.ShopId, req.ItemId, req.ProductCount, saveEnabled);

    /// <summary><c>mid=56 Clt_G_InAppPurchase</c>：离线模拟支付结算并发放道具。</summary>
    public ShopService.OpReply Purchase(Messages.InAppPurchaseRequest req, bool saveEnabled) =>
        SettleIap(56, req.ProductId, 0, 0, 0, 1, saveEnabled);

    /// <summary><c>mid=67 Clt_G_InAppPurchaseTest</c>：客户端测试直充通道。</summary>
    public ShopService.OpReply PurchaseTest(long id, bool saveEnabled) =>
        SettleIap(67, "", id, 0, 0, 1, saveEnabled);

    private ShopService.OpReply SettleIap(
        int mid,
        string productId,
        long numericId,
        long reqShopId,
        long reqItemId,
        long reqCount,
        bool saveEnabled)
    {
        if (string.Equals(_config.IapMode, "reject", StringComparison.OrdinalIgnoreCase))
            return Error(mid, OP_PURCHASE_FAILED, $"[iap] mid={mid} rejected by iapMode=reject");

        var ackMid = mid == 174 ? 43 : mid;
        if (!saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(ackMid))], $"[iap] mid={mid} no-save product={productId} id={numericId}");

        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            _shopService.EnsureFreshUnderLock(data);

            var (pendingProduct, pendingShopId, pendingGoodsId) = ShopState.ConsumePendingPrePurchase(data);
            var usePending = mid == 56;
            var lookupProduct = productId.Length > 0 ? productId : (usePending ? pendingProduct : "");
            var lookupGoodsId = numericId != 0 ? numericId : (usePending ? pendingGoodsId : 0L);
            var currency = ResolveCurrencyDef(lookupProduct, lookupGoodsId, reqItemId);
            if (currency is null)
                return Error(mid, OP_PURCHASE_PRODUCT_ID_ERROR,
                    $"[iap] mid={mid} unknown product='{lookupProduct}' id={lookupGoodsId} item={reqItemId}");

            var nowSec = _clock.UnixSeconds;
            var hintShopId = reqShopId != 0 ? reqShopId : (usePending ? pendingShopId : 0L);
            var goodsId = ResolveAssociatedGoodsId(currency.Id, hintShopId, lookupGoodsId);
            var shopId = hintShopId != 0 ? hintShopId : (_config.GetGoods(goodsId)?.ShopId ?? 0);
            var buyUnits = reqCount > 1 ? reqCount : 1L;
            if (buyUnits > 1000L)
                return Error(mid, OP_PURCHASE_MAX_COUNT_LIMIT, $"[iap] mid={mid} rejected count={buyUnits}");

            var rc = ValidateIapEligibility(data, currency, shopId, goodsId, buyUnits, nowSec);
            if (rc != 0)
                return Error(mid, rc, $"[iap] mid={mid} rejected id={currency.Id} rc={rc}");

            long addPayAmount;
            try { addPayAmount = checked(currency.PriceRmb * buyUnits); }
            catch (OverflowException)
            {
                return Error(mid, OP_PURCHASE_MAX_COUNT_LIMIT, $"[iap] mid={mid} rejected price overflow id={currency.Id} count={buyUnits}");
            }

            var prevIapCount = ShopState.IapPurchaseCount(data, currency.Id);
            var isFirstPurchase = prevIapCount == 0;
            ShopState.IncrementIapPurchaseCount(data, currency.Id, buyUnits);

            if (goodsId != 0 && _config.GetGoods(goodsId) is not null)
                ShopState.AddPurchasedCount(data, goodsId, buyUnits);

            // 更新玩家累计充值金额（props[21]=LastPayTime, props[22]=TotalPayAmounts）
            var props = data.Map("props");
            props["21"] = nowSec;
            props["22"] = props.Int("22") + addPayAmount;

            var tracker = new TaskTracker();
            var trackTasks = TaskService.IsActive(data);
            var fullSync = trackTasks && TaskService.EnsureSynced(
                data, _mail, _clock.UtcNow, nowSec, tracker, _battlePassSeason, evaluate: false).FullSyncNeeded;
            var combinedOutcome = new ShopService.GrantOutcome();

            foreach (var (itemId, baseCount) in currency.Items)
            {
                var totalBase = checked(baseCount * buyUnits);
                var grantCount = currency.ProductType == 1 && currency.IsFirstDouble && isFirstPurchase
                    ? checked(baseCount * 2 + baseCount * (buyUnits - 1))
                    : totalBase;
                var single = ShopService.GrantItemOrPack(data, _config, _cultivation, itemId, grantCount, nowSec, trackTasks ? tracker : null, _battlePassSeason);
                MergeOutcome(combinedOutcome, single);
            }

            var extraUnits = currency.IsFirstDouble && isFirstPurchase ? buyUnits - 1 : buyUnits;
            if (extraUnits > 0)
            {
                foreach (var (extraId, extraCount) in currency.ExtraItems)
                {
                    if (extraCount <= 0) continue;
                    var extra = ShopService.GrantItemOrPack(data, _config, _cultivation, extraId, checked(extraCount * extraUnits), nowSec, trackTasks ? tracker : null, _battlePassSeason);
                    MergeOutcome(combinedOutcome, extra);
                }
            }

            if (trackTasks)
            {
                if (shopId != 0)
                {
                    var shopDef = _config.GetShop(shopId);
                    tracker.OnShopPurchase(data, shopId, shopDef?.ActivityId ?? 0, buyUnits);
                }
                TaskService.EvaluateAll(data, tracker, _battlePassSeason);
            }

            _state.SaveUnderLock();

            var itemSource = mid == 67 ? ShopService.SRC_IN_APP_PURCHASE_TEST : currency.ProductType switch
            {
                2 => ShopService.SRC_BUY_MONTHLY_PASS,
                3 => currency.Id == 8100103 ? ShopService.SRC_BUY_UPGRADE_BATTLE_PASS : ShopService.SRC_BUY_BATTLE_PASS,
                5 => ShopService.SRC_BUY_LEVEL_PASS_PREMIUM,
                _ => ShopService.SRC_CURRENCY_SHOP
            };

            var mergedRewards = TaskService.Merge(combinedOutcome.DisplayRewards);
            var frames = new List<GachaEngine.Message>
            {
                new(12, Messages.BuildMid12ForState(data))
            };
            if (combinedOutcome.AddedCharacters.Count > 0)
                frames.Add(new(13, Messages.BuildMid13(data.Map("chars"), Vehicles(data), 0, combinedOutcome.AddedCharacters.ToArray())));
            if (combinedOutcome.AddedVehicles.Count > 0)
                frames.Add(new(13, Messages.BuildMid13(new OrderedMap(), combinedOutcome.AddedVehicles, isAll: 0)));
            if (combinedOutcome.LogicDelta.Count > 0)
                frames.Add(new(15, Messages.BuildMid15(combinedOutcome.LogicDelta, isAll: 0)));

            if (shopId != 0 && _config.GetShop(shopId) is not null && _config.GetShopGoods(shopId).Count > 0)
                frames.Add(new(42, ShopService.BuildShopDataWire(data, _config, shopId)));

            // 首充三连礼包（9030001..9030003）：全部买完后把活动 10008 状态推进
            if (_config.FirstRecharge.PurchaseList.Contains(currency.Id))
            {
                var allDone = _config.FirstRecharge.PurchaseList.All(id => ShopState.PurchasedCount(data, id) >= 1);
                frames.Add(new(147, Messages.BuildMid147(false,
                    [new Messages.ActorActivityInfo(_config.FirstRecharge.ActivityId, 0, 0, allDone ? 2 : 1, 0, 0)])));
            }

            frames.Add(new(57, Messages.BuildMid57(ShopState.PurchaseUuid(data), ShopState.AllIapPurchases(data))));
            ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);

            // mid=23 必须在 mid=12/13/15/42/57 之后下发，确保客户端弹窗逻辑读取到的月卡/高账/首充状态已刷新
            if (mergedRewards.Count > 0)
                frames.Add(new(23, Messages.BuildMid23(
                    itemSource,
                    currency.Id,
                    mergedRewards.Select(r => r.Id).ToArray(),
                    mergedRewards.Select(r => r.Count).ToArray())));

            frames.Add(new(10, Messages.BuildMid10(ackMid)));

            return new ShopService.OpReply(0, frames.ToArray(),
                $"[iap] mid={mid}->ack={ackMid} ok id={currency.Id} type={currency.ProductType} first={(isFirstPurchase ? 1 : 0)} rewards={mergedRewards.Count}");
        });
    }

    // =====================================================================
    // mid=130 领取月卡每日奖励
    // =====================================================================

    /// <summary><c>mid=130 Clt_G_ClaimMonthlyPassReward</c>：领取当日空月补给（80 钻石 + 60 指挥点数）。</summary>
    public ShopService.OpReply ClaimMonthlyPassReward(long passId, bool saveEnabled)
    {
        if (!saveEnabled)
            return new(0, [new(10, Messages.BuildMid10(130))], $"[monthly] claim no-save pass={passId}");

        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            _shopService.EnsureFreshUnderLock(data);

            if (passId != 0 && passId != _config.MonthlyPass.Id)
                return Error(130, OP_MONTHLY_PASS_CFG_NOT_EXIST, $"[monthly] claim rejected unknown pass={passId}");

            var logic = data.Map("logic");
            var nowSec = _clock.UnixSeconds;
            var validity = logic.Int("22");
            if (validity <= nowSec)
                return Error(130, OP_MONTHLY_PASS_NOT_QUALIFIED,
                    $"[monthly] claim rejected expired validity={validity} now={nowSec}");

            if (logic.Int("23") != 0)
                return Error(130, OP_MONTHLY_PASS_AWARD_CLAIMED, "[monthly] claim rejected already claimed today");

            var tracker = new TaskTracker();
            var trackTasks = TaskService.IsActive(data);
            var fullSync = trackTasks && TaskService.EnsureSynced(data, _mail, _clock.UtcNow, nowSec, tracker, _battlePassSeason, evaluate: false).FullSyncNeeded;
            var rewards = _config.MonthlyPass.DailyRewards;
            ItemLedger.AddItems(data, rewards, track: trackTasks, tracker: tracker);

            logic["23"] = 1L;
            logic["29"] = nowSec;
            if (trackTasks) TaskService.EvaluateAll(data, tracker, _battlePassSeason);
            _state.SaveUnderLock();

            var logicDelta = new OrderedMap
            {
                ["23"] = 1L,
                ["29"] = nowSec
            };
            var frames = new List<GachaEngine.Message>
            {
                new(23, Messages.BuildMid23(
                    ShopService.SRC_MONTHLY_PASS_REWARD,
                    _config.MonthlyPass.Id,
                    rewards.Select(r => r.Id).ToArray(),
                    rewards.Select(r => r.Count).ToArray())),
                new(12, Messages.BuildMid12ForState(data)),
                new(15, Messages.BuildMid15(logicDelta, isAll: 0))
            };
            ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);
            frames.Add(new(10, Messages.BuildMid10(130)));

            return new ShopService.OpReply(0, frames.ToArray(),
                $"[monthly] claim ok pass={_config.MonthlyPass.Id} validity={validity}");
        });
    }

    // =====================================================================
    // 内部校验与解析
    // =====================================================================

    private ShopConfig.CurrencyShopDef? ResolveCurrencyDef(string productId, long goodsId, long itemId)
    {
        if (productId.Length > 0 && _config.FindCurrencyByProduct(productId) is { } byProd)
            return byProd;
        if (goodsId != 0)
        {
            if (_config.GetCurrencyGoods(goodsId) is { } byCid) return byCid;
            if (_config.GetGoods(goodsId) is { CurrencyShopId: > 0 } g && _config.GetCurrencyGoods(g.CurrencyShopId) is { } byGoods)
                return byGoods;
        }
        if (itemId != 0)
        {
            if (_config.GetCurrencyGoods(itemId) is { } byItemCid) return byItemCid;
            var match = _config.CurrencyGoods.Values.FirstOrDefault(c => c.Items.Any(i => i.Id == itemId));
            if (match is not null) return match;
        }
        return null;
    }

    private long ResolveAssociatedGoodsId(long currencyId, long shopId, long goodsId)
    {
        if (goodsId != 0 && _config.GetGoods(goodsId) is not null) return goodsId;
        if (_config.GetGoods(currencyId) is not null) return currencyId;
        if (shopId != 0)
        {
            var inShop = _config.GetShopGoods(shopId).FirstOrDefault(g => g.CurrencyShopId == currencyId);
            if (inShop is not null) return inShop.Id;
        }
        var any = _config.Goods.Values.FirstOrDefault(g => g.CurrencyShopId == currencyId);
        return any?.Id ?? 0;
    }

    private int ValidateIapEligibility(
        OrderedMap data,
        ShopConfig.CurrencyShopDef currency,
        long shopId,
        long goodsId,
        long buyUnits,
        long nowSec)
    {
        var logic = data.Map("logic");

        // 1. CurrencyShop 自身 MaxCount 限购
        if (currency.MaxCount > 0 && buyUnits > currency.MaxCount - ShopState.IapPurchaseCount(data, currency.Id))
            return OP_PURCHASE_MAX_COUNT_LIMIT;

        // 2. 关联的商店商品限购与前置解锁（如首充链 9030001 -> 9030002 -> 9030003）
        var resolvedGoodsId = ResolveAssociatedGoodsId(currency.Id, shopId, goodsId);
        if (resolvedGoodsId != 0 && _config.GetGoods(resolvedGoodsId) is { } goods)
        {
            if (!ShopService.IsGoodsUnlocked(data, goods.Unlocks, nowSec))
                return ShopService.OP_SHOP_CHECK_NOT_UNLOCK;
            if (goods.MaxPurchaseCount > 0 && buyUnits > goods.MaxPurchaseCount - ShopState.PurchasedCount(data, goods.Id))
                return OP_PURCHASE_MAX_COUNT_LIMIT;
        }

        // 3. 月卡累计天数上限（180 天）
        if (currency.ProductType == 2)
        {
            var curValidity = logic.Int("22");
            var remainSec = curValidity > nowSec ? curValidity - nowSec : 0L;
            if (remainSec + 30L * 86400L * buyUnits > _config.Global.MonthlyMaxDays * 86400L)
                return OP_MONTHLY_PASS_PURCHASE_MAX_TIME_ERROR;
        }

        // 3b. 战令直购资格（ProductType == 3）：
        //     8100101(高级 1220002) / 8100102(豪华 1220003) 仅当 logic[16] == 0 可购；
        //     8100103(升级豪华 1220004) 仅当 logic[16] == 1 可购。
        if (currency.ProductType == 3)
        {
            if (buyUnits > 1) return OP_PURCHASE_MAX_COUNT_LIMIT;
            var advState = logic.Int(PlayerState.Key(BattlePassService.L_PREMIUM));
            var isUpgrade = currency.Id == 8100103 || currency.Items.Any(i => i.Id == BattlePassService.ITEM_PASS_UPGRADE);
            if (isUpgrade)
            {
                if (advState == 0) return ShopService.OP_SHOP_CHECK_NOT_UNLOCK;
                if (advState >= 2) return OP_PURCHASE_MAX_COUNT_LIMIT;
            }
            else if (advState != 0)
            {
                return OP_PURCHASE_MAX_COUNT_LIMIT;
            }
        }

        // 4. 高级账号累计天数上限（360 天）
        if (currency.ProductType == 5)
        {
            var curEnd = logic.Int("27");
            var remainSec = curEnd > nowSec ? curEnd - nowSec : 0L;
            long addDays = 0;
            foreach (var (iid, cnt) in currency.Items)
            {
                var itemDef = _config.GetItem(iid);
                var days = itemDef?.Param2 > 0 ? itemDef.Param2 : 1L;
                addDays += days * cnt * buyUnits;
            }
            if (remainSec + addDays * 86400L > _config.Global.PremiumMaxDays * 86400L)
                return OP_PREMIUM_PURCHASE_MAX_TIME_ERROR;
        }

        // 5. 时装直购：已拥有同名皮肤道具或已兑换实际皮肤时不可重复购买
        if (currency.ProductType == 10)
        {
            if (buyUnits > 1) return OP_PURCHASE_MAX_COUNT_LIMIT;
            foreach (var (iid, _) in currency.Items)
            {
                if (PlayerState.ItemCount(data, iid) >= 1)
                    return OP_PURCHASE_MAX_COUNT_LIMIT;
                if (_cultivation.GetSkinItemByCostItem(iid) is { } skinItemId && PlayerState.ItemCount(data, skinItemId) >= 1)
                    return OP_PURCHASE_MAX_COUNT_LIMIT;
            }
        }

        return OP_OK;
    }

    private static void MergeOutcome(ShopService.GrantOutcome into, ShopService.GrantOutcome from)
    {
        into.DisplayRewards.AddRange(from.DisplayRewards);
        foreach (var cid in from.AddedCharacters)
            if (!into.AddedCharacters.Contains(cid)) into.AddedCharacters.Add(cid);
        into.AddedVehicles.AddRange(from.AddedVehicles);
        foreach (var (k, v) in from.LogicDelta)
            into.LogicDelta[k] = v;
    }

    private static byte[] Vehicles(OrderedMap data) => Convert.FromHexString((string)(data.Get("vehicles") ?? ""));
    private static ShopService.OpReply Error(int mid, int rc, string log) =>
        new(rc, [new(10, Messages.BuildMid10(mid, rc))], log);
}
