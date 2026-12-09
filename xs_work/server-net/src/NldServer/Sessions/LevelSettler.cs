using System.Globalization;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;

namespace NldServer.Sessions;

public sealed class LevelSettler(ServerRuntime runtime)
{
    /// <summary>
    /// 构造 <c>G_Clt_BattleResult</c>（mid=120..220 盲发区间的 body）。
    /// <para>
    /// 结构以 <c>NLDPB.G_Clt_BattleResult</c> 为准：
    /// <c>f1=gUID(string)</c>、<c>f2=result(uint32)</c>、<c>f3=items(repeated G_Clt_ItemList)</c>。
    /// </para>
    /// <para>
    /// 客户端把 <c>items</c> 解成 <c>Gameplay.Level.BattleResult.itemList</c>，
    /// 扫荡结算页 <c>UI_PassGame_SweepController.Open(itemList, …)</c> 的第一个入参就是它。
    /// <c>items</c> 为空时该页拿不到任何奖励条目，会渲染成上一场遗留/未初始化的数值。
    /// 普通结算的奖励另有 mid=23/186 承载，保持不传 <paramref name="items"/>（既有字节不变）。
    /// </para>
    /// </summary>
    public static byte[] BattleResultBody(string guid,bool ok,byte[]? items=null) => items is null
        ? Wire.Cat(Wire.Ld(1,Utf8.Encode(guid)),Wire.Vi(2,ok?1UL:0UL))
        : Wire.Cat(Wire.Ld(1,Utf8.Encode(guid)),Wire.Vi(2,ok?1UL:0UL),Wire.Ld(3,items));

    /// <summary>
    /// 扫荡（mid=63）成功后的应答链。
    /// <para>
    /// 三点与该页面直接相关（证据见 <c>evidence/guide-audit/sweep-settlement.md</c>）：
    /// </para>
    /// <list type="number">
    /// <item>奖励必须真的下发：<c>mid=23 G_Clt_ItemList</c>（f2=关卡 id）→ <c>mid=12</c> 刷新。
    /// 只回 OpResult 时客户端手里没有任何奖励数据。</item>
    /// <item>扫荡结算页由 <c>G_Clt_BattleResult</c> 打开，且入参 ItemList 取自它的
    /// <c>items</c>；因此 BattleResult 必须带上同一份奖励，result=1。</item>
    /// <item>扫荡本身不改星级与通关记录，所以不下发 mid=18。</item>
    /// </list>
    /// </summary>
    private static bool TryConsumeStageStamina(OrderedMap data, long cost, bool taskActive, TaskTracker tracker, out long have)
    {
        if (cost > 0 && !ItemLedger.ConsumeItem(data, ActorLevelTable.ItemStamina, cost, track: taskActive, tracker: taskActive ? tracker : null))
        {
            have = PlayerState.ItemCount(data, ActorLevelTable.ItemStamina);
            return false;
        }
        have = PlayerState.ItemCount(data, ActorLevelTable.ItemStamina);
        return true;
    }

    private static GachaEngine.Message? BuildMid16IfTouched(OrderedMap data, TaskTracker tracker, bool fullSync = false) =>
        TaskService.BuildMid16Frame(data, tracker, fullSync) is { } body ? new(16, body) : null;

    public async Task SweepAsync(SessionWriter writer,long level,long count,PlayerContext? ctx=null)
    {
        var target=ctx??runtime.DefaultContext;
        var grant=StateAccess.Run(()=>
        {
            var data=target.State.Data;
            if(count<=0||(level!=0&&!ActorLevelTable.TryValidateSweep(level,count,out var sweepErr)))
            {
                var err=count<=0?Consts.OP_LEVEL_SWEEP_COUNT_ERROR:(ActorLevelTable.TryValidateSweep(level,count,out var se)?0:se);
                runtime.Log.Write($"  [sweep] rejected level={level} x{count}: rc={err}");
                return new List<GachaEngine.Message>{ new(10,Wire.Cat(Wire.Vi(1,63),Wire.Vi(2,(ulong)err))) };
            }
            var n=count;
            var periodChanged=runtime.Options.Save!=0&&level!=0&&StageState.EnsurePeriodSynced(data,runtime.Clock.UtcNow);
            if(runtime.Options.Save!=0&&level!=0&&StageData.TryGetLevel(level,out var sweepLv))
            {
                if(sweepLv.ChapterId>0&&StageData.TryGetChapter(sweepLv.ChapterId,out var sweepCh))
                {
                    if(!StageService.IsChapterOpenToday(sweepCh,runtime.Clock.UtcNow))
                    {
                        if(periodChanged) target.State.SaveUnderLock();
                        runtime.Log.Write($"  [sweep] rejected level={level} x{n}: chapter {sweepCh.Id} not open today");
                        return [new(10,Wire.Cat(Wire.Vi(1,63),Wire.Vi(2,(ulong)Consts.OP_LEVEL_WEEKLY_CHAPTER_NOT_OPEN)))];
                    }
                    if(sweepCh.MaxCount>0&&StageState.ChapterDayCount(data,sweepCh.Id)+n>sweepCh.MaxCount)
                    {
                        if(periodChanged) target.State.SaveUnderLock();
                        runtime.Log.Write($"  [sweep] rejected level={level} x{n}: chapter {sweepCh.Id} daily limit");
                        return [new(10,Wire.Cat(Wire.Vi(1,63),Wire.Vi(2,(ulong)Consts.OP_LEVEL_CHAPTER_COUNT_ERROR)))];
                    }
                }
                if(sweepLv.DailyLimit>0&&StageState.LevelDayCount(data,level)+n>sweepLv.DailyLimit)
                {
                    if(periodChanged) target.State.SaveUnderLock();
                    runtime.Log.Write($"  [sweep] rejected level={level} x{n}: level daily limit {sweepLv.DailyLimit}");
                    return [new(10,Wire.Cat(Wire.Vi(1,63),Wire.Vi(2,(ulong)Consts.OP_LEVEL_DAILY_COUNT_LIMIT)))];
                }
            }
            var costPerRun=level!=0?ActorLevelTable.GetLevelStaminaCost(level):0;
            long totalCost;
            StageService.StageDropPlan dropPlan;
            try
            {
                totalCost=checked(costPerRun*n);
                dropPlan=StageService.RollSweepRewards(data,level,n,runtime.Clock.UnixSeconds,runtime.StageRandom,includeActorExp:runtime.Options.TutorialReward!=0,activities:target.Activities);
            }
            catch(OverflowException)
            {
                runtime.Log.Write($"  [sweep] rejected level={level} x{n}: count overflow");
                return [new(10,Wire.Cat(Wire.Vi(1,63),Wire.Vi(2,(ulong)Consts.OP_LEVEL_SWEEP_COUNT_ERROR)))];
            }
            var sweepTracker=new TaskTracker();
            var taskActive=runtime.Options.Save!=0&&level!=0&&TaskService.IsActive(data);
            var energyActive=EnergyService.IsEnabled(runtime.Options,data);
            var energyTimerChanged=false;
            if(energyActive&&level!=0&&totalCost>0)
                energyTimerChanged|=EnergyService.Settle(data,runtime.Clock.UnixSeconds,target.Energy.IntervalSeconds).Changed;
            var bpSeason=BattlePassService.ResolveTargetSeason(runtime.Options);
            var fullSync=taskActive&&TaskService.EnsureSynced(data,target.Mail,runtime.Clock.UtcNow,runtime.Clock.UnixSeconds,sweepTracker,bpSeason,evaluate:false).FullSyncNeeded;
            if(runtime.Options.Save!=0&&level!=0&&!TryConsumeStageStamina(data,totalCost,taskActive,sweepTracker,out var haveBefore))
            {
                if(periodChanged) target.State.SaveUnderLock();
                runtime.Log.Write($"  [sweep] rejected level={level} x{n}: stamina have={haveBefore} need={totalCost}");
                return [new(10,Wire.Cat(Wire.Vi(1,63),Wire.Vi(2,(ulong)Consts.OP_LEVEL_ITEM_NOT_ENOUGH)))];
            }
            List<(long Id,long Count)>? granted=null; ActorExpGainResult? actorExp=null;
            List<(long Id,long Level)>? unlockedSkills=null;
            long actorExpTotal=0;
            var needMid18=false;
            if(runtime.Options.Save!=0&&level!=0)
            {
                var tracker=taskActive?sweepTracker:null;
                granted=[];
                foreach(var bucket in dropPlan.Buckets)
                {
                    for(var i=0;i<bucket.Ids.Length;i++)
                    {
                        var id=bucket.Ids[i]; var cnt=bucket.Counts[i];
                        if(cnt<=0) continue;
                        if(id==ActorLevelTable.ItemActorExp) { actorExpTotal=checked(actorExpTotal+cnt); continue; }
                        ItemLedger.AddItem(data,id,cnt,id==1?0:Consts.DEFAULT_ITEM_EXPIRY,track:taskActive,tracker:tracker);
                        granted.Add((id,cnt));
                    }
                }
                if(actorExpTotal>0) actorExp=PlayerState.AddActorExp(data,actorExpTotal,runtime.Clock.UnixSeconds+30*86400);
                if(actorExp is { ExpGained: >0 } epUnlock&&epUnlock.NewLevel>epUnlock.OldLevel&&(runtime.Options.TutorialReward!=0||PlayerSkillState.IsActive(data)))
                    unlockedSkills=PlayerSkillService.SyncUnlockedByActorLevel(data);
                if(energyActive)
                    energyTimerChanged|=EnergyService.SyncTimerAfterChange(data,runtime.Clock.UnixSeconds);
                StageState.RecordClear(data,level,n,isSweep:true,runtime.Clock.UtcNow);
                if(runtime.Options.TutorialReward!=0) target.Activities.RecordActivityProgressOnLevelClear(data,level,3,n);
                needMid18=StageData.TryGetLevel(level,out var clv)&&(clv.DailyLimit>0||(clv.ChapterId>0&&StageData.TryGetChapter(clv.ChapterId,out var cch)&&(cch.MaxCount>0||cch.EnergyMaxCount>0)));
                // 扫荡按次推进任务：EV=5/16 记 n 次，EV=4 记该关卡 n 次，EV=2 消耗精力与 EV=1 获得道具已入账；
                // 扫荡不改星级与首通记录，因此只走「已通关关卡」这一类计数。
                if(taskActive)
                {
                    sweepTracker.OnLevelCleared(data,level,n);
                    var sweepChType=StageData.TryGetChapterForLevel(level,out var sweepCh)?sweepCh.Type:TaskCfg.ChapterTypeOf(level);
                    sweepTracker.OnEnterLevelType(data,sweepChType,n);
                    TaskService.EvaluateAll(data,sweepTracker,bpSeason);
                }
                target.State.SaveUnderLock();
                var haveAfter=PlayerState.ItemCount(data,ActorLevelTable.ItemStamina);
                runtime.Log.Write($"  [save] sweep level {level} x{n}, drops={PyFormat.List(granted.Select(g=>g.Id).ToArray())} counts={PyFormat.List(granted.Select(g=>g.Count).ToArray())}, Energy=-{totalCost}->{haveAfter}{(actorExp is { ExpGained: >0 } a?$", actorExp=+{a.ExpGained} lv={a.OldLevel}->{a.NewLevel}({a.NewExp}) energy=+{a.RewardEnergy}":"")}");
            }
            // 客户端扫荡由 mid=10 OpResult(msgId=63, result=0) 派发 Event 282 打开 UI_PassGame_SweepController；
            // OnAfterShow 会直接把 GetItemBySource(LevelPassNormal=0) 传给 GetFilterRewardItemList，若 lists[0] 为空会 NRE；
            // 同时 SweepController.CalculatePlayerExpCount 会从 lists[0] 读取道具 1000 的数量并比对 mid=11 更新后的等级经验。
            var frames=new List<GachaEngine.Message>();
            foreach(var bucket in dropPlan.Buckets)
                frames.Add(new(23,TutorialReward.BuildItemList(bucket.Source==0?null:bucket.Source,level,bucket.Ids,bucket.Counts,bucket.Index)));
            if(actorExp is { ExpGained: >0 } ep) frames.Add(new(11,Messages.BuildMid11ActorProgress(ep.NewLevel,ep.NewExp)));
            if(unlockedSkills is { Count: >0 }) frames.Add(new(44,Messages.BuildMid44ActorPlayerSkill(clear:false,unlockedSkills)));
            if((granted is { Count: >0 })||(actorExp?.RewardEnergy??0)>0||totalCost>0) frames.Add(new(12,Messages.BuildMid12ForState(data)));
            if(energyTimerChanged) frames.Add(EnergyService.BuildTimerDeltaMessage(data.Map("logic").Int(PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME))));
            if(needMid18&&data.Map("levels").ContainsKey(PlayerState.Key(level)))
            {
                var chCounts=StageState.GetChapterCounts(data).Select(c=>(c.ChapterId,c.DayCount,c.WeeklyEnergyCount)).ToArray();
                frames.Add(new(18,Messages.BuildMid18Delta(
                    data.Map("levels"),[level],
                    id=>LevelStarRewardService.CollectState(data,id),[],
                    id=>StageState.LevelDayCount(data,id),
                    id=>StageState.LevelSweepDayCount(data,id),
                    chCounts.Length>0?chCounts:null)));
            }
            if(BuildMid16IfTouched(data,sweepTracker,fullSync) is { } m16)
            {
                frames.Add(m16);
                runtime.Log.Write($"  [sweep] -> mid=16 tasks={sweepTracker.TouchedTasks.Count} counts={sweepTracker.TouchedCounts.Count}");
            }
            frames.Add(new(10,Wire.Vi(1,63)));
            runtime.Log.Write($"  [sweep] settled level={level} x{n} buckets={dropPlan.Buckets.Count}{(actorExpTotal>0?$" actorExp={actorExpTotal}":"")}{(totalCost>0?$" cost={totalCost}":"")} frames={frames.Count}");
            return frames;
        });
        await writer.SendManyAsync(grant);
    }

    /// <summary>
    /// 星级收集奖励领取（mid=24 Clt_G_GroupReward / mid=180 Clt_G_LevelStarReward）。
    /// <para>
    /// 应答顺序遵循客户端协议（evidence：OpResult.Execute 对 msgId 24/180 发 Event 281 并
    /// <c>UI_GetItemWindow_New2Controller.OpenWithoutClassify(Actor.RewardItems)</c> 弹获得物品窗）：
    /// mid=23（每个 itemSource 一条，index=0 先清空该来源）→ mid=12 → mid=18 增量 → mid=10。
    /// 无可领/不合法时只回带错误码的 mid=10，不改存档。
    /// </para>
    /// </summary>
    public async Task ClaimStarRewardAsync(SessionWriter writer,int mid,ulong a,ulong b,PlayerContext? ctx=null)
    {
        var target=ctx??runtime.DefaultContext;
        var frames=StateAccess.Run(()=>
        {
            var data=target.State.Data; var o=runtime.Options; var log=runtime.Log;
            var result=o.Save==0?new LevelStarRewardService.ClaimResult{ResultCode=1}
                :mid==24?LevelStarRewardService.ClaimGroup(data,(long)a,(long)b,runtime.Clock.UnixSeconds+30*86400)
                :LevelStarRewardService.ClaimLevel(data,(long)a,(long)b,runtime.Clock.UnixSeconds+30*86400);
            var batch=new List<GachaEngine.Message>();
            if(result.ResultCode==0)
            {
                target.State.SaveUnderLock();
                foreach(var (source,items) in result.BySource)
                    batch.Add(new(23,TutorialReward.BuildItemList(source,(long)a,items.Keys.ToArray(),items.Values.ToArray())));
                batch.Add(new(12,Messages.BuildMid12ForState(data)));
                var groups=result.ChangedGroups.Select(g=>(g,LevelStarRewardService.GroupMask(data,g)));
                batch.Add(new(18,Messages.BuildMid18Delta(
                    data.Map("levels"),
                    result.ChangedLevels,
                    id=>LevelStarRewardService.CollectState(data,id),
                    groups,
                    dayPassCount:o.TutorialReward!=0?id=>StageState.LevelDayCount(data,id):null,
                    sweepDayPassCount:o.TutorialReward!=0?id=>StageState.LevelSweepDayCount(data,id):null)));
                if(TaskService.IsActive(data)&&result.TaskTracker is { } stTracker&&BuildMid16IfTouched(data,stTracker,false) is { } stMid16)
                    batch.Add(stMid16);
                batch.Add(new(10,Wire.Vi(1,(ulong)mid)));
                log.Write($"  [star-reward] mid={mid} a={a} b={b} -> "+string.Join(", ",result.BySource.Select(s=>$"src{s.Key}:"+string.Join("+",s.Value.Select(i=>$"{i.Key}x{i.Value}"))))+$" levels={PyFormat.List(result.ChangedLevels.ToArray())} groups={PyFormat.List(result.ChangedGroups.ToArray())}");
            }
            else
            {
                batch.Add(new(10,Wire.Cat(Wire.Vi(1,(ulong)mid),Wire.Vi(2,(ulong)result.ResultCode))));
                log.Write($"  [star-reward] mid={mid} a={a} b={b} rejected rc={result.ResultCode}");
            }
            return batch;
        });
        await writer.SendManyAsync(frames);
    }

    /// <summary>
    /// 训练关（<c>mid=160 Clt_G_ExitTrainingLevel</c>）结算。
    /// <para>
    /// 训练关用的是普通关卡的 <c>levels</c> 记录（<c>LevelID</c> 为 330101 这类真实关卡 id），
    /// 通关后 <c>CheckType=16/17</c> 的「教学全通」成就才可能达成。首次通关另外发
    /// <c>FristRewardID</c> 首通奖励，重复通关不再发，避免刷。
    /// </para>
    /// </summary>
    public async Task SettleTrainingAsync(SessionWriter writer, bool ok, long[] stars, string guid, byte[] echo, PlayerContext? ctx = null)
    {
        var target = ctx ?? runtime.DefaultContext;
        var frames = StateAccess.Run(() =>
        {
            var data = target.State.Data; var o = runtime.Options; var log = runtime.Log;
            var guidParts = guid.Split('_');
            var parsedLevel = guidParts.Length >= 2 && long.TryParse(guidParts[1], CultureInfo.InvariantCulture, out var parsedId) ? parsedId : 0L;
            var levelId = parsedLevel != 0 ? parsedLevel : data.Int("lastEnterId");
            var batch = new List<GachaEngine.Message>();
            TutorialReward.GrantResult? grant = null;
            StageService.StageDropPlan? dropPlan = null;
            var firstClear = false;

            if (o.Save != 0 && levelId != 0 && ok)
            {
                firstClear = !TaskEvaluator.IsLevelPassed(data, levelId);
                var key = PlayerState.Key(levelId);
                var prevRec = data.Map("levels").Get(key) as List<object?> ?? [0L, new List<object?>(), new List<object?>(), 0L, 0L, 0L];
                var oldStars = ((List<object?>)prevRec[1]!).Select(J.Int).Concat(new long[3]).Take(3).ToArray();
                var curStars = (stars.Length > 0 ? stars : [1L, 1L, 1L]).Concat(new long[3]).Take(3).ToArray();
                var mergedStars = oldStars.Zip(curStars, Math.Max).ToArray();
                data.Map("levels")[key] = new List<object?>
                {
                    1L,
                    mergedStars.Cast<object?>().ToList(),
                    new List<object?> { 1L }, prevRec[3], prevRec[4], prevRec[5]
                };
                if (firstClear)
                {
                    var rolled = StageService.RollTrainingFirstRewards(levelId, runtime.StageRandom);
                    if (rolled.HasAny)
                    {
                        dropPlan = rolled;
                        grant = TutorialReward.GrantBuckets(data, rolled.Buckets, runtime.Clock.UnixSeconds + 30 * 86400);
                    }
                    else if (TutorialReward.ForStage(levelId) is { } stageReward)
                    {
                        grant = TutorialReward.Grant(data, stageReward, runtime.Clock.UnixSeconds + 30 * 86400);
                    }
                    // 任务推进只在任务系统已启用时发生（oracle 存档不含任务键）。
                    if (TaskService.IsActive(data))
                    {
                        var tracker = new TaskTracker();
                        var bpSeason = BattlePassService.ResolveTargetSeason(o);
                        var fullSync = TaskService.EnsureSynced(data, target.Mail, runtime.Clock.UtcNow, runtime.Clock.UnixSeconds, tracker, bpSeason, evaluate: false).FullSyncNeeded;
                        if (grant is { Granted.Count: > 0 })
                            foreach (var (gid, gcnt) in grant.Granted) tracker.OnItemAdded(data, gid, gcnt);
                        tracker.OnLevelCleared(data, levelId, 1);
                        TaskService.EvaluateAll(data, tracker, bpSeason);
                        if (BuildMid16IfTouched(data, tracker, fullSync) is { } m16)
                            batch.Add(m16);
                    }
                }
                else if (TaskService.IsActive(data))
                {
                    var tracker = new TaskTracker();
                    var bpSeason = BattlePassService.ResolveTargetSeason(o);
                    var fullSync = TaskService.EnsureSynced(data, target.Mail, runtime.Clock.UtcNow, runtime.Clock.UnixSeconds, tracker, bpSeason, evaluate: false).FullSyncNeeded;
                    tracker.OnLevelCleared(data, levelId, 1);
                    TaskService.EvaluateAll(data, tracker, bpSeason);
                    if (BuildMid16IfTouched(data, tracker, fullSync) is { } m16)
                        batch.Add(m16);
                }
                target.State.SaveUnderLock();
                log.Write($"  [training] settled level={levelId} ok={ok} stars={stars.Count(x => x != 0)} firstClear={PyFormat.Bool(firstClear)}"
                    + (grant is { } g ? $" drops={PyFormat.List(g.Granted.Select(x => x.Id).ToArray())} counts={PyFormat.List(g.Granted.Select(x => x.Count).ToArray())}" : ""));
            }

            if (dropPlan is { HasAny: true })
            {
                for (var i = dropPlan.Buckets.Count - 1; i >= 0; i--)
                {
                    var b = dropPlan.Buckets[i];
                    batch.Insert(0, new(23, TutorialReward.BuildItemList(b.Source == 0 ? null : b.Source, levelId, b.Ids, b.Counts, b.Index)));
                }
            }
            else if (grant is { } granted && granted.Granted.Count > 0)
            {
                batch.Insert(0, new(23, TutorialReward.BuildItemList(Consts.SRC_TRAINING_LEVEL, levelId,
                    granted.Granted.Select(x => x.Id).ToArray(), granted.Granted.Select(x => x.Count).ToArray())));
            }
            if (grant?.ActorExp is { ExpGained: > 0 } trExp)
            {
                batch.Add(new(11, Messages.BuildMid11ActorProgress(trExp.NewLevel, trExp.NewExp)));
                if (o.TutorialReward != 0 || PlayerSkillState.IsActive(data))
                {
                    var unlockedSkills = PlayerSkillService.SyncUnlockedByActorLevel(data);
                    if (unlockedSkills.Count > 0)
                    {
                        target.State.SaveUnderLock();
                        batch.Add(new(44, Messages.BuildMid44ActorPlayerSkill(clear: false, unlockedSkills)));
                    }
                }
            }
            batch.Add(new(12, Messages.BuildMid12ForState(data)));
            if (o.Save != 0 && levelId != 0 && ok)
                batch.Add(new(18, Messages.BuildMid18Delta(
                    data.Map("levels"),
                    [levelId],
                    o.TutorialReward != 0 ? id => LevelStarRewardService.CollectState(data, id) : null,
                    [],
                    dayPassCount: o.TutorialReward != 0 ? id => StageState.LevelDayCount(data, id) : null,
                    sweepDayPassCount: o.TutorialReward != 0 ? id => StageState.LevelSweepDayCount(data, id) : null)));
            batch.Add(new(10, Wire.Vi(1, 160)));
            _ = echo; _ = guid;
            return batch;
        });
        await writer.SendManyAsync(frames);
    }

    public async Task SendExitRejectAsync(SessionWriter writer, long level, string? clientGuid, byte[]? echo, int opResult, PlayerContext? ctx = null)
    {
        var target = ctx ?? runtime.DefaultContext;
        var frames = StateAccess.Run(() =>
            BuildExitRejectFrames(target.State.Data, runtime.Options, runtime.Options.ExitMode, level, runtime.Clock.UnixSeconds, clientGuid, echo, opResult));
        await writer.SendManyAsync(frames);
    }

    /// <param name="rewardOnce">
    /// 为真时**跳过奖励发放**（只结算星级与 BattleResult）。
    /// 冻结守卫在同一关反复触发时用它，避免重复刷奖励。
    /// </param>
    private string ResolveBattleGuid(OrderedMap data,Options o,long level,long guidTs,string? clientGuid)
    {
        var acct=o.Save!=0?data.Map("props").Int("1"):0;
        return clientGuid??$"{acct}_{level}_{(guidTs!=0?guidTs:runtime.Clock.UnixSeconds)}";
    }

    private List<GachaEngine.Message> BuildExitRejectFrames(OrderedMap data,Options o,string mode,long level,long guidTs,string? clientGuid,byte[]? echo,int opResult)
    {
        var batch=new List<GachaEngine.Message> { new(10,Wire.Cat(Wire.Vi(1,20),Wire.Vi(2,(ulong)opResult))) };
        var mids=runtime.Hot.ReadBattleMids();
        if(mids.Length>0)
        {
            var body=BattleResultBody(ResolveBattleGuid(data,o,level,guidTs,clientGuid),false);
            batch.AddRange(mids.Select(mid=>new GachaEngine.Message(checked((int)mid),body)));
        }
        if(echo is not null&&mode.Contains("echo",StringComparison.Ordinal)) batch.Add(new(20,echo));
        return batch;
    }

    public async Task SettleAsync(SessionWriter writer,long level,bool ok,long kill,long[] stars,long guidTs=0,string? clientGuid=null,byte[]? echo=null,bool rewardOnce=false,IReadOnlyDictionary<long,long>? killByJob=null,IReadOnlyList<long>? activeUnits=null,bool enterEventRecorded=false,PlayerContext? ctx=null)
    {
        var target=ctx??runtime.DefaultContext;
        var frames=StateAccess.Run(()=>
        {
            var data=target.State.Data; var o=runtime.Options; var mode=o.ExitMode;
            var effective=stars.Length>0?stars:new long[]{1,0,0}; var key=PlayerState.Key(level);
            var taskTracker=new TaskTracker();
            StageService.StageDropPlan? dropPlan=null; TutorialReward.GrantResult? grantResult=null;
            long consumedStamina=0;
            var fullSync=false;
            var favorUpdatedChars=new List<long>();
            var favorRewardIds=new List<(long Id,long Count)>();
            List<(long Id,long Level)>? unlockedSkills=null;
            var energyActive=EnergyService.IsEnabled(o,data);
            var energyTimerChanged=false;
            if(o.Save!=0&&level!=0&&ok)
            {
                var staminaCost=(o.TutorialReward!=0&&!rewardOnce)?ActorLevelTable.GetLevelStaminaCost(level):0;
                var taskActive=!rewardOnce&&TaskService.IsActive(data);
                var bpSeason=BattlePassService.ResolveTargetSeason(o);
                var periodChanged=false;
                if(o.TutorialReward!=0&&!rewardOnce)
                {
                    periodChanged=StageState.EnsurePeriodSynced(data,runtime.Clock.UtcNow);
                    if(StageData.TryGetLevel(level,out var lvCfg))
                    {
                        if(lvCfg.ChapterId>0&&StageData.TryGetChapter(lvCfg.ChapterId,out var chCfg)
                            &&chCfg.MaxCount>0&&StageState.ChapterDayCount(data,chCfg.Id)+1>chCfg.MaxCount)
                        {
                            if(periodChanged) target.State.SaveUnderLock();
                            runtime.Log.Write($"  [exit] rejected level={level}: chapter {chCfg.Id} daily limit");
                            return BuildExitRejectFrames(data,o,mode,level,guidTs,clientGuid,echo,Consts.OP_LEVEL_CHAPTER_COUNT_ERROR);
                        }
                        if(lvCfg.DailyLimit>0&&StageState.LevelDayCount(data,level)+1>lvCfg.DailyLimit)
                        {
                            if(periodChanged) target.State.SaveUnderLock();
                            runtime.Log.Write($"  [exit] rejected level={level}: daily limit {lvCfg.DailyLimit}");
                            return BuildExitRejectFrames(data,o,mode,level,guidTs,clientGuid,echo,Consts.OP_LEVEL_DAILY_COUNT_LIMIT);
                        }
                    }
                }
                if(energyActive&&staminaCost>0)
                    energyTimerChanged|=EnergyService.Settle(data,runtime.Clock.UnixSeconds,target.Energy.IntervalSeconds).Changed;
                var syncChanged=false;
                if(taskActive)
                {
                    var syncRes=TaskService.EnsureSynced(data,target.Mail,runtime.Clock.UtcNow,runtime.Clock.UnixSeconds,taskTracker,bpSeason,evaluate:false);
                    fullSync=syncRes.FullSyncNeeded;
                    syncChanged=syncRes.Changed;
                }
                if(staminaCost>0&&!TryConsumeStageStamina(data,staminaCost,taskActive,taskTracker,out var remBefore))
                {
                    if(periodChanged||energyTimerChanged||syncChanged) target.State.SaveUnderLock();
                    runtime.Log.Write($"  [exit] rejected level={level}: stamina have={remBefore} need={staminaCost}");
                    return BuildExitRejectFrames(data,o,mode,level,guidTs,clientGuid,echo,Consts.OP_LEVEL_ITEM_NOT_ENOUGH);
                }
                consumedStamina=staminaCost;
                var firstClear=!TaskEvaluator.IsLevelPassed(data,level);
                var previous=data.Map("levels").Get(key) as List<object?> ?? [0L,new List<object?>(),new List<object?>(),0L,0L,0L];
                var old=((List<object?>)previous[1]!).Select(J.Int).Concat(new long[3]).Take(3).ToArray();
                var current=effective.Concat(new long[3]).Take(3).ToArray(); var merged=old.Zip(current,Math.Max).ToArray();
                data.Map("levels")[key]=new List<object?>{1L,merged.Cast<object?>().ToList(),new List<object?>{1L},previous[3],previous[4],previous[5]};
                data["lastEnterId"]=level;
                // 官服教程按实测表发固定掉落与首通 P，非教程关卡按 Luban 掉落表随机/发放；
                // --tutorial-reward 0 可退回 oracle 行为（G3 字节等价测试走这条路径）。
                // rewardOnce 为真表示该关已经结算过（冻结守卫重复触发），不再发奖励、扣体力或计次数。
                if(o.TutorialReward!=0&&!rewardOnce)
                {
                    dropPlan=StageService.RollBattleRewards(data,level,firstClear,runtime.Clock.UnixSeconds,runtime.StageRandom,activities:target.Activities);
                    if(dropPlan.HasAny)
                    {
                        grantResult=TutorialReward.GrantBuckets(data,dropPlan.Buckets,runtime.Clock.UnixSeconds+30*86400);
                        if(taskActive)
                            foreach(var (gid,gcount) in grantResult.Granted) taskTracker.OnItemAdded(data,gid,gcount);
                    }
                    StageState.RecordClear(data,level,1,isSweep:false,runtime.Clock.UtcNow);
                    target.Activities.RecordActivityProgressOnLevelClear(data,level,merged.Count(x=>x!=0),1);
                    if(StageData.TryGetLevel(level,out var lvFavor)&&lvFavor.SettleLikability>0)
                    {
                        var chTypeFavor=StageData.TryGetChapterForLevel(level,out var chFavor)?chFavor.Type:0;
                        var baseMult=target.Activities.GetLikelyBonusMultiplier(data,chTypeFavor,0,runtime.Clock.UnixSeconds);
                        IEnumerable<long> participants=activeUnits is { Count: >0 }
                            ?activeUnits
                            :(Teams.Load(data).FirstOrDefault(t=>t.Index==0)?.UnitIds??[]);
                        foreach(var uid in participants.Where(id=>id>0).Distinct())
                        {
                            var mult=Math.Max(baseMult,target.Activities.GetLikelyBonusMultiplier(data,chTypeFavor,uid,runtime.Clock.UnixSeconds));
                            var expGain=(long)Math.Round(lvFavor.SettleLikability*mult,MidpointRounding.AwayFromZero);
                            if(expGain<=0||!CultivationService.GrantLikabilityExp(data,runtime.Cultivation,uid,expGain,out var lvUpRewards,out _,out _)) continue;
                            favorUpdatedChars.Add(uid);
                            foreach(var (rid,rcnt) in lvUpRewards)
                            {
                                if(taskActive) taskTracker.OnItemAdded(data,rid,rcnt);
                                favorRewardIds.Add((rid,rcnt));
                            }
                        }
                    }
                }
                // 冻结守卫重复触发时不发任何奖励（含原来的 P+100），否则仍可无限刷。
                else if(!rewardOnce)
                {
                    ItemLedger.AddItem(data,1,100,0,track:taskActive,tracker:taskActive?taskTracker:null);
                }
                if(energyActive&&(consumedStamina>0||(grantResult?.ActorExp is { RewardEnergy: >0 })))
                    energyTimerChanged|=EnergyService.SyncTimerAfterChange(data,runtime.Clock.UnixSeconds);
                // 结算事件：关卡通关（EV=4/5/6/16/22/31）、精力与金币的增减（EV=2/1）。
                // 任务计数只在该关卡非重复锁定（!rewardOnce）时推进，EV=2 消耗精力已在 TryConsumeStageStamina 记账。
                if(taskActive)
                {
                    taskTracker.OnLevelCleared(data,level,1);
                    if(!enterEventRecorded)
                    {
                        var chType=StageData.TryGetChapterForLevel(level,out var chForTask)?chForTask.Type:TaskCfg.ChapterTypeOf(level);
                        taskTracker.OnEnterLevelType(data,chType,1);
                    }
                    var safeKill=Math.Clamp(kill,0,BattleSessionContext.MaxReasonableKillsPerBattle);
                    if(safeKill>0) taskTracker.OnKillMonster(data,safeKill);
                    if(killByJob is not null)
                        foreach(var (job,jcnt) in killByJob)
                        {
                            var safeJobKills=Math.Clamp(jcnt,0,BattleSessionContext.MaxReasonableKillsPerBattle);
                            if(safeJobKills>0) taskTracker.OnKillMonsterByJob(data,job,safeJobKills);
                        }
                    TaskService.EvaluateAll(data,taskTracker,bpSeason);
                }
                if(grantResult?.ActorExp is { ExpGained: >0 } epUnlock&&epUnlock.NewLevel>epUnlock.OldLevel&&(o.TutorialReward!=0||PlayerSkillState.IsActive(data)))
                    unlockedSkills=PlayerSkillService.SyncUnlockedByActorLevel(data);
                target.State.SaveUnderLock();
                var expNote=grantResult?.ActorExp is { ExpGained: >0 } a?$" actorExp=+{a.ExpGained} lv={a.OldLevel}->{a.NewLevel}({a.NewExp}) energy=+{a.RewardEnergy}":"";
                var costNote=consumedStamina>0?$" energy=-{consumedStamina}->{PlayerState.ItemCount(data,ActorLevelTable.ItemStamina)}":"";
                var pBal=data.Map("items").Get("1") is List<object?> { Count: >0 } pList?J.Int(pList[0]):0L;
                runtime.Log.Write(dropPlan is { HasAny: true } dp
                    ? $"  [save] level {level} passed stars={merged.Count(x=>x!=0)}/3 firstClear={PyFormat.Bool(firstClear)}, {dp.Note} drops={PyFormat.List(grantResult!.Granted.Select(g=>g.Id).ToArray())} counts={PyFormat.List(grantResult!.Granted.Select(g=>g.Count).ToArray())}{expNote}{costNote}, P={pBal}"
                    : $"  [save] level {level} passed stars={merged.Count(x=>x!=0)}/3{costNote}, P={pBal}");
            }
            var batch=new List<GachaEngine.Message>();
            // 官服结算顺序：mid=23 各来源掉落 → mid=11 等级/经验 → mid=12 道具刷新 → mid=10 ack → mid=18 → mid=16 → mid=13 → mid=186。
            var itemsChanged=(grantResult is { HasItemsChanged: true })||consumedStamina>0||favorRewardIds.Count>0;
            if(dropPlan is { HasAny: true } plan)
            {
                foreach(var bucket in plan.Buckets)
                    batch.Add(new(23,TutorialReward.BuildItemList(bucket.Source==0?null:bucket.Source,level,bucket.Ids,bucket.Counts,bucket.Index)));
                if(favorRewardIds.Count>0)
                    batch.Add(new(23,TutorialReward.BuildItemList(Consts.SRC_LIKELY_LEVEL_UP,level,favorRewardIds.Select(x=>x.Id).ToArray(),favorRewardIds.Select(x=>x.Count).ToArray(),plan.Buckets[^1].Index+1)));
                if(grantResult?.ActorExp is { ExpGained: >0 } ep) batch.Add(new(11,Messages.BuildMid11ActorProgress(ep.NewLevel,ep.NewExp)));
                if(unlockedSkills is { Count: >0 }) batch.Add(new(44,Messages.BuildMid44ActorPlayerSkill(clear:false,unlockedSkills)));
                if(itemsChanged) batch.Add(new(12,Messages.BuildMid12ForState(data)));
                runtime.Log.Write($"  [reward] level {level} -> mid=23 x{plan.Buckets.Count}, mid=11 x{(grantResult?.ActorExp is { ExpGained: >0 }?1:0)}, mid=12 x{(itemsChanged?1:0)}");
            }
            else if(itemsChanged)
            {
                if(favorRewardIds.Count>0)
                    batch.Add(new(23,TutorialReward.BuildItemList(Consts.SRC_LIKELY_LEVEL_UP,level,favorRewardIds.Select(x=>x.Id).ToArray(),favorRewardIds.Select(x=>x.Count).ToArray(),0)));
                batch.Add(new(12,Messages.BuildMid12ForState(data)));
            }
            if(energyTimerChanged)
                batch.Add(EnergyService.BuildTimerDeltaMessage(data.Map("logic").Int(PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME))));
            if(mode.Contains("op",StringComparison.Ordinal)) batch.Add(new(10,Wire.Vi(1,20)));
            var rec=o.Save!=0&&level!=0?data.Map("levels").Get(key) as List<object?>:null;
            if(level!=0&&mode.Contains("level",StringComparison.Ordinal))
            {
                var passed=rec is not null?J.Truth(rec[0]):ok;
                var actual=rec is not null?((List<object?>)rec[1]!).Select(J.Int).Take(3).ToArray():ok?stars.Take(3).ToArray():[];
                actual=actual.Concat(new long[3]).Take(3).ToArray();
                // 单关星级收集奖励状态（f8）与当日通关/扫荡次数（f7/f9）：只在 --tutorial-reward 开启时写入，保持 G3 oracle 字节不变。
                var collect=o.TutorialReward!=0&&rec is not null?LevelStarRewardService.CollectState(data,level):null;
                var dayCount=o.TutorialReward!=0&&o.Save!=0?StageState.LevelDayCount(data,level):0L;
                var sweepCount=o.TutorialReward!=0&&o.Save!=0?StageState.LevelSweepDayCount(data,level):0L;
                var entry=Wire.Cat(Wire.Vi(1,(ulong)level),Wire.Vi(2,passed?1UL:0UL),actual.Any(x=>x!=0)?Wire.Ld(3,Wire.Pack(actual.Select(x=>x!=0?1UL:0UL))):[],[0x20,1],
                    dayCount>0?Wire.Vi(7,(ulong)dayCount):[],
                    collect is null?[]:Wire.Ld(8,Wire.Pack(collect.Select(x=>(ulong)x))),
                    sweepCount>0?Wire.Vi(9,(ulong)sweepCount):[]);
                var mid18Parts=new List<byte[]> { Wire.Ld(4,entry) };
                if(o.TutorialReward!=0&&o.Save!=0&&StageData.TryGetChapterForLevel(level,out var chForMid18))
                {
                    var dc=StageState.ChapterDayCount(data,chForMid18.Id);
                    var wc=StageState.ChapterWeeklyCount(data,chForMid18.Id);
                    if(dc>0||wc>0) mid18Parts.Add(Messages.BuildChapterCount(chForMid18.Id,dc,wc));
                }
                batch.Add(new(18,Wire.Cat(mid18Parts)));
            }
            // mid=186 = 关卡结算界面。官服顺序为 23,23,11,12,13,15,18,152,16,10,186。
            if(BuildMid16IfTouched(data,taskTracker,fullSync) is { } m16)
            {
                batch.Add(m16);
                runtime.Log.Write($"  [task] level {level} -> mid=16 tasks={taskTracker.TouchedTasks.Count} counts={taskTracker.TouchedCounts.Count}");
            }
            if((dropPlan is { HasAny: true }||favorUpdatedChars.Count>0)&&level!=0)
            {
                var roster=data.Map("chars");
                if(roster.Count>0)
                {
                    var onlyList=dropPlan is { HasAny: true }
                        ?roster.Keys.Select(k=>long.Parse(k,CultureInfo.InvariantCulture)).Order().Take(5).Concat(favorUpdatedChars).Distinct().ToArray()
                        :favorUpdatedChars.Where(id=>roster.ContainsKey(PlayerState.Key(id))).Distinct().ToArray();
                    if(onlyList.Length>0) batch.Add(new(13,Messages.BuildMid13(roster,(byte[]?)null,0,onlyList)));
                }
                if(dropPlan is { HasAny: true } shown)
                {
                    var settleGuid=ResolveBattleGuid(data,o,level,guidTs,clientGuid);
                    batch.Add(new(186,TutorialReward.BuildMid186(settleGuid,level,shown.Buckets)));
                    runtime.Log.Write($"  [reward] level {level} -> mid=13 x1, mid=186 settle UI guid={settleGuid}");
                }
            }
            var mids=runtime.Hot.ReadBattleMids();
            if(mids.Length>0)
            {
                var body=BattleResultBody(ResolveBattleGuid(data,o,level,guidTs,clientGuid),ok);
                batch.AddRange(mids.Select(mid=>new GachaEngine.Message(checked((int)mid),body)));
                runtime.Log.Write($"  [br] BattleResult -> mids {mids[0]}..{mids[^1]} ({mids.Length}) result={(ok?1:0)}");
            }
            if(echo is not null&&mode.Contains("echo",StringComparison.Ordinal)) batch.Add(new(20,echo));
            return batch;
        });
        await writer.SendManyAsync(frames);
    }
}
