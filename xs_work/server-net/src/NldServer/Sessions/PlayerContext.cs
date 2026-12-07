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

    public ShopService Shop { get; private set; }
    public BillingService Billing { get; private set; }
    public ActivityService Activities { get; private set; }
    public DispatchService Dispatch { get; private set; }
    public EnergyService Energy { get; private set; }
    public TaskProtocol Tasks { get; private set; }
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

        Shop = new ShopService(state, shopConfig, cultivation, mail, clock, shopRandom);
        Billing = new BillingService(state, Shop, shopConfig, cultivation, clock, bpSeason, mail);
        Activities = new ActivityService(state, activityConfig, shopConfig, cultivation, mail, clock, bpSeason);
        Dispatch = new DispatchService(state, shopConfig, cultivation, mail, clock, shopRandom, bpSeason);
        Energy = new EnergyService(state, shopConfig, clock);
        Profile = new PlayerProfileService(state, clock);
        Tasks = new TaskProtocol(state, mail, clock, bpSeason, cultivation, externalCardResolver);
        Vehicles = new VehicleService(state, mail, clock, bpSeason);
        PlayerSkills = new PlayerSkillService(state, mail, clock, bpSeason);
    }

    internal void SetExternalCardResolver(Func<long, Messages.PlayerCardInfo?>? resolver)
    {
        lock (_serviceGate)
        {
            _externalCardResolver = resolver;
            Tasks.ExternalCardResolver = resolver;
        }
    }

    /// <summary>热重载配置文件后刷新该账号挂载的无状态业务服务配置引用。</summary>
    public void RefreshConfigs(ShopConfig shopConfig, ActivityConfig activityConfig, CultivationConfig cultivation)
    {
        lock (_serviceGate)
        {
            MailStore mail = Mail;
            Shop = new ShopService(State, shopConfig, cultivation, mail, _clock, _shopRandom);
            Billing = new BillingService(State, Shop, shopConfig, cultivation, _clock, _bpSeason, mail);
            Activities = new ActivityService(State, activityConfig, shopConfig, cultivation, mail, _clock, _bpSeason);
            Dispatch = new DispatchService(State, shopConfig, cultivation, mail, _clock, _shopRandom, _bpSeason);
            Energy = new EnergyService(State, shopConfig, _clock);
            Tasks = new TaskProtocol(State, mail, _clock, _bpSeason, cultivation, _externalCardResolver);
        }
    }
}
