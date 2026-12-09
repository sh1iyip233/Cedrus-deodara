using System.Buffers.Binary;
using System.Globalization;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;

namespace NldServer.Sessions;

public sealed class SessionHandler(ServerRuntime runtime)
{
    public static IReadOnlyList<int> ImplementedMids { get; }=Array.AsReadOnly(new[]{1,3,6,14,17,19,20,22,32,34,37,38,55,59,63,151,140,176});
    // 迁移后的扩展分支：不参与 oracle 等价断言，provenance.midCoverage 也不含它。
    // 任务/战令/名片一族（40,91,93,136,142,146,159,160,179,181,182,184,195,197）
    // 也全部走 ExtendedMids：它们只在 --save 1 下生效，oracle 字节流不受影响。
    public static IReadOnlyList<int> ExtendedMids { get; }=Array.AsReadOnly(new[]{27,28,39,58,60,65,87,135,145,149,154,157,168,169,175,191,199,24,180,
        40,91,93,136,142,146,159,160,179,181,182,184,195,197,
        41,43,56,67,128,130,143,174,
        165,166,167,172,173,
        45,46,190,198,193,
        25,68,69,70,
        201,203,205,206,207,208,209,211,212,213,214,216,219,
        29,30,61,62,66,141,153,156,158,189,
        47,49,50,52,53,178,
        72,74,75,76,77,78,79,80,81,86,
        161,162,163,170,
        112,113,114,115,116,117,119,125,131,
        89,92,99,100,107,110,122,123,137,138});
    public async Task RunAsync(Stream stream,string peer,CancellationToken cancellationToken=default)
    {
        var o=runtime.Options; var log=runtime.Log;
        var connection=runtime.NextConnection();
        var enhancedAuth=o.Save!=0&&(o.TutorialReward!=0||runtime.HasEnhancedAuth);
        log.Write($"[conn] {peer} variant={o.Variant} node0={o.Node0} patch18={PyFormat.Bool(!o.NoPatch18)}");

        using var sessionCts=CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var st=sessionCts.Token;
        var hello=await FrameCodec.ReadAsync(stream,st); if(hello is null) return;
        var first=new Rc4(runtime.InitialSbox).Xor(hello);
        var helloMid=ReadMid(first);
        var handshakeBody=first.Length>6?first[6..]:[];
        var handshakeReq=Messages.ParseHandshake(handshakeBody);
        log.Write($"  hello mid={helloMid} serverId={handshakeReq.ServerId}");
        using var writer=new SessionWriter(stream,log,st);
        if(enhancedAuth&&helloMid!=1)
        {
            log.Write($"  [auth] invalid first mid={helloMid} -> Gt_Clt_Disconnect(MsgInvalidHandshake=14)");
            await writer.TrySendManyAsync([new(5,Messages.BuildMid5Disconnect(Consts.DR_MSG_INVALID_HANDSHAKE))]);
            return;
        }
        await writer.SendRawAsync(FrameCodec.EncodeServer(2,[0x10,1])); log.Write("  -> mid=2 (plain)");

        var up=new Rc4(Rc4.Ksa([1,0,0,0,0,0,0,0])); long index=0; var pushed=false; long guideStep=25,guideSub=1;
        byte[]? battleLast=null; var battleStuck=0; const int battleLimit=3;
        var ctx=runtime.DefaultContext;
        var activeSession=runtime.Sessions.CreateSession(peer,writer,sessionCts,runtime.Clock.UnixSeconds);
        var revokeOnClose=false;

        // 真实 TCP/长连接心跳超时看门狗：在 enhancedAuth 且配置了超时秒数时启用
        Task? watchdogTask=null;
        if(enhancedAuth&&runtime.Accounts.Config.HeartbeatTimeoutSeconds>0)
        {
            watchdogTask=Task.Run(async ()=>
            {
                while(!st.IsCancellationRequested)
                {
                    var timeoutSec=runtime.Accounts.Config.HeartbeatTimeoutSeconds;
                    if(timeoutSec>0)
                    {
                        var idle=runtime.Clock.UnixSeconds-Volatile.Read(ref activeSession.LastHeartbeatUnixRef);
                        if(pushed&&idle>=timeoutSec)
                        {
                            log.Write($"  [heartbeat] timeout actor={ctx.ActorId} idle={idle}s >= {timeoutSec}s -> Gt_Clt_Disconnect(HTTimeout=2)");
                            await writer.TrySendManyAsync([new(5,Messages.BuildMid5Disconnect(Consts.DR_HT_TIMEOUT))]);
                            try { sessionCts.Cancel(); } catch(ObjectDisposedException) { }
                            break;
                        }
                    }
                    var pollMs=Math.Clamp((timeoutSec>0?timeoutSec:5)*250,100,1000);
                    try { await Task.Delay(pollMs,st); }
                    catch(OperationCanceledException) { break; }
                }
            },CancellationToken.None);
        }

        try
        {
            while(await FrameCodec.ReadAsync(stream,st) is { } raw)
            {
                var plain=up.Xor(raw); var mid=ReadMid(plain); var body=plain.Length>6?plain[6..]:[];
                Volatile.Write(ref activeSession.LastHeartbeatUnixRef,runtime.Clock.UnixSeconds);
                if(runtime.Clock is IRequestClock replayClock) replayClock.BeginRequest(connection,plain.Length>=6?BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(2)):0,mid);
                var hex=Convert.ToHexString(body).ToLowerInvariant(); log.Write($"  <- #{index} mid={mid} len={raw.Length} body={hex[..Math.Min(60,hex.Length)]}");
                Dictionary<int,ulong>? fields=null;
                ulong N(int f,ulong fallback=0)=>Messages.Number(fields??=Messages.ParsePairs(body),f,fallback);
                async Task Pause(int ms)=>await Task.Delay(ms,st);
                List<long>? SnapshotUnlockedHeads()=>o.Save==0?null:StateAccess.Run(()=>EnergyService.IsEnabled(o,ctx.State.Data)?PlayerHeadData.GetUnlockedHeadIds(ctx.State.Data,runtime.Clock.UnixSeconds):null);
                List<(long Id,long Level)>? SyncUnlockedPlayerSkills()=>o.Save==0?null:StateAccess.Run(()=>
                {
                    var d=ctx.State.Data;
                    if(o.TutorialReward==0&&!PlayerSkillState.IsActive(d)&&!enhancedAuth) return null;
                    var unlocked=PlayerSkillService.SyncUnlockedByActorLevel(d);
                    if(unlocked.Count>0) ctx.State.SaveUnderLock();
                    return unlocked;
                });
                async Task PushUnlockedHeadDiffAsync(List<long>? before)
                {
                    if(before is null) return;
                    var added=StateAccess.Run(()=>PlayerHeadData.GetUnlockedHeadIds(ctx.State.Data,runtime.Clock.UnixSeconds).Where(id=>!before.Contains(id)).ToList());
                    if(added.Count>0)
                    {
                        var frame185=Messages.BuildMid185(added,isAll:false);
                        log.Write($"  [profile] unlocked new headicons={PyFormat.List(added)} len={frame185.Length}");
                        await writer.SendAsync(185,frame185);
                    }
                    if(SyncUnlockedPlayerSkills() is { Count: >0 } unlockedSkills)
                    {
                        var frame44=Messages.BuildMid44ActorPlayerSkill(clear:false,unlockedSkills);
                        log.Write($"  [skill] unlocked new skills={PyFormat.List(unlockedSkills.Select(s=>s.Id).ToArray())} len={frame44.Length}");
                        await writer.SendAsync(44,frame44);
                    }
                }
                async Task SendWithAvatarDiffAsync(List<long>? before,IReadOnlyList<GachaEngine.Message> replyFrames)
                {
                    if(before is not null)
                    {
                        var extra=new List<GachaEngine.Message>();
                        var added=StateAccess.Run(()=>PlayerHeadData.GetUnlockedHeadIds(ctx.State.Data,runtime.Clock.UnixSeconds).Where(id=>!before.Contains(id)).ToList());
                        if(added.Count>0)
                        {
                            var frame185=new GachaEngine.Message(185,Messages.BuildMid185(added,isAll:false));
                            log.Write($"  [profile] unlocked new headicons={PyFormat.List(added)} len={frame185.Body.Length}");
                            extra.Add(frame185);
                        }
                        if(SyncUnlockedPlayerSkills() is { Count: >0 } unlockedSkills)
                        {
                            var frame44=new GachaEngine.Message(44,Messages.BuildMid44ActorPlayerSkill(clear:false,unlockedSkills));
                            log.Write($"  [skill] unlocked new skills={PyFormat.List(unlockedSkills.Select(s=>s.Id).ToArray())} len={frame44.Body.Length}");
                            extra.Add(frame44);
                        }
                        if(extra.Count>0)
                        {
                            var withDiff=new List<GachaEngine.Message>(replyFrames.Count+extra.Count);
                            var insertAt=replyFrames.Count>0&&replyFrames[^1].Mid==10?replyFrames.Count-1:replyFrames.Count;
                            for(var i=0;i<replyFrames.Count;i++)
                            {
                                if(i==insertAt) withDiff.AddRange(extra);
                                withDiff.Add(replyFrames[i]);
                            }
                            if(insertAt==replyFrames.Count) withDiff.AddRange(extra);
                            await writer.SendManyAsync(withDiff);
                            return;
                        }
                    }
                    await writer.SendManyAsync(replyFrames);
                }

                if((mid==6||mid==37)&&!pushed)
                {
                    if(!enhancedAuth)
                    {
                        await writer.SendAsync(148); await Pause(200);
                        var frames=o.NoPatch18?runtime.Replay.State:runtime.Patcher.Patch(ctx,runtime.Replay.State,o.Node0);
                        var bytes=Wire.Cat(frames.Select(FrameCodec.Encode)); await writer.SendRawAsync(bytes);
                        pushed=true; guideStep=25; guideSub=1; log.Write($"  -> pushed {frames.Length} frames ({bytes.Length} B)");
                    }
                    else if(mid==6)
                    {
                        var hotCfg=runtime.HotUpdate.CurrentConfig;
                        if(hotCfg.Maintenance||!runtime.Accounts.Config.ServerOpen)
                        {
                            log.Write("  [auth] login rejected: server maintenance");
                            await writer.SendManyAsync([
                                new(7,Messages.BuildMid7LoginResult(Consts.LR_SERVER_NOT_OPEN)),
                                new(5,Messages.BuildMid5Disconnect(Consts.DR_SERVER_DOWN))
                            ]);
                            revokeOnClose=true; break;
                        }

                        var loginReq=Messages.ParseLogin(body);
                        var peerIp=loginReq.Ip.Length>0?loginReq.Ip:ExtractPeerIp(peer);
                        var auth=runtime.Accounts.AuthenticateLogin(loginReq,peerIp,runtime.PrimaryActorId,runtime.PrimaryAccountKey);
                        if(!auth.Ok)
                        {
                            log.Write($"  [auth] login failed rc={auth.LoginResult} reason={auth.LogReason}");
                            var errFrames=new List<GachaEngine.Message> { new(7,Messages.BuildMid7LoginResult(auth.LoginResult)) };
                            if(auth.LoginResult==Consts.LR_ACCOUNT_IS_BAN)
                                errFrames.Add(new(5,Messages.BuildMid5Disconnect(Consts.DR_ACCOUNT_IS_BAN)));
                            await writer.SendManyAsync(errFrames);
                            revokeOnClose=true; break;
                        }

                        ctx=runtime.GetOrCreateContext(auth.Account!);
                        StateAccess.Run(()=>
                        {
                            var d=ctx.State.Data;
                            var props=d.Map("props");
                            var sprops=d.Map("sprops");
                            props[PlayerState.Key(Consts.PROP_LASTLOGIN)]=runtime.Clock.UnixSeconds;
                            props[PlayerState.Key(Consts.PROP_LOGIN_TYPE)]=(long)auth.Account!.LoginType;
                            if(peerIp.Length>0) sprops[PlayerState.Key(Consts.PROP_IP)]=peerIp;
                            if(auth.Account.Mail.Length>0) sprops[PlayerState.Key(Consts.PROP_MAIL)]=auth.Account.Mail;
                            if(o.TutorialReward!=0)
                            {
                                var defaultNick=$"nld{ctx.ActorId}";
                                var curNick=sprops.Str(PlayerState.Key(Consts.PROP_NICKNAME));
                                var setNickKey=PlayerState.Key(Consts.PROP_SET_NICK_TIME);
                                if((curNick.Length==0||curNick==defaultNick)&&props.Int(setNickKey)>0)
                                    props[setNickKey]=0L;
                            }
                            if(o.Save!=0) ctx.State.SaveUnderLock();
                        });

                        var bind=await runtime.Sessions.BindLoginAsync(activeSession,ctx,handshakeReq.ServerId,runtime.Clock.UnixSeconds,runtime.Accounts.Config);
                        if(!bind.Ok)
                        {
                            log.Write($"  [auth] bind failed rc={bind.LoginResult} dr={bind.DisconnectReason} reason={bind.LogReason}");
                            var errFrames=new List<GachaEngine.Message> { new(7,Messages.BuildMid7LoginResult(bind.LoginResult)) };
                            if(bind.DisconnectReason!=Consts.DR_NONE)
                                errFrames.Add(new(5,Messages.BuildMid5Disconnect(bind.DisconnectReason)));
                            await writer.SendManyAsync(errFrames);
                            revokeOnClose=true; break;
                        }

                        log.Write($"  [auth] login ok {auth.LogReason} {bind.LogReason}");
                        await writer.SendAsync(71,Messages.BuildMid71NldToken(auth.NldToken,auth.TokenExpires));
                        await writer.SendAsync(148); await Pause(200);
                        var frames=o.NoPatch18?runtime.Replay.State:runtime.Patcher.Patch(ctx,runtime.Replay.State,o.Node0,bind.LoginKey,handshakeReq.ServerId,isEnhanced:true);
                        var bytes=Wire.Cat(frames.Select(FrameCodec.Encode)); await writer.SendRawAsync(bytes);
                        if(!string.IsNullOrWhiteSpace(hotCfg.Notice))
                            await writer.SendAsync(64,Messages.BuildMid64HorseLight(hotCfg.Notice));
                        pushed=true; guideStep=25; guideSub=1; log.Write($"  -> pushed {frames.Length} frames ({bytes.Length} B)");
                    }
                    else // mid==37 Clt_G_Relogin
                    {
                        var reloginReq=Messages.ParseRelogin(body);
                        var hotCfg=runtime.HotUpdate.CurrentConfig;
                        if(hotCfg.Maintenance||!runtime.Accounts.Config.ServerOpen)
                        {
                            log.Write($"  [relogin] rejected actor={reloginReq.ActorId}: server maintenance");
                            await writer.SendManyAsync([
                                new(9,Messages.BuildMid9GameLoginResult(Consts.LR_SERVER_NOT_OPEN)),
                                new(5,Messages.BuildMid5Disconnect(Consts.DR_SERVER_DOWN))
                            ]);
                            revokeOnClose=true; break;
                        }

                        SessionRegistry.BindOutcome bind;
                        if(reloginReq.ActorId==0&&reloginReq.LoginKey.Length==0&&!runtime.Accounts.Config.StrictAuth)
                        {
                            // 兼容旧测试脚本直接发空 mid=37 的场景
                            ctx=runtime.DefaultContext;
                            bind=await runtime.Sessions.BindLoginAsync(activeSession,ctx,handshakeReq.ServerId,runtime.Clock.UnixSeconds,runtime.Accounts.Config);
                        }
                        else
                        {
                            bind=await runtime.Sessions.ValidateAndBindReloginAsync(
                                activeSession,
                                reloginReq.ActorId,
                                reloginReq.LoginKey,
                                runtime.Clock.UnixSeconds,
                                runtime.Accounts.Config,
                                runtime.Accounts,
                                runtime.FindContextByActorId);
                        }

                        if(!bind.Ok)
                        {
                            log.Write($"  [relogin] rejected actor={reloginReq.ActorId} rc={bind.LoginResult} reason={bind.LogReason}");
                            var errFrames=new List<GachaEngine.Message> { new(9,Messages.BuildMid9GameLoginResult(bind.LoginResult)) };
                            if(bind.DisconnectReason!=Consts.DR_NONE)
                                errFrames.Add(new(5,Messages.BuildMid5Disconnect(bind.DisconnectReason)));
                            await writer.SendManyAsync(errFrames);
                            revokeOnClose=bind.LoginResult is Consts.LR_ACCOUNT_IS_BAN or Consts.LR_SERVER_NOT_OPEN;
                            break;
                        }

                        ctx=bind.Context!;
                        log.Write($"  [relogin] ok {bind.LogReason}");
                        await writer.SendAsync(148); await Pause(200);
                        var frames=o.NoPatch18?runtime.Replay.State:runtime.Patcher.Patch(ctx,runtime.Replay.State,o.Node0,bind.LoginKey,bind.ServerId,isEnhanced:true);
                        var bytes=Wire.Cat(frames.Select(FrameCodec.Encode)); await writer.SendRawAsync(bytes);
                        if(!frames.Any(f=>ReplayFrames.Mid(f)==9))
                            await writer.SendAsync(9,Messages.BuildMid9GameLoginResult(Consts.LR_SUCCESS));
                        if(!string.IsNullOrWhiteSpace(hotCfg.Notice))
                            await writer.SendAsync(64,Messages.BuildMid64HorseLight(hotCfg.Notice));
                        pushed=true; guideStep=25; guideSub=1; log.Write($"  -> relogin pushed {frames.Length} frames ({bytes.Length} B)");
                    }
                }
                else switch(mid)
                {
                    case 3:
                        var ts=FirstVarint(body); await writer.SendAsync(4,Wire.Cat(Wire.Vi(1,ts),Wire.Vi(2,(ulong)runtime.Clock.UnixMilliseconds)));
                        if(o.Save!=0&&ctx.Dispatch.PollFinishedFrame() is { } dispatchFinished)
                        {
                            log.Write($"  [dispatch] poll finish mid=164 len={dispatchFinished.Length}");
                            await writer.SendAsync(164,dispatchFinished);
                        }
                        if(ctx.Energy.PollSessionFrames(o) is { } energyFrames)
                        {
                            log.Write($"  [energy] poll recover frames={PyFormat.List(energyFrames.Select(f=>f.Mid).ToArray())}");
                            await writer.SendManyAsync(energyFrames);
                        }
                        await runtime.DayChange.PollSessionAsync(ctx,activeSession);
                        break;
                    case 149:
                        log.Write("  [login] Clt_G_Login ack");
                        await writer.SendAsync(10,Wire.Vi(1,149));
                        break;
                    case 157:
                    {
                        var bindMailReq=Messages.ParseBindMail(body);
                        var curNick157=StateAccess.Run(()=>ctx.State.Data.Map("sprops").Str(PlayerState.Key(Consts.PROP_NICKNAME)));
                        var bindRes=runtime.Accounts.BindMail(ctx.ActorId,bindMailReq,ctx.AccountKey,curNick157);
                        log.Write($"  {bindRes.LogLine}");
                        if(bindRes.OpResult==Consts.OP_OK&&o.Save!=0)
                        {
                            StateAccess.Run(()=>
                            {
                                ctx.State.Data.Map("sprops")[PlayerState.Key(Consts.PROP_MAIL)]=bindRes.Mail;
                                ctx.State.SaveUnderLock();
                            });
                            var deltaProps=new OrderedMap();
                            var deltaSprops=new OrderedMap { [PlayerState.Key(Consts.PROP_MAIL)]=bindRes.Mail };
                            await writer.SendAsync(11,Messages.BuildMid11(deltaProps,deltaSprops,isAll:0));
                        }
                        await writer.SendAsync(10,Messages.BuildMid10(157,bindRes.OpResult));
                        break;
                    }
                    case 199:
                    {
                        var friendListType=(int)Messages.ParseFriendListReq(body);
                        var friendReply=runtime.Friends.GetList(ctx.State,friendListType,o.Save!=0);
                        await SendFriendReplyAsync(writer,log,friendReply);
                        break;
                    }
                    case 201:
                    {
                        var searchReq=Messages.ParseFriendSearch(body);
                        var friendReply=runtime.Friends.Search(ctx.State,searchReq);
                        await SendFriendReplyAsync(writer,log,friendReply);
                        break;
                    }
                    case 203:
                    {
                        var friendReply=runtime.Friends.Recommend(ctx.State);
                        await SendFriendReplyAsync(writer,log,friendReply);
                        break;
                    }
                    case 205:
                    {
                        var targetActorId=Messages.ParseFirstUInt(body);
                        var friendReply=runtime.Friends.Apply(ctx.State,targetActorId,o.Save!=0);
                        await SendFriendReplyAsync(writer,log,friendReply);
                        break;
                    }
                    case 206:
                    {
                        var opReq=Messages.ParseFriendRequestOperate(body);
                        var friendReply=runtime.Friends.RequestOperate(ctx.State,opReq,o.Save!=0);
                        await SendFriendReplyAsync(writer,log,friendReply);
                        break;
                    }
                    case 207:
                    {
                        var targetActorId=Messages.ParseFirstUInt(body);
                        var friendReply=runtime.Friends.ApplyDelete(ctx.State,targetActorId,o.Save!=0);
                        await SendFriendReplyAsync(writer,log,friendReply);
                        break;
                    }
                    case 208:
                    {
                        var targetActorId=Messages.ParseFirstUInt(body);
                        var friendReply=runtime.Friends.DeleteFriend(ctx.State,targetActorId,o.Save!=0);
                        await SendFriendReplyAsync(writer,log,friendReply);
                        break;
                    }
                    case 209:
                    {
                        var targetActorId=Messages.ParseFirstUInt(body);
                        var bpSeason=BattlePassService.ResolveTargetSeason(o);
                        var friendReply=runtime.Friends.Gift(ctx.State,ctx.Mail,targetActorId,bpSeason,o.Save!=0);
                        await SendFriendReplyAsync(writer,log,friendReply);
                        break;
                    }
                    case 211:
                    {
                        var enabled=Messages.ParseFriendDoNotDisturb(body);
                        var friendReply=runtime.Friends.SetDoNotDisturb(ctx.State,enabled,o.Save!=0);
                        await SendFriendReplyAsync(writer,log,friendReply);
                        break;
                    }
                    case 212:
                    {
                        var targetActorId=Messages.ParseFirstUInt(body);
                        var friendReply=runtime.Friends.BlacklistAdd(ctx.State,targetActorId,o.Save!=0);
                        await SendFriendReplyAsync(writer,log,friendReply);
                        break;
                    }
                    case 213:
                    {
                        var targetActorId=Messages.ParseFirstUInt(body);
                        var friendReply=runtime.Friends.BlacklistDelete(ctx.State,targetActorId,o.Save!=0);
                        await SendFriendReplyAsync(writer,log,friendReply);
                        break;
                    }
                    case 214:
                    {
                        var logType=(int)Messages.ParseFriendPointLogReq(body);
                        var friendReply=runtime.Friends.PointLog(ctx.State,logType,o.Save!=0);
                        await SendFriendReplyAsync(writer,log,friendReply);
                        break;
                    }
                    case 216:
                    {
                        var friendReply=runtime.Friends.GetDoNotDisturbStatus(ctx.State);
                        await SendFriendReplyAsync(writer,log,friendReply);
                        break;
                    }
                    case 219:
                    {
                        var bpSeason=BattlePassService.ResolveTargetSeason(o);
                        var friendReply=runtime.Friends.GiftAll(ctx.State,ctx.Mail,bpSeason,o.Save!=0);
                        await SendFriendReplyAsync(writer,log,friendReply);
                        break;
                    }
                    case 151 when o.Save!=0:
                        if(o.TutorialReward!=0)
                        {
                            var pfRc=Consts.OP_OK;
                            if(body.Length>0)
                            {
                                try { ctx.Battle.OnPostFightData(Messages.ParsePostFightData(body),out pfRc); }
                                catch(FormatException) { pfRc=Consts.OP_LEVEL_UNITS_DATA_ERROR; }
                            }
                            var battle=ctx.Battle;
                            // The client also sends identical snapshots while the tutorial is paused for input.
                            if(pfRc==Consts.OP_OK&&body.Length>0&&battle.ActiveLevelId>0&&!battle.IsTraining&&battle.SawSuccessTask)
                            {
                                battleStuck=battleLast is not null&&body.AsSpan().SequenceEqual(battleLast)?battleStuck+1:0;
                                battleLast=body;
                                if(battleStuck==battleLimit)
                                {
                                    var level=battle.ActiveLevelId;
                                    var firstClear=!TaskEvaluator.IsLevelPassed(ctx.State.Snapshot(),level);
                                    log.Write($"  [battle] active level {level} frozen x{battleStuck} -> auto-settling");
                                    await runtime.Settler.SettleAsync(writer,level,true,1,[1,0,0],runtime.Clock.UnixSeconds,
                                        rewardOnce:!firstClear,activeUnits:battle.ActiveUnitIds,enterEventRecorded:battle.EnterEventRecorded,ctx:ctx);
                                    battleStuck=0; battleLast=null; battle.Clear();
                                    break;
                                }
                            }
                            else { battleStuck=0; battleLast=null; }
                            await writer.SendAsync(10,Messages.BuildMid10(151,pfRc));
                            break;
                        }
                        if(battleLast is null||!body.AsSpan().SequenceEqual(battleLast)) { battleLast=body; battleStuck=0; } else battleStuck++;
                        if(battleStuck==battleLimit)
                        {
                            var level=ctx.State.Snapshot().Int("lastEnterId");
                            // 只有**首次**结算该关卡才发奖励。冻结守卫会在客户端卡死时反复触发，
                            // 之前每次都对同一关重发掉落与经验，实测把 P 刷到 29 万（33 次）。
                            var firstClear=ctx.State.Snapshot().Map("levels").Get(PlayerState.Key(level)) is not List<object?> rec||!J.Truth(rec[0]);
                            log.Write($"  [battle] state frozen x{battleStuck} -> auto-settling level {level} (firstClear={PyFormat.Bool(firstClear)})");
                            if(level!=0) await runtime.Settler.SettleAsync(writer,level,true,1,[1,0,0],runtime.Clock.UnixSeconds,rewardOnce:!firstClear,enterEventRecorded:ctx.Battle.ActiveLevelId==level&&ctx.Battle.EnterEventRecorded,ctx:ctx);
                            battleStuck=0; battleLast=null; ctx.Battle.Clear();
                        }
                        else await writer.SendAsync(10,Wire.Vi(1,151));
                        break;
                    case 154:
                    {
                        var postTaskId=Messages.ParsePostTask(body);
                        var ptRc=Consts.OP_OK;
                        if(o.Save!=0&&o.TutorialReward!=0)
                        {
                            if(!ctx.Battle.OnPostTask(postTaskId,out ptRc))
                                log.Write($"  [battle] PostTask rejected level={ctx.Battle.ActiveLevelId} taskId={postTaskId} rc={ptRc}");
                            else
                                log.Write($"  [battle] PostTask ok level={ctx.Battle.ActiveLevelId} taskId={postTaskId} succ={PyFormat.Bool(ctx.Battle.SawSuccessTask)} fail={PyFormat.Bool(ctx.Battle.SawFailTask)}");
                        }
                        else log.Write($"  [battle] PostTask ack taskId={postTaskId}");
                        await writer.SendAsync(10,Messages.BuildMid10(154,ptRc));
                        break;
                    }
                    case 59:
                    {
                        guideStep=(long)N(1,25); guideSub=(long)N(2);
                        long next;
                        if(o.TutorialReward==0)
                        {
                            next=o.Guide>0?o.Guide:guideSub==GuideSentinel?GuideSentinel:guideSub+1;
                            if(o.Save!=0) ctx.State.Mutate(d=>{d.Map("logic")[PlayerState.Key(guideStep)]=next;if(guideStep==25)d["guide"]=next;},true);
                        }
                        else if(o.Save!=0)
                        {
                            next=StateAccess.Run(()=>
                            {
                                var d=ctx.State.Data;
                                var logic=d.Map("logic");
                                var key=PlayerState.Key(guideStep);
                                var resolved=guideStep==25&&o.Guide>0
                                    ?(long)o.Guide
                                    :(guideStep==11?(logic.Int(key)|guideSub):guideSub);
                                logic[key]=resolved;
                                if(guideStep==25) d["guide"]=resolved;
                                ctx.State.SaveUnderLock();
                                return resolved;
                            });
                        }
                        else
                        {
                            next=guideStep==25&&o.Guide>0?(long)o.Guide:guideSub;
                        }
                        log.Write($"  [guide] report step={guideStep} sub={guideSub} -> mid=15 val={next} (saved logic[{guideStep}]={next})");
                        await writer.SendAsync(15,GuideReply(guideStep,next)); break;
                    }
                    case 19:
                    {
                        var enterReq=Messages.ParseEnterLevel(body);
                        var node=enterReq.LevelId;
                        log.Write($"  [node] request node={node} team={enterReq.TeamIndex} tasks={enterReq.TaskTotal} (last step={guideStep} sub={guideSub})");
                        var (enterRc,haveStamina,energySyncFrames,selectedTeam,enterMid16,enterEventRecorded)=StateAccess.Run(()=>
                        {
                            var data=ctx.State.Data;
                            GachaEngine.Message[]? sync=null;
                            var energyChanged=EnergyService.IsEnabled(o,data);
                            var settled=energyChanged?EnergyService.Settle(data,runtime.Clock.UnixSeconds,ctx.Energy.IntervalSeconds):default;
                            var have=PlayerState.ItemCount(data,ActorLevelTable.ItemStamina);
                            if(settled.Changed)
                            {
                                var list=new List<GachaEngine.Message>();
                                if(settled.Gained>0) list.Add(new(12,Messages.BuildMid12ForState(data)));
                                list.Add(EnergyService.BuildTimerDeltaMessage(settled.TimerValue));
                                sync=list.ToArray();
                            }
                            var periodChanged=false;
                            Teams.TeamInfo? enterTeam=null;
                            if(o.Save!=0&&o.TutorialReward!=0&&node!=0)
                            {
                                if(!StageService.ValidateEnter(data,node,runtime.Clock.UtcNow,runtime.Clock.UnixSeconds,out var gateErr,out periodChanged,ctx.Activities))
                                {
                                    if(settled.Changed||periodChanged) ctx.State.SaveUnderLock();
                                    return (gateErr,have,sync,(Teams.TeamInfo?)null,(byte[]?)null,false);
                                }
                                if(!TeamService.ValidateEnterTeam(data,node,enterReq.TeamIndex,o.TutorialTeam!=0,out enterTeam,out var teamErr))
                                {
                                    if(settled.Changed||periodChanged) ctx.State.SaveUnderLock();
                                    return (teamErr,have,sync,(Teams.TeamInfo?)null,(byte[]?)null,false);
                                }
                            }
                            byte[]? m16=null;
                            var recorded=false;
                            if(o.Save!=0&&node!=0&&TaskService.IsActive(data))
                            {
                                var bpSeason=BattlePassService.ResolveTargetSeason(o);
                                var tracker=new TaskTracker();
                                var fullSync=TaskService.EnsureSynced(data,ctx.Mail,runtime.Clock.UtcNow,runtime.Clock.UnixSeconds,tracker,bpSeason,evaluate:false).FullSyncNeeded;
                                var chType=StageData.TryGetChapterForLevel(node,out var enterCh)?enterCh.Type:TaskCfg.ChapterTypeOf(node);
                                tracker.OnEnterLevelType(data,chType,1);
                                TaskService.EvaluateAll(data,tracker,bpSeason);
                                m16=TaskService.BuildMid16Frame(data,tracker,fullSync);
                                recorded=true;
                            }
                            if((o.Save!=0&&node!=0)||settled.Changed||periodChanged||m16 is not null)
                            {
                                if(o.Save!=0&&node!=0) data["lastEnterId"]=node;
                                ctx.State.SaveUnderLock();
                            }
                            return (Consts.OP_OK,have,sync,enterTeam,m16,recorded);
                        });
                        if(energySyncFrames is not null) await writer.SendManyAsync(energySyncFrames);
                        if(enterRc!=Consts.OP_OK)
                        {
                            log.Write($"  [node] rejected node={node}: rc={enterRc} stamina={haveStamina}");
                            await writer.SendAsync(10,Wire.Cat(Wire.Vi(1,19),Wire.Vi(2,(ulong)enterRc))); break;
                        }
                        var enterUnits=selectedTeam is not null
                            ? (selectedTeam.Commander>0 ? selectedTeam.UnitIds.Prepend(selectedTeam.Commander).Where(x=>x>0).ToArray() : selectedTeam.UnitIds.Where(x=>x>0).ToArray())
                            : null;
                        ctx.Battle.OnEnter(node,enterReq.TeamIndex,enterReq.TaskTotal,isTraining:false,runtime.Clock.UnixSeconds,enterUnits,enterEventRecorded);
                        battleLast=null; battleStuck=0;
                        var chain=EnterChain(o.Variant,ctx,node,enterReq.TeamIndex,selectedTeam);
                        if(o.Variant==0)
                        {
                            await writer.SendAsync(15,GuideReply(guideStep+1,1));
                            if(enterMid16 is not null) await writer.SendAsync(16,enterMid16);
                        }
                        else
                        {
                            var finalOpIdx=Array.FindLastIndex(chain,f=>f.Mid==10&&f.Body.Length>=2&&f.Body[0]==8&&f.Body[1]==19);
                            for(var ci=0;ci<chain.Length;ci++)
                            {
                                if(ci==finalOpIdx&&enterMid16 is not null)
                                {
                                    await writer.SendAsync(16,enterMid16);
                                    await Pause(20);
                                }
                                var frame=chain[ci];
                                var enterBody=frame.Body;
                                if(frame.Mid==15)
                                {
                                    var progress=o.Guide>0?o.Guide:o.Save!=0?ctx.State.Snapshot().Int("guide",4):guideSub;
                                    enterBody=Wire.Cat(Wire.Ld(2,Wire.Cat(Wire.Vi(1,6),Wire.Vi(2,(ulong)runtime.Clock.UnixSeconds))),Wire.Ld(2,Wire.Cat(Wire.Vi(1,25),Wire.Vi(2,(ulong)progress))));
                                }
                                await writer.SendAsync(frame.Mid,enterBody); await Pause(20);
                            }
                            if(finalOpIdx<0&&enterMid16 is not null) await writer.SendAsync(16,enterMid16);
                        }
                        log.Write($"  [node] variant={o.Variant} chain done ({chain.Length} frames)"); break;
                    }
                    case 20:
                    {
                        var exitReq=Messages.ParseExitLevel(body);
                        var guid=exitReq.Guid; var parts=guid.Split('_'); var levelId=parts.Length>=2&&long.TryParse(parts[1],out var parsed)?parsed:0;
                        var stars=exitReq.Stars; var ok=exitReq.Success; var kill=exitReq.KillCount;
                        var jobKillNote=exitReq.KillCountByJob.Count>0
                            ?" killByJob={"+string.Join(",",exitReq.KillCountByJob.OrderBy(kv=>kv.Key).Select(kv=>$"{kv.Key}:{kv.Value}"))+"}"
                            :"";
                        log.Write($"  [exit] ExitLevel ok={PyFormat.Bool(ok)} level={levelId} kill={kill}{jobKillNote} stars={stars.Count(x=>x!=0)}/{(stars.Length!=0?stars.Length:3)} guid={guid}");
                        if(o.Save!=0&&o.TutorialReward!=0&&!ctx.Battle.ValidateExit(levelId,isTraining:false,ok,stars,out var exitErr))
                        {
                            log.Write($"  [exit] rejected level={levelId}: rc={exitErr} (failTask={PyFormat.Bool(ctx.Battle.SawFailTask)} succTask={PyFormat.Bool(ctx.Battle.SawSuccessTask)})");
                            await runtime.Settler.SendExitRejectAsync(writer,levelId,guid,body,exitErr,ctx);
                            break;
                        }
                        var activeUnits=ctx.Battle.ActiveLevelId==levelId&&ctx.Battle.ActiveUnitIds.Length>0?ctx.Battle.ActiveUnitIds:null;
                        var enterRecorded=ctx.Battle.ActiveLevelId==levelId&&ctx.Battle.EnterEventRecorded;
                        await runtime.Settler.SettleAsync(writer,levelId,ok,kill,stars,clientGuid:guid,echo:body,killByJob:exitReq.KillCountByJob,activeUnits:activeUnits,enterEventRecorded:enterRecorded,ctx:ctx);
                        ctx.Battle.Clear(); battleStuck=0; battleLast=null;
                        break;
                    }
                    case 22:
                        var raffleReq=Messages.ParseRaffle(body);
                        var gid=raffleReq.GachaId; var count=raffleReq.Count; log.Write($"  [raffle] draw gacha={gid} count={count} free={PyFormat.Bool(raffleReq.IsFree)} discount={PyFormat.Bool(raffleReq.IsDiscount)} body={hex}");
                        var before22=SnapshotUnlockedHeads();
                        var draw=runtime.Gacha.Draw(ctx.State,gid,count,o.RaffleMode!=0,log.Write,raffleReq.IsFree,raffleReq.IsDiscount,ctx.Activities);
                        if(draw.ReturnCode!=0) log.Write($"  [raffle] rejected gacha={gid} rc={draw.ReturnCode}");
                        else index=J.Str(draw.Variants.Get("idx","no")) switch { "0"=>0,"1"=>1,_=>ctx.State.Snapshot().Int("raffleNo",1) };
                        await writer.SendManyAsync(draw.Frames);
                        if(draw.ReturnCode==0) log.Write($"  [raffle] -> frames={PyFormat.List(draw.Frames.Select(f=>f.Mid).ToArray())} lens={PyFormat.List(draw.Frames.Select(f=>f.Body.Length).ToArray())}");
                        if(draw.ReturnCode==0&&o.Save!=0) await SendTaskDeltaAsync(ctx,writer,log,(d,t)=>t.OnRaffle(d,count));
                        if(draw.ReturnCode==0) await PushUnlockedHeadDiffAsync(before22);
                        break;
                    case 55:
                        var exchangeGid=(long)N(1); var exchangeIndex=N(2); log.Write($"  [patio] exchange request gacha={exchangeGid} index={exchangeIndex} body={hex}");
                        index=exchangeIndex>long.MaxValue?long.MaxValue:(long)exchangeIndex;
                        var before55=SnapshotUnlockedHeads();
                        var exchange=runtime.Gacha.Exchange(ctx.State,exchangeGid,exchangeIndex>long.MaxValue?long.MaxValue:(long)exchangeIndex,o.RaffleMode!=0,log.Write);
                        if(exchange.ReturnCode!=0) log.Write($"  [patio] rejected gacha={exchangeGid} index={exchangeIndex} rc={exchange.ReturnCode}");
                        await writer.SendManyAsync(exchange.Frames);
                        if(exchange.ReturnCode==0)
                        {
                            var coin=runtime.Gacha.GetPool(exchangeGid)?.Int("patioCoin",Consts.PATIO_COIN_ITEM)??0;
                            var balance=ctx.State.Snapshot().Map("items").Get(PlayerState.Key(coin)) is List<object?> bl&&bl.Count>0?bl[0]:0L;
                            log.Write($"  [patio] success gacha={exchangeGid} index={exchangeIndex} cid={exchange.Drawn[0]} point_left({coin})={balance} -> frames={PyFormat.List(exchange.Frames.Select(f=>f.Mid).ToArray())}");
                            await PushUnlockedHeadDiffAsync(before55);
                        }
                        break;
                    case 176:
                        var page=N(1); var logGid=N(2); log.Write($"  [raffle_log] request page={page} gacha={logGid} body={hex}");
                        var vv=runtime.Hot.ReadRaffleVariants(); var logMid=int.Parse(J.Str(vv.Get("logmid",177L)),CultureInfo.InvariantCulture);
                        var logAck=J.Str(vv.Get("logack","first")); var pageSize=int.Parse(J.Str(vv.Get("logpage",10L)),CultureInfo.InvariantCulture);
                        var records=ctx.State.Snapshot().List("raffleLogs").Cast<OrderedMap>().Where(r=>logGid==0||J.UInt(r.Get("gachaId",0L))==logGid).OrderByDescending(r=>r.Int("no")).ToArray();
                        var start=page*(ulong)Math.Max(0,pageSize); var slice=start>(ulong)records.Length?[]:records.Skip((int)start).Take(Math.Max(0,pageSize)).Cast<object?>().ToList();
                        var recordBody=Messages.BuildMidRaffleLog(slice); var batch=new List<GachaEngine.Message>();
                        if(logAck=="first")batch.Add(new(10,Wire.Vi(1,176))); batch.Add(new(logMid,recordBody)); if(logAck=="last")batch.Add(new(10,Wire.Vi(1,176)));
                        await writer.SendManyAsync(batch); log.Write($"  [raffle_log] total={records.Length} slice={slice.Count} page={page} logmid={logMid} ack={logAck} -> frames={PyFormat.List(batch.Select(f=>f.Mid).ToArray())} pb_len={recordBody.Length}"); break;
                    case 27:
                    {
                        Teams.CreateTeamReq? createReq=null;
                        try { createReq=Teams.ParseCreateTeam(body); }
                        catch(Exception error) when(error is FormatException or OverflowException) { log.Write($"  [team] parse error {error.Message} body={hex}"); }
                        if(createReq is null) { await writer.SendAsync(10,Messages.BuildMid10(27,Consts.OP_TEAM_CREATE_INDEX_ERROR)); break; }
                        var team=createReq.Team; var teamPage=createReq.Page;
                        log.Write($"  [team] save page={teamPage} index={team.Index} name='{team.Name}' icon={team.Icon} commander={team.Commander} units={PyFormat.List(team.UnitIds)} skills={PyFormat.List(team.PlayerSkills)}");
                        var outcome=StateAccess.Run(()=>
                        {
                            var res=TeamService.SaveTeam(
                                ctx.State.Data,
                                team,
                                teamPage,
                                strictValidate:o.Save!=0&&o.TutorialReward!=0,
                                saveEnabled:o.Save!=0,
                                replayBaseline:()=>
                                {
                                    var frame26=(o.NoPatch18?runtime.Replay.All:runtime.Replay.State).FirstOrDefault(f=>ReplayFrames.Mid(f)==26);
                                    return frame26 is { Length: >2 }?Teams.LoadFromMid26(frame26[2..]):Teams.LoadFromMid26(officialBody());
                                });
                            if(res.ResultCode==Consts.OP_OK&&o.Save!=0) ctx.State.SaveUnderLock();
                            return res;
                        });
                        if(outcome.ResultCode!=Consts.OP_OK) log.Write($"  [team] rejected page={teamPage} index={team.Index} rc={outcome.ResultCode}");
                        else log.Write($"  [team] saved page={teamPage} index={team.Index} -> frames={PyFormat.List(outcome.Frames.Select(f=>f.Mid).ToArray())}");
                        await writer.SendManyAsync(outcome.Frames);
                        break;
                    }
                    case 46:
                    {
                        Messages.SetPvpTeamReq? defReq=null;
                        try { defReq=Messages.ParseSetDefenceTeamForPvp(body); }
                        catch(FormatException ex) { log.Write($"  [pvp] parse defence error {ex.Message} body={hex}"); }
                        if(defReq is null) { await writer.SendAsync(10,Messages.BuildMid10(46,Consts.OP_PVP_TEAM_DATA_NOT_EXIST)); break; }
                        var res46=StateAccess.Run(()=>
                        {
                            var outcome=TeamService.SetDefenceTeamForPvp(ctx.State.Data,defReq,runtime.Replay.PvpBody,o.Save!=0);
                            if(outcome.ResultCode==Consts.OP_OK&&o.Save!=0) ctx.State.SaveUnderLock();
                            return outcome;
                        });
                        log.Write($"  [pvp] set defence commander={defReq.Commander} units={PyFormat.List(defReq.UnitIds)} rc={res46.ResultCode}");
                        await writer.SendManyAsync(res46.Frames);
                        break;
                    }
                    case 190:
                    {
                        Messages.SetPvpTeamReq? atkReq=null;
                        try { atkReq=Messages.ParseSetAtkTeamForPvp(body); }
                        catch(FormatException ex) { log.Write($"  [pvp] parse atk error {ex.Message} body={hex}"); }
                        if(atkReq is null) { await writer.SendAsync(10,Messages.BuildMid10(190,Consts.OP_PVP_TEAM_DATA_NOT_EXIST)); break; }
                        var res190=StateAccess.Run(()=>
                        {
                            var outcome=TeamService.SetAtkTeamForPvp(ctx.State.Data,atkReq,runtime.Replay.PvpBody,o.Save!=0);
                            if(outcome.ResultCode==Consts.OP_OK&&o.Save!=0) ctx.State.SaveUnderLock();
                            return outcome;
                        });
                        log.Write($"  [pvp] set atk commander={atkReq.Commander} units={PyFormat.List(atkReq.UnitIds)} rc={res190.ResultCode}");
                        await writer.SendManyAsync(res190.Frames);
                        break;
                    }
                    case 47:
                    {
                        var res47=runtime.Pvp.GetInformation(ctx.State,o.Save!=0);
                        log.Write($"  {res47.LogLine}");
                        await writer.SendManyAsync(res47.Frames);
                        break;
                    }
                    case 49:
                    {
                        var startReq=Messages.ParsePvpStart(body);
                        var res49=runtime.Pvp.StartBattle(ctx.State,startReq.RivalId,o.Save!=0);
                        log.Write($"  {res49.LogLine}");
                        await writer.SendManyAsync(res49.Frames);
                        break;
                    }
                    case 50:
                    {
                        var pvpResReq=Messages.ParsePvpResult(body);
                        var res50=runtime.Pvp.SubmitResult(ctx.State,pvpResReq,o.Save!=0);
                        log.Write($"  {res50.LogLine}");
                        await writer.SendManyAsync(res50.Frames);
                        if(res50.OpResult==Consts.OP_OK&&o.Save!=0)
                            await SendTaskDeltaAsync(ctx,writer,log,(d,t)=>t.OnPvpBattle(d,pvpResReq.IsWin));
                        break;
                    }
                    case 52:
                    {
                        var res52=runtime.Pvp.GetRecords(ctx.State);
                        log.Write($"  {res52.LogLine}");
                        await writer.SendManyAsync(res52.Frames);
                        break;
                    }
                    case 53:
                    {
                        var orderReq=Messages.ParsePvpOrderList(body);
                        var res53=runtime.Pvp.GetOrderList(ctx.State,orderReq);
                        log.Write($"  {res53.LogLine}");
                        await writer.SendManyAsync(res53.Frames);
                        break;
                    }
                    case 178:
                    {
                        var res178=runtime.Pvp.MarkSeasonViewed(ctx.State,o.Save!=0);
                        log.Write($"  {res178.LogLine}");
                        await writer.SendManyAsync(res178.Frames);
                        break;
                    }
                    case 198:
                    {
                        var assistVehicleId=Messages.ParseSetAssistVehicle(body);
                        var res198=StateAccess.Run(()=>
                        {
                            var outcome=TeamService.SetAssistVehicle(ctx.State.Data,assistVehicleId,o.Save!=0);
                            if(outcome.ResultCode==Consts.OP_OK&&o.Save!=0) ctx.State.SaveUnderLock();
                            return outcome;
                        });
                        log.Write($"  [team] set assist vehicle={assistVehicleId} rc={res198.ResultCode}");
                        await writer.SendManyAsync(res198.Frames);
                        break;
                    }
                    case 45:
                    {
                        Messages.PlayerSkillUpgradeReq? psReq=null;
                        try { psReq=Messages.ParsePlayerSkillUpgrade(body); }
                        catch(Exception error) when(error is FormatException or OverflowException) { log.Write($"  [skill] parse upgrade error {error.Message} body={hex}"); }
                        if(psReq is null) { await writer.SendAsync(10,Messages.BuildMid10(45,Consts.OP_PLAYER_SKILL_PARAM_ERROR)); break; }
                        var psReply=ctx.PlayerSkills.Upgrade(psReq,o.Save!=0);
                        log.Write($"  {psReply.LogLine}");
                        await writer.SendManyAsync(psReply.Frames);
                        break;
                    }
                    case 32:
                        log.Write($"  [mail] request count body={hex[..Math.Min(40,hex.Length)]}");
                        var mailBody=o.MailMode!=0?ctx.Mail.BuildMid33():runtime.Replay.MailBody; await writer.SendAsync(33,mailBody);
                        if(o.MailMode!=0)log.Write($"  [mail] -> mid=33 custom len={mailBody.Length} mails={ctx.Mail.Load().Count}");
                        await Pause(50); await writer.SendAsync(10,Wire.Vi(1,32)); break;
                    case 34:
                        var mailId=FirstVarint(body); log.Write($"  [mail] open id={mailId}"); if(o.MailMode!=0&&mailId!=0)ctx.Mail.MarkRead(mailId);
                        await writer.SendAsync(10,Wire.Vi(1,34)); break;
                    case 38:
                        var mailIds=new List<ulong>();
                        try { foreach(var f in Wire.Walk(body)) if(f.Number==1) { if(f.Type==2)mailIds.AddRange(Wire.Unpack(f.Bytes)); else if(f.Type==0)mailIds.Add(f.NumberValue); } }
                        catch(Exception error) { log.Write($"  [mail] claim parse error {error.Message} body={hex}"); }
                        log.Write($"  [mail] claim body={hex[..Math.Min(80,hex.Length)]} ids={PyFormat.List(mailIds)}");
                        if(o.MailMode!=0&&mailIds.Count>0)
                        {
                            var before38=SnapshotUnlockedHeads();
                            var claim=ctx.Mail.Claim(ctx.State,mailIds,convertVehicles:o.TutorialReward!=0);
                            log.Write($"  [mail] -> granted [{string.Join(", ",claim.Granted.Select(g=>$"({g.Id}, {g.Count})"))}] items_total={ctx.State.Snapshot().Map("items").Count}");
                            if(claim.Props is not null) { await writer.SendAsync(11,claim.Props); await Pause(50); }
                            if(claim.Characters is not null) { await writer.SendAsync(13,claim.Characters); await Pause(50); }
                            if(claim.Vehicles is not null) { await writer.SendAsync(13,claim.Vehicles); await Pause(50); }
                            if(claim.Items is not null) { await writer.SendAsync(12,claim.Items); await Pause(50); }
                            if(claim.Mails is not null) { await writer.SendAsync(33,claim.Mails); log.Write("  [mail] -> mid=33 refresh after claim"); await Pause(50); }
                            if(o.Save!=0&&claim.Granted.Length>0)
                            {
                                var bpChanged=false;
                                byte[]? bpMid15=null;
                                byte[]? bpMid12=null;
                                await SendTaskDeltaAsync(ctx,writer,log,(d,t)=>{foreach(var (gid,gcount) in claim.Granted){
                                    t.OnItemAdded(d,gid,gcount);
                                    var bpRes=BattlePassService.ConsumeExpItems(d,gid,gcount);
                                    if(bpRes.Gained>0||bpRes.NewLevel!=bpRes.OldLevel) bpChanged=true;
                                }
                                if(bpChanged)
                                {
                                    var bpLogic=d.Map("logic");
                                    bpMid15=Messages.BuildMid15(new OrderedMap{["14"]=bpLogic.Int("14"),["17"]=bpLogic.Int("17"),["20"]=bpLogic.Int("20")},isAll:0);
                                    bpMid12=Messages.BuildMid12ForState(d);
                                }});
                                if(bpMid12 is not null) await writer.SendAsync(12,bpMid12);
                                if(bpMid15 is not null) await writer.SendAsync(15,bpMid15);
                            }
                            await PushUnlockedHeadDiffAsync(before38);
                        }
                        await writer.SendAsync(10,Wire.Vi(1,38)); break;
                    case 39:
                    {
                        var delMailId=Messages.ParseDeleteMail(body);
                        log.Write($"  [mail] delete id={delMailId}");
                        if(o.MailMode!=0)
                        {
                            var delRes=ctx.Mail.Delete(delMailId);
                            log.Write($"  [mail] -> deleted [{string.Join(", ",delRes.DeletedIds)}] mid=33 len={delRes.Mails.Length}");
                            await writer.SendAsync(33,delRes.Mails);
                        }
                        await writer.SendAsync(10,Wire.Vi(1,39));
                        break;
                    }
                    case 63:
                        var lid=(long)N(1); var rawSweepCount=N(3,1);
                        var sweepCount=rawSweepCount==0?1L:rawSweepCount>(ulong)long.MaxValue?long.MaxValue:(long)rawSweepCount;
                        log.Write($"  [sweep] level={lid} count={sweepCount}");
                        if(o.SweepSettle==0)
                        {
                            var oracleRc=StateAccess.Run(()=>
                            {
                                if(o.Save==0||lid==0)return 0;
                                var data=ctx.State.Data; var rec=data.Map("levels").Get(PlayerState.Key(lid)) as List<object?>;
                                if(rec is null||!J.Truth(rec[0]))return 79;
                                if(((List<object?>)rec[1]!).Count(J.Truth)<3)return 80;
                                return 0;
                            });
                            if(oracleRc!=0)
                            {
                                log.Write($"  [sweep] rejected level={lid} rc={oracleRc}");
                                await writer.SendAsync(10,Wire.Cat(Wire.Vi(1,63),Wire.Vi(2,(ulong)oracleRc))); break;
                            }
                            StateAccess.Run(()=>{ if(o.Save!=0&&lid!=0){ctx.State.Data.Map("items");PlayerState.AddItem(ctx.State.Data,1,100*sweepCount,0);ctx.State.SaveUnderLock();log.Write($"  [save] sweep level {lid} x{sweepCount}, P={J.Int(ctx.State.Data.Map("items").List("1")[0])}");} });
                            await writer.SendAsync(10,Wire.Vi(1,63)); break;
                        }
                        var rc=StateAccess.Run(()=>
                        {
                            if(o.Save!=0&&lid!=0)
                            {
                                var okGate=StageService.ValidateSweepGate(ctx.State.Data,lid,sweepCount,runtime.Clock.UtcNow,out var gateRc,out var periodChanged,ctx.Activities);
                                if(periodChanged) ctx.State.SaveUnderLock();
                                return okGate?Consts.OP_OK:gateRc;
                            }
                            return lid!=0&&!ActorLevelTable.TryValidateSweep(lid,sweepCount,out var opErr)?opErr:0;
                        });
                        if(rc!=0)
                        {
                            log.Write($"  [sweep] rejected level={lid} rc={rc}");
                            await writer.SendAsync(10,Wire.Cat(Wire.Vi(1,63),Wire.Vi(2,(ulong)rc))); break;
                        }
                        await runtime.Settler.SweepAsync(writer,lid,sweepCount,ctx); break;
                    case 140:
                    {
                        var avatar=(long)N(1); log.Write($"  [avatar] set avatar id={avatar} mode={o.AvatarMode}");
                        if(o.TutorialReward==0)
                        {
                            if(o.Save!=0&&avatar!=0) { ctx.State.Mutate(d=>d.Map("props")["13"]=avatar,true); log.Write($"  [save] avatar={avatar}"); }
                            if(o.AvatarMode is "op" or "op+base") { await writer.SendAsync(10,Wire.Vi(1,140)); await Pause(150); }
                            if(o.AvatarMode=="op+base") { await writer.SendAsync(11,[0x12,1,13,0x1a,1,checked((byte)avatar)]); await Pause(150); }
                            if(o.AvatarMode=="echo")await writer.SendAsync(140,Wire.Vi(1,(ulong)avatar));
                            break;
                        }
                        if(avatar is not (Consts.AVATAR_LONG_HAIR or Consts.AVATAR_SHORT_HAIR))
                        {
                            log.Write($"  [avatar] rejected invalid avatar id={avatar}");
                            await writer.SendAsync(10,Messages.BuildMid10(140,1));
                            break;
                        }
                        if(o.Save!=0) { ctx.State.Mutate(d=>d.Map("props")[PlayerState.Key(Consts.PROP_AVATAR)]=avatar,true); log.Write($"  [save] avatar={avatar}"); }
                        if(o.AvatarMode=="echo")
                        {
                            await writer.SendAsync(140,Wire.Vi(1,(ulong)avatar));
                            break;
                        }
                        var avatarDelta=Messages.BuildMid11(new OrderedMap{ [PlayerState.Key(Consts.PROP_AVATAR)]=avatar },new OrderedMap(),isAll:0);
                        await writer.SendAsync(11,avatarDelta);
                        await writer.SendAsync(10,Messages.BuildMid10(140));
                        break;
                    }
                    case 14:
                        var upReq=Messages.ParseUpgradeCharacter(body);
                        if(upReq.UpgradeType==Consts.UT_NONE)
                        {
                            var cid=upReq.CharacterId; var target=upReq.TargetLevel; log.Write($"  [char] upgrade cid={cid} type=0 target={target} body={hex}");
                            var upgraded=StateAccess.Run(()=>
                            {
                                var data=ctx.State.Data; if(cid==0||o.Save!=0&&!data.Map("chars").ContainsKey(PlayerState.Key(cid)))return 1;
                                if(o.Save!=0)
                                {
                                    var rec=data.Map("chars").List(PlayerState.Key(cid)).Concat(Enumerable.Repeat<object?>(0L,9)).ToArray(); var old=J.Truth(rec[1])?J.Int(rec[1]):1;
                                    var nextLevel=target>old?target:old; rec[0]=0L; rec[1]=nextLevel; data.Map("chars")[PlayerState.Key(cid)]=rec.Take(9).ToList(); ctx.State.SaveUnderLock();
                                    log.Write($"  [char] {cid} level {old} -> {nextLevel} (saved)");
                                }
                                return 0;
                            });
                            await writer.SendAsync(10,Wire.Cat(Wire.Vi(1,14),upgraded==0?[]:Wire.Vi(2,(ulong)upgraded)));
                            if(o.Save!=0&&upgraded==0)
                            {
                                var data=ctx.State.Snapshot(); var characters=Messages.BuildMid13(data.Map("chars"),PlayerState.AllVehiclesRaw(data),1);
                                await writer.SendAsync(13,characters); log.Write($"  [char] sent mid=13 isAll=1 len={characters.Length}");
                                var items=Messages.BuildMid12ForState(data); await writer.SendAsync(12,items); log.Write($"  [char] sent mid=12 items={data.Map("items").Count} len={items.Length}");
                            }
                            break;
                        }
                        var cultService=new CultivationService(runtime.Cultivation,runtime.Clock,runtime.ShopConfig,ctx.Mail);
                        var upReply=cultService.UpgradeCharacter(ctx.State,upReq,o.Save!=0);
                        log.Write($"  {upReply.LogLine}");
                        await writer.SendManyAsync(upReply.Frames);
                        break;
                    case 28:
                        var before28=SnapshotUnlockedHeads();
                        var cult28=new CultivationService(runtime.Cultivation,runtime.Clock,runtime.ShopConfig,ctx.Mail);
                        var useReply=cult28.UseItem(ctx.State,Messages.ParseUseItem(body),o.Save!=0);
                        log.Write($"  {useReply.LogLine}");
                        await SendWithAvatarDiffAsync(useReply.OpResult==0?before28:null,useReply.Frames);
                        break;
                    case 145:
                        var before145=SnapshotUnlockedHeads();
                        var cult145=new CultivationService(runtime.Cultivation,runtime.Clock,runtime.ShopConfig,ctx.Mail);
                        var usesReply=cult145.UseItems(ctx.State,Messages.ParseUseItems(body),o.Save!=0);
                        log.Write($"  {usesReply.LogLine}");
                        await SendWithAvatarDiffAsync(usesReply.OpResult==0?before145:null,usesReply.Frames);
                        break;
                    case 58:
                        var cult58=new CultivationService(runtime.Cultivation,runtime.Clock,runtime.ShopConfig,ctx.Mail);
                        var exReply=cult58.ExchangeItem(ctx.State,Messages.ParseExchangeItem(body),o.Save!=0);
                        log.Write($"  {exReply.LogLine}");
                        await writer.SendManyAsync(exReply.Frames);
                        break;
                    case 169:
                        var cult169=new CultivationService(runtime.Cultivation,runtime.Clock,runtime.ShopConfig,ctx.Mail);
                        var disReply=cult169.DisassembleItem(ctx.State,Messages.ParseDisassembleItem(body),o.Save!=0);
                        log.Write($"  {disReply.LogLine}");
                        await writer.SendManyAsync(disReply.Frames);
                        break;
                    case 87:
                        var cult87=new CultivationService(runtime.Cultivation,runtime.Clock,runtime.ShopConfig,ctx.Mail);
                        var chkReply=cult87.CheckCharacter(ctx.State,Messages.ParseCheckCharacter(body),o.Save!=0);
                        log.Write($"  {chkReply.LogLine}");
                        await writer.SendManyAsync(chkReply.Frames);
                        break;
                    case 135:
                    {
                        var before135=SnapshotUnlockedHeads();
                        var strictSignUnlock=o.Save!=0&&(o.TutorialReward!=0||StateAccess.Run(()=>TaskService.IsActive(ctx.State.Data)));
                        var signReply=DailySignService.Sign(ctx.State,runtime.Clock.UtcNow,o.Save!=0,strictSignUnlock,ctx.Mail,BattlePassService.ResolveTargetSeason(o));
                        log.Write($"  {signReply.LogLine}");
                        await SendWithAvatarDiffAsync(signReply.OpResult==Consts.OP_OK&&!signReply.AlreadySigned?before135:null,signReply.Frames);
                        break;
                    }
                    case 17:
                    {
                        var nickname=""; var sceneType=0L;
                        foreach(var f in Wire.Walk(body))
                        {
                            if(f.Number==1&&f.Type==2) nickname=Utf8.DecodeIgnore(f.Bytes);
                            else if(f.Number==2&&f.Type==0) sceneType=(long)f.NumberValue;
                        }
                        log.Write($"  [name] Clt_G_SetNickname nick='{nickname}' sceneType={sceneType}");
                        if(o.TutorialReward==0)
                        {
                            if(o.Save!=0&&nickname.Length>0) { ctx.State.Mutate(d=>d.Map("sprops")["2"]=nickname,true); log.Write($"  [save] updated sprops[2]='{nickname}'"); }
                            await writer.SendAsync(10,[8,17]); await Pause(50);
                            var actor=o.Save!=0?ctx.State.Snapshot():new OrderedMap{["props"]=new OrderedMap(),["sprops"]=new OrderedMap{["2"]=nickname}};
                            var actorBody=Messages.BuildMid11(actor.Map("props"),actor.Map("sprops"),o.Save!=0?1:0); await writer.SendAsync(11,actorBody);
                            log.Write($"  [name] sent mid=10 and mid=11 len={actorBody.Length}");
                            if(o.Save!=0&&nickname.Length>0) await SendTaskDeltaAsync(ctx,writer,log,(d,t)=>t.OnNicknameChanged(d));
                            break;
                        }
                        var nickInvalid=string.IsNullOrWhiteSpace(nickname)||nickname.Length>32||nickname.Any(ch=>ch<0x20||ch==0x7F);
                        if(nickInvalid)
                        {
                            log.Write($"  [name] rejected invalid nick='{nickname}'");
                            await writer.SendAsync(10,Messages.BuildMid10(17,Consts.OP_TXT_INVALID));
                            break;
                        }
                        var deltaProps=new OrderedMap();
                        var deltaSprops=new OrderedMap{ [PlayerState.Key(Consts.PROP_NICKNAME)]=nickname };
                        if(sceneType==Consts.SET_NICK_LOBBY)
                            deltaProps[PlayerState.Key(Consts.PROP_SET_NICK_TIME)]=runtime.Clock.UnixSeconds;
                        if(o.Save!=0)
                        {
                            ctx.State.Mutate(d=>
                            {
                                d.Map("sprops")[PlayerState.Key(Consts.PROP_NICKNAME)]=nickname;
                                if(sceneType==Consts.SET_NICK_LOBBY)
                                    d.Map("props")[PlayerState.Key(Consts.PROP_SET_NICK_TIME)]=runtime.Clock.UnixSeconds;
                            },true);
                            runtime.Accounts.UpdateNicknameIfPresent(ctx.ActorId,nickname);
                            log.Write($"  [save] updated sprops[2]='{nickname}' sceneType={sceneType}");
                        }
                        var nickBody=Messages.BuildMid11(deltaProps,deltaSprops,isAll:0);
                        await writer.SendAsync(11,nickBody);
                        if(o.Save!=0) await SendTaskDeltaAsync(ctx,writer,log,(d,t)=>t.OnNicknameChanged(d));
                        await writer.SendAsync(10,Messages.BuildMid10(17));
                        log.Write($"  [name] sent mid=11 len={nickBody.Length} and mid=10");
                        break;
                    }
                    case 24:
                        log.Write($"  [star-reward] Clt_G_GroupReward group={N(1)} star={N(2)} body={hex}");
                        await runtime.Settler.ClaimStarRewardAsync(writer,24,N(1),N(2),ctx); break;
                    case 180:
                        log.Write($"  [star-reward] Clt_G_LevelStarReward level={N(1)} star={N(2)} body={hex}");
                        await runtime.Settler.ClaimStarRewardAsync(writer,180,N(1),N(2),ctx); break;
                    // ---- 任务 / 战令 / 名片 ------------------------------------
                    case 40:
                    {
                        var before40 = SnapshotUnlockedHeads();
                        var taskId = Messages.ParseTaskClaim(body);
                        log.Write($"  [task] claim id={taskId}");
                        await SendWithAvatarDiffAsync(before40, ctx.Tasks.ClaimTask(taskId, o.Save!=0));
                        break;
                    }
                    case 136:
                    {
                        var before136 = SnapshotUnlockedHeads();
                        var (taskType, activityId, taskTypes) = Messages.ParseTaskClaimAll(body);
                        log.Write($"  [task] claim-all type={taskType} activity={activityId} types={PyFormat.List(taskTypes)}");
                        var reply136 = TaskProtocol.IsActivityClaimRequest(taskType, activityId, taskTypes)
                            ? ctx.Activities.ClaimActivityTasks(activityId, o.Save!=0)
                            : ctx.Tasks.ClaimAll(taskType, activityId, taskTypes, o.Save!=0);
                        await SendWithAvatarDiffAsync(before136, reply136);
                        break;
                    }
                    case 142:
                    {
                        var before142 = SnapshotUnlockedHeads();
                        var (activityId, param) = Messages.ParseTwoUInt(body);
                        log.Write($"  [activity] request id={activityId} param={param}");
                        await SendWithAvatarDiffAsync(before142, ctx.Activities.HandleActivityRequest(activityId, param, o.Save!=0));
                        break;
                    }
                    case 193:
                    {
                        var rankReq = Messages.ParseActivityRank(body);
                        log.Write($"  [activity-rank] request id={rankReq.ActivityId} offset={rankReq.Offset} count={rankReq.Count}");
                        await writer.SendManyAsync(ctx.Activities.GetActivityRank(rankReq, o.Save!=0));
                        break;
                    }
                    case 146:
                    {
                        var mask = Messages.ParseFirstUInt(body);
                        log.Write($"  [lock] set mask={mask}");
                        await writer.SendManyAsync(ctx.Tasks.SetLockStatus(mask, o.Save!=0));
                        break;
                    }
                    case 179:
                    {
                        var (eventId, eventCount) = Messages.ParseTwoUInt(body);
                        log.Write($"  [task-event] id={eventId} count={eventCount}");
                        await writer.SendManyAsync(ctx.Tasks.ReportEventCount(eventId, eventCount, o.Save!=0));
                        break;
                    }
                    case 184:
                    {
                        var (scene, sceneCount) = Messages.ParseTwoUInt(body);
                        log.Write($"  [interaction] scene={scene} count={sceneCount}");
                        await writer.SendManyAsync(ctx.Tasks.Interaction(scene, sceneCount, o.Save!=0));
                        break;
                    }
                    case 91:
                        log.Write("  [battlepass] claim all rewards");
                        await writer.SendManyAsync(BattlePassService.ClaimAll(ctx.State, o.Save!=0, BattlePassService.ResolveTargetSeason(o)).Frames); break;
                    case 93:
                    {
                        var (levels, cost) = Messages.ParseTwoUInt(body);
                        log.Write($"  [battlepass] buy levels={levels} cost={cost}");
                        await writer.SendManyAsync(BattlePassService.BuyLevel(ctx.State, levels, cost, o.Save!=0, BattlePassService.ResolveTargetSeason(o)).Frames); break;
                    }
                    case 181:
                        log.Write("  [battlepass] season view");
                        await writer.SendManyAsync(BattlePassService.MarkViewed(ctx.State, o.Save!=0, BattlePassService.ResolveTargetSeason(o)).Frames); break;
                    case 182:
                    {
                        var bpMailReply = BattlePassService.ClaimMailItems(ctx.State, ctx.Mail, o.Save!=0, BattlePassService.ResolveTargetSeason(o));
                        log.Write($"  {bpMailReply.LogLine}");
                        await writer.SendManyAsync(bpMailReply.Frames); break;
                    }
                    case 195:
                    {
                        var actorId = Messages.ParseFirstUInt(body);
                        log.Write($"  [card] request actor={actorId}");
                        await writer.SendManyAsync(ctx.Tasks.PlayerCard(actorId));
                        break;
                    }
                    case 197:
                    {
                        var background = Messages.ParseFirstUInt(body);
                        log.Write($"  [card] set background={background}");
                        await writer.SendManyAsync(ctx.Tasks.SetPlayerCard(background, o.Save!=0));
                        break;
                    }
                    case 168:
                    {
                        var trainTeamReq=Messages.ParseCreateTrainingTeam(body);
                        var trRes=StateAccess.Run(()=>
                        {
                            var res=StageService.CreateTrainingTeam(ctx.State.Data,trainTeamReq.TrainingId,trainTeamReq.Units,trainTeamReq.PlayerSkillIds,o.Save!=0);
                            if(res.ResultCode==Consts.OP_OK&&o.Save!=0) ctx.State.SaveUnderLock();
                            return res;
                        });
                        log.Write($"  [training] create_team id={trainTeamReq.TrainingId} level={trRes.LevelId} units={trainTeamReq.Units.Length} skills={trainTeamReq.PlayerSkillIds.Length} rc={trRes.ResultCode}");
                        await writer.SendAsync(10,Messages.BuildMid10(168,trRes.ResultCode));
                        break;
                    }
                    case 159:
                    {
                        var trainingLevel = Messages.ParseFirstUInt(body);
                        log.Write($"  [training] enter level={trainingLevel}");
                        var (trEnterRc,trUnits,trMid16,trRecorded)=StateAccess.Run(()=>
                        {
                            if(o.Save!=0&&o.TutorialReward!=0&&trainingLevel!=0&&!StageService.ValidateTrainingEnter(ctx.State.Data,trainingLevel,runtime.Clock.UnixSeconds,out var trErr))
                                return (trErr,(long[]?)null,(byte[]?)null,false);
                            long[]? savedUnits=null;
                            byte[]? m16=null;
                            var recorded=false;
                            if(o.Save!=0&&trainingLevel!=0)
                            {
                                var data=ctx.State.Data;
                                data["lastEnterId"]=trainingLevel;
                                if(StageData.TryGetTrainingByLevel(trainingLevel,out var trCfg)&&StageState.GetTrainingTeam(data,trCfg.Id) is { } trTeam)
                                    savedUnits=trTeam.Units.Select(u=>u.UnitId).Where(id=>id>0).ToArray();
                                if(TaskService.IsActive(data))
                                {
                                    var bpSeason=BattlePassService.ResolveTargetSeason(o);
                                    var tracker=new TaskTracker();
                                    var fullSync=TaskService.EnsureSynced(data,ctx.Mail,runtime.Clock.UtcNow,runtime.Clock.UnixSeconds,tracker,bpSeason,evaluate:false).FullSyncNeeded;
                                    var chType=StageData.TryGetChapterForLevel(trainingLevel,out var trCh)?trCh.Type:TaskCfg.ChapterTypeOf(trainingLevel);
                                    tracker.OnEnterLevelType(data,chType,1);
                                    TaskService.EvaluateAll(data,tracker,bpSeason);
                                    m16=TaskService.BuildMid16Frame(data,tracker,fullSync);
                                    recorded=true;
                                }
                                ctx.State.SaveUnderLock();
                            }
                            return (Consts.OP_OK,savedUnits,m16,recorded);
                        });
                        if(trEnterRc!=Consts.OP_OK)
                        {
                            log.Write($"  [training] enter rejected level={trainingLevel} rc={trEnterRc}");
                            await writer.SendAsync(10,Messages.BuildMid10(159,trEnterRc)); break;
                        }
                        ctx.Battle.OnEnter(trainingLevel,0,0,isTraining:true,runtime.Clock.UnixSeconds,trUnits,trRecorded);
                        battleLast=null; battleStuck=0;
                        if(trMid16 is not null) await writer.SendAsync(16,trMid16);
                        await writer.SendAsync(10,Wire.Vi(1,159)); break;
                    }
                    case 160:
                    {
                        var (trainingOk, trainingStars, trainingGuid) = Messages.ParseExitTrainingLevel(body);
                        log.Write($"  [training] exit ok={PyFormat.Bool(trainingOk)} stars={PyFormat.List(trainingStars)} guid={trainingGuid}");
                        var guidParts=trainingGuid.Split('_');
                        var trainingLevel=guidParts.Length>=2&&long.TryParse(guidParts[1],out var parsedId)?parsedId:0L;
                        if(o.TutorialReward!=0&&trainingLevel==0) trainingLevel=ctx.Battle.ActiveLevelId;
                        if(o.Save!=0&&o.TutorialReward!=0&&!ctx.Battle.ValidateExit(trainingLevel,isTraining:true,trainingOk,trainingStars,out var exitErr))
                        {
                            await writer.SendAsync(10,Messages.BuildMid10(160,exitErr));
                            break;
                        }
                        await runtime.Settler.SettleTrainingAsync(writer, trainingOk, trainingStars, trainingLevel, ctx);
                        ctx.Battle.Clear(); battleStuck=0; battleLast=null;
                        break;
                    }
                    // ---- 商店 / 充值 / 月卡 ------------------------------------
                    case 143:
                    {
                        var shopListReply = ctx.Shop.GetShopList(o.Save!=0);
                        log.Write($"  {shopListReply.LogLine}");
                        await writer.SendManyAsync(shopListReply.Frames);
                        break;
                    }
                    case 41:
                    {
                        var shopId = Messages.ParseGetShopContent(body);
                        var shopContentReply = ctx.Shop.GetShopContent(shopId, o.Save!=0);
                        log.Write($"  {shopContentReply.LogLine}");
                        await writer.SendManyAsync(shopContentReply.Frames);
                        break;
                    }
                    case 43:
                    {
                        var before43 = SnapshotUnlockedHeads();
                        var shopPurchaseReq = Messages.ParseShopPurchase(body);
                        var shopPurchaseReply = ctx.Shop.Purchase(shopPurchaseReq, o.Save!=0);
                        log.Write($"  {shopPurchaseReply.LogLine}");
                        await SendWithAvatarDiffAsync(shopPurchaseReply.OpResult == 0 ? before43 : null, shopPurchaseReply.Frames);
                        break;
                    }
                    case 128:
                    {
                        var refreshReq = Messages.ParseRefreshShop(body);
                        var refreshReply = ctx.Shop.RefreshShop(refreshReq, o.Save!=0);
                        log.Write($"  {refreshReply.LogLine}");
                        await writer.SendManyAsync(refreshReply.Frames);
                        break;
                    }
                    case 174:
                    {
                        var prePurchaseReq = Messages.ParseInAppPrePurchase(body);
                        var prePurchaseReply = ctx.Billing.PrePurchase(prePurchaseReq, o.Save!=0);
                        log.Write($"  {prePurchaseReply.LogLine}");
                        await writer.SendManyAsync(prePurchaseReply.Frames);
                        break;
                    }
                    case 56:
                    {
                        var before56 = SnapshotUnlockedHeads();
                        var iapReq = Messages.ParseInAppPurchase(body);
                        var iapReply = ctx.Billing.Purchase(iapReq, o.Save!=0);
                        log.Write($"  {iapReply.LogLine}");
                        await SendWithAvatarDiffAsync(iapReply.OpResult == 0 ? before56 : null, iapReply.Frames);
                        break;
                    }
                    case 67:
                    {
                        var before67 = SnapshotUnlockedHeads();
                        var testIapId = Messages.ParseInAppPurchaseTest(body);
                        var testIapReply = ctx.Billing.PurchaseTest(testIapId, o.Save!=0);
                        log.Write($"  {testIapReply.LogLine}");
                        await SendWithAvatarDiffAsync(testIapReply.OpResult == 0 ? before67 : null, testIapReply.Frames);
                        break;
                    }
                    case 130:
                    {
                        var passId = Messages.ParseClaimMonthlyPassReward(body);
                        var mpReply = ctx.Billing.ClaimMonthlyPassReward(passId, o.Save!=0);
                        log.Write($"  {mpReply.LogLine}");
                        await writer.SendManyAsync(mpReply.Frames);
                        break;
                    }
                    case 172:
                    {
                        var createReq = Messages.ParseCreateDispatchTeam(body);
                        var dReply = ctx.Dispatch.CreateDispatchTeam(createReq, o.Save!=0);
                        log.Write($"  {dReply.LogLine}");
                        await writer.SendManyAsync(dReply.Frames);
                        break;
                    }
                    case 165:
                    {
                        var regionId = Messages.ParseDispatchRegionId(body);
                        var dReply = ctx.Dispatch.Start(regionId, o.Save!=0);
                        log.Write($"  {dReply.LogLine}");
                        await writer.SendManyAsync(dReply.Frames);
                        break;
                    }
                    case 166:
                    {
                        var regionId = Messages.ParseDispatchRegionId(body);
                        var dReply = ctx.Dispatch.Cancel(regionId, o.Save!=0);
                        log.Write($"  {dReply.LogLine}");
                        await writer.SendManyAsync(dReply.Frames);
                        break;
                    }
                    case 167:
                    {
                        var before167 = SnapshotUnlockedHeads();
                        var claimReq = Messages.ParseDispatchClaim(body);
                        var dReply = ctx.Dispatch.Claim(claimReq, o.Save!=0);
                        log.Write($"  {dReply.LogLine}");
                        await SendWithAvatarDiffAsync(dReply.OpResult == 0 ? before167 : null, dReply.Frames);
                        break;
                    }
                    case 173:
                    {
                        var regionId = Messages.ParseDispatchRegionId(body);
                        var dReply = ctx.Dispatch.Accelerate(regionId, o.Save!=0);
                        log.Write($"  {dReply.LogLine}");
                        await writer.SendManyAsync(dReply.Frames);
                        break;
                    }
                    // ---- 玩家基础资料 / 云存储 / 物品红点 ------------------------------
                    case 60:
                    {
                        var headId = Messages.ParseSetHeadicon(body);
                        log.Write($"  [profile] set headicon={headId}");
                        await writer.SendManyAsync(ctx.Profile.SetHeadicon(headId, o.Save!=0));
                        break;
                    }
                    case 65:
                    {
                        var (hasBirthday, birthday, hasDesc, desc) = Messages.ParseSetActorBase(body);
                        log.Write($"  [profile] set actor base hasBday={PyFormat.Bool(hasBirthday)} bday={birthday} hasDesc={PyFormat.Bool(hasDesc)} descLen={desc.Length}");
                        await writer.SendManyAsync(ctx.Profile.SetActorBase(hasBirthday, birthday, hasDesc, desc, o.Save!=0));
                        break;
                    }
                    case 175:
                    {
                        var itemId = Messages.ParseCheckItem(body);
                        log.Write($"  [profile] check item={itemId}");
                        await writer.SendManyAsync(ctx.Profile.CheckItem(itemId, o.Save!=0));
                        break;
                    }
                    case 191:
                    {
                        var entries = Messages.ParseSetStorage(body);
                        log.Write($"  [profile] set storage entries={entries.Count}");
                        await writer.SendManyAsync(ctx.Profile.SetStorage(entries, o.Save!=0));
                        break;
                    }
                    // ---- 载具养成与涂装 ----------------------------------------
                    case 25:
                    {
                        Messages.VehicleUpgradeReq? vUpReq=null;
                        try { vUpReq=Messages.ParseVehicleUpgrade(body); }
                        catch(Exception error) when(error is FormatException or OverflowException) { log.Write($"  [vehicle] parse v1 upgrade error {error.Message} body={hex}"); }
                        if(vUpReq is null) { await writer.SendAsync(10,Messages.BuildMid10(25,Consts.OP_VEHICLE_UPGRADE_PARAM_ERROR)); break; }
                        var vUpReply=ctx.Vehicles.UpgradeLegacy(vUpReq,o.Save!=0);
                        log.Write($"  {vUpReply.LogLine}");
                        await writer.SendManyAsync(vUpReply.Frames);
                        break;
                    }
                    case 68:
                    {
                        var before68=SnapshotUnlockedHeads();
                        Messages.VehicleDevelopmentReq? vDevReq=null;
                        try { vDevReq=Messages.ParseVehicleDevelopment(body); }
                        catch(Exception error) when(error is FormatException or OverflowException) { log.Write($"  [vehicle] parse dev error {error.Message} body={hex}"); }
                        if(vDevReq is null) { await writer.SendAsync(10,Messages.BuildMid10(68,Consts.OP_VEHICLE_DEV_PARAM_ERROR)); break; }
                        var vDevReply=ctx.Vehicles.Develop(vDevReq,o.Save!=0);
                        log.Write($"  {vDevReply.LogLine}");
                        await SendWithAvatarDiffAsync(vDevReply.OpResult==Consts.OP_OK?before68:null,vDevReply.Frames);
                        break;
                    }
                    case 69:
                    {
                        var before69=SnapshotUnlockedHeads();
                        Messages.VehiclePaintReq? vBuyReq=null;
                        try { vBuyReq=Messages.ParseVehiclePaint(body); }
                        catch(Exception error) when(error is FormatException or OverflowException) { log.Write($"  [vehicle] parse buy_paint error {error.Message} body={hex}"); }
                        if(vBuyReq is null) { await writer.SendAsync(10,Messages.BuildMid10(69,Consts.OP_VEHICLE_PAINT_PARAM_ERROR)); break; }
                        var vBuyReply=ctx.Vehicles.BuyPaint(vBuyReq,o.Save!=0);
                        log.Write($"  {vBuyReply.LogLine}");
                        await SendWithAvatarDiffAsync(vBuyReply.OpResult==Consts.OP_OK?before69:null,vBuyReply.Frames);
                        break;
                    }
                    case 70:
                    {
                        Messages.VehiclePaintReq? vSetReq=null;
                        try { vSetReq=Messages.ParseVehiclePaint(body); }
                        catch(Exception error) when(error is FormatException or OverflowException) { log.Write($"  [vehicle] parse set_paint error {error.Message} body={hex}"); }
                        if(vSetReq is null) { await writer.SendAsync(10,Messages.BuildMid10(70,Consts.OP_VEHICLE_PAINT_PARAM_ERROR)); break; }
                        var vSetReply=ctx.Vehicles.SetPaint(vSetReq,o.Save!=0);
                        log.Write($"  {vSetReply.LogLine}");
                        await writer.SendManyAsync(vSetReply.Frames);
                        break;
                    }
                    // ---- 专辑 / 音乐盒 / 图鉴收集 / 礼包码 / 实名 / FB绑定 / GM / 测试初始化 ----
                    case 61:
                    {
                        var albumId=Messages.ParseBuyAlbum(body);
                        var res61=runtime.Misc.BuyAlbum(ctx.State,albumId,o.Save!=0);
                        log.Write($"  {res61.LogLine}");
                        await writer.SendManyAsync(res61.Frames);
                        break;
                    }
                    case 153:
                    {
                        var mbReq=Messages.ParseMusicBoxCollect(body);
                        var res153=runtime.Misc.MusicBoxCollect(ctx.State,mbReq,o.Save!=0);
                        log.Write($"  {res153.LogLine}");
                        await writer.SendManyAsync(res153.Frames);
                        break;
                    }
                    case 158:
                    {
                        var before158=SnapshotUnlockedHeads();
                        var factionId=Messages.ParseCharacterCollectReward(body);
                        var res158=runtime.Misc.ClaimCharacterCollectReward(ctx.State,factionId,o.Save!=0);
                        log.Write($"  {res158.LogLine}");
                        await SendWithAvatarDiffAsync(res158.OpResult==Consts.OP_OK?before158:null,res158.Frames);
                        break;
                    }
                    case 30:
                    case 141:
                    {
                        var beforeGc=SnapshotUnlockedHeads();
                        var giftCode=Messages.ParseGiftCode(body);
                        var resGc=runtime.Misc.RedeemGiftCode(ctx.State,mid,giftCode,o.Save!=0);
                        log.Write($"  {resGc.LogLine}");
                        await SendWithAvatarDiffAsync(resGc.OpResult==Consts.OP_OK?beforeGc:null,resGc.Frames);
                        break;
                    }
                    case 66:
                    {
                        var content=Messages.ParseStringCheck(body);
                        var res66=MiscService.StringCheck(content);
                        log.Write($"  {res66.LogLine}");
                        await writer.SendManyAsync(res66.Frames);
                        break;
                    }
                    case 62:
                    {
                        var authReq=Messages.ParseAdultAuth(body);
                        var res62=runtime.Misc.AdultAuth(ctx.State,authReq,o.Save!=0);
                        log.Write($"  {res62.LogLine}");
                        await writer.SendManyAsync(res62.Frames);
                        break;
                    }
                    case 156:
                    {
                        var bindFbReq=Messages.ParseBindFacebook(body);
                        var curNick156=StateAccess.Run(()=>ctx.State.Data.Map("sprops").Str(PlayerState.Key(Consts.PROP_NICKNAME)));
                        var fbRes=runtime.Accounts.BindFacebook(ctx.ActorId,bindFbReq,ctx.AccountKey,curNick156);
                        log.Write($"  {fbRes.LogLine}");
                        if(fbRes.OpResult==Consts.OP_OK&&o.Save!=0)
                        {
                            StateAccess.Run(()=>
                            {
                                ctx.State.Data.Map("sprops")[PlayerState.Key(Consts.PROP_FACEBOOK)]=fbRes.FacebookAccount;
                                ctx.State.SaveUnderLock();
                            });
                            var deltaProps=new OrderedMap();
                            var deltaSprops=new OrderedMap { [PlayerState.Key(Consts.PROP_FACEBOOK)]=fbRes.FacebookAccount };
                            await writer.SendAsync(11,Messages.BuildMid11(deltaProps,deltaSprops,isAll:0));
                        }
                        await writer.SendAsync(10,Messages.BuildMid10(156,fbRes.OpResult));
                        break;
                    }
                    case 189:
                    {
                        var before189=SnapshotUnlockedHeads();
                        var gmReq=Messages.ParseGmCommand(body);
                        var res189=runtime.Misc.ExecuteGmCommand(ctx.State,gmReq,o.Save!=0);
                        log.Write($"  {res189.LogLine}");
                        await SendWithAvatarDiffAsync(before189,res189.Frames);
                        break;
                    }
                    case 29:
                    {
                        var before29=SnapshotUnlockedHeads();
                        var res29=runtime.Misc.TestInit(ctx.State,o.Save!=0);
                        log.Write($"  {res29.LogLine}");
                        await SendWithAvatarDiffAsync(before29,res29.Frames);
                        break;
                    }
                    // ---- 军团核心（mid=72,74..81,86） ----
                    case 72:
                    {
                        var req72=Messages.ParseLegionList(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.GetLegionList(req72));
                        break;
                    }
                    case 74:
                    {
                        var info74=Messages.ParseLegionDataWrapper(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.CreateLegion(ctx.ActorId,info74,o.Save!=0));
                        break;
                    }
                    case 75:
                    {
                        var info75=Messages.ParseLegionDataWrapper(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.UpdateLegion(ctx.ActorId,info75,o.Save!=0));
                        break;
                    }
                    case 76:
                    {
                        var lgId76=Messages.ParseFirstUInt(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.JoinLegion(ctx.ActorId,lgId76,o.Save!=0));
                        break;
                    }
                    case 77:
                    {
                        var req77=Messages.ParseLegionExamine(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.ExamineJoinLegion(ctx.ActorId,req77,o.Save!=0));
                        break;
                    }
                    case 78:
                    {
                        await SendLegionReplyAsync(writer,log,runtime.Legions.QuitLegion(ctx.ActorId,o.Save!=0));
                        break;
                    }
                    case 79:
                    {
                        var req79=Messages.ParseLegionUpdateMember(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.UpdateMember(ctx.ActorId,req79,o.Save!=0));
                        break;
                    }
                    case 80:
                    {
                        var target80=Messages.ParseFirstUInt(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.DismissMember(ctx.ActorId,target80,o.Save!=0));
                        break;
                    }
                    case 81:
                    {
                        await SendLegionReplyAsync(writer,log,runtime.Legions.GetMyLegionInfo(ctx.ActorId));
                        break;
                    }
                    case 86:
                    {
                        var part86=(int)Messages.ParseFirstUInt(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.GetLegionPart(ctx.ActorId,part86));
                        break;
                    }
                    // ---- 军团 PVE（mid=161..163,170） ----
                    case 161:
                    {
                        var req161=Messages.ParseLegionPveStart(body);
                        var res161=runtime.LegionPve.Start(ctx.State,req161,o.Save!=0);
                        log.Write($"  {res161.LogLine}");
                        await writer.SendManyAsync(res161.Frames);
                        break;
                    }
                    case 162:
                    {
                        var req162=Messages.ParseLegionPveEnd(body);
                        var res162=runtime.LegionPve.End(ctx.State,req162,o.Save!=0);
                        log.Write($"  {res162.LogLine}");
                        await writer.SendManyAsync(res162.Frames);
                        break;
                    }
                    case 163:
                    {
                        var req163=Messages.ParseLegionPveResurrect(body);
                        var res163=runtime.LegionPve.UseResurrectionItem(ctx.State,req163,o.Save!=0);
                        log.Write($"  {res163.LogLine}");
                        await writer.SendManyAsync(res163.Frames);
                        break;
                    }
                    case 170:
                    {
                        var req170=Messages.ParseLegionPveBattleData(body);
                        var res170=runtime.LegionPve.SaveBattleData(ctx.State,req170,o.Save!=0);
                        log.Write($"  {res170.LogLine}");
                        await writer.SendManyAsync(res170.Frames);
                        break;
                    }
                    // ---- 军团雇佣兵（mid=112..117,119,125,131） ----
                    case 112:
                    {
                        var req112=Messages.ParseLegionPostHiring(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.PostHiring(ctx.ActorId,req112,o.Save!=0));
                        break;
                    }
                    case 113:
                    {
                        var cost113=Messages.ParseFirstUInt(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.MercenarySignUp(ctx.ActorId,cost113,o.Save!=0));
                        break;
                    }
                    case 114:
                    {
                        var lgId114=Messages.ParseFirstUInt(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.MercenaryApply(ctx.ActorId,lgId114,o.Save!=0));
                        break;
                    }
                    case 115:
                    {
                        var req115=Messages.ParseMercenaryApprove(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.MercenaryApprove(ctx.ActorId,req115,o.Save!=0));
                        break;
                    }
                    case 116:
                    {
                        var target116=Messages.ParseFirstUInt(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.MercenaryHire(ctx.ActorId,target116,o.Save!=0));
                        break;
                    }
                    case 117:
                    {
                        var req117=Messages.ParseMercenaryPage(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.GetMercenaryHireDatas(req117));
                        break;
                    }
                    case 119:
                    {
                        var req119=Messages.ParseMercenaryPage(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.GetMercenarySignUpDatas(req119));
                        break;
                    }
                    case 125:
                    {
                        var target125=Messages.ParseFirstUInt(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.SearchMercenary(target125));
                        break;
                    }
                    case 131:
                    {
                        await SendLegionReplyAsync(writer,log,runtime.Legions.GetMyLegionMercenaryDatas(ctx.ActorId));
                        break;
                    }
                    // ---- 军团战沙盘（mid=89,92,99,100,107,110,122,123,137,138） ----
                    case 89:
                    {
                        await SendLegionReplyAsync(writer,log,runtime.Legions.BattleSignUp(ctx.ActorId,o.Save!=0));
                        break;
                    }
                    case 92:
                    {
                        await SendLegionReplyAsync(writer,log,runtime.Legions.EnterBattlefield(ctx.ActorId));
                        break;
                    }
                    case 99:
                    {
                        await SendLegionReplyAsync(writer,log,runtime.Legions.EnterBattlefieldOk(ctx.ActorId));
                        break;
                    }
                    case 100:
                    {
                        var req100=Messages.ParseLegionBattleCommand(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.ExecuteBattleCommand(ctx.ActorId,req100));
                        break;
                    }
                    case 107:
                    {
                        var req107=Messages.ParseLegionBattleCaptainOrder(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.CaptainOrder(ctx.ActorId,req107));
                        break;
                    }
                    case 110:
                    {
                        var page110=(int)Messages.ParseFirstUInt(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.GetBattleLogs(page110));
                        break;
                    }
                    case 122:
                    {
                        await SendLegionReplyAsync(writer,log,runtime.Legions.ExitBattlefield(ctx.ActorId));
                        break;
                    }
                    case 123:
                    {
                        await SendLegionReplyAsync(writer,log,runtime.Legions.GetBattleTeams(ctx.ActorId));
                        break;
                    }
                    case 137:
                    {
                        await SendLegionReplyAsync(writer,log,runtime.Legions.SetBattleTeamLock(ctx.ActorId,o.Save!=0));
                        break;
                    }
                    case 138:
                    {
                        var req138=Messages.ParseLegionBattleSelectTeam(body);
                        await SendLegionReplyAsync(writer,log,runtime.Legions.SelectBattleTeam(ctx.ActorId,req138,o.Save!=0));
                        break;
                    }
                    default:
                        if(mid is not (3 or 4)) { log.Write($"  [ack] unhandled mid={mid} -> OpResult"); await writer.SendAsync(10,Wire.Vi(1,(ulong)mid)); }
                        break;
                }
                index++;
            }
        }
        catch(OperationCanceledException) when(st.IsCancellationRequested) { }
        finally
        {
            var nowSec=runtime.Clock.UnixSeconds;
            var wasCurrent=runtime.Sessions.Unregister(activeSession,nowSec,runtime.Accounts.Config,revokeOnClose);
            if(enhancedAuth&&pushed&&o.Save!=0&&wasCurrent)
            {
                var onlineDuration=Math.Max(0L,nowSec-activeSession.ConnectedAtUnix);
                StateAccess.Run(()=>
                {
                    var props=ctx.State.Data.Map("props");
                    props[PlayerState.Key(Consts.PROP_LOGOUT_TIME)]=nowSec;
                    props[PlayerState.Key(Consts.PROP_TOTAL_ONLINE_TIME)]=props.Int(PlayerState.Key(Consts.PROP_TOTAL_ONLINE_TIME))+onlineDuration;
                    ctx.State.SaveUnderLock();
                });
            }
            try { sessionCts.Cancel(); } catch(ObjectDisposedException) { }
            if(watchdogTask is not null) { try { await watchdogTask; } catch { } }
            log.Write($"[close] {peer} frames={index}");
        }
    }
    private static string ExtractPeerIp(string peer)
    {
        var q1=peer.IndexOf('\''); if(q1<0) return "";
        var q2=peer.IndexOf('\'',q1+1); if(q2<=q1) return "";
        return peer[(q1+1)..q2];
    }
    private static int ReadMid(byte[] plain)=>plain.Length>=2?BinaryPrimitives.ReadUInt16LittleEndian(plain):plain.Length==1?plain[0]:0;
    private async Task SendFriendReplyAsync(SessionWriter writer,Log log,FriendService.FriendReply reply)
    {
        log.Write($"  {reply.LogLine}");
        await writer.SendManyAsync(reply.SelfFrames);
        foreach(var push in reply.RemotePushes)
        {
            var targetSession=runtime.Sessions.FindOnlineByActor(push.TargetActorId);
            if(targetSession is not null)
            {
                var ok=await targetSession.Writer.TrySendManyAsync(push.Frames);
                log.Write($"  [friend] push actor={push.TargetActorId} frames={push.Frames.Length} ok={ok}");
            }
        }
    }
    private async Task SendLegionReplyAsync(SessionWriter writer,Log log,LegionService.LegionReply reply)
    {
        log.Write($"  {reply.LogLine}");
        await writer.SendManyAsync(reply.SelfFrames);
        foreach(var push in reply.RemotePushes)
        {
            var targetSession=runtime.Sessions.FindOnlineByActor(push.TargetActorId);
            if(targetSession is not null)
            {
                var ok=await targetSession.Writer.TrySendManyAsync(push.Frames);
                log.Write($"  [legion] push actor={push.TargetActorId} frames={push.Frames.Length} ok={ok}");
            }
        }
    }
    private async Task SendTaskDeltaAsync(PlayerContext ctx,SessionWriter writer,Log log,Action<OrderedMap,TaskTracker> record)
    {
        var payload=StateAccess.Run(()=>
        {
            var data=ctx.State.Data;
            if(!TaskService.IsActive(data)) return (byte[]?)null;
            var bpSeason=BattlePassService.ResolveTargetSeason(runtime.Options);
            var tracker=new TaskTracker();
            var fullSync=TaskService.EnsureSynced(data,ctx.Mail,runtime.Clock.UtcNow,runtime.Clock.UnixSeconds,tracker,bpSeason,evaluate:false).FullSyncNeeded;
            record(data,tracker);
            TaskService.EvaluateAll(data,tracker,bpSeason);
            var body=TaskService.BuildMid16Frame(data,tracker,fullSync);
            if(body is null) return null;
            ctx.State.SaveUnderLock();
            log.Write($"  [task] event -> mid=16 tasks={tracker.TouchedTasks.Count} counts={tracker.TouchedCounts.Count} full={PyFormat.Bool(fullSync)}");
            return body;
        });
        if(payload is not null) await writer.SendAsync(16,payload);
    }
    private const long GuideSentinel=999;
    private static byte[] GuideReply(long step,long value)=>Wire.Ld(2,Wire.Cat(Wire.Vi(1,(ulong)step),Wire.Vi(2,(ulong)value)));
    private static ulong FirstVarint(byte[] body)=>body.Length>0&&body[0]==8?Wire.ReadVarint(body,1).Value??0:0;
    private GachaEngine.Message[] EnterChain(int variant,PlayerContext ctx,long level,long teamIndex=0,Teams.TeamInfo? selectedTeam=null) => variant switch
    {
        0=>[], 1=>[new(15,[])], 2=>[new(15,[]),new(152,[]),new(10,[8,27]),new(152,[]),new(10,[8,19])],
        3=>[new(15,[]),new(152,[]),new(26,EnterTeamBody(ctx,level,teamIndex,selectedTeam)),new(152,[]),new(10,[8,27]),new(152,[]),new(10,[8,19])],
        _=>throw new ArgumentException("Unknown enter variant")
    };
    private byte[] EnterTeamBody(PlayerContext ctx,long level,long teamIndex=0,Teams.TeamInfo? selectedTeam=null)
    {
        var official=Convert.FromHexString(ENTER_TEAM_OFFICIAL);
        if(runtime.Options.TutorialTeam!=0&&TutorialTeam.ForLevel(level) is { } units)
        {
            var teams=StateAccess.Run(()=>Teams.Load(ctx.State.Data));
            var baseline=teams.Count>0?teams:Teams.LoadFromMid26(officialBody());
            if(baseline.Count>0)
            {
                var skills=TutorialTeam.SkillsForLevel(level);
                var patched=TutorialTeam.BuildWithUnits(baseline,units,skills);
                runtime.Log.Write($"  [team] enter level={level} units={PyFormat.List(units)} skills={(skills is null?"(回放)":PyFormat.List(skills))} len={patched.Length}");
                return patched;
            }
        }
        if(selectedTeam is not null)
        {
            var single=Teams.BuildMid26([selectedTeam],false);
            runtime.Log.Write($"  [team] enter level={level} team={teamIndex} units={PyFormat.List(selectedTeam.UnitIds)} len={single.Length}");
            return single;
        }
        var storedTeams=StateAccess.Run(()=>Teams.Load(ctx.State.Data));
        if(storedTeams.Count==0) return official;
        var chosen=storedTeams.FirstOrDefault(t=>t.Index==teamIndex);
        return chosen is not null?Teams.BuildMid26([chosen],false):Teams.BuildMid26(storedTeams,false);
    }
    private static byte[] officialBody()=>Convert.FromHexString(ENTER_TEAM_OFFICIAL);
    private const string ENTER_TEAM_OFFICIAL="1222120ce9bb98e8aea4e9989fe4bc8d18ba901f20ab8d062a0500000000003203000000";
}
