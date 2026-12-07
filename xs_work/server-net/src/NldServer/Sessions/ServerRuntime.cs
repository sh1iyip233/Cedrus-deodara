using System.Collections.Concurrent;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Random;

namespace NldServer.Sessions;

public sealed class ServerRuntime
{
    private int connectionSequence = -1;
    internal int NextConnection() => Interlocked.Increment(ref connectionSequence);
    private readonly ConcurrentDictionary<long, PlayerContext> _contexts = new();
    private readonly object _ctxGate = new();

    public Options Options { get; }
    public IClock Clock { get; }
    public Log Log { get; }
    public PlayerContext DefaultContext { get; }

    public PlayerState State => DefaultContext.State;
    public MailStore Mail => DefaultContext.Mail;
    public GachaEngine Gacha { get; }
    public HotConfig Hot { get; }
    public CultivationConfig Cultivation { get; private set; }
    public CultivationService CultivationService { get; private set; }
    public ShopConfig ShopConfig { get; private set; }
    public ActivityConfig ActivityConfig { get; private set; }
    public PythonRandom ShopRandom { get; }
    public PythonRandom StageRandom { get; }
    public ShopService Shop => DefaultContext.Shop;
    public BillingService Billing => DefaultContext.Billing;
    public ActivityService Activities => DefaultContext.Activities;
    public ReplayFrames Replay { get; }
    public byte[] InitialSbox { get; }
    public FramePatcher Patcher { get; }
    public LevelSettler Settler { get; }
    /// <summary>任务/战令/名片/功能锁协议层（<c>mid=40/136/91/93/142/146/179/181/184/195/197</c>）。</summary>
    public TaskProtocol Tasks => DefaultContext.Tasks;
    /// <summary>营地资源派遣协议层（<c>mid=164/165/166/167/172/173</c>）。</summary>
    public DispatchService Dispatch => DefaultContext.Dispatch;
    /// <summary>体力自然恢复服务（<c>logic[4]</c> / <c>item 4</c>）。</summary>
    public EnergyService Energy => DefaultContext.Energy;
    /// <summary>玩家资料编辑、头像解锁、云存储与红点清理服务（<c>mid=60/65/175/185/187/191/192</c>）。</summary>
    public PlayerProfileService Profile => DefaultContext.Profile;
    /// <summary>载具科技树研发与涂装购买/装配服务（<c>mid=25/68/69/70</c>）。</summary>
    public VehicleService Vehicles => DefaultContext.Vehicles;

    public long PrimaryActorId { get; }
    public string PrimaryAccountKey { get; }
    public AccountService Accounts { get; }
    public SessionRegistry Sessions { get; }
    /// <summary>好友、黑名单、免打扰与友情点服务（<c>mid=199..220</c>）。</summary>
    public FriendService Friends { get; }
    /// <summary>专辑/音乐盒/图鉴收集/礼包码/实名认证/GM 指令等综合服务。</summary>
    public MiscService Misc { get; }
    /// <summary>PVP 竞技场服务（<c>mid=47/48/49/50/51/52/53/54/90/178</c>）。</summary>
    public PvpService Pvp { get; }
    /// <summary>军团核心、雇佣兵与军团战沙盘服务（<c>mid=72..139</c>）。</summary>
    public LegionService Legions { get; }
    /// <summary>军团 PVE 棋盘推演服务（<c>mid=161..163, 170, 171</c>）。</summary>
    public LegionPveService LegionPve { get; }
    public DayChangeCoordinator DayChange { get; }
    public HotUpdateService HotUpdate { get; }
    public bool HasEnhancedAuth => Accounts.Config.IsLoadedFromFile || HotUpdate.CurrentConfig.IsLoadedFromFile;

    public ServerRuntime(Options options, IClock clock, Log log)
    {
        Options = options; Clock = clock; Log = log;
        var primaryState = PlayerState.Load(options.DataDir);
        Hot = new(options.DataDir, ReplayFrames.ParseRanges(options.BattleMids));
        Cultivation = CultivationConfig.Load(options.DataDir);
        ShopConfig = ShopConfig.Load(options.DataDir);
        ActivityConfig = ActivityConfig.Load(options.DataDir);
        ShopRandom = new PythonRandom(options.RngSeed);
        StageRandom = new PythonRandom(options.RngSeed);
        Gacha = GachaEngine.Load(options.DataDir, new PythonRandom(options.RngSeed), clock, Hot, Cultivation);
        var primaryMail = new MailStore(options.DataDir, clock, Cultivation);
        CultivationService = new(Cultivation, clock, ShopConfig, primaryMail);
        var bpSeason = BattlePassService.ResolveTargetSeason(options);
        Replay = new(options); Replay.Initialize(primaryState, options, log);

        var primarySnap = primaryState.Snapshot();
        var primaryId = primarySnap.Map("props").Int(PlayerState.Key(Consts.P_ACCOUNTID), AccountService.PrimaryActorId);
        PrimaryActorId = primaryId > 0 ? primaryId : AccountService.PrimaryActorId;
        var primaryKey = J.Str(primarySnap.Map("sprops").Get("0"));
        PrimaryAccountKey = primaryKey.Length > 0 ? primaryKey : AccountService.PrimaryAccountKey;

        DefaultContext = new PlayerContext(
            PrimaryActorId,
            PrimaryAccountKey,
            isPrimary: true,
            primaryState,
            primaryMail,
            ShopConfig,
            ActivityConfig,
            Cultivation,
            clock,
            ShopRandom,
            bpSeason);
        _contexts[PrimaryActorId] = DefaultContext;

        var authCfg = AuthConfig.Load(options.DataDir);
        Accounts = new AccountService(options.DataDir, clock, authCfg);
        Sessions = new SessionRegistry();
        Friends = new FriendService(
            PrimaryActorId,
            Accounts,
            clock,
            id => Sessions.FindOnlineByActor(id) is not null,
            id => FindContextByActorId(id)?.State ?? throw new InvalidOperationException($"Unknown actor {id}"));
        DefaultContext.SetExternalCardResolver(Friends.ResolveExternalCard);
        Misc = new MiscService(options.DataDir, clock);
        Pvp = new PvpService(
            PrimaryActorId,
            Accounts,
            clock,
            id => FindContextByActorId(id)?.State,
            () => Replay.PvpBody);
        Legions = new LegionService(
            options.DataDir,
            clock,
            id => Sessions.FindOnlineByActor(id) is not null,
            id => FindContextByActorId(id)?.State,
            id => FindContextByActorId(id)?.Mail);
        LegionPve = new LegionPveService(clock);
        DayChange = new DayChangeCoordinator(this);
        HotUpdate = new HotUpdateService(this, HotUpdateConfig.Load(options.DataDir, options.CaptureDir));

        InitialSbox = ((List<object?>)PyJson.ReadFile(Path.Combine(options.CaptureDir, "sbox_init.json"))!)
            .Select(v => checked((byte)J.Int(v))).ToArray();
        Patcher = new(this); Settler = new(this);
        log.Write($"=== srv26 start variant={options.Variant} frames={Replay.State.Length} node0={options.Node0} ===");
    }

    public PlayerContext? FindContextByActorId(long actorId)
    {
        if (actorId == PrimaryActorId) return DefaultContext;
        if (_contexts.TryGetValue(actorId, out var existing)) return existing;
        var acc = Accounts.FindByActorId(actorId);
        return acc is not null ? GetOrCreateContext(acc) : null;
    }

    public PlayerContext GetOrCreateContext(AccountService.AccountRecord account)
    {
        if (account.ActorId == PrimaryActorId) return DefaultContext;
        if (_contexts.TryGetValue(account.ActorId, out var cached)) return cached;

        lock (_ctxGate)
        {
            if (_contexts.TryGetValue(account.ActorId, out cached)) return cached;
            var accountDir = Path.GetFullPath(Path.Combine(Options.DataDir, "accounts", PlayerState.Key(account.ActorId)));
            Directory.CreateDirectory(accountDir);
            var state = PlayerState.LoadFromFile(Path.Combine(accountDir, "savestate.json"));
            StateAccess.Run(() => Replay.SeedAccountUnderLock(state, account, Options, Log));
            var mail = new MailStore(accountDir, Clock, Cultivation);
            var bpSeason = BattlePassService.ResolveTargetSeason(Options);
            var ctx = new PlayerContext(
                account.ActorId,
                account.AccountKey,
                isPrimary: false,
                state,
                mail,
                ShopConfig,
                ActivityConfig,
                Cultivation,
                Clock,
                ShopRandom,
                bpSeason,
                Friends.ResolveExternalCard);
            _contexts[account.ActorId] = ctx;
            return ctx;
        }
    }

    internal void ReloadDomainConfigs(bool cultivationChanged, bool shopChanged, bool actChanged)
    {
        if (cultivationChanged) Cultivation = CultivationConfig.Load(Options.DataDir);
        if (shopChanged) ShopConfig = ShopConfig.Load(Options.DataDir);
        if (actChanged) ActivityConfig = ActivityConfig.Load(Options.DataDir);
        CultivationService = new(Cultivation, Clock, ShopConfig, DefaultContext.Mail);
        foreach (var ctx in _contexts.Values)
            ctx.RefreshConfigs(ShopConfig, ActivityConfig, Cultivation);
    }
}
