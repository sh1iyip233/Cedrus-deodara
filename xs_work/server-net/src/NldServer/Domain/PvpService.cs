#nullable enable
using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// PVP 竞技场完整领域服务：
/// <list type="bullet">
/// <item><c>mid=47/48</c> <c>Clt_G_PvpInformation / G_Clt_PvpInformation</c>：查询积分、排名与对手列表；</item>
/// <item><c>mid=49</c> <c>Clt_G_PvpStart</c>：开战校验（每日次数/门票）、锁定对手与战局 Key；</item>
/// <item><c>mid=50</c> <c>Clt_G_PvpResult</c>：官方 Elo（K=50, L=400, 保护分=1500）积分结算、胜负奖励（Item 9 x9 / x1）、连胜与战报；</item>
/// <item><c>mid=52/90</c> <c>Clt_G_PvpRecords / G_Clt_PvpRecords</c>：攻防历史记录查询；</item>
/// <item><c>mid=53/54</c> <c>Clt_Mg_PvpOrderList / Mg_Clt_PvpOrderListData</c>：全服实时排行榜分页；</item>
/// <item><c>mid=178</c> <c>Clt_G_PvpSeasonView</c>：赛季结算界面已读标记；</item>
/// <item><c>mid=51</c> <c>G_Clt_ActorPvp</c>：登录同步与攻防状态更新。</item>
/// </list>
/// </summary>
public sealed class PvpService
{
    public const int MaxRecords = 50;
    public const long RecordExpireSeconds = 10L * 86400L; // PvpRecordDay = 10
    public const long WinRewardCoinCount = 9L;            // rewarditems 301001: Item 9 x9
    public const long LoseRewardCoinCount = 1L;           // rewarditems 301002: Item 9 x1

    public sealed record PvpReply(int OpResult, GachaEngine.Message[] Frames, string LogLine);

    private sealed record BotProfile(
        long ActorId,
        string Nickname,
        long Score,
        long Level,
        long HeadIcon,
        long PowerScore,
        long Commander,
        long[] Units,
        long Avatar);

    /// <summary>内置竞技场防卫机器人梯队（基于官服 PvpRobotName="机器防御者" 与 PvpDefendCellList 构造合法防线）。</summary>
    private static readonly BotProfile[] Bots =
    [
        new(10L, "机器防御者·α", 880L, 12L, 100001L, 12500L, 100001L, [100002L, 100003L, 100004L], 1L),
        new(11L, "机器防御者·β", 960L, 16L, 100006L, 16800L, 100006L, [100001L, 100002L, 100005L], 1L),
        new(12L, "机器防御者·γ", 1040L, 20L, 100007L, 21500L, 100007L, [100006L, 100008L, 100009L], 2L),
        new(13L, "机器防御者·δ", 1150L, 25L, 100008L, 27400L, 100008L, [100007L, 100010L, 100012L], 1L),
        new(14L, "机器防御者·ε", 1280L, 30L, 100012L, 33600L, 100012L, [100001L, 100008L, 100015L], 2L),
        new(15L, "机器防御者·ζ", 1420L, 36L, 100015L, 41200L, 100015L, [100010L, 100012L, 100021L], 1L),
        new(16L, "机器防御者·η", 1600L, 42L, 100021L, 49500L, 100021L, [100001L, 100015L, 100025L], 2L),
        new(17L, "机器防御者·θ", 1820L, 50L, 100025L, 58800L, 100025L, [100008L, 100021L, 100096L], 1L),
        new(18L, "机器防御者·ι", 2050L, 55L, 100096L, 67200L, 100096L, [100001L, 100012L, 100025L], 2L),
        new(19L, "机器防御者·κ", 2300L, 60L, 100088L, 76000L, 100088L, [100008L, 100015L, 100096L], 1L),
    ];

    private readonly long _primaryActorId;
    private readonly AccountService _accounts;
    private readonly IClock _clock;
    private readonly Func<long, PlayerState?> _stateLookup;
    private readonly Func<byte[]> _replayMid51Provider;

    public PvpService(
        long primaryActorId,
        AccountService accounts,
        IClock clock,
        Func<long, PlayerState?> stateLookup,
        Func<byte[]> replayMid51Provider)
    {
        _primaryActorId = primaryActorId;
        _accounts = accounts;
        _clock = clock;
        _stateLookup = stateLookup;
        _replayMid51Provider = replayMid51Provider;
    }

    /// <summary>登录/实时构造 <c>mid=51 G_Clt_ActorPvp</c>（oracle 未激活存档原样透传回放字节）。</summary>
    public static byte[] BuildLoginMid51(OrderedMap data, byte[] replayBody)
    {
        var hasTeams = data.Get(TeamService.KeyPvpDefenceTeam) is OrderedMap || data.Get(TeamService.KeyPvpAtkTeam) is OrderedMap;
        var root = PvpState.Root(data, false);
        if (root is null && !hasTeams)
            return replayBody;
        if (root is null)
            return TeamService.BuildLoginActorPvp(data, replayBody);

        byte[]? defenceBytes = null;
        if (data.Get(TeamService.KeyPvpDefenceTeam) is OrderedMap defRec)
        {
            var d = ParseTeamRec(defRec);
            defenceBytes = Messages.BuildPvpDefenceData(data, d.Commander, d.UnitIds, d.PlayerSkills, d.TeamDataRaw);
        }
        byte[]? atkBytes = null;
        if (data.Get(TeamService.KeyPvpAtkTeam) is OrderedMap atkRec)
        {
            var a = ParseTeamRec(atkRec);
            atkBytes = Messages.BuildPvpAtkData(a.Commander, a.UnitIds, a.PlayerSkills, a.TeamDataRaw);
        }

        return Messages.BuildMid51ActorPvpFull(new Messages.ActorPvpFields(
            DefenceData: defenceBytes,
            Season: root.Int(PvpState.KeySeason, Consts.PVP_DEFAULT_SEASON),
            Count: root.Int(PvpState.KeyCount),
            WinStreak: root.Int(PvpState.KeyWinStreak),
            LastEnemyPower: root.Int(PvpState.KeyLastEnemyPower),
            LastSeason: root.Int(PvpState.KeyLastSeason),
            LastWinCount: root.Int(PvpState.KeyLastWinCount),
            LastDefenceWinCount: root.Int(PvpState.KeyLastDefWinCount),
            LastMedalGold: root.Int(PvpState.KeyLastMedalGold),
            LastMedalSilver: root.Int(PvpState.KeyLastMedalSilver),
            LastMedalCopper: root.Int(PvpState.KeyLastMedalCopper),
            LastSeasonOrder: root.Int(PvpState.KeyLastSeasonOrder),
            LastSeasonScore: root.Int(PvpState.KeyLastSeasonScore),
            SeasonView: root.Int(PvpState.KeySeasonView, Consts.PVP_DEFAULT_SEASON),
            AtkData: atkBytes));
    }

    /// <summary><c>mid=47 Clt_G_PvpInformation</c>：拉取当前 PVP 积分、排名与匹配对手。</summary>
    public PvpReply GetInformation(PlayerState state, bool saveEnabled)
    {
        var ladder = SnapshotLadder(state);
        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var root = saveEnabled ? PvpState.Root(data, create: true)! : PvpState.Root(data, create: false);
            var dayChanged = saveEnabled && PvpState.EnsureDaySynced(data, _clock.UtcNow);
            if (root is not null && saveEnabled && root.Int(PvpState.KeyDay) == 0)
                root[PvpState.KeyDay] = GameClock.DayKey(_clock.UtcNow);

            var selfId = ResolveActorId(data);
            var myScore = root?.Int(PvpState.KeyScore, Consts.PVP_NEW_SCORE) ?? Consts.PVP_NEW_SCORE;
            var myOrder = ComputeRank(ladder, selfId, myScore);
            var rivals = BuildRivals(ladder, selfId, myScore);

            if (saveEnabled && root is not null)
            {
                root[PvpState.KeyRivals] = rivals.Select(r => (object?)new OrderedMap
                {
                    ["actorId"] = r.ActorId,
                    ["nickname"] = r.Nickname,
                    ["score"] = r.Score,
                    ["order"] = r.Order,
                    ["level"] = r.Level,
                    ["powerScore"] = r.PowerScore,
                    ["headIcon"] = r.HeadIcon,
                    ["avatar"] = r.Avatar,
                }).ToList();
                state.SaveUnderLock();
            }

            var body48 = Messages.BuildMid48PvpInformation(
                myScore,
                myOrder,
                rivals,
                root?.Int(PvpState.KeyDefWinScore) ?? 0L,
                root?.Int(PvpState.KeyDefLossScore) ?? 0L);

            return new PvpReply(Consts.OP_OK,
                [new(48, body48), new(10, Messages.BuildMid10(47, Consts.OP_OK))],
                $"[pvp] info actor={selfId} score={myScore} rank={myOrder} rivals={rivals.Count}");
        });
    }

    /// <summary><c>mid=49 Clt_G_PvpStart</c>：校验每日次数/门票并开启 PVP 对战。</summary>
    public PvpReply StartBattle(PlayerState state, long rivalId, bool saveEnabled)
    {
        if (rivalId <= 0)
        {
            return new(Consts.OP_PVP_RIVAL_NOT_EXIST,
                [new(10, Messages.BuildMid10(49, Consts.OP_PVP_RIVAL_NOT_EXIST))],
                $"[pvp] start invalid rival={rivalId}");
        }

        var ladder = SnapshotLadder(state);
        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var root = saveEnabled ? PvpState.Root(data, create: true)! : PvpState.Root(data, create: false);
            if (saveEnabled && root is not null)
            {
                PvpState.EnsureDaySynced(data, _clock.UtcNow);
                if (root.Int(PvpState.KeyDay) == 0)
                    root[PvpState.KeyDay] = GameClock.DayKey(_clock.UtcNow);
            }

            var selfId = ResolveActorId(data);
            var myScore = root?.Int(PvpState.KeyScore, Consts.PVP_NEW_SCORE) ?? Consts.PVP_NEW_SCORE;
            var rival = ResolveRival(root, ladder, selfId, myScore, rivalId);
            if (rival is null)
            {
                return new PvpReply(Consts.OP_PVP_RIVAL_NOT_EXIST,
                    [new(10, Messages.BuildMid10(49, Consts.OP_PVP_RIVAL_NOT_EXIST))],
                    $"[pvp] start rival={rivalId} not found");
            }

            var usedCount = root?.Int(PvpState.KeyCount) ?? 0L;
            var usedPaidCost = false;
            if (usedCount >= Consts.PVP_DAILY_COUNT)
            {
                if (PlayerState.ItemCount(data, Consts.ITEM_PVP_TICKET) < Consts.PVP_COST_COUNT)
                {
                    return new PvpReply(Consts.OP_PVP_COUNT_ERROR,
                        [new(10, Messages.BuildMid10(49, Consts.OP_PVP_COUNT_ERROR))],
                        $"[pvp] start rejected daily count={usedCount}/{Consts.PVP_DAILY_COUNT}");
                }
                usedPaidCost = true;
            }

            var nowSec = _clock.UnixSeconds;
            var battleKey = ((nowSec & 0xFFFFL) << 12) ^ (rival.ActorId & 0xFFFL);
            if (battleKey <= 0) battleKey = 1L;

            if (saveEnabled && root is not null)
            {
                if (usedPaidCost)
                    PlayerState.AddItem(data, Consts.ITEM_PVP_TICKET, -Consts.PVP_COST_COUNT, 0);
                root[PvpState.KeyCount] = usedCount + 1;
                root[PvpState.KeyLastEnemyPower] = rival.PowerScore;
                root[PvpState.KeyActiveBattle] = new OrderedMap
                {
                    ["key"] = battleKey,
                    ["rivalId"] = rival.ActorId,
                    ["rivalName"] = rival.Nickname,
                    ["rivalScore"] = rival.Score,
                    ["rivalPower"] = rival.PowerScore,
                    ["rivalLevel"] = rival.Level,
                    ["rivalHeadIcon"] = rival.HeadIcon,
                    ["rivalOrder"] = rival.Order,
                    ["startTime"] = nowSec,
                };
                state.SaveUnderLock();
            }

            var frames = new List<GachaEngine.Message>();
            if (usedPaidCost) frames.Add(new(12, Messages.BuildMid12ForState(data)));
            frames.Add(new(51, BuildLoginMid51(data, _replayMid51Provider())));
            frames.Add(new(10, Messages.BuildMid10(49, Consts.OP_OK)));
            return new PvpReply(Consts.OP_OK, frames.ToArray(),
                $"[pvp] start actor={selfId} rival={rival.ActorId}({rival.Nickname}) count={usedCount + 1} key={battleKey}");
        });
    }

    /// <summary><c>mid=50 Clt_G_PvpResult</c>：结算 PVP 战果、更新 Elo 积分/连胜/战报并下发奖励。</summary>
    public PvpReply SubmitResult(PlayerState state, Messages.PvpResultReq req, bool saveEnabled)
    {
        var ladder = SnapshotLadder(state);
        // 在获取 StateAccess.Gate 之前预解析真实防守方状态，避免嵌套锁
        var preSnap = state.Snapshot();
        var preRivalId = PvpState.Root(preSnap, create: false)?.Get(PvpState.KeyActiveBattle) is OrderedMap preActive
            ? preActive.Int("rivalId")
            : 0L;
        PlayerState? defenderState = preRivalId > 0 && !Bots.Any(b => b.ActorId == preRivalId)
            ? _stateLookup(preRivalId)
            : null;
        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var root = PvpState.Root(data, create: false);
            if (root?.Get(PvpState.KeyActiveBattle) is not OrderedMap active)
            {
                return new PvpReply(Consts.OP_PVP_RESULT_STATUS_ERROR,
                    [new(10, Messages.BuildMid10(50, Consts.OP_PVP_RESULT_STATUS_ERROR))],
                    "[pvp] result rejected: no active battle");
            }

            var expectedKey = active.Int("key");
            var rivalId = active.Int("rivalId");
            if (req.Key != 0 && req.Key != expectedKey && req.Key != rivalId)
            {
                return new PvpReply(Consts.OP_PVP_RESULT_KEY_ERROR,
                    [new(10, Messages.BuildMid10(50, Consts.OP_PVP_RESULT_KEY_ERROR))],
                    $"[pvp] result rejected: key={req.Key} expected={expectedKey}");
            }

            var selfId = ResolveActorId(data);
            var oldScore = root.Int(PvpState.KeyScore, Consts.PVP_NEW_SCORE);
            var oldRank = ComputeRank(ladder, selfId, oldScore);
            var rivalScore = active.Int("rivalScore", Consts.PVP_NEW_SCORE);
            var delta = ComputeEloDelta(oldScore, rivalScore, req.IsWin);
            var newScore = Math.Max(0L, oldScore + delta);
            var newRank = ComputeRank(ladder, selfId, newScore);
            var rankChange = (int)(oldRank - newRank);
            var nowSec = _clock.UnixSeconds;

            var rewardCoin = req.IsWin ? WinRewardCoinCount : LoseRewardCoinCount;
            var rewardList = new (long Id, long Count)[] { (Consts.ITEM_PVP_COIN, rewardCoin) };

            if (saveEnabled)
            {
                PlayerState.AddItem(data, Consts.ITEM_PVP_COIN, rewardCoin, 0);
                root[PvpState.KeyScore] = newScore;
                root[PvpState.KeyWinStreak] = req.IsWin ? root.Int(PvpState.KeyWinStreak) + 1 : 0L;
                if (req.IsWin) root[PvpState.KeyLastWinCount] = root.Int(PvpState.KeyLastWinCount) + 1;
                root.Remove(PvpState.KeyActiveBattle);

                var records = root.Get(PvpState.KeyRecords) as List<object?> ?? [];
                var selfPower = ComputeSelfPower(data);
                records.Insert(0, new OrderedMap
                {
                    ["actorId"] = rivalId,
                    ["nickname"] = active.Str("rivalName", "机器防御者"),
                    ["headIcon"] = active.Int("rivalHeadIcon", 10000101L),
                    ["level"] = active.Int("rivalLevel", 10L),
                    ["win"] = req.IsWin ? 1L : 0L,
                    ["scoreChange"] = (long)delta,
                    ["time"] = nowSec,
                    ["medalGold"] = PlayerState.ItemCount(data, Consts.ITEM_PVP_MEDAL_GOLD),
                    ["medalSilver"] = PlayerState.ItemCount(data, Consts.ITEM_PVP_MEDAL_SILVER),
                    ["medalCopper"] = PlayerState.ItemCount(data, Consts.ITEM_PVP_MEDAL_COPPER),
                    ["selfFightPower"] = selfPower,
                    ["rankChange"] = (long)rankChange,
                    ["isAttack"] = 1L,
                });
                PruneRecords(records, nowSec);
                root[PvpState.KeyRecords] = records;
                state.SaveUnderLock();

                // 若对手为真实玩家，同步更新其防守积分与防守战报（isAttack=0）
                if (defenderState is not null && !ReferenceEquals(defenderState, state) && rivalId == preRivalId)
                {
                    var defData = defenderState.Data;
                    var defRoot = PvpState.Root(defData, create: true)!;
                    var defOldScore = defRoot.Int(PvpState.KeyScore, Consts.PVP_NEW_SCORE);
                    var defWin = !req.IsWin;
                    var defDelta = ComputeEloDelta(defOldScore, oldScore, defWin);
                    var defNewScore = Math.Max(0L, defOldScore + defDelta);
                    defRoot[PvpState.KeyScore] = defNewScore;
                    if (defWin)
                    {
                        defRoot[PvpState.KeyDefWinScore] = defRoot.Int(PvpState.KeyDefWinScore) + Math.Max(0L, defDelta);
                        defRoot[PvpState.KeyLastDefWinCount] = defRoot.Int(PvpState.KeyLastDefWinCount) + 1;
                    }
                    else
                    {
                        defRoot[PvpState.KeyDefLossScore] = defRoot.Int(PvpState.KeyDefLossScore) + Math.Max(0L, -defDelta);
                    }
                    var defRecords = defRoot.Get(PvpState.KeyRecords) as List<object?> ?? [];
                    var selfNick = data.Map("sprops").Str("2", $"准将{selfId}");
                    var selfHead = data.Map("props").Int(PlayerState.Key(Consts.PROP_HEADICON), 10000101L);
                    var selfLv = Math.Max(1L, data.Map("props").Int(PlayerState.Key(Consts.P_LEVEL), 1L));
                    defRecords.Insert(0, new OrderedMap
                    {
                        ["actorId"] = selfId,
                        ["nickname"] = selfNick,
                        ["headIcon"] = selfHead,
                        ["level"] = selfLv,
                        ["win"] = defWin ? 1L : 0L,
                        ["scoreChange"] = (long)defDelta,
                        ["time"] = nowSec,
                        ["medalGold"] = PlayerState.ItemCount(defData, Consts.ITEM_PVP_MEDAL_GOLD),
                        ["medalSilver"] = PlayerState.ItemCount(defData, Consts.ITEM_PVP_MEDAL_SILVER),
                        ["medalCopper"] = PlayerState.ItemCount(defData, Consts.ITEM_PVP_MEDAL_COPPER),
                        ["selfFightPower"] = ComputeSelfPower(defData),
                        ["rankChange"] = 0L,
                        ["isAttack"] = 0L,
                    });
                    PruneRecords(defRecords, nowSec);
                    defRoot[PvpState.KeyRecords] = defRecords;
                    defenderState.SaveUnderLock();
                }
            }

            var updatedRivals = BuildRivals(ladder, selfId, newScore);
            var frames = new List<GachaEngine.Message>
            {
                new(23, Messages.BuildMid23(rewardList, Consts.SRC_PVP_BATTLE)),
                new(12, Messages.BuildMid12ForState(data)),
                new(51, BuildLoginMid51(data, _replayMid51Provider())),
                new(48, Messages.BuildMid48PvpInformation(newScore, newRank, updatedRivals, root.Int(PvpState.KeyDefWinScore), root.Int(PvpState.KeyDefLossScore))),
                new(10, Messages.BuildMid10(50, Consts.OP_OK)),
            };
            return new PvpReply(Consts.OP_OK, frames.ToArray(),
                $"[pvp] result actor={selfId} rival={rivalId} win={PyFormat.Bool(req.IsWin)} score={oldScore}->{newScore}({delta:+#;-#;0}) coin=+{rewardCoin}");
        });
    }

    /// <summary><c>mid=52 Clt_G_PvpRecords</c>：查询 PVP 攻防战报。</summary>
    public PvpReply GetRecords(PlayerState state)
    {
        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var root = PvpState.Root(data, create: false);
            var nowSec = _clock.UnixSeconds;
            var list = new List<Messages.PvpRecordInfo>();
            if (root?.Get(PvpState.KeyRecords) is List<object?> raw)
            {
                foreach (var entry in raw)
                {
                    if (entry is not OrderedMap m) continue;
                    var t = m.Int("time");
                    if (t > 0 && nowSec - t > RecordExpireSeconds) continue;
                    list.Add(new Messages.PvpRecordInfo(
                        ActorId: m.Int("actorId"),
                        Nickname: J.Str(m.Get("nickname")),
                        HeadIcon: m.Int("headIcon"),
                        Level: m.Int("level", 1),
                        Win: m.Int("win"),
                        ScoreChange: (int)m.Int("scoreChange"),
                        Time: t,
                        MedalGold: m.Int("medalGold"),
                        MedalSilver: m.Int("medalSilver"),
                        MedalCopper: m.Int("medalCopper"),
                        SelfFightPower: m.Int("selfFightPower"),
                        RankChange: (int)m.Int("rankChange"),
                        IsAttack: m.Int("isAttack", 1)));
                }
            }
            return new PvpReply(Consts.OP_OK,
                [new(90, Messages.BuildMid90PvpRecords(list)), new(10, Messages.BuildMid10(52, Consts.OP_OK))],
                $"[pvp] records count={list.Count}");
        });
    }

    /// <summary><c>mid=53 Clt_Mg_PvpOrderList</c>：分页查询 PVP 积分排行榜。</summary>
    public PvpReply GetOrderList(PlayerState state, Messages.PvpOrderListReq req)
    {
        var ladder = SnapshotLadder(state);
        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var selfId = ResolveActorId(data);
            var myScore = PvpState.GetScore(data);
            var myRank = ComputeRank(ladder, selfId, myScore);

            var offset = Math.Max(0, req.Offset);
            var count = Math.Clamp(req.Count, 1, 100);
            var slice = ladder.Skip(offset).Take(count)
                .Select(e => new Messages.PvpOrderInfo(
                    e.ActorId, e.Nickname, e.Score, e.Level, e.DefenceData,
                    e.HeadIcon, e.MedalGold, e.MedalSilver, e.MedalCopper))
                .ToArray();

            var body54 = Messages.BuildMid54PvpOrderList(slice, myScore, myRank);
            return new PvpReply(Consts.OP_OK,
                [new(54, body54), new(10, Messages.BuildMid10(53, Consts.OP_OK))],
                $"[pvp] orderlist offset={offset} count={slice.Length}/{ladder.Count} myRank={myRank} myScore={myScore}");
        });
    }

    /// <summary><c>mid=178 Clt_G_PvpSeasonView</c>：标记当前赛季结算弹窗已查看。</summary>
    public PvpReply MarkSeasonViewed(PlayerState state, bool saveEnabled)
    {
        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var root = saveEnabled ? PvpState.Root(data, create: true)! : PvpState.Root(data, create: false);
            var season = root?.Int(PvpState.KeySeason, Consts.PVP_DEFAULT_SEASON) ?? Consts.PVP_DEFAULT_SEASON;
            if (saveEnabled && root is not null)
            {
                root[PvpState.KeySeasonView] = season;
                state.SaveUnderLock();
            }
            return new PvpReply(Consts.OP_OK,
                [new(51, BuildLoginMid51(data, _replayMid51Provider())), new(10, Messages.BuildMid10(178, Consts.OP_OK))],
                $"[pvp] season_view season={season}");
        });
    }

    private List<Messages.PvpActorInfo> SnapshotLadder(PlayerState selfState)
    {
        var entries = new Dictionary<long, Messages.PvpActorInfo>();

        // 1. 添加所有内置防卫机器人
        foreach (var bot in Bots)
        {
            var defData = BuildBotDefenceData(bot);
            entries[bot.ActorId] = new Messages.PvpActorInfo(
                bot.ActorId, bot.Nickname, bot.Score, 0, bot.Level, defData, bot.PowerScore,
                bot.HeadIcon, 0, 0, 0, bot.Avatar);
        }

        // 2. 添加主账号与已注册真实账号
        var actorIds = new HashSet<long> { _primaryActorId };
        foreach (var acc in _accounts.ListAllAccounts())
            actorIds.Add(acc.ActorId);

        foreach (var aid in actorIds)
        {
            var st = _stateLookup(aid);
            if (st is null) continue;
            var snap = st.Snapshot();
            var info = BuildActorEntryFromSnapshot(snap, aid);
            entries[info.ActorId] = info;
        }

        // 确保调用者自身一定在榜单内
        var selfSnap = selfState.Snapshot();
        var selfEntry = BuildActorEntryFromSnapshot(selfSnap, ResolveActorId(selfSnap));
        entries[selfEntry.ActorId] = selfEntry;

        var ordered = entries.Values
            .OrderByDescending(e => e.Score)
            .ThenBy(e => e.ActorId)
            .ToList();

        for (var i = 0; i < ordered.Count; i++)
            ordered[i] = ordered[i] with { Order = i + 1 };

        return ordered;
    }

    private static Messages.PvpActorInfo BuildActorEntryFromSnapshot(OrderedMap snap, long fallbackActorId)
    {
        var props = snap.Map("props");
        var sprops = snap.Map("sprops");
        var aid = props.Int(PlayerState.Key(Consts.P_ACCOUNTID), fallbackActorId);
        if (aid <= 0) aid = fallbackActorId;
        var nick = sprops.Str("2");
        if (nick.Length == 0) nick = $"准将{aid}";
        var level = Math.Max(1L, props.Int(PlayerState.Key(Consts.P_LEVEL), 1L));
        var head = props.Int(PlayerState.Key(Consts.PROP_HEADICON), 10000101L);
        if (head <= 0) head = 10000101L;
        var avatar = props.Int(PlayerState.Key(Consts.P_AVATAR), 1L);
        var score = PvpState.GetScore(snap);
        var power = ComputeSelfPower(snap);

        byte[] defData;
        if (snap.Get(TeamService.KeyPvpDefenceTeam) is OrderedMap defRec)
        {
            var d = ParseTeamRec(defRec);
            defData = Messages.BuildPvpDefenceData(snap, d.Commander, d.UnitIds, d.PlayerSkills, d.TeamDataRaw);
        }
        else
        {
            var firstChar = snap.Map("chars").Keys.Select(k => long.TryParse(k, out var v) ? v : 0L).FirstOrDefault(v => v > 0);
            if (firstChar <= 0) firstChar = 100001L;
            defData = Messages.BuildPvpDefenceData(snap, firstChar, [firstChar], [911L], []);
        }

        return new Messages.PvpActorInfo(
            ActorId: aid,
            Nickname: nick,
            Score: score,
            Order: 0,
            Level: level,
            DefenceData: defData,
            PowerScore: power,
            HeadIcon: head,
            MedalGold: PlayerState.ItemCount(snap, Consts.ITEM_PVP_MEDAL_GOLD),
            MedalSilver: PlayerState.ItemCount(snap, Consts.ITEM_PVP_MEDAL_SILVER),
            MedalCopper: PlayerState.ItemCount(snap, Consts.ITEM_PVP_MEDAL_COPPER),
            Avatar: avatar);
    }

    private static byte[] BuildBotDefenceData(BotProfile bot)
    {
        var synthetic = new OrderedMap
        {
            ["chars"] = new OrderedMap(),
            ["vehicles"] = "",
        };
        var chars = synthetic.Map("chars");
        var allUnits = bot.Units.Prepend(bot.Commander).Distinct().ToArray();
        foreach (var cid in allUnits)
            chars[PlayerState.Key(cid)] = new List<object?> { 0L, bot.Level, 1L, 0L, 0L, 1L, new List<object?> { 1L, 1L, 1L }, 1L, 0L };

        // 构造合法的 PvpTeamData（使用官方 PvpDefendCellList = [245, 270, 295, 246, 271, 296, 247]）
        var cells = new long[] { 245, 270, 295, 246, 271, 296, 247 };
        var unitCells = bot.Units.Select((_, idx) => cells[Math.Min(idx + 1, cells.Length - 1)]).ToArray();
        var teamData = Wire.Cat(
            Wire.Vi(1, (ulong)cells[0]),
            bot.Units.Length > 0 ? Wire.Ld(2, Wire.Pack(bot.Units.Select(x => (ulong)x))) : [],
            unitCells.Length > 0 ? Wire.Ld(3, Wire.Pack(unitCells.Select(x => (ulong)x))) : []);

        return Messages.BuildPvpDefenceData(synthetic, bot.Commander, bot.Units, [911L], teamData);
    }

    private static List<Messages.PvpActorInfo> BuildRivals(IReadOnlyList<Messages.PvpActorInfo> ladder, long selfId, long myScore)
    {
        var candidates = ladder.Where(e => e.ActorId != selfId)
            .OrderBy(e => Math.Abs(e.Score - myScore))
            .ThenBy(e => e.ActorId)
            .ToList();
        return candidates.Take(3).ToList();
    }

    private static Messages.PvpActorInfo? ResolveRival(
        OrderedMap? root,
        IReadOnlyList<Messages.PvpActorInfo> ladder,
        long selfId,
        long myScore,
        long rivalId)
    {
        if (rivalId == selfId) return null;
        var found = ladder.FirstOrDefault(e => e.ActorId == rivalId);
        if (found is not null) return found;
        var rivals = BuildRivals(ladder, selfId, myScore);
        return rivals.FirstOrDefault(e => e.ActorId == rivalId);
    }

    private static long ComputeRank(IReadOnlyList<Messages.PvpActorInfo> ladder, long selfId, long score)
    {
        var rank = 1L;
        foreach (var e in ladder)
        {
            if (e.ActorId == selfId) continue;
            if (e.Score > score || (e.Score == score && e.ActorId < selfId))
                rank++;
        }
        return rank;
    }

    private static int ComputeEloDelta(long selfScore, long rivalScore, bool isWin)
    {
        var expected = 1.0 / (1.0 + Math.Pow(10.0, (rivalScore - selfScore) / (double)Consts.PVP_SCORE_L));
        var actual = isWin ? 1.0 : 0.0;
        var raw = (int)Math.Round(Consts.PVP_SCORE_K * (actual - expected));
        if (isWin) return Math.Max(10, raw);
        // 保护分以下减半扣分（PvpProtectScore = 1500）
        var loss = Math.Min(-5, raw);
        return selfScore < Consts.PVP_PROTECT_SCORE ? Math.Max(-10, loss / 2) : loss;
    }

    private static long ComputeSelfPower(OrderedMap data)
    {
        var lv = Math.Max(1L, data.Map("props").Int(PlayerState.Key(Consts.P_LEVEL), 1L));
        var chars = data.Map("chars").Count;
        return 5000L + lv * 450L + chars * 1200L;
    }

    private static long ResolveActorId(OrderedMap data)
    {
        var aid = data.Map("props").Int(PlayerState.Key(Consts.P_ACCOUNTID), AccountService.PrimaryActorId);
        return aid > 0 ? aid : AccountService.PrimaryActorId;
    }

    private static void PruneRecords(List<object?> records, long nowSec)
    {
        for (var i = records.Count - 1; i >= 0; i--)
        {
            if (records[i] is not OrderedMap m || (m.Int("time") > 0 && nowSec - m.Int("time") > RecordExpireSeconds))
                records.RemoveAt(i);
        }
        while (records.Count > MaxRecords)
            records.RemoveAt(records.Count - 1);
    }

    private static Messages.SetPvpTeamReq ParseTeamRec(OrderedMap rec)
    {
        var commander = rec.Int("commander");
        var unitsRaw = rec.Get("unitIds") ?? rec.Get("units");
        var units = unitsRaw is List<object?> ul ? ul.Select(J.Int).ToArray() : [];
        var skillsRaw = rec.Get("playerSkills") ?? rec.Get("skills");
        var skills = skillsRaw is List<object?> sl ? sl.Select(J.Int).ToArray() : [];
        var hex = rec.Str("teamDataHex");
        var raw = hex.Length > 0 ? Convert.FromHexString(hex) : [];
        return new(commander, units, skills, raw);
    }
}
