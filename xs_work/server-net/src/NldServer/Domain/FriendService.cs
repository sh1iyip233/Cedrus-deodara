using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 好友、黑名单、免打扰与友情点服务（覆盖 <c>mid=199..220</c> 全部 14 条好友协议及 <c>PlayerCard</c> 跨人解析）。
/// <para>
/// 支持同服多真实账号之间的实时双向互动（申请/审批/删友/拉黑/赠礼与在线推送）以及无其他账号时的预设离线指挥官兜底。
/// 为避免与 <see cref="StateAccess.Gate"/> 产生非重入自死锁，任何按需加载外部账号存档的动作都先在锁外执行。
/// </para>
/// </summary>
public sealed class FriendService
{
    public sealed record RemotePush(long TargetActorId, GachaEngine.Message[] Frames);

    public sealed record FriendReply(
        int OpResult,
        GachaEngine.Message[] SelfFrames,
        RemotePush[] RemotePushes,
        string LogLine);

    /// <summary>单人本地可交互的预设离线指挥官（奇数自动通过申请，偶数保持已发送申请）。</summary>
    public sealed record PresetCommander(
        long ActorId, string Nickname, long Level, long HeadIcon, long Avatar,
        long BackgroundId, long MaxMainLevelId, long CollectedMedalCount,
        long CollectedVehicleCount, long CollectedCharacterCount, long LastLogout);

    public static IReadOnlyList<PresetCommander> Presets { get; } =
    [
        new(80000001L, "北方司令部·艾琳", 42, 10000701L, 2L, 0, 100510L, 12, 5, 18, 1730000000L),
        new(80000002L, "冻土前哨·巴格达", 36, 10000801L, 1L, 0, 100410L, 8, 4, 15, 1729990000L),
        new(80000003L, "白鹰中队·格蕾丝", 50, 10009601L, 2L, 0, 100610L, 16, 6, 22, 1729980000L),
        new(80000004L, "铁壁防线·维克多", 29, 10000601L, 1L, 0, 100310L, 5, 3, 12, 1729970000L),
        new(80000005L, "苍穹雷达·希尔薇", 45, 10001201L, 2L, 0, 100512L, 14, 5, 20, 1729960000L),
        new(80000006L, "红星重工·卡洛斯", 33, 10001001L, 1L, 0, 100405L, 7, 4, 14, 1729950000L),
        new(80000007L, "雪松后勤·索菲亚", 38, 10001501L, 2L, 0, 100412L, 10, 4, 16, 1729940000L),
        new(80000008L, "极地侦察·莱昂", 31, 10000101L, 1L, 0, 100312L, 6, 3, 13, 1729930000L),
        new(80000009L, "曙光航空·娜塔莉", 48, 10008801L, 2L, 0, 100605L, 15, 6, 21, 1729920000L),
        new(80000010L, "寒锋机动·德米特里", 26, 10000901L, 1L, 0, 100212L, 4, 2, 11, 1729910000L),
    ];

    private static readonly Dictionary<long, PresetCommander> PresetById =
        Presets.ToDictionary(p => p.ActorId);

    private readonly long _primaryActorId;
    private readonly AccountService _accounts;
    private readonly IClock _clock;
    private readonly Func<long, bool> _isOnline;
    private readonly Func<long, PlayerState> _getOrCreateState;

    public FriendService(
        long primaryActorId,
        AccountService accounts,
        IClock clock,
        Func<long, bool> isOnline,
        Func<long, PlayerState> getOrCreateState)
    {
        _primaryActorId = primaryActorId;
        _accounts = accounts;
        _clock = clock;
        _isOnline = isOnline;
        _getOrCreateState = getOrCreateState;
    }

    public static bool IsPresetId(long actorId) => PresetById.ContainsKey(actorId);
    public static bool IsAutoAcceptPreset(long actorId) => IsPresetId(actorId) && (actorId & 1L) == 1L;

    /// <summary>在 <see cref="StateAccess.Run"/> 之外预先加载主账号及已注册真实账号的玩家状态。</summary>
    private Dictionary<long, PlayerState> PreloadRealStates(IEnumerable<long>? filterActorIds = null)
    {
        var needed = filterActorIds?.ToHashSet();
        var map = new Dictionary<long, PlayerState>();
        if (needed is null || needed.Contains(_primaryActorId))
            map[_primaryActorId] = _getOrCreateState(_primaryActorId);
        foreach (var acc in _accounts.ListAllAccounts())
        {
            if (needed is not null && !needed.Contains(acc.ActorId)) continue;
            map[acc.ActorId] = _getOrCreateState(acc.ActorId);
        }
        return map;
    }

    private Dictionary<long, PlayerState> PreloadPairReferencedStates(PlayerState selfState, PlayerState? targetState, long targetActorId)
    {
        var (ids, selfId) = StateAccess.Run(() =>
        {
            var set = new HashSet<long>(FriendState.CollectReferencedActorIds(selfState.Data));
            var sid = selfState.Data.Map("props").Int("1");
            if (sid > 0) set.Add(sid);
            if (targetActorId > 0 && !IsPresetId(targetActorId)) set.Add(targetActorId);
            if (targetState is not null)
            {
                foreach (var id in FriendState.CollectReferencedActorIds(targetState.Data))
                    set.Add(id);
            }
            return (set, sid);
        });
        var map = ids.Count > 0 ? PreloadRealStates(ids) : new Dictionary<long, PlayerState>();
        if (selfId > 0) map[selfId] = selfState;
        if (targetState is not null && targetActorId > 0) map[targetActorId] = targetState;
        return map;
    }

    private PlayerState? PreloadSingleRealState(long actorId)
    {
        if (actorId <= 0 || IsPresetId(actorId)) return null;
        if (actorId == _primaryActorId) return _getOrCreateState(actorId);
        return _accounts.FindByActorId(actorId) is not null ? _getOrCreateState(actorId) : null;
    }

    private bool TargetExists(long actorId, PlayerState? preloadedTarget) =>
        preloadedTarget is not null || IsPresetId(actorId);

    /// <summary>为任意角色 ID（自己、其他真实账号、或预设离线指挥官）构建 <see cref="Messages.PlayerCardInfo"/>。</summary>
    public Messages.PlayerCardInfo? BuildPlayerCard(long selfActorId, long targetActorId)
    {
        if (targetActorId <= 0) targetActorId = selfActorId;
        var targetState = PreloadSingleRealState(targetActorId);
        if (!TargetExists(targetActorId, targetState)) return null;

        return StateAccess.Run(() =>
        {
            if (targetState is not null)
                return BuildCardFromDataUnderLock(targetState.Data, isSelf: targetActorId == selfActorId);
            return BuildPresetCard(PresetById[targetActorId]);
        });
    }

    /// <summary>供任务协议 <c>mid=195 Clt_G_PlayerCard</c> 作为非自身目标的回调解析。</summary>
    public Messages.PlayerCardInfo? ResolveExternalCard(long targetActorId)
    {
        var targetState = PreloadSingleRealState(targetActorId);
        if (!TargetExists(targetActorId, targetState)) return null;
        return StateAccess.Run(() =>
            targetState is not null
                ? BuildCardFromDataUnderLock(targetState.Data, isSelf: false)
                : BuildPresetCard(PresetById[targetActorId]));
    }

    public Messages.PlayerCardInfo BuildCardFromDataUnderLock(OrderedMap data, bool isSelf = false)
    {
        var props = data.Map("props");
        var sprops = data.Map("sprops");
        var actorId = props.Int("1");
        var wall = new List<long>();
        for (var slot = 1; slot <= 20; slot++)
            wall.Add(TaskState.MedalAt(data, slot));
        var assistVehicleId = props.Int(PlayerState.Key(Consts.PROP_ASSIST_VEHICLE_ID));
        var assistVehicleRaw = assistVehicleId > 0 ? PlayerState.FindVehicleRaw(data, assistVehicleId) : null;
        var online = isSelf || _isOnline(actorId);
        var lastLogout = online ? 0L : props.Int(PlayerState.Key(Consts.PROP_LOGOUT_TIME));

        return new Messages.PlayerCardInfo(
            Result: 0,
            ActorId: actorId,
            Nickname: J.Str(sprops.Get("2", $"nld{actorId}")),
            Level: props.Int("8", ActorLevelTable.MinLevel),
            HeadIcon: props.Int(PlayerState.Key(Consts.PROP_HEADICON)),
            Avatar: props.Int("13"),
            IsOnline: online,
            BackgroundId: props.Int(PlayerState.Key(Consts.P_BACKGROUND)),
            MaxMainLevelId: TaskProtocol.MaxMainLevelId(data),
            CollectedMedalCount: TaskProtocol.CountOwnedMedals(data),
            MedalWall: wall,
            AssistVehicle: assistVehicleRaw,
            CollectedVehicleCount: PlayerState.DistinctVehicleCount(data),
            CollectedCharacterCount: data.Map("chars").Count,
            LastLogout: lastLogout);
    }

    private static Messages.PlayerCardInfo BuildPresetCard(PresetCommander p) => new(
        Result: 0,
        ActorId: p.ActorId,
        Nickname: p.Nickname,
        Level: p.Level,
        HeadIcon: p.HeadIcon,
        Avatar: p.Avatar,
        IsOnline: false,
        BackgroundId: p.BackgroundId,
        MaxMainLevelId: p.MaxMainLevelId,
        CollectedMedalCount: p.CollectedMedalCount,
        MedalWall: [],
        AssistVehicle: null,
        CollectedVehicleCount: p.CollectedVehicleCount,
        CollectedCharacterCount: p.CollectedCharacterCount,
        LastLogout: p.LastLogout);

    private Messages.PlayerCardInfo? CardByIdUnderLock(long actorId, Dictionary<long, PlayerState> realStates)
    {
        if (realStates.TryGetValue(actorId, out var st))
            return BuildCardFromDataUnderLock(st.Data, isSelf: false);
        if (PresetById.TryGetValue(actorId, out var preset))
            return BuildPresetCard(preset);
        return null;
    }

    /// <summary>在持锁状态下构建指定列表类型的 <c>mid=200 Mg_Clt_FriendList</c> 帧体（供登录帧与日切推送复用）。</summary>
    public byte[] BuildFriendListBodyUnderLock(OrderedMap selfData, int listType, Dictionary<long, PlayerState>? preloadedReal = null)
    {
        if (!FriendState.IsActive(selfData))
            return Messages.BuildMid200FriendList(listType);

        var root = FriendState.Root(selfData, false)!;
        var map = ListMapByType(root, listType);
        if (map is null)
            return Messages.BuildMid200FriendList(listType, Consts.OP_FRIEND_PARAM_ERROR);

        var realStates = preloadedReal ?? new Dictionary<long, PlayerState>();
        var cards = new List<Messages.PlayerCardInfo>();
        Dictionary<long, long>? joinTimes = listType == Consts.FRIEND_LIST_FRIEND ? new Dictionary<long, long>() : null;

        foreach (var k in map.Keys)
        {
            if (!long.TryParse(k, out var id) || id <= 0) continue;
            var card = CardByIdUnderLock(id, realStates);
            if (card is null) continue;
            cards.Add(card);
            if (joinTimes is not null)
                joinTimes[id] = map.Int(k);
        }

        IReadOnlyList<long>? giftSent = listType == Consts.FRIEND_LIST_FRIEND
            ? FriendState.GiftSentActorIds(selfData)
            : null;
        return Messages.BuildMid200FriendList(listType, 0, cards, giftSent, joinTimes);
    }

    /// <summary>在锁外预先加载自己好友/申请/黑名单里引用的全部真实账号，供 <see cref="FramePatcher"/> 与 <see cref="DayChangeCoordinator"/> 调用。</summary>
    public Dictionary<long, PlayerState> PreloadReferencedRealStatesForContext(PlayerState selfState)
    {
        var ids = StateAccess.Run(() => FriendState.CollectReferencedActorIds(selfState.Data));
        return ids.Count > 0 ? PreloadRealStates(ids) : [];
    }

    /// <summary><c>mid=199 Clt_Mg_FriendList</c>：查询指定分页的好友/申请/收件/黑名单列表。</summary>
    public FriendReply GetList(PlayerState selfState, int listType, bool saveEnabled)
    {
        if (listType is < Consts.FRIEND_LIST_FRIEND or > Consts.FRIEND_LIST_BLACKLIST)
        {
            return new(Consts.OP_FRIEND_PARAM_ERROR,
                [new(200, Messages.BuildMid200FriendList(listType, Consts.OP_FRIEND_PARAM_ERROR))],
                [], $"[friend] list type={listType} invalid");
        }

        var snapshotIds = StateAccess.Run(() =>
        {
            var ids = new HashSet<long>();
            var root = FriendState.Root(selfState.Data, false);
            if (root is null) return ids;
            var map = ListMapByType(root, listType);
            if (map is null) return ids;
            foreach (var k in map.Keys)
                if (long.TryParse(k, out var id) && id > 0) ids.Add(id);
            return ids;
        });

        var realStates = snapshotIds.Count > 0 ? PreloadRealStates(snapshotIds) : [];

        return StateAccess.Run(() =>
        {
            var data = selfState.Data;
            if (FriendState.IsActive(data) && FriendState.EnsureDaySynced(data, _clock.UtcNow) && saveEnabled)
                selfState.SaveUnderLock();
            var body = BuildFriendListBodyUnderLock(data, listType, realStates);
            return new FriendReply(0, [new(200, body)], [],
                $"[friend] list type={listType} len={body.Length}");
        });
    }

    /// <summary><c>mid=201 Clt_Mg_FriendSearch</c>：按 UID 或昵称搜索玩家名片。</summary>
    public FriendReply Search(PlayerState selfState, Messages.FriendSearchReq req)
    {
        var realStates = PreloadRealStates();
        return StateAccess.Run(() =>
        {
            var selfActorId = selfState.Data.Map("props").Int("1");
            var nickQuery = (req.Nickname ?? "").Trim();
            long queryUid = req.ActorId;
            if (queryUid <= 0 && nickQuery.Length > 0 && nickQuery.Length <= Consts.FRIEND_SEARCH_UID_MAX_LEN
                && long.TryParse(nickQuery, out var parsedUid) && parsedUid > 0)
            {
                queryUid = parsedUid;
            }

            if (queryUid <= 0 && nickQuery.Length == 0)
            {
                return new FriendReply(Consts.OP_FRIEND_PARAM_ERROR,
                    [new(202, Messages.BuildMid202FriendSearch(Consts.OP_FRIEND_PARAM_ERROR))],
                    [], "[friend] search empty query");
            }

            var cards = new List<Messages.PlayerCardInfo>();
            bool Matches(Messages.PlayerCardInfo c)
            {
                if (c.ActorId == selfActorId) return false;
                if (req.ActorId > 0) return c.ActorId == req.ActorId;
                if (queryUid > 0 && c.ActorId == queryUid) return true;
                return nickQuery.Length > 0 && c.Nickname.Contains(nickQuery, StringComparison.OrdinalIgnoreCase);
            }

            foreach (var st in realStates.Values.OrderBy(s => s.Data.Map("props").Int("1")))
            {
                var c = BuildCardFromDataUnderLock(st.Data, false);
                if (Matches(c)) cards.Add(c);
                if (cards.Count >= Consts.FRIEND_SEARCH_MAX) break;
            }
            if (cards.Count < Consts.FRIEND_SEARCH_MAX)
            {
                foreach (var p in Presets)
                {
                    var c = BuildPresetCard(p);
                    if (Matches(c)) cards.Add(c);
                    if (cards.Count >= Consts.FRIEND_SEARCH_MAX) break;
                }
            }

            return new FriendReply(0,
                [new(202, Messages.BuildMid202FriendSearch(0, cards))],
                [], $"[friend] search uid={req.ActorId} nick={nickQuery} hits={cards.Count}");
        });
    }

    /// <summary><c>mid=203 Clt_Mg_FriendRecommend</c>：推荐同服活跃账号与预设离线指挥官。</summary>
    public FriendReply Recommend(PlayerState selfState)
    {
        var realStates = PreloadRealStates();
        return StateAccess.Run(() =>
        {
            var data = selfState.Data;
            var selfActorId = data.Map("props").Int("1");
            var excluded = new HashSet<long> { selfActorId };
            var root = FriendState.Root(data, false);
            if (root is not null)
            {
                foreach (var map in new[]
                {
                    FriendState.FriendsMap(root),
                    FriendState.SentMap(root),
                    FriendState.InboxMap(root),
                    FriendState.BlacklistMap(root),
                })
                {
                    foreach (var k in map.Keys)
                        if (long.TryParse(k, out var id)) excluded.Add(id);
                }
            }

            var cards = new List<Messages.PlayerCardInfo>();
            foreach (var st in realStates.Values.OrderBy(s => s.Data.Map("props").Int("1")))
            {
                var id = st.Data.Map("props").Int("1");
                if (excluded.Add(id))
                    cards.Add(BuildCardFromDataUnderLock(st.Data, false));
                if (cards.Count >= Consts.FRIEND_RECOMMEND_MAX) break;
            }
            if (cards.Count < Consts.FRIEND_RECOMMEND_MAX)
            {
                foreach (var p in Presets)
                {
                    if (excluded.Add(p.ActorId))
                        cards.Add(BuildPresetCard(p));
                    if (cards.Count >= Consts.FRIEND_RECOMMEND_MAX) break;
                }
            }

            return new FriendReply(0,
                [new(204, Messages.BuildMid204FriendRecommend(0, cards))],
                [], $"[friend] recommend count={cards.Count}");
        });
    }

    /// <summary><c>mid=205 Clt_Mg_FriendApply</c>：发起好友申请（互申自动成为好友；奇数预设账号即时通过）。</summary>
    public FriendReply Apply(PlayerState selfState, long targetActorId, bool saveEnabled)
    {
        var targetState = PreloadSingleRealState(targetActorId);
        if (!TargetExists(targetActorId, targetState))
            return AckError(205, Consts.OP_FRIEND_PARAM_ERROR, $"[friend] apply target={targetActorId} not found");

        var realMap = PreloadPairReferencedStates(selfState, targetState, targetActorId);
        return StateAccess.Run(() =>
        {
            var nowSec = _clock.UnixSeconds;
            var nowUtc = _clock.UtcNow;
            var selfData = selfState.Data;
            var selfActorId = selfData.Map("props").Int("1");
            if (targetActorId == selfActorId)
                return AckError(205, Consts.OP_FRIEND_SELF, "[friend] apply self rejected");

            if (!saveEnabled)
                return new(0, [Ack(205)], [], $"[friend] apply target={targetActorId} (dry-run)");

            FriendState.EnsureDaySynced(selfData, nowUtc);
            var selfRootRO = FriendState.Root(selfData, false);
            var selfKey = PlayerState.Key(selfActorId);
            var targetKey = PlayerState.Key(targetActorId);

            if (selfRootRO is not null)
            {
                if (FriendState.FriendsMap(selfRootRO).ContainsKey(targetKey))
                    return AckError(205, Consts.OP_FRIEND_ALREADY_FRIEND, $"[friend] apply target={targetActorId} already friend");
                if (FriendState.BlacklistMap(selfRootRO).ContainsKey(targetKey))
                    return AckError(205, Consts.OP_FRIEND_BLACKLISTED, $"[friend] apply target={targetActorId} in self blacklist");
                if (FriendState.SentMap(selfRootRO).ContainsKey(targetKey))
                    return AckError(205, Consts.OP_FRIEND_ALREADY_APPLIED, $"[friend] apply target={targetActorId} already applied");

                var selfLimit = MaxFriendsForData(selfData);
                if (FriendState.FriendsMap(selfRootRO).Count >= selfLimit)
                    return AckError(205, Consts.OP_FRIEND_SELF_LIST_FULL, $"[friend] apply self friend list full ({selfLimit})");
            }

            if (targetState is not null)
            {
                var targetData = targetState.Data;
                FriendState.EnsureDaySynced(targetData, nowUtc);
                var targetRootRO = FriendState.Root(targetData, false);
                if (targetRootRO is not null && FriendState.BlacklistMap(targetRootRO).ContainsKey(selfKey))
                    return AckError(205, Consts.OP_FRIEND_BLACKLISTED, $"[friend] apply blocked by target={targetActorId}");
                if (FriendState.IsDnd(targetData))
                    return AckError(205, Consts.OP_FRIEND_DO_NOT_DISTURB, $"[friend] apply target={targetActorId} DND");

                var targetLimit = MaxFriendsForData(targetData);
                if (targetRootRO is not null && FriendState.FriendsMap(targetRootRO).Count >= targetLimit)
                    return AckError(205, Consts.OP_FRIEND_TARGET_LIST_FULL, $"[friend] apply target={targetActorId} friend list full");

                var selfRoot = FriendState.Root(selfData, true)!;
                var targetRoot = FriendState.Root(targetData, true)!;

                // 若对方此前已申请加自己，互申直接成为好友
                if (FriendState.InboxMap(selfRoot).ContainsKey(targetKey))
                {
                    FriendState.InboxMap(selfRoot).Remove(targetKey);
                    FriendState.SentMap(selfRoot).Remove(targetKey);
                    FriendState.FriendsMap(selfRoot)[targetKey] = nowSec;

                    FriendState.InboxMap(targetRoot).Remove(selfKey);
                    FriendState.SentMap(targetRoot).Remove(selfKey);
                    FriendState.FriendsMap(targetRoot)[selfKey] = nowSec;

                    selfState.SaveUnderLock();
                    targetState.SaveUnderLock();

                    var selfFrames = new[]
                    {
                        new GachaEngine.Message(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_FRIEND, realMap)),
                        new GachaEngine.Message(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_INBOX, realMap)),
                        Ack(205),
                    };
                    var pushes = new RemotePush[]
                    {
                        new(targetActorId,
                        [
                            new(200, BuildFriendListBodyUnderLock(targetData, Consts.FRIEND_LIST_FRIEND, realMap)),
                            new(200, BuildFriendListBodyUnderLock(targetData, Consts.FRIEND_LIST_APPLY, realMap)),
                        ])
                    };
                    return new(0, selfFrames, pushes, $"[friend] mutual apply -> became friends {selfActorId}<->{targetActorId}");
                }

                if (FriendState.SentMap(selfRoot).Count >= Consts.FRIEND_REQUEST_MAX)
                    return AckError(205, Consts.OP_FRIEND_REQUEST_LIST_FULL, $"[friend] apply sent list full");
                if (FriendState.InboxMap(targetRoot).Count >= Consts.FRIEND_INBOX_MAX)
                    return AckError(205, Consts.OP_FRIEND_INBOX_FULL, $"[friend] apply target={targetActorId} inbox full");

                FriendState.SentMap(selfRoot)[targetKey] = nowSec;
                FriendState.InboxMap(targetRoot)[selfKey] = nowSec;
                selfState.SaveUnderLock();
                targetState.SaveUnderLock();

                var replyFrames = new[]
                {
                    new GachaEngine.Message(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_APPLY, realMap)),
                    Ack(205),
                };
                var remotePushes = new RemotePush[]
                {
                    new(targetActorId,
                    [
                        new(218, Messages.BuildMid218FriendApplyNotify(selfActorId)),
                        new(200, BuildFriendListBodyUnderLock(targetData, Consts.FRIEND_LIST_INBOX, realMap)),
                    ])
                };
                return new(0, replyFrames, remotePushes, $"[friend] apply {selfActorId} -> {targetActorId}");
            }
            else
            {
                var selfRoot = FriendState.Root(selfData, true)!;
                // 预设离线指挥官：奇数自动通过成好友，偶数停留在已申请列表
                if (IsAutoAcceptPreset(targetActorId))
                {
                    FriendState.InboxMap(selfRoot).Remove(targetKey);
                    FriendState.SentMap(selfRoot).Remove(targetKey);
                    FriendState.FriendsMap(selfRoot)[targetKey] = nowSec;
                    selfState.SaveUnderLock();
                    return new(0,
                        [
                            new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_FRIEND, realMap)),
                            Ack(205),
                        ],
                        [], $"[friend] apply preset={targetActorId} auto-accepted");
                }

                if (FriendState.SentMap(selfRoot).Count >= Consts.FRIEND_REQUEST_MAX)
                    return AckError(205, Consts.OP_FRIEND_REQUEST_LIST_FULL, "[friend] apply sent list full");
                FriendState.SentMap(selfRoot)[targetKey] = nowSec;
                selfState.SaveUnderLock();
                return new(0,
                    [
                        new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_APPLY, realMap)),
                        Ack(205),
                    ],
                    [], $"[friend] apply preset={targetActorId} pending");
            }
        });
    }

    /// <summary><c>mid=206 Clt_Mg_FriendRequestOperate</c>：同意或拒绝好友申请（拒绝时可同步拉黑）。</summary>
    public FriendReply RequestOperate(PlayerState selfState, Messages.FriendRequestOperateReq req, bool saveEnabled)
    {
        if (req.ActorId <= 0)
            return AckError(206, Consts.OP_FRIEND_PARAM_ERROR, "[friend] operate invalid actorId=0");

        var targetState = PreloadSingleRealState(req.ActorId);
        var realMap = PreloadPairReferencedStates(selfState, targetState, req.ActorId);

        return StateAccess.Run(() =>
        {
            var nowSec = _clock.UnixSeconds;
            var nowUtc = _clock.UtcNow;
            var selfData = selfState.Data;
            var selfActorId = selfData.Map("props").Int("1");
            if (req.ActorId == selfActorId)
                return AckError(206, Consts.OP_FRIEND_SELF, "[friend] operate self");

            if (!saveEnabled)
                return new(0, [Ack(206)], [], $"[friend] operate target={req.ActorId} (dry-run)");

            FriendState.EnsureDaySynced(selfData, nowUtc);
            var selfRoot = FriendState.Root(selfData, true)!;
            var selfKey = PlayerState.Key(selfActorId);
            var targetKey = PlayerState.Key(req.ActorId);

            if (!FriendState.InboxMap(selfRoot).ContainsKey(targetKey))
                return AckError(206, Consts.OP_FRIEND_APPLICATION_NOT_EXIST, $"[friend] operate missing request actor={req.ActorId}");

            if (req.Accept)
            {
                if (FriendState.BlacklistMap(selfRoot).ContainsKey(targetKey))
                    return AckError(206, Consts.OP_FRIEND_BLACKLISTED, $"[friend] operate blacklisted actor={req.ActorId}");
                if (FriendState.FriendsMap(selfRoot).Count >= MaxFriendsForData(selfData))
                    return AckError(206, Consts.OP_FRIEND_SELF_LIST_FULL, "[friend] operate self list full");

                if (targetState is not null)
                {
                    var targetData = targetState.Data;
                    FriendState.EnsureDaySynced(targetData, nowUtc);
                    var targetRoot = FriendState.Root(targetData, true)!;
                    if (FriendState.BlacklistMap(targetRoot).ContainsKey(selfKey))
                        return AckError(206, Consts.OP_FRIEND_BLACKLISTED, $"[friend] operate target={req.ActorId} blacklisted self");
                    if (FriendState.FriendsMap(targetRoot).Count >= MaxFriendsForData(targetData))
                        return AckError(206, Consts.OP_FRIEND_TARGET_LIST_FULL, $"[friend] operate target={req.ActorId} list full");
                }

                FriendState.InboxMap(selfRoot).Remove(targetKey);
                FriendState.SentMap(selfRoot).Remove(targetKey);
                FriendState.FriendsMap(selfRoot)[targetKey] = nowSec;
                selfState.SaveUnderLock();

                RemotePush[] pushes = [];
                if (targetState is not null)
                {
                    var targetData = targetState.Data;
                    var targetRoot = FriendState.Root(targetData, true)!;
                    FriendState.InboxMap(targetRoot).Remove(selfKey);
                    FriendState.SentMap(targetRoot).Remove(selfKey);
                    FriendState.FriendsMap(targetRoot)[selfKey] = nowSec;
                    targetState.SaveUnderLock();
                    pushes =
                    [
                        new(req.ActorId,
                        [
                            new(200, BuildFriendListBodyUnderLock(targetData, Consts.FRIEND_LIST_FRIEND, realMap)),
                            new(200, BuildFriendListBodyUnderLock(targetData, Consts.FRIEND_LIST_APPLY, realMap)),
                        ])
                    ];
                }

                return new(0,
                    [
                        new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_FRIEND, realMap)),
                        new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_INBOX, realMap)),
                        Ack(206),
                    ],
                    pushes, $"[friend] operate accept {req.ActorId} <-> {selfActorId}");
            }
            else
            {
                if (req.AddToBlacklist && FriendState.BlacklistMap(selfRoot).Count >= Consts.FRIEND_MAX_BLACKLIST)
                    return AckError(206, Consts.OP_FRIEND_BLACKLIST_FULL, "[friend] operate reject+blacklist full");

                FriendState.InboxMap(selfRoot).Remove(targetKey);
                if (req.AddToBlacklist && TargetExists(req.ActorId, targetState))
                {
                    FriendState.SentMap(selfRoot).Remove(targetKey);
                    FriendState.FriendsMap(selfRoot).Remove(targetKey);
                    FriendState.BlacklistMap(selfRoot)[targetKey] = nowSec;
                }
                selfState.SaveUnderLock();

                RemotePush[] pushes = [];
                if (targetState is not null)
                {
                    var targetData = targetState.Data;
                    var targetRoot = FriendState.Root(targetData, true)!;
                    FriendState.SentMap(targetRoot).Remove(selfKey);
                    targetState.SaveUnderLock();
                    pushes =
                    [
                        new(req.ActorId,
                        [
                            new(200, BuildFriendListBodyUnderLock(targetData, Consts.FRIEND_LIST_APPLY, realMap)),
                        ])
                    ];
                }

                var selfFrames = new List<GachaEngine.Message>
                {
                    new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_INBOX, realMap)),
                };
                if (req.AddToBlacklist)
                    selfFrames.Add(new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_BLACKLIST, realMap)));
                selfFrames.Add(Ack(206));
                return new(0, selfFrames.ToArray(), pushes,
                    $"[friend] operate reject {req.ActorId} blacklist={req.AddToBlacklist}");
            }
        });
    }

    /// <summary><c>mid=207 Clt_Mg_FriendApplyDelete</c>：撤回自己发出的好友申请。</summary>
    public FriendReply ApplyDelete(PlayerState selfState, long targetActorId, bool saveEnabled)
    {
        if (targetActorId <= 0)
            return AckError(207, Consts.OP_FRIEND_PARAM_ERROR, "[friend] apply_delete invalid actorId=0");

        var targetState = PreloadSingleRealState(targetActorId);
        var realMap = PreloadPairReferencedStates(selfState, targetState, targetActorId);
        return StateAccess.Run(() =>
        {
            var selfData = selfState.Data;
            var selfActorId = selfData.Map("props").Int("1");
            if (!saveEnabled)
                return new(0, [Ack(207)], [], $"[friend] apply_delete target={targetActorId} (dry-run)");

            var selfRoot = FriendState.Root(selfData, true)!;
            var targetKey = PlayerState.Key(targetActorId);
            if (!FriendState.SentMap(selfRoot).ContainsKey(targetKey))
                return AckError(207, Consts.OP_FRIEND_APPLICATION_NOT_EXIST, $"[friend] apply_delete missing {targetActorId}");

            FriendState.SentMap(selfRoot).Remove(targetKey);
            selfState.SaveUnderLock();

            RemotePush[] pushes = [];
            if (targetState is not null)
            {
                var targetData = targetState.Data;
                var targetRoot = FriendState.Root(targetData, true)!;
                FriendState.InboxMap(targetRoot).Remove(PlayerState.Key(selfActorId));
                targetState.SaveUnderLock();
                pushes =
                [
                    new(targetActorId,
                    [
                        new(200, BuildFriendListBodyUnderLock(targetData, Consts.FRIEND_LIST_INBOX, realMap)),
                    ])
                ];
            }

            return new(0,
                [
                    new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_APPLY, realMap)),
                    Ack(207),
                ],
                pushes, $"[friend] apply_delete {selfActorId} -X-> {targetActorId}");
        });
    }

    /// <summary><c>mid=208 Clt_Mg_FriendDelete</c>：双向解除好友关系。</summary>
    public FriendReply DeleteFriend(PlayerState selfState, long targetActorId, bool saveEnabled)
    {
        if (targetActorId <= 0)
            return AckError(208, Consts.OP_FRIEND_PARAM_ERROR, "[friend] delete invalid actorId=0");

        var targetState = PreloadSingleRealState(targetActorId);
        var realMap = PreloadPairReferencedStates(selfState, targetState, targetActorId);
        return StateAccess.Run(() =>
        {
            var selfData = selfState.Data;
            var selfActorId = selfData.Map("props").Int("1");
            if (targetActorId == selfActorId)
                return AckError(208, Consts.OP_FRIEND_SELF, "[friend] delete self");

            if (!saveEnabled)
                return new(0, [Ack(208)], [], $"[friend] delete target={targetActorId} (dry-run)");

            var selfRoot = FriendState.Root(selfData, true)!;
            var targetKey = PlayerState.Key(targetActorId);
            if (!FriendState.FriendsMap(selfRoot).ContainsKey(targetKey))
                return AckError(208, Consts.OP_FRIEND_NOT_FRIEND, $"[friend] delete {targetActorId} not friend");

            FriendState.FriendsMap(selfRoot).Remove(targetKey);
            selfState.SaveUnderLock();

            RemotePush[] pushes = [];
            if (targetState is not null)
            {
                var targetData = targetState.Data;
                var targetRoot = FriendState.Root(targetData, true)!;
                FriendState.FriendsMap(targetRoot).Remove(PlayerState.Key(selfActorId));
                targetState.SaveUnderLock();
                pushes =
                [
                    new(targetActorId,
                    [
                        new(200, BuildFriendListBodyUnderLock(targetData, Consts.FRIEND_LIST_FRIEND, realMap)),
                    ])
                ];
            }

            return new(0,
                [
                    new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_FRIEND, realMap)),
                    Ack(208),
                ],
                pushes, $"[friend] delete {selfActorId} <-> {targetActorId}");
        });
    }

    /// <summary><c>mid=209 Clt_G_FriendGift</c>：向单个好友赠送友情点并触发 <c>EV_FRIEND_GIFT(32)</c>。</summary>
    public FriendReply Gift(PlayerState selfState, IMailSink selfMail, long targetActorId, long bpSeason, bool saveEnabled)
    {
        if (targetActorId <= 0)
        {
            return new(Consts.OP_FRIEND_PARAM_ERROR,
                [new(210, Messages.BuildMid210FriendGift(Consts.OP_FRIEND_PARAM_ERROR))],
                [], "[friend] gift invalid target=0");
        }

        var targetState = PreloadSingleRealState(targetActorId);
        var realMap = PreloadPairReferencedStates(selfState, targetState, targetActorId);
        return StateAccess.Run<FriendReply>(() =>
        {
            var nowSec = _clock.UnixSeconds;
            var nowUtc = _clock.UtcNow;
            var selfData = selfState.Data;
            var selfActorId = selfData.Map("props").Int("1");
            if (targetActorId == selfActorId)
            {
                return new(Consts.OP_FRIEND_SELF,
                    [new(210, Messages.BuildMid210FriendGift(Consts.OP_FRIEND_SELF))],
                    [], "[friend] gift self rejected");
            }

            if (!saveEnabled)
            {
                return new(0,
                    [new(210, Messages.BuildMid210FriendGift(0, selfActorId, Consts.ITEM_FRIEND_POINT, Consts.FRIEND_GIFT_POINT, targetActorId))],
                    [], $"[friend] gift target={targetActorId} (dry-run)");
            }

            FriendState.EnsureDaySynced(selfData, nowUtc);
            var selfRoot = FriendState.Root(selfData, true)!;
            var targetKey = PlayerState.Key(targetActorId);
            if (!FriendState.FriendsMap(selfRoot).ContainsKey(targetKey))
            {
                return new(Consts.OP_FRIEND_NOT_FRIEND,
                    [new(210, Messages.BuildMid210FriendGift(Consts.OP_FRIEND_NOT_FRIEND))],
                    [], $"[friend] gift target={targetActorId} not friend");
            }
            if (FriendState.GiftSentActorIds(selfData).Contains(targetActorId))
            {
                return new(Consts.OP_FRIEND_GIFT_ALREADY_SENT,
                    [new(210, Messages.BuildMid210FriendGift(Consts.OP_FRIEND_GIFT_ALREADY_SENT))],
                    [], $"[friend] gift target={targetActorId} already sent today");
            }
            if (FriendState.GiftSentActorIds(selfData).Count >= Consts.FRIEND_GIFT_DAILY_MAX)
            {
                return new(Consts.OP_FRIEND_GIFT_SEND_LIMIT,
                    [new(210, Messages.BuildMid210FriendGift(Consts.OP_FRIEND_GIFT_SEND_LIMIT))],
                    [], "[friend] gift daily send limit reached");
            }

            var tracker = new TaskTracker();
            var taskActive = TaskService.IsActive(selfData);
            var taskFullSync = false;
            if (taskActive)
                taskFullSync = TaskService.EnsureSynced(selfData, selfMail, nowUtc, nowSec, tracker, bpSeason, evaluate: false).FullSyncNeeded;

            var (senderGranted, remotePush) = ExecuteGiftUnderLock(
                selfData, selfRoot, selfActorId, targetActorId, targetState, nowSec, nowUtc, tracker);

            byte[]? mid16 = null;
            if (taskActive)
            {
                TaskService.EvaluateAll(selfData, tracker, bpSeason);
                mid16 = TaskService.BuildMid16Frame(selfData, tracker, taskFullSync);
            }

            selfState.SaveUnderLock();
            targetState?.SaveUnderLock();

            var frames = new List<GachaEngine.Message>();
            if (senderGranted > 0)
                frames.Add(new(12, Messages.BuildMid12ForState(selfData, isAll: 0, onlyIds: [Consts.ITEM_FRIEND_POINT])));
            if (mid16 is not null)
                frames.Add(new(16, mid16));
            frames.Add(new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_FRIEND, realMap)));
            frames.Add(new(210, Messages.BuildMid210FriendGift(0, selfActorId, Consts.ITEM_FRIEND_POINT, senderGranted, targetActorId)));

            return new(0, frames.ToArray(),
                remotePush is null ? [] : [remotePush],
                $"[friend] gift {selfActorId} -> {targetActorId} point={senderGranted}");
        });
    }

    /// <summary><c>mid=219 Clt_G_FriendGiftAll</c>：一键向所有今日未赠好友赠送友情点并触发对应次数的 <c>EV_FRIEND_GIFT(32)</c>。</summary>
    public FriendReply GiftAll(PlayerState selfState, IMailSink selfMail, long bpSeason, bool saveEnabled)
    {
        var friendIds = StateAccess.Run(() =>
        {
            var list = new List<long>();
            var root = FriendState.Root(selfState.Data, false);
            if (root is null) return list;
            foreach (var k in FriendState.FriendsMap(root).Keys)
                if (long.TryParse(k, out var id) && id > 0) list.Add(id);
            return list;
        });

        var realMap = friendIds.Count > 0 ? PreloadRealStates(friendIds) : [];

        return StateAccess.Run<FriendReply>(() =>
        {
            var nowSec = _clock.UnixSeconds;
            var nowUtc = _clock.UtcNow;
            var selfData = selfState.Data;
            var selfActorId = selfData.Map("props").Int("1");
            realMap[selfActorId] = selfState;

            if (!saveEnabled)
                return new(0, [new(220, Messages.BuildMid220FriendGiftAll(0, friendIds))], [], "[friend] gift_all (dry-run)");

            FriendState.EnsureDaySynced(selfData, nowUtc);
            var selfRoot = FriendState.Root(selfData, true)!;
            var friendsMap = FriendState.FriendsMap(selfRoot);
            if (friendsMap.Count == 0)
                return new(0, [new(220, Messages.BuildMid220FriendGiftAll(0, []))], [], "[friend] gift_all empty friends");

            var alreadySent = FriendState.GiftSentActorIds(selfData);
            if (alreadySent.Count >= Consts.FRIEND_GIFT_DAILY_MAX)
            {
                return new(Consts.OP_FRIEND_GIFT_SEND_LIMIT,
                    [new(220, Messages.BuildMid220FriendGiftAll(Consts.OP_FRIEND_GIFT_SEND_LIMIT, []))],
                    [], "[friend] gift_all daily limit reached");
            }

            var sentSet = alreadySent.ToHashSet();
            var candidates = new List<long>();
            foreach (var k in friendsMap.Keys)
            {
                if (!long.TryParse(k, out var tid) || tid <= 0 || sentSet.Contains(tid)) continue;
                if (TargetExists(tid, realMap.GetValueOrDefault(tid)))
                    candidates.Add(tid);
                if (sentSet.Count + candidates.Count >= Consts.FRIEND_GIFT_DAILY_MAX) break;
            }

            if (candidates.Count == 0)
            {
                return new(Consts.OP_FRIEND_GIFT_ALREADY_SENT,
                    [new(220, Messages.BuildMid220FriendGiftAll(Consts.OP_FRIEND_GIFT_ALREADY_SENT, []))],
                    [], "[friend] gift_all no eligible friends");
            }

            var tracker = new TaskTracker();
            var taskActive = TaskService.IsActive(selfData);
            var taskFullSync = false;
            if (taskActive)
                taskFullSync = TaskService.EnsureSynced(selfData, selfMail, nowUtc, nowSec, tracker, bpSeason, evaluate: false).FullSyncNeeded;

            long totalSenderGranted = 0;
            var gifted = new List<long>();
            var pushes = new List<RemotePush>();
            var touchedTargets = new HashSet<PlayerState>();

            foreach (var tid in candidates)
            {
                realMap.TryGetValue(tid, out var tState);
                var (granted, push) = ExecuteGiftUnderLock(
                    selfData, selfRoot, selfActorId, tid, tState, nowSec, nowUtc, tracker);
                totalSenderGranted += granted;
                gifted.Add(tid);
                if (push is not null) pushes.Add(push);
                if (tState is not null) touchedTargets.Add(tState);
            }

            byte[]? mid16 = null;
            if (taskActive)
            {
                TaskService.EvaluateAll(selfData, tracker, bpSeason);
                mid16 = TaskService.BuildMid16Frame(selfData, tracker, taskFullSync);
            }

            selfState.SaveUnderLock();
            foreach (var ts in touchedTargets) ts.SaveUnderLock();

            var frames = new List<GachaEngine.Message>();
            if (totalSenderGranted > 0)
                frames.Add(new(12, Messages.BuildMid12ForState(selfData, isAll: 0, onlyIds: [Consts.ITEM_FRIEND_POINT])));
            if (mid16 is not null)
                frames.Add(new(16, mid16));
            frames.Add(new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_FRIEND, realMap)));
            frames.Add(new(220, Messages.BuildMid220FriendGiftAll(0, gifted)));

            return new(0, frames.ToArray(), pushes.ToArray(),
                $"[friend] gift_all count={gifted.Count} point={totalSenderGranted}");
        });
    }

    private (long SenderGranted, RemotePush? Push) ExecuteGiftUnderLock(
        OrderedMap selfData,
        OrderedMap selfRoot,
        long selfActorId,
        long targetActorId,
        PlayerState? targetState,
        long nowSec,
        DateTimeOffset nowUtc,
        TaskTracker tracker)
    {
        FriendState.AddGiftSent(selfRoot, targetActorId);

        var selfNick = J.Str(selfData.Map("sprops").Get("2", $"nld{selfActorId}"));
        var targetNick = ResolveNicknameUnderLock(targetActorId, targetState);

        var senderTaskActive = TaskService.IsActive(selfData);
        var senderCurDaily = FriendState.DailyPoint(selfRoot, Consts.FRIEND_POINT_LOG_GIFT);
        var senderGranted = Math.Min(Consts.FRIEND_GIFT_POINT, Math.Max(0L, Consts.FRIEND_POINT_DAILY_MAX - senderCurDaily));
        if (senderGranted > 0)
        {
            ItemLedger.AddItem(selfData, Consts.ITEM_FRIEND_POINT, senderGranted, track: senderTaskActive, tracker: senderTaskActive ? tracker : null);
            FriendState.AddDailyPoint(selfRoot, Consts.FRIEND_POINT_LOG_GIFT, senderGranted);
        }
        FriendState.AppendPointLog(
            selfRoot,
            Consts.FRIEND_POINT_LOG_GIFT,
            playerName: selfNick,
            source: "赠送好友",
            point: senderGranted,
            acquiredAt: nowSec,
            relatedActorId: targetActorId,
            relatedPlayerName: targetNick);

        if (senderTaskActive) tracker.OnFriendGift(selfData, 1);

        RemotePush? remotePush = null;
        if (targetState is not null)
        {
            var targetData = targetState.Data;
            FriendState.EnsureDaySynced(targetData, nowUtc);
            var targetRoot = FriendState.Root(targetData, true)!;
            var targetTaskActive = TaskService.IsActive(targetData);
            var targetCurDaily = FriendState.DailyPoint(targetRoot, Consts.FRIEND_POINT_LOG_GIFT);
            var recvGranted = Math.Min(Consts.FRIEND_GIFT_POINT, Math.Max(0L, Consts.FRIEND_POINT_DAILY_MAX - targetCurDaily));
            if (recvGranted > 0)
            {
                ItemLedger.AddItem(targetData, Consts.ITEM_FRIEND_POINT, recvGranted, track: targetTaskActive, tracker: null);
                FriendState.AddDailyPoint(targetRoot, Consts.FRIEND_POINT_LOG_GIFT, recvGranted);
            }
            FriendState.AppendPointLog(
                targetRoot,
                Consts.FRIEND_POINT_LOG_GIFT,
                playerName: targetNick,
                source: "好友赠送",
                point: recvGranted,
                acquiredAt: nowSec,
                relatedActorId: selfActorId,
                relatedPlayerName: selfNick);

            var pushFrames = new List<GachaEngine.Message>();
            if (recvGranted > 0)
                pushFrames.Add(new(12, Messages.BuildMid12ForState(targetData, isAll: 0, onlyIds: [Consts.ITEM_FRIEND_POINT])));
            pushFrames.Add(new(210, Messages.BuildMid210FriendGift(0, selfActorId, Consts.ITEM_FRIEND_POINT, recvGranted, targetActorId)));
            remotePush = new(targetActorId, pushFrames.ToArray());
        }

        return (senderGranted, remotePush);
    }

    /// <summary><c>mid=214 Clt_G_FriendPointLog</c>：查询友情点收支流水。</summary>
    public FriendReply PointLog(PlayerState selfState, int logType, bool saveEnabled)
    {
        if (logType is < Consts.FRIEND_POINT_LOG_NONE or > Consts.FRIEND_POINT_LOG_ABYSS)
        {
            return new(Consts.OP_FRIEND_PARAM_ERROR,
                [new(215, Messages.BuildMid215FriendPointLog(Consts.OP_FRIEND_PARAM_ERROR, null, 0, logType))],
                [], $"[friend] point_log invalid type={logType}");
        }

        return StateAccess.Run(() =>
        {
            var data = selfState.Data;
            if (FriendState.IsActive(data) && FriendState.EnsureDaySynced(data, _clock.UtcNow) && saveEnabled)
                selfState.SaveUnderLock();

            var root = FriendState.Root(data, false);
            var daily = root is not null ? FriendState.DailyPoint(root, logType) : 0L;
            var entries = FriendState.ReadPointLogs(data, logType);
            return new FriendReply(0,
                [new(215, Messages.BuildMid215FriendPointLog(0, entries, daily, logType))],
                [], $"[friend] point_log type={logType} entries={entries.Count} daily={daily}");
        });
    }

    /// <summary><c>mid=211 Clt_Mg_FriendDoNotDisturb</c>：开关免打扰。</summary>
    public FriendReply SetDoNotDisturb(PlayerState selfState, bool enabled, bool saveEnabled)
    {
        return StateAccess.Run(() =>
        {
            if (saveEnabled)
            {
                FriendState.EnsureDaySynced(selfState.Data, _clock.UtcNow);
                FriendState.SetDnd(selfState.Data, enabled);
                selfState.SaveUnderLock();
            }
            return new FriendReply(0,
                [
                    new(217, Messages.BuildMid217DoNotDisturbStatus(0, enabled)),
                    Ack(211),
                ],
                [], $"[friend] set dnd={enabled}");
        });
    }

    /// <summary><c>mid=216 Clt_Mg_FriendDoNotDisturbStatus</c>：查询免打扰状态。</summary>
    public FriendReply GetDoNotDisturbStatus(PlayerState selfState)
    {
        return StateAccess.Run(() =>
        {
            var enabled = FriendState.IsDnd(selfState.Data);
            return new FriendReply(0,
                [new(217, Messages.BuildMid217DoNotDisturbStatus(0, enabled))],
                [], $"[friend] dnd_status={enabled}");
        });
    }

    /// <summary><c>mid=212 Clt_Mg_FriendBlacklistAdd</c>：拉黑玩家（同时双边解除好友与待处理申请）。</summary>
    public FriendReply BlacklistAdd(PlayerState selfState, long targetActorId, bool saveEnabled)
    {
        var targetState = PreloadSingleRealState(targetActorId);
        if (!TargetExists(targetActorId, targetState))
            return AckError(212, Consts.OP_FRIEND_PARAM_ERROR, $"[friend] blacklist add target={targetActorId} not found");

        var realMap = PreloadPairReferencedStates(selfState, targetState, targetActorId);
        return StateAccess.Run(() =>
        {
            var nowSec = _clock.UnixSeconds;
            var nowUtc = _clock.UtcNow;
            var selfData = selfState.Data;
            var selfActorId = selfData.Map("props").Int("1");
            if (targetActorId == selfActorId)
                return AckError(212, Consts.OP_FRIEND_SELF, "[friend] blacklist add self");

            if (!saveEnabled)
                return new(0, [Ack(212)], [], $"[friend] blacklist add target={targetActorId} (dry-run)");

            FriendState.EnsureDaySynced(selfData, nowUtc);
            var selfRoot = FriendState.Root(selfData, true)!;
            var targetKey = PlayerState.Key(targetActorId);
            var selfKey = PlayerState.Key(selfActorId);

            if (FriendState.BlacklistMap(selfRoot).ContainsKey(targetKey))
                return AckError(212, Consts.OP_FRIEND_BLACKLISTED, $"[friend] blacklist add {targetActorId} already blacklisted");
            if (FriendState.BlacklistMap(selfRoot).Count >= Consts.FRIEND_MAX_BLACKLIST)
                return AckError(212, Consts.OP_FRIEND_BLACKLIST_FULL, "[friend] blacklist full");

            var removedFriend = FriendState.FriendsMap(selfRoot).Remove(targetKey);
            var removedSent = FriendState.SentMap(selfRoot).Remove(targetKey);
            var removedInbox = FriendState.InboxMap(selfRoot).Remove(targetKey);
            FriendState.BlacklistMap(selfRoot)[targetKey] = nowSec;
            selfState.SaveUnderLock();

            RemotePush[] pushes = [];
            if (targetState is not null)
            {
                var targetData = targetState.Data;
                var targetRoot = FriendState.Root(targetData, true)!;
                var tFriend = FriendState.FriendsMap(targetRoot).Remove(selfKey);
                var tSent = FriendState.SentMap(targetRoot).Remove(selfKey);
                var tInbox = FriendState.InboxMap(targetRoot).Remove(selfKey);
                if (tFriend || tSent || tInbox)
                {
                    targetState.SaveUnderLock();
                    var pushList = new List<GachaEngine.Message>();
                    if (tFriend) pushList.Add(new(200, BuildFriendListBodyUnderLock(targetData, Consts.FRIEND_LIST_FRIEND, realMap)));
                    if (tSent) pushList.Add(new(200, BuildFriendListBodyUnderLock(targetData, Consts.FRIEND_LIST_APPLY, realMap)));
                    if (tInbox) pushList.Add(new(200, BuildFriendListBodyUnderLock(targetData, Consts.FRIEND_LIST_INBOX, realMap)));
                    pushes = [new(targetActorId, pushList.ToArray())];
                }
            }

            var selfFrames = new List<GachaEngine.Message>
            {
                new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_BLACKLIST, realMap)),
            };
            if (removedFriend) selfFrames.Add(new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_FRIEND, realMap)));
            if (removedSent) selfFrames.Add(new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_APPLY, realMap)));
            if (removedInbox) selfFrames.Add(new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_INBOX, realMap)));
            selfFrames.Add(Ack(212));

            return new(0, selfFrames.ToArray(), pushes, $"[friend] blacklist add {targetActorId}");
        });
    }

    /// <summary><c>mid=213 Clt_Mg_FriendBlacklistDelete</c>：将玩家移出黑名单。</summary>
    public FriendReply BlacklistDelete(PlayerState selfState, long targetActorId, bool saveEnabled)
    {
        if (targetActorId <= 0)
            return AckError(213, Consts.OP_FRIEND_PARAM_ERROR, "[friend] blacklist delete target=0");

        var realMap = PreloadPairReferencedStates(selfState, null, 0);
        return StateAccess.Run(() =>
        {
            var selfData = selfState.Data;
            if (!saveEnabled)
                return new(0, [Ack(213)], [], $"[friend] blacklist delete target={targetActorId} (dry-run)");

            var selfRoot = FriendState.Root(selfData, true)!;
            var targetKey = PlayerState.Key(targetActorId);
            if (!FriendState.BlacklistMap(selfRoot).Remove(targetKey))
                return AckError(213, Consts.OP_FRIEND_PARAM_ERROR, $"[friend] blacklist delete {targetActorId} not in blacklist");

            selfState.SaveUnderLock();
            return new FriendReply(0,
                [
                    new(200, BuildFriendListBodyUnderLock(selfData, Consts.FRIEND_LIST_BLACKLIST, realMap)),
                    Ack(213),
                ],
                [], $"[friend] blacklist delete {targetActorId}");
        });
    }

    private string ResolveNicknameUnderLock(long actorId, PlayerState? targetState)
    {
        if (targetState is not null)
            return J.Str(targetState.Data.Map("sprops").Get("2", $"nld{actorId}"));
        if (PresetById.TryGetValue(actorId, out var preset))
            return preset.Nickname;
        return $"nld{actorId}";
    }

    private static int MaxFriendsForData(OrderedMap data) =>
        ActorLevelTable.GetMaxFriend((int)data.Map("props").Int("8", ActorLevelTable.MinLevel));

    private static OrderedMap? ListMapByType(OrderedMap root, int listType) => listType switch
    {
        Consts.FRIEND_LIST_FRIEND => FriendState.FriendsMap(root),
        Consts.FRIEND_LIST_APPLY => FriendState.SentMap(root),
        Consts.FRIEND_LIST_INBOX => FriendState.InboxMap(root),
        Consts.FRIEND_LIST_BLACKLIST => FriendState.BlacklistMap(root),
        _ => null,
    };

    private static GachaEngine.Message Ack(int reqMid, int opResult = 0) =>
        new(10, Messages.BuildMid10(reqMid, opResult));

    private static FriendReply AckError(int reqMid, int opResult, string logLine) =>
        new(opResult, [Ack(reqMid, opResult)], [], logLine);
}
