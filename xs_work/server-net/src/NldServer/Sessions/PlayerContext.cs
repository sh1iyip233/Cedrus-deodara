using NldServer.Domain;
using NldServer.Proto;
using NldServer.Random;

namespace NldServer.Sessions;

/// <summary>
/// 单个玩家账号的运行时上下文：封装隔离的 <see cref="PlayerState"/>、<see cref="MailStore"/>、
/// 战斗会话上下文（支持断线重连后继续结算）以及绑定到该存档的各业务服务实例。
/// <para>
/// 默认主账号（<c>17179171</c>）直接共享 <c>data-dir/savestate.json</c> 与 <c>data-dir/mails.json</c>；
/// 新增账号独立存储于 <c>data-dir/accounts/&lt;actorId&gt;/</c>，互不串档。
/// </para>
/// </summary>
public sealed class PlayerContext
{
    private readonly object _serviceGate = new();
    private readonly IClock _clock;
    private readonly PythonRandom _shopRandom;
    private readonly long _bpSeason;
    private Func<long, Messages.PlayerCardInfo?>? _externalCardResolver;

    public long ActorId { get; }
    public string AccountKey { get; }
    public bool IsPrimary { get; }
    public PlayerState State { get; }
    public MailStore Mail { get; }
    public BattleSessionContext Battle { get; } = new();

    private ShopService _shop;
    private BillingService _billing;
    private ActivityService _activities;
    private DispatchService _dispatch;
    private EnergyService _energy;
    private TaskProtocol _tasks;

    public ShopService Shop => Volatile.Read(ref _shop);
    public BillingService Billing => Volatile.Read(ref _billing);
    public ActivityService Activities => Volatile.Read(ref _activities);
    public DispatchService Dispatch => Volatile.Read(ref _dispatch);
    public EnergyService Energy => Volatile.Read(ref _energy);
    public TaskProtocol Tasks => Volatile.Read(ref _tasks);
    public PlayerProfileService Profile { get; }
    public VehicleService Vehicles { get; }
    public PlayerSkillService PlayerSkills { get; }

    public PlayerContext(
        long actorId,
        string accountKey,
        bool isPrimary,
        PlayerState state,
        MailStore mail,
        ShopConfig shopConfig,
        ActivityConfig activityConfig,
        CultivationConfig cultivation,
        IClock clock,
        PythonRandom shopRandom,
        long bpSeason,
        Func<long, Messages.PlayerCardInfo?>? externalCardResolver = null)
    {
        ActorId = actorId;
        AccountKey = accountKey;
        IsPrimary = isPrimary;
        State = state;
        Mail = mail;
        _clock = clock;
        _shopRandom = shopRandom;
        _bpSeason = bpSeason;
        _externalCardResolver = externalCardResolver;

        _shop = new ShopService(state, shopConfig, cultivation, mail, clock, shopRandom, bpSeason);
        _billing = new BillingService(state, _shop, shopConfig, cultivation, clock, bpSeason, mail);
        _activities = new ActivityService(state, activityConfig, shopConfig, cultivation, mail, clock, bpSeason);
        _dispatch = new DispatchService(state, shopConfig, cultivation, mail, clock, shopRandom, bpSeason);
        _energy = new EnergyService(state, shopConfig, clock);
        Profile = new PlayerProfileService(state, clock);
        _tasks = new TaskProtocol(state, mail, clock, bpSeason, cultivation, externalCardResolver);
        Vehicles = new VehicleService(state, mail, clock, bpSeason);
        PlayerSkills = new PlayerSkillService(state, mail, clock, bpSeason);
    }

    internal void SetExternalCardResolver(Func<long, Messages.PlayerCardInfo?>? resolver)
    {
        lock (_serviceGate)
        {
            _externalCardResolver = resolver;
            _tasks.ExternalCardResolver = resolver;
        }
    }

    /// <summary>热重载配置文件后刷新该账号挂载的无状态业务服务配置引用。</summary>
    public void RefreshConfigs(ShopConfig shopConfig, ActivityConfig activityConfig, CultivationConfig cultivation)
    {
        lock (_serviceGate)
        {
            MailStore mail = Mail;
            mail.RefreshConfig(cultivation);
            var shop = new ShopService(State, shopConfig, cultivation, mail, _clock, _shopRandom, _bpSeason);
            Volatile.Write(ref _shop, shop);
            Volatile.Write(ref _billing, new BillingService(State, shop, shopConfig, cultivation, _clock, _bpSeason, mail));
            Volatile.Write(ref _activities, new ActivityService(State, activityConfig, shopConfig, cultivation, mail, _clock, _bpSeason));
            Volatile.Write(ref _dispatch, new DispatchService(State, shopConfig, cultivation, mail, _clock, _shopRandom, _bpSeason));
            Volatile.Write(ref _energy, new EnergyService(State, shopConfig, _clock));
            Volatile.Write(ref _tasks, new TaskProtocol(State, mail, _clock, _bpSeason, cultivation, _externalCardResolver));
        }
    }
}
