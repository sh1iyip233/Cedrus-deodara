using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 玩家资料编辑（头像、生日/签名）、头像解锁推送、客户端云存储与物品红点清理服务。
/// </summary>
public sealed class PlayerProfileService
{
    public const int MaxSignatureLength = 100;

    private readonly PlayerState _state;
    private readonly IClock _clock;

    public PlayerProfileService(PlayerState state, IClock clock)
    {
        _state = state;
        _clock = clock;
    }

    /// <summary><c>mid=60 Clt_G_SetHeadicon</c>：校验头像解锁条件后更新 <c>props[3]</c>。</summary>
    public GachaEngine.Message[] SetHeadicon(long headId, bool saveEnabled)
    {
        return StateAccess.Run<GachaEngine.Message[]>(() =>
        {
            var data = _state.Data;
            var nowSec = _clock.UnixSeconds;
            if (!PlayerHeadData.IsUnlocked(headId, data, nowSec))
                return [new GachaEngine.Message(10, Messages.BuildMid10(60, 1))];

            if (saveEnabled)
            {
                data.Map("props")[PlayerState.Key(Consts.PROP_HEADICON)] = headId;
                _state.SaveUnderLock();
            }

            var deltaProps = new OrderedMap { [PlayerState.Key(Consts.PROP_HEADICON)] = headId };
            return
            [
                new GachaEngine.Message(11, Messages.BuildMid11(deltaProps, new OrderedMap(), isAll: 0)),
                new GachaEngine.Message(10, Messages.BuildMid10(60))
            ];
        });
    }

    /// <summary><c>mid=65 Clt_G_SetActorBase</c>：更新生日（<c>props[11]</c>）与/或个性签名（<c>sprops[12]</c>）。</summary>
    public GachaEngine.Message[] SetActorBase(bool hasBirthday, long birthday, bool hasDesc, string desc, bool saveEnabled)
    {
        if (hasDesc && !IsValidDesc(desc))
            return [new GachaEngine.Message(10, Messages.BuildMid10(65, Consts.OP_TXT_INVALID))];

        return StateAccess.Run<GachaEngine.Message[]>(() =>
        {
            var data = _state.Data;
            var deltaProps = new OrderedMap();
            var deltaSprops = new OrderedMap();

            if (hasBirthday)
            {
                var key = PlayerState.Key(Consts.PROP_BIRTHDAY);
                if (saveEnabled) data.Map("props")[key] = birthday;
                deltaProps[key] = birthday;
            }
            if (hasDesc)
            {
                var key = PlayerState.Key(Consts.PROP_DESC);
                if (saveEnabled) data.Map("sprops")[key] = desc;
                deltaSprops[key] = desc;
            }

            if (saveEnabled && (hasBirthday || hasDesc))
                _state.SaveUnderLock();

            if (!hasBirthday && !hasDesc)
                return [new GachaEngine.Message(10, Messages.BuildMid10(65))];

            return
            [
                new GachaEngine.Message(11, Messages.BuildMid11(deltaProps, deltaSprops, isAll: 0)),
                new GachaEngine.Message(10, Messages.BuildMid10(65))
            ];
        });
    }

    /// <summary><c>mid=191 Clt_G_SetStorage</c>：持久化客户端云存储 key-value 映射。</summary>
    public GachaEngine.Message[] SetStorage(IReadOnlyList<(string Key, string Value)> entries, bool saveEnabled)
    {
        return StateAccess.Run<GachaEngine.Message[]>(() =>
        {
            var echoed = new OrderedMap();
            foreach (var (k, v) in entries)
                if (k.Length > 0) echoed[k] = v;

            if (saveEnabled && echoed.Count > 0)
            {
                var storage = PlayerProfileState.StorageMap(_state.Data, create: true)!;
                foreach (var (k, v) in echoed)
                    storage[k] = v;
                _state.SaveUnderLock();
            }

            return echoed.Count > 0
                ?
                [
                    new GachaEngine.Message(192, Messages.BuildMid192(echoed)),
                    new GachaEngine.Message(10, Messages.BuildMid10(191))
                ]
                : [new GachaEngine.Message(10, Messages.BuildMid10(191))];
        });
    }

    /// <summary><c>mid=175 Clt_G_CheckItem</c>：清除物品红点，并在增量 <c>mid=12</c> 中返回 <c>is_check=1</c>。</summary>
    public GachaEngine.Message[] CheckItem(long itemId, bool saveEnabled)
    {
        return StateAccess.Run<GachaEngine.Message[]>(() =>
        {
            var data = _state.Data;
            if (!saveEnabled || itemId <= 0 || PlayerState.ItemCount(data, itemId) <= 0)
                return [new GachaEngine.Message(10, Messages.BuildMid10(175))];

            PlayerProfileState.MarkItemChecked(data, itemId);
            _state.SaveUnderLock();

            return
            [
                new GachaEngine.Message(12, Messages.BuildMid12ForState(data, isAll: 0, onlyIds: [itemId])),
                new GachaEngine.Message(10, Messages.BuildMid10(175))
            ];
        });
    }

    /// <summary>登录全量已解锁头像列表帧（<c>mid=185</c>）。</summary>
    public static byte[] BuildLoginAvatarFrame(OrderedMap data, long nowSec) =>
        Messages.BuildMid185(PlayerHeadData.GetUnlockedHeadIds(data, nowSec), isAll: true);

    /// <summary>登录定时头像框开放列表帧（<c>mid=187</c>）。</summary>
    public static byte[] BuildLoginUnlockHeadListFrame(long nowSec) =>
        Messages.BuildMid187(PlayerHeadData.GetOpenedTimedHeadIds(nowSec));

    /// <summary>
    /// 在新增角色或头像解锁道具后，生成增量 <c>mid=185 (is_all=false)</c>；若无新增已开启头像则返回 null。
    /// </summary>
    public static byte[]? BuildNewAvatarDeltaFrame(
        OrderedMap data,
        IEnumerable<long>? gainedChars,
        IEnumerable<long>? gainedItems,
        long nowSec)
    {
        var candidateIds = new HashSet<long>();
        if (gainedChars is not null)
            foreach (var cid in gainedChars)
                foreach (var hid in PlayerHeadData.HeadsForChar(cid))
                    candidateIds.Add(hid);
        if (gainedItems is not null)
            foreach (var iid in gainedItems)
                foreach (var hid in PlayerHeadData.HeadsForItem(iid))
                    candidateIds.Add(hid);
        if (candidateIds.Count == 0) return null;

        var unlocked = new List<long>();
        foreach (var hid in candidateIds)
            if (PlayerHeadData.IsUnlocked(hid, data, nowSec))
                unlocked.Add(hid);
        if (unlocked.Count == 0) return null;
        unlocked.Sort();
        return Messages.BuildMid185(unlocked, isAll: false);
    }

    private static bool IsValidDesc(string desc)
    {
        if (desc.Length > MaxSignatureLength) return false;
        foreach (var ch in desc)
            if (ch < 0x20 || ch == 0x7F) return false;
        return true;
    }
}
