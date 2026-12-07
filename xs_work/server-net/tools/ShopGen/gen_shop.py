"""Generate xs_work/server/shop.json from the client's Luban tables (luban_tables.json).

usage: py gen_shop.py <luban_tables.json> <out shop.json>

The output is read-only server data (see ShopConfig.cs). Re-running with the same input
yields byte-identical output (sorted keys / fixed layout, CRLF, no trailing newline).
"""
import hashlib, json, sys

src, out = sys.argv[1], sys.argv[2]
raw = open(src, "rb").read()
t = json.loads(raw.decode("utf-8"))

def tbl(prefix):
    for k in t:
        if k.rsplit("_", 1)[0] == prefix:
            return t[k]
    raise KeyError(prefix)

shops_raw = tbl("DataShop")
goods_raw = tbl("DataShopContent")
cur_raw = tbl("DataCurrencyShopCfg")
items_raw = {r["ID"]: r for r in tbl("DataItem")}
rewards_raw = tbl("DataRewards")
glob = tbl("GlobalConfig")[0]
mp = tbl("DataMonthlyPass")[0]
energy = tbl("DataEnergyPointPurchase")
fr = tbl("FirstRecharge")[0]
act_shop = tbl("DataActivityShop")

shop_ids = {s["ID"] for s in shops_raw}

shops = {}
for s in shops_raw:
    shops[str(s["ID"])] = {
        "type": s["ShopType"], "refresh": s["RefreshType"], "hand": s["HandRefresh"],
        "refreshItem": s["ShopRefreshItemId"], "refreshCosts": s["ShopRefreshCostList"],
        "hideSoldOut": s["SellOutHidden"], "activity": s["ActivityID"],
        "priceIds": s["PriceId"], "monthlyPass": s["MonthlyPassID"],
        "pick": 8 if s["ID"] == 90201 else 0,
    }

# goods row = [shop, purchaseType, itemId, itemCount, priceId, priceCount, max,
#              currencyShopId, limitType, bornDays, refresh, unlocks, sellOutHidden]
goods = {}
item_ids = {7, 8, 11}
for g in goods_raw:
    shop = g["Id"] // 100
    if shop not in shop_ids:
        continue
    goods[str(g["Id"])] = [shop, g["PurchaseType"], g["ItemID"], g["ItemCount"], g["PriceID"],
                           g["PriceCount"], g["MaxPurchaseCount"], g["CurrencyShopID"],
                           g["IsLimitTime"], g["BornDayCount"], g["RefreshType"], g["Unlocks"],
                           g["SellOutHidden"]]
    item_ids.add(g["ItemID"])

# currency row = [productType, rmb, [[item,count]...], firstDouble, [[item,count]...extra], maxCount, productId]
currency = {}
for c in cur_raw:
    items = list(zip(c["ItemID"], c["ItemCount"]))
    extra = list(zip(c["ItemID"], c["ExtraItemCount"])) if c["ExtraItemCount"] else []
    currency[str(c["Id"])] = [c["ProductTypes"], c["NowPriceRMB"], [list(i) for i in items],
                              c["IsFirstDouble"], [list(i) for i in extra], c["MaxCount"],
                              c["PhxhProductID"]]
    item_ids.update(c["ItemID"])

# item row = [type, storage, p1, p2, p3, showInStorage]
reward_ids = set()
for i in list(item_ids):
    r = items_raw.get(i)
    if r and r["Type"] == 5 and r["StorageType"] == 2 and r["Param1"] == 2:
        reward_ids.add(r["Param2"])

# reward rows = [[rewardType, item, min, max]...]
rewards = {}
for r in rewards_raw:
    if r["Id"] in reward_ids:
        rewards.setdefault(str(r["Id"]), []).append([r["RewardType"], r["ItemID"], r["MinCount"], r["MaxCount"]])
        item_ids.add(r["ItemID"])

items = {}
for i in sorted(item_ids):
    r = items_raw.get(i)
    if r is None:
        continue
    items[str(i)] = [r["Type"], r["StorageType"], r["Param1"], r["Param2"], r["Param3"], 1 if r.get("ShowInStorage") else 0]

G = lambda k, d=0: glob.get(k, d)
doc = {
    "_source": {"file": "luban_tables.json", "sha256": hashlib.sha256(raw).hexdigest()},
    "_schema": {
        "goods": "[shop,purchaseType,itemId,itemCount,priceId,priceCount,max,currencyShopId,limitType,bornDays,refresh,unlocks,sellOutHidden]",
        "currency": "[productType,rmb,[[item,count]],firstDouble,[[item,count]],maxCount,productId]",
        "items": "[type,storage,p1,p2,p3,showInStorage]",
        "rewards": "[[rewardType,item,min,max]]",
    },
    "iapMode": "sim",
    "serverOpenTime": 1781712300,
    "global": {
        "dailyChangeHour": G("DailyChangeHour", 5), "energyId": G("EnergyPointID", 4),
        "candyId": G("CandyID", 7), "creditId": G("CreditID", 11), "diamondId": G("DiamondItemId", 2),
        "energyDailyLimit": G("EnergyDailyPurchaseLimit", 5),
        "monthlyMaxDays": G("MonthlyPassMaxTime", 180), "monthlyMailDays": G("MonthlyPassMailTime", 2),
        "monthlyMailId": G("MonthlyPassMailID", 3000007), "monthlyRewardMailId": G("MonthlyPassRewardMailID", 3000008),
        "monthlyShopId": G("MonthlyPassShopID", 90100),
        "premiumMaxDays": G("premiumMaxTime", 360), "premiumMailDays": G("PremiumMailDay", 2),
        "premiumMailId": G("PremiumMailID", 3000006),
    },
    "shopList": [90802, 90201, 90202, 90204, 90302, 90801, 90602, 90203, 90205, 90300, 90301,
                 90303, 90401, 90100, 90101, 90102, 90103, 90104, 90105, 90106, 90107, 90108,
                 90304, 90501, 90601],
    "shopDataOrder": [90802, 90201, 90202, 90204, 90302, 90801, 90602, 90203, 90205, 90300,
                      90301, 90303, 90401],
    "monthly": {"id": mp["ID"], "product": mp["PassProductID"],
                "direct": [[x["Id"], x["Count"]] for x in mp["DirectlyExtraRewards"]],
                "daily": [[x["Id"], x["Count"]] for x in mp["DailyRewards"]]},
    "energy": [[e["Count"], e["PurchaseItem"], e["Price"], e["EnergyPointGet"]] for e in energy],
    "firstRecharge": {"id": fr["Id"], "list": fr["PurchaseList"], "shop": fr["ShopID"]},
    "activityShops": {str(a["Id"]): a["ShopID"] for a in act_shop},
    "shops": shops, "goods": goods, "currency": currency, "items": items, "rewards": rewards,
}

text = json.dumps(doc, ensure_ascii=False, indent=1, sort_keys=False).replace("\n", "\r\n")
open(out, "wb").write(text.encode("utf-8"))
print("wrote", out, len(text), "bytes;", len(shops), "shops", len(goods), "goods", len(currency), "currency", len(items), "items")
