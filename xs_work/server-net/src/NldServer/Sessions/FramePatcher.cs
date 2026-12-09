using System.Buffers.Binary;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Sessions;

public sealed class FramePatcher(ServerRuntime runtime)
{
    public static byte[] Frame(int mid, byte[] body)
    { var raw = new byte[body.Length+2]; BinaryPrimitives.WriteUInt16LittleEndian(raw,checked((ushort)mid)); body.CopyTo(raw,2); return raw; }
    public static byte[] LevelEntry(long id,long passed=1,long[]? stars=null,long[]? units=null) => Wire.Ld(4,Wire.Cat(
        Wire.Vi(1,(ulong)id),Wire.Vi(2,passed!=0?1UL:0UL), stars is null ? Wire.Ld(3,[1,1,1]) : stars.Length>0?Wire.Ld(3,Wire.Pack(stars.Select(x=>(ulong)x))):[],
        units is null ? Wire.Ld(4,[1]) : units.Length>0?Wire.Ld(4,Wire.Pack(units.Select(x=>(ulong)x))):[]));
    public byte[] Mid18(long node,ulong f1=1,ulong f7=19,bool full=false)
    {
        var ids = full ? runtime.Replay.LevelIds.ToList() : new List<long>();
        if(full) foreach(var id in runtime.Replay.ExtraIds) if(!ids.Contains(id)) ids.Add(id);
        if(!full || node!=0&&!ids.Contains(node)) ids.Add(node);
        return Wire.Cat(new[]{Wire.Vi(1,f1)}.Concat(ids.Select(id=>LevelEntry(id))).Append(Wire.Vi(7,f7)));
    }
    public static byte[] PatchMid11(byte[] body,long account=17179171,long level=0,long avatar=0)
    {
        long[] ids=[1,3,4,5,6,7,8,9,11,13,16,20,21,22,23,24];
        long[] values=[account,0,1793967095,1793967478,0,1793967238,level!=0?level:1,0,0,avatar,1004,143,0,0,0,0];
        return Wire.Cat(Wire.Walk(body).Select(f=> f.Type==2&&f.Number==2 ? Wire.Ld(2,Wire.Pack(ids.Select(x=>(ulong)x))) :
            f.Type==2&&f.Number==3 ? Wire.Ld(3,Wire.Pack(values.Select(x=>(ulong)x))) : body[f.Start..Math.Min(f.End,body.Length)]));
    }
    public static byte[] PatchMid16(byte[] body,long state)
    {
        var parts=new List<byte[]>();
        foreach(var f in Wire.Walk(body))
        {
            ulong? task=null;
            if(f.Number==2&&f.Type==2) foreach(var inner in Wire.Walk(f.Bytes))
            { if(inner.Type is not (0 or 2)) break; if(inner.Number==1&&inner.Type==0) task=inner.NumberValue; }
            parts.Add(task is not null ? Wire.Ld(2,Wire.Cat(Wire.Vi(1,task.Value),Wire.Vi(2,(ulong)state))) : body[f.Start..Math.Min(f.End,body.Length)]);
        }
        return Wire.Cat(parts);
    }
    public byte[][] Patch(byte[][] frames,long node) =>
        Patch(runtime.DefaultContext,frames,node,loginKey:null,serverId:0,isEnhanced:false);

    public byte[][] Patch(PlayerContext ctx,byte[][] frames,long node,string? loginKey=null,uint serverId=0,bool isEnhanced=false)
    {
        var preloadedFriendReal=runtime.Friends.PreloadReferencedRealStatesForContext(ctx.State);
        // 在获取 StateAccess.Gate 之前预取军团登录同步帧，彻底避免 StateAccess.Gate <-> LegionService._gate AB-BA 死锁。
        var legionEnabled=runtime.Options.Save!=0&&runtime.Legions.HasStateForActor(ctx.ActorId);
        byte[]? prebuiltLegion88=legionEnabled?runtime.Legions.BuildLoginActorLegion(ctx.ActorId):null;
        byte[]? prebuiltLegion82=legionEnabled?runtime.Legions.BuildLoginLegionBase(ctx.ActorId):null;
        byte[]? prebuiltLegion127=legionEnabled?runtime.Legions.BuildLoginMercenaryActor(ctx.ActorId):null;
        return StateAccess.Run(() =>
        {
        var result=new List<byte[]>(); var hit=false; var o=runtime.Options; var data=ctx.State.Data; var log=runtime.Log;
        // 登录前先做赛季同步（若切赛季则补发旧赛季未领奖励邮件并清零进度）、跨日/跨周重置并补发未领奖励；
        // oracle 存档（!IsActive && TutorialReward == 0）必须完全跳过以保持逐字节等价。
        var bpSeason=BattlePassService.ResolveTargetSeason(o);
        var bpSync=o.Save!=0&&(TaskService.IsActive(data)||o.TutorialReward!=0)&&BattlePassService.EnsureSeasonSynced(data,ctx.Mail,runtime.Clock.UnixSeconds,bpSeason);
        var taskReset=o.Save!=0&&TaskService.PrepareLogin(data,ctx.Mail,runtime.Clock.UtcNow,runtime.Clock.UnixSeconds,bpSeason);
        var shopActivate=o.Save!=0&&o.TutorialReward!=0&&runtime.ShopConfig.IsLoaded&&!ShopState.IsActive(data);
        if(shopActivate) ShopService.Activate(data,runtime.ShopConfig,runtime.Clock.UtcNow);
        var shopReset=o.Save!=0&&ShopService.PrepareLogin(data,runtime.ShopConfig,ctx.Mail,runtime.ShopRandom,runtime.Clock.UtcNow,runtime.Clock.UnixSeconds);
        var actSync=o.Save!=0&&(TaskService.IsActive(data)||o.TutorialReward!=0)&&ctx.Activities.PrepareLogin(data,runtime.Clock.UtcNow,runtime.Clock.UnixSeconds,bpSeason);
        var dispatchExpired=o.Save!=0&&DispatchState.IsActive(data)&&DispatchService.PromoteExpired(data,runtime.Clock.UnixSeconds);
        var stageReset=o.Save!=0&&o.TutorialReward!=0&&StageState.EnsurePeriodSynced(data,runtime.Clock.UtcNow);
        var friendEnabled=o.Save!=0&&(o.TutorialReward!=0||isEnhanced||FriendState.IsActive(data));
        var friendReset=o.Save!=0&&FriendState.IsActive(data)&&FriendState.EnsureDaySynced(data,runtime.Clock.UtcNow);
        var pvpReset=o.Save!=0&&PvpState.IsActive(data)&&PvpState.EnsureDaySynced(data,runtime.Clock.UtcNow);
        var energyEnabled=EnergyService.IsEnabled(o,data);
        var signSync=energyEnabled&&DailySignService.PrepareLogin(data,runtime.Clock.UtcNow);
        var energySettled=energyEnabled&&EnergyService.Settle(data,runtime.Clock.UnixSeconds,ctx.Energy.IntervalSeconds).Changed;
        var fixSync=false;
        if(isEnhanced&&o.Save!=0)
        {
            var fixVer=(long)runtime.HotUpdate.CurrentConfig.FixVersion;
            var fixKey=PlayerState.Key(Consts.LOGIC_FIX_VERSION);
            if(data.Map("logic").Int(fixKey)!=fixVer)
            {
                data.Map("logic")[fixKey]=fixVer;
                fixSync=true;
            }
        }
        var playerSkillEnabled=o.Save!=0&&(o.TutorialReward!=0||PlayerSkillState.IsActive(data)||isEnhanced);
        var skillSync=playerSkillEnabled&&PlayerSkillService.SyncUnlockedByActorLevel(data).Count>0;
        var nickTimeHealed=false;
        if(o.Save!=0&&o.TutorialReward!=0)
        {
            var p=data.Map("props");
            var sp=data.Map("sprops");
            var defaultNick=$"nld{ctx.ActorId}";
            var curNick=sp.Str(PlayerState.Key(Consts.PROP_NICKNAME));
            var setNickKey=PlayerState.Key(Consts.PROP_SET_NICK_TIME);
            if((curNick.Length==0||curNick==defaultNick)&&p.Int(setNickKey)>0)
            {
                p[setNickKey]=0L;
                nickTimeHealed=true;
            }
        }
        if(taskReset||shopActivate||shopReset||bpSync||actSync||dispatchExpired||stageReset||friendReset||pvpReset||signSync||energySettled||fixSync||skillSync||nickTimeHealed) ctx.State.SaveUnderLock();
        var seen185=false; var seen187=false; var seen192=false;
        var seen31=false; var seen33=false; var seen36=false; var seen44=false; var seen152=false;
        var seen88=false; var seen82=false; var seen127=false; var seen171=false;
        var seen200Friend=false; var seen200Apply=false; var seen200Inbox=false; var seen200Blacklist=false; var seen217=false;
        var framesHas187=frames.Any(f=>ReplayFrames.Mid(f)==187);
        var storageEnabled=o.Save!=0&&PlayerProfileState.HasStorage(data);
        var musicBoxEnabled=o.Save!=0&&MiscService.HasMusicBox(data);
        var legionPveEnabled=o.Save!=0&&LegionPveService.IsActive(data);
        var dynamicMailLogin=o.Save!=0&&o.MailMode!=0&&(o.TutorialReward!=0||TaskService.IsActive(data)||isEnhanced);
        var loginMail=dynamicMailLogin?ctx.Mail.BuildLoginMailFramesUnderLock():default;
        void AppendMissingLoginFrames(bool isFinalPass=false)
        {
            if(dynamicMailLogin&&!seen31)
            {
                result.Add(Frame(31,loginMail.Mid31));
                seen31=true;
                log.Write($"  [mail] inserted mid=31 unread={loginMail.Unread} total={loginMail.Total} len={loginMail.Mid31.Length}");
            }
            if(energyEnabled&&!seen185)
            {
                var body185=PlayerProfileService.BuildLoginAvatarFrame(data,runtime.Clock.UnixSeconds);
                result.Add(Frame(185,body185));
                seen185=true;
                log.Write($"  [profile] inserted mid=185 len={body185.Length}");
            }
            if(energyEnabled&&!seen187&&(!framesHas187||isFinalPass))
            {
                var body187=PlayerProfileService.BuildLoginUnlockHeadListFrame(runtime.Clock.UnixSeconds);
                result.Add(Frame(187,body187));
                seen187=true;
                log.Write($"  [profile] inserted mid=187 len={body187.Length}");
            }
            if(storageEnabled&&!seen192)
            {
                var body192=Messages.BuildMid192(PlayerProfileState.StorageMap(data,false)!);
                result.Add(Frame(192,body192));
                seen192=true;
                log.Write($"  [profile] inserted mid=192 entries={PlayerProfileState.StorageMap(data,false)!.Count} len={body192.Length}");
            }
            if(playerSkillEnabled&&!seen44)
            {
                var body44=PlayerSkillService.BuildLoginMid44(data);
                result.Add(Frame(44,body44));
                seen44=true;
                log.Write($"  [skill] inserted mid=44 skills={PlayerSkillState.GetEffectiveLevels(data).Count} len={body44.Length}");
            }
            if(musicBoxEnabled&&!seen152)
            {
                var body152=MiscService.BuildLoginMid152(data);
                result.Add(Frame(152,body152));
                seen152=true;
                log.Write($"  [musicbox] inserted mid=152 count={MiscService.GetMusicBoxIds(data).Count} len={body152.Length}");
            }
            if(legionEnabled)
            {
                var insertedLegion=false;
                if(!seen88&&prebuiltLegion88 is not null)
                {
                    result.Add(Frame(88,prebuiltLegion88));
                    seen88=true;
                    insertedLegion=true;
                }
                if(!seen82&&prebuiltLegion82 is not null)
                {
                    result.Add(Frame(82,prebuiltLegion82));
                    seen82=true;
                    insertedLegion=true;
                }
                if(!seen127&&prebuiltLegion127 is not null)
                {
                    result.Add(Frame(127,prebuiltLegion127));
                    seen127=true;
                    insertedLegion=true;
                }
                if(insertedLegion) log.Write($"  [legion] inserted login legion sync actor={ctx.ActorId}");
            }
            if(legionPveEnabled&&!seen171)
            {
                var body171=LegionPveService.BuildMid171(data);
                result.Add(Frame(171,body171));
                seen171=true;
                log.Write($"  [legion-pve] inserted mid=171 len={body171.Length}");
            }
        }
        foreach(var frame in frames)
        {
            var mid=ReplayFrames.Mid(frame); var body=frame[2..]; byte[] next;
            if(mid==9) AppendMissingLoginFrames();
            if(mid==31&&dynamicMailLogin)
            {
                seen31=true;
                next=loginMail.Mid31;
                log.Write($"  [mail] mid=31 unread={loginMail.Unread} total={loginMail.Total} len={next.Length}");
            }
            else if(mid==33&&dynamicMailLogin)
            {
                seen33=true;
                next=loginMail.Mid33;
                log.Write($"  [mail] mid=33 mails={loginMail.Total} unread={loginMail.Unread} len={next.Length}");
            }
            else if(mid==18&&o.Save!=0)
            {
                // 星级收集奖励状态（f8 + f5 groups）与每日/周次数（f7/f9/f6）只在 --tutorial-reward 开启时下发；关闭时保持 oracle 字节等价。
                var starRewards=o.TutorialReward!=0;
                var chapterCounts=starRewards?StageState.GetChapterCounts(data).Select(c=>(c.ChapterId,c.DayCount,c.WeeklyEnergyCount)).ToArray():null;
                next=Messages.BuildMid18(data.Map("levels"),1,data.Int("lastEnterId"),data.Int("lastEnterId")!=0?runtime.Clock.UnixSeconds:0,
                    collectState:starRewards?id=>LevelStarRewardService.CollectState(data,id):null,
                    groups:starRewards?LevelStarRewardService.ClaimedGroups(data):null,
                    dayPassCount:starRewards?id=>StageState.LevelDayCount(data,id):null,
                    sweepDayPassCount:starRewards?id=>StageState.LevelSweepDayCount(data,id):null,
                    chapterCounts:chapterCounts is { Length: >0 }?chapterCounts:null); hit=true;
                log.Write($"  [save] mid=18 levels={data.Map("levels").Count} len={next.Length}");
            }
            else if(mid==18)
            { var p=Messages.ParsePairs(body); next=Mid18(node,Messages.Number(p,1,1),Messages.Number(p,7,19),o.Unlock!=0); hit=true; log.Write($"  [patch] mid=18 unlock={o.Unlock} levels={runtime.Replay.LevelIds.Length} len={next.Length}"); }
            else if(mid==13&&o.Save!=0)
            { var vehicles=PlayerState.AllVehiclesRaw(data); next=Messages.BuildMid13(data.Map("chars"),vehicles,1); log.Write($"  [save] mid=13 chars={data.Map("chars").Count} vehicles={vehicles.Count} len={next.Length}"); }
            else if(mid==21&&o.Save!=0&&o.RaffleMode!=0)
            { next=runtime.Gacha.BuildMid21UnderLock(ctx.State); log.Write($"  [save] mid=21 pools={PyFormat.List(Wire.Unpack(Wire.Walk(next).First(f=>f.Number==3).Bytes))} counts={CountsLog(next)} len={next.Length}"); }
            // NOTE: Patch() 整体已经跑在 StateAccess.Run(...) 里，持有 StateAccess.Gate。
            // 这里**不能**再调用 StateAccess.Run —— SemaphoreSlim(1,1) 不可重入，
            // 嵌套获取会自死锁，导致登录帧推到 mid=21 之后彻底停住（mid=26 恰好排在
            // mid=21 与 mid=15 之间，实测每次都在这一帧卡死）。直接读 data 即可。
            else if(mid==26&&o.Save!=0)
            {
                // 官服教程的出战单位**按关卡 id 绑定**（见 Proto/TutorialTeam.cs 的实测映射）：
                // 0-1 空编队、0-2 单兵、0-3 单兵、0-4 双兵、0-5 满编 + 载具(300008)。
                // 早先按 logic[25] 选阶段是错的：教程完成后进度恒为 999，
                // 每一关都会拿到满编 + 载具，与官服不符。
                var teams=Teams.Load(data);
                if(teams.Count==0) teams=Teams.Load(ParseReplayTeams(o.NoPatch18));
                var lbTeams=Teams.LoadLegion(data);
                var current=data.Int("lastEnterId");
                var units=o.TutorialTeam!=0?TutorialTeam.ForLevel(current):null;
                if(teams.Count>0&&units is not null)
                {
                    var skills=TutorialTeam.SkillsForLevel(current);
                    // 登录全量帧原样带 f1 isAll=1；沿用原 body 的 isAll 语义。
                    var hadIsAll=body.Length>=2&&body[0]==0x08&&body[1]==0x01;
                    next=TutorialTeam.BuildWithUnits(teams,units,skills,hadIsAll,lbTeams);
                    log.Write($"  [team] mid=26 level={current} units={PyFormat.List(units)} skills={(skills is null?"(回放)":PyFormat.List(skills))} lb={lbTeams.Count} len={next.Length}");
                }
                else if(teams.Count>0||lbTeams.Count>0) { next=Teams.BuildMid26(teams,true,lbTeams); log.Write($"  [team] mid=26 teams={teams.Count} lb={lbTeams.Count} len={next.Length}"); }
                else { next=body; log.Write("  [team] mid=26 no teams available, keep replay body"); }
            }
            else if(mid==51&&o.Save!=0)
            {
                next=PvpService.BuildLoginMid51(data,body);
                if(!ReferenceEquals(next,body)) log.Write($"  [pvp] mid=51 patched len={next.Length}");
            }
            else if(mid==11&&o.Save!=0)
            { next=Messages.BuildMid11(data.Map("props"),data.Map("sprops"),1); log.Write($"  [save] mid=11 lv={data.Map("props").Get("8",0L)} avatar={data.Map("props").Get("13",0L)}"); }
            else if(mid==12&&o.Save!=0)
            {
                // 勋章要带 f4 槽位，否则客户端认为勋章没装备上、展示墙空白。
                next=ctx.Tasks.BuildItems(data);
                log.Write($"  [save] mid=12 items={data.Map("items").Count} len={next.Length}");
            }
            // mid=147 里带的赛季/活动截止时间会随抓包日期固化。官服 40004 赛季的 EndTime 是
            // 1794171599（2026-11-09）；一旦本地时钟越过它，客户端就把活动当过期、整个战令页消失。
            // 这里把已过期的活动按「现在 + 30 天」续期。
            // 只在任务系统已启用或非 oracle 真实存档时改写：oracle 存档（!IsActive && TutorialReward==0）
            // 必须逐字节复现回放，而新存档首次登录即需续期使战令页立即可见。
            else if(mid==147&&o.Save!=0&&(TaskService.IsActive(data)||o.TutorialReward!=0))
            {
                next=ctx.Activities.BuildLoginMid147(data,body,runtime.Clock.UnixSeconds,bpSeason,log);
            }
            else if(mid==36&&isEnhanced&&loginKey is { Length: >0 })
            {
                seen36=true;
                next=Messages.BuildMid36LoginKey(loginKey,serverId);
                log.Write($"  [auth] mid=36 issued dynamic loginKey len={next.Length}");
            }
            else if(mid==15&&o.Save!=0)
            {
                if(o.Guide>0) { data.Map("logic")["25"]=(long)o.Guide; data["guide"]=(long)o.Guide; }
                next=Messages.BuildMid15(data.Map("logic"),1,runtime.Replay.LogicOrder.ToArray());
                log.Write($"  [save] mid=15 logic={data.Map("logic").Count} guide={PyFormat.Value(data.Map("logic").Get("25"))}");
            }
            else if(mid==11&&(o.ActorLevel!=0||o.Avatar!=0)) { next=PatchMid11(body,level:o.ActorLevel,avatar:o.Avatar); log.Write($"  [patch] mid=11 level={o.ActorLevel} avatar={o.Avatar}"); }
            // 存档开启且任务系统已启用时，用真实任务状态覆盖回放里的全量 mid=16。
            // oracle 存档没有任务键，这里保持原样回放，G3 字节向量因此不受影响。
            else if(mid==16&&o.Save!=0&&TaskService.IsActive(data))
            {
                next=TaskService.BuildFullMid16(data);
                log.Write($"  [save] mid=16 tasks={TaskState.StatusMap(data,false).Count} counts={TaskState.CountsMap(data,false).Count} len={next.Length}");
            }
            else if(mid==144&&o.Save!=0&&ShopState.IsActive(data)&&runtime.ShopConfig.IsLoaded)
            {
                var (effList,effDatas)=ShopService.GetEffectiveShopOrder(data,runtime.ShopConfig);
                next=ShopService.BuildGetShopListWire(data,runtime.ShopConfig);
                log.Write($"  [save] mid=144 shops={effList.Count} datas={effDatas.Count} len={next.Length}");
            }
            else if(mid==57&&o.Save!=0&&ShopState.IsActive(data))
            {
                var purchases=ShopState.AllIapPurchases(data);
                next=Messages.BuildMid57(ShopState.PurchaseUuid(data),purchases);
                log.Write($"  [save] mid=57 purchases={purchases.Count} len={next.Length}");
            }
            else if(mid==164&&o.Save!=0&&DispatchState.IsActive(data))
            {
                next=DispatchService.BuildFullMid164(data);
                log.Write($"  [save] mid=164 dispatch={DispatchState.TasksMap(data,false).Count} len={next.Length}");
            }
            else if(mid==185&&energyEnabled)
            {
                seen185=true;
                next=PlayerProfileService.BuildLoginAvatarFrame(data,runtime.Clock.UnixSeconds);
                log.Write($"  [profile] mid=185 unlocked={PlayerHeadData.GetUnlockedHeadIds(data,runtime.Clock.UnixSeconds).Count} len={next.Length}");
            }
            else if(mid==187&&energyEnabled)
            {
                seen187=true;
                next=PlayerProfileService.BuildLoginUnlockHeadListFrame(runtime.Clock.UnixSeconds);
                log.Write($"  [profile] mid=187 opened={PlayerHeadData.GetOpenedTimedHeadIds(runtime.Clock.UnixSeconds).Count} len={next.Length}");
            }
            else if(mid==192&&storageEnabled)
            {
                seen192=true;
                next=Messages.BuildMid192(PlayerProfileState.StorageMap(data,false)!);
                log.Write($"  [profile] mid=192 entries={PlayerProfileState.StorageMap(data,false)!.Count} len={next.Length}");
            }
            else if(mid==200&&friendEnabled)
            {
                var reqListType=(int)Messages.Number(Messages.ParsePairs(body),2,Consts.FRIEND_LIST_FRIEND);
                if(reqListType==Consts.FRIEND_LIST_FRIEND) seen200Friend=true;
                else if(reqListType==Consts.FRIEND_LIST_APPLY) seen200Apply=true;
                else if(reqListType==Consts.FRIEND_LIST_INBOX) seen200Inbox=true;
                else if(reqListType==Consts.FRIEND_LIST_BLACKLIST) seen200Blacklist=true;
                next=runtime.Friends.BuildFriendListBodyUnderLock(data,reqListType,preloadedFriendReal);
                log.Write($"  [friend] mid=200 type={reqListType} len={next.Length}");
            }
            else if(mid==217&&friendEnabled)
            {
                seen217=true;
                var dnd=FriendState.IsDnd(data);
                next=Messages.BuildMid217DoNotDisturbStatus(0,dnd);
                log.Write($"  [friend] mid=217 dnd={dnd}");
            }
            else if(mid==44&&playerSkillEnabled)
            {
                seen44=true;
                next=PlayerSkillService.BuildLoginMid44(data);
                log.Write($"  [skill] mid=44 skills={PlayerSkillState.GetEffectiveLevels(data).Count} len={next.Length}");
            }
            else if(mid==152&&musicBoxEnabled)
            {
                seen152=true;
                next=MiscService.BuildLoginMid152(data);
                log.Write($"  [musicbox] mid=152 count={MiscService.GetMusicBoxIds(data).Count} len={next.Length}");
            }
            else if(mid==88&&legionEnabled&&prebuiltLegion88 is not null)
            {
                seen88=true;
                next=prebuiltLegion88;
                log.Write($"  [legion] mid=88 len={next.Length}");
            }
            else if(mid==82&&legionEnabled&&prebuiltLegion82 is not null)
            {
                seen82=true;
                next=prebuiltLegion82;
                log.Write($"  [legion] mid=82 len={next.Length}");
            }
            else if(mid==127&&legionEnabled&&prebuiltLegion127 is not null)
            {
                seen127=true;
                next=prebuiltLegion127;
                log.Write($"  [legion] mid=127 len={next.Length}");
            }
            else if(mid==171&&legionPveEnabled)
            {
                seen171=true;
                next=LegionPveService.BuildMid171(data);
                log.Write($"  [legion-pve] mid=171 len={next.Length}");
            }
            else if(mid==16&&o.TaskState>0) { next=PatchMid16(body,o.TaskState); log.Write($"  [patch] mid=16 tasks state={o.TaskState} len {body.Length} -> {next.Length}"); }
            else if(mid==15&&o.Guide>0)
            {
                var old=Convert.FromHexString("120408191002"); var replacement=Wire.Cat(Convert.FromHexString("1204081910"),Wire.Varint((ulong)o.Guide));
                var hitGuide=o.Guide<128&&body.AsSpan().IndexOf(old)>=0;
                var changed=new List<byte>(); var offset=0;
                if(hitGuide) while(offset<body.Length)
                {
                    var found=body.AsSpan(offset).IndexOf(old);
                    if(found<0){changed.AddRange(body[offset..]);break;}
                    changed.AddRange(body[offset..(offset+found)]);changed.AddRange(replacement);offset+=found+old.Length;
                }
                next=hitGuide?changed.ToArray():body;
                log.Write(hitGuide?$"  [patch] mid=15 guide 2 -> {o.Guide}":"  [patch] mid=15 guide pattern miss");
            }
            else next=body;
            result.Add(Frame(mid,next));
        }
        AppendMissingLoginFrames(isFinalPass:true);
        if(isEnhanced&&loginKey is { Length: >0 }&&!seen36)
        {
            result.Add(Frame(36,Messages.BuildMid36LoginKey(loginKey,serverId)));
            log.Write("  [auth] mid=36 inserted dynamic loginKey");
        }
        if(dynamicMailLogin&&!seen33)
        {
            result.Add(Frame(33,loginMail.Mid33));
            seen33=true;
            log.Write($"  [mail] inserted mid=33 mails={loginMail.Total} unread={loginMail.Unread} len={loginMail.Mid33.Length}");
        }
        if(friendEnabled)
        {
            void AddMissing200(ref bool seen, int listType)
            {
                if(seen) return;
                var body200=runtime.Friends.BuildFriendListBodyUnderLock(data,listType,preloadedFriendReal);
                result.Add(Frame(200,body200));
                seen=true;
                log.Write($"  [friend] inserted mid=200 type={listType} len={body200.Length}");
            }
            AddMissing200(ref seen200Friend, Consts.FRIEND_LIST_FRIEND);
            AddMissing200(ref seen200Apply, Consts.FRIEND_LIST_APPLY);
            AddMissing200(ref seen200Inbox, Consts.FRIEND_LIST_INBOX);
            AddMissing200(ref seen200Blacklist, Consts.FRIEND_LIST_BLACKLIST);
            if(!seen217)
            {
                var dnd=FriendState.IsDnd(data);
                result.Add(Frame(217,Messages.BuildMid217DoNotDisturbStatus(0,dnd)));
                log.Write($"  [friend] inserted mid=217 dnd={dnd}");
            }
        }
        if(!hit) { var body=Mid18(node,full:o.Unlock!=0); result.Insert(Math.Min(2,result.Count),Frame(18,body)); log.Write($"  [patch] mid=18 inserted unlock={o.Unlock} len={body.Length}"); }
        return result.ToArray();
        });
    }
    /// <summary>
    /// 登录全量 <c>mid=16</c>：<c>isAll=1</c> + 全部任务状态 + 全部计数 + 已领活跃宝箱。
    /// 静态回放里那一条是抓包当时的快照（173 条 status=1），登录时必须换成存档里的真实值，
    /// 否则「已完成未领」的任务在客户端面板上永远显示成进行中。
    /// </summary>
    private static string CountsLog(byte[] body) => "{"+string.Join(", ",Wire.Walk(body).Where(f=>f.Number==2&&f.Type==2).Select(f=>{var p=Messages.ParsePairs(f.Bytes); return $"{Messages.Number(p,1)}: {Messages.Number(p,6)}";}))+"}";
    /// <summary>
    /// 从官方回放帧里取出 mid=26 的编队，作为一个只含一条 index=0 队伍的 OrderedMap，
    /// 供 <see cref="Teams.Load(Json.OrderedMap)"/> 解析。存档没有 teams 键时用它兜底。
    /// </summary>
    private OrderedMap ParseReplayTeams(bool noPatch18)
    {
        var frames=noPatch18?runtime.Replay.All:runtime.Replay.State;
        var result=new OrderedMap();
        var teamFrame=frames.FirstOrDefault(f=>ReplayFrames.Mid(f)==26);
        if(teamFrame is null||teamFrame.Length<=2) return result;
        var teams=Teams.LoadFromMid26(teamFrame[2..]);
        if(teams.Count==0) return result;
        result["teams"]=new OrderedMap{["0"]=Teams.ToRecord(teams[0])};
        return result;
    }
}
