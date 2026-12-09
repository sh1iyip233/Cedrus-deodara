#nullable enable
using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

public sealed partial class LegionService
{
    private sealed class BattlefieldActorState
    {
        public long ActorId { get; set; }
        public int Camp { get; set; } // 1=CampA, 2=CampB
        public long HpMax { get; set; } = 10000;
        public long HpCurrent { get; set; } = 10000;
        public long Attack { get; set; } = 1500;
        public long Defence { get; set; } = 800;
        public long Hunger { get; set; } = 100;
        public double Speed { get; set; } = 3.0;
        public int Command { get; set; } = 1; // Idle
        public double Wx { get; set; }
        public double Wz { get; set; }
        public long ReliveTime { get; set; }
        public long Score { get; set; }
        public long Kill { get; set; }
        public long Dead { get; set; }
        public long ScoreTime { get; set; }
    }

    private sealed class BattlefieldBuildingState
    {
        public long Index { get; set; }
        public long BuildingId { get; set; }
        public int Nx { get; set; }
        public int Nz { get; set; }
        public int Camp { get; set; } // 0=neutral, 1=CampA, 2=CampB
        public List<long> Actors { get; } = [];
    }

    private sealed class BattlefieldInstance
    {
        public long BattlefieldId { get; set; }
        public long MapId { get; set; } = 1;
        public long StartTime { get; set; }
        public long TimeLength { get; set; } = 1800;
        public long LegionAId { get; set; }
        public string LegionAName { get; set; } = "";
        public long LegionAIcon { get; set; } = 1;
        public long LegionBId { get; set; }
        public string LegionBName { get; set; } = "机械防卫团";
        public long LegionBIcon { get; set; } = 2;
        public long ScoreA { get; set; }
        public long ScoreB { get; set; }
        public long ScoreTimeA { get; set; }
        public long ScoreTimeB { get; set; }
        public int Status { get; set; } = 4; // LBS_Combat = 4
        public long NextCombatId { get; set; } = 1;
        public bool Finished { get; set; }
        public Dictionary<long, BattlefieldActorState> Actors { get; } = new();
        public List<BattlefieldBuildingState> Buildings { get; } = [];
        public Dictionary<(int X, int Z), int> HexCamps { get; } = new();
        public List<Messages.LbCombatRecordInfo> CombatRecords { get; } = [];
        public HashSet<long> Viewers { get; } = [];
    }

    private long _nextBattlefieldId = 1;
    private readonly Dictionary<long, BattlefieldInstance> _battlefieldsByLegion = new();
    private readonly List<Messages.LbLogInfo> _battleLogs = [];

    /// <summary><c>mid=89 Clt_Lg_LegionBattleSignUp</c>：报名军团战。</summary>
    public LegionReply BattleSignUp(long actorId, bool saveEnabled)
    {
        long[] mailMembers;
        string mailLegionName;
        long mailTime;
        LegionReply reply;
        lock (_gate)
        {
            if (!TryGetActorLegionLocked(actorId, out var lg))
                return Fail(89, Consts.OP_LEGION_NO_JOINED, "[legion-battle] signup not in legion");
            if (!HasOfficerPermissionLocked(lg, actorId))
                return Fail(89, Consts.OP_LEGION_POSITION_MISMATCH, "[legion-battle] signup no permission");
            if (lg.BattleSignStatus == 1)
                return Fail(89, Consts.OP_LEGION_BATTLE_SIGNED, $"[legion-battle] legion={lg.Id} already signed");
            if (lg.Members.Count < 1)
                return Fail(89, Consts.OP_LEGION_MEMBER_NOT_ENOUGH, "[legion-battle] signup member not enough");

            var nowSec = _clock.UnixSeconds;
            lg.BattleSignStatus = 1; // LBSS_Signed
            AppendLogLocked(lg, 7, "报名参加了军团战", nowSec);
            if (saveEnabled) SaveLocked();

            mailMembers = lg.Members.Select(m => m.ActorId).ToArray();
            mailLegionName = lg.Name;
            mailTime = nowSec;

            var body82 = BuildMid82Locked(lg);
            var body121 = Messages.BuildMid121BattleStatus(2); // LBS_Team
            reply = new(Consts.OP_OK,
                [new(82, body82), new(121, body121), new(10, Messages.BuildMid10(89, Consts.OP_OK))],
                NotifyOtherMembersLocked(lg, actorId, [new(82, body82), new(121, body121)]),
                $"[legion-battle] signed up legion={lg.Id}");
        }
        foreach (var mid in mailMembers)
            _mailLookup(mid)?.AddSystemMail(4000000L, "军团战报名成功", $"军团「{mailLegionName}」已成功报名本期军团战，请做好编队准备。", [], mailTime);
        return reply;
    }

    /// <summary><c>mid=123 Clt_B_GetLegionBattleTeams</c>：查询军团战参战阵容与锁定/出战状态。</summary>
    public LegionReply GetBattleTeams(long actorId)
    {
        lock (_gate)
        {
            if (!TryResolveBattleLegionLocked(actorId, out var lg))
                return Fail(123, Consts.OP_LEGION_NO_JOINED, "[legion-battle] get_teams not in legion");

            var (members, mercs) = BuildBattleRosterLocked(lg);
            var camp = _battlefieldsByLegion.TryGetValue(lg.Id, out var bf) && bf.LegionBId == lg.Id ? 2 : 1;
            var body124 = Messages.BuildMid124BattleTeams(1L, members, mercs, camp);
            return new(Consts.OP_OK,
                [new(124, body124), new(10, Messages.BuildMid10(123, Consts.OP_OK))],
                [],
                $"[legion-battle] get_teams legion={lg.Id} members={members.Length} mercs={mercs.Length}");
        }
    }

    /// <summary><c>mid=137 Clt_B_SetLegionBattleTeamLock</c>：锁定本人的军团战编队。</summary>
    public LegionReply SetBattleTeamLock(long actorId, bool saveEnabled)
    {
        lock (_gate)
        {
            if (!TryResolveBattleLegionLocked(actorId, out var lg))
                return Fail(137, Consts.OP_LEGION_NO_JOINED, "[legion-battle] lock_team not in legion");

            var member = lg.Members.FirstOrDefault(m => m.ActorId == actorId);
            if (member is not null)
                member.BattleTeamStatus = 2; // LBTS_Lock
            if (saveEnabled) SaveLocked();

            var (members, mercs) = BuildBattleRosterLocked(lg);
            var camp = _battlefieldsByLegion.TryGetValue(lg.Id, out var bf) && bf.LegionBId == lg.Id ? 2 : 1;
            var body124 = Messages.BuildMid124BattleTeams(1L, members, mercs, camp);
            return new(Consts.OP_OK,
                [new(124, body124), new(10, Messages.BuildMid10(137, Consts.OP_OK))],
                NotifyOtherMembersLocked(lg, actorId, [new(124, body124)]),
                $"[legion-battle] lock_team actor={actorId} legion={lg.Id}");
        }
    }

    /// <summary><c>mid=138 Clt_B_SelectLegionBattleTeam</c>：军团官员选择/取消出战成员。</summary>
    public LegionReply SelectBattleTeam(long actorId, Messages.LegionBattleSelectTeamReq req, bool saveEnabled)
    {
        lock (_gate)
        {
            if (!TryGetActorLegionLocked(actorId, out var lg))
                return Fail(138, Consts.OP_LEGION_NO_JOINED, "[legion-battle] select_team not in legion");
            if (!HasOfficerPermissionLocked(lg, actorId))
                return Fail(138, Consts.OP_LEGION_POSITION_MISMATCH, "[legion-battle] select_team no permission");

            var target = lg.Members.FirstOrDefault(m => m.ActorId == req.ActorId);
            if (target is null)
                return Fail(138, Consts.OP_LEGION_SELECT_MEMBER_NOT_EXIST, $"[legion-battle] select_team target={req.ActorId} not found");

            if (req.IsSelect)
            {
                var selectedCount = lg.Members.Count(m => m.BattleTeamStatus == 3);
                if (target.BattleTeamStatus != 3 && selectedCount >= Consts.LEGION_BATTLE_MAX_MEMBERS)
                    return Fail(138, Consts.OP_LEGION_SELECTED_MEMBER_FULL, "[legion-battle] selected member full");
                target.BattleTeamStatus = 3; // LBTS_Ok
            }
            else
            {
                target.BattleTeamStatus = 2; // LBTS_Lock
            }
            if (saveEnabled) SaveLocked();

            var (members, mercs) = BuildBattleRosterLocked(lg);
            var camp = _battlefieldsByLegion.TryGetValue(lg.Id, out var bf) && bf.LegionBId == lg.Id ? 2 : 1;
            var body124 = Messages.BuildMid124BattleTeams(1L, members, mercs, camp);
            return new(Consts.OP_OK,
                [new(124, body124), new(10, Messages.BuildMid10(138, Consts.OP_OK))],
                NotifyOtherMembersLocked(lg, actorId, [new(124, body124)]),
                $"[legion-battle] select_team target={req.ActorId} select={req.IsSelect} legion={lg.Id}");
        }
    }

    /// <summary><c>mid=92 Clt_B_EnterLegionBattlefield</c>：进入军团战沙盘并推送全量战场状态。</summary>
    public LegionReply EnterBattlefield(long actorId)
    {
        lock (_gate)
        {
            if (!TryResolveBattleLegionLocked(actorId, out var lg))
                return Fail(92, Consts.OP_LEGION_NO_JOINED, "[legion-battle] enter not in legion");
            if (lg.BattleSignStatus != 1)
                return Fail(92, Consts.OP_LEGION_BATTLE_NOT_SIGNUP, $"[legion-battle] enter legion={lg.Id} not signed up");

            var bf = GetOrCreateBattlefieldLocked(lg);
            if (IsBattlefieldExpired(bf, _clock.UnixSeconds))
                return Fail(92, Consts.OP_LEGION_BATTLE_NOT_START, "[legion-battle] enter after battlefield deadline");
            bf.Viewers.Add(actorId);

            var (legA, legB) = BuildBattlefieldLegionsLocked(bf);
            var frames = new GachaEngine.Message[]
            {
                new(95, Messages.BuildMid95Battlefield(bf.MapId, bf.StartTime, legA, legB, bf.TimeLength)),
                new(94, Messages.BuildMid94BattlefieldInfo(bf.ScoreA, bf.ScoreB)),
                new(101, BuildMid101Locked(bf)),
                new(102, BuildMid102Locked(bf)),
                new(133, BuildMid133Locked(bf)),
                new(134, Messages.BuildMid134CombatRecords(bf.CombatRecords)),
                new(121, Messages.BuildMid121BattleStatus(bf.Status)),
                new(10, Messages.BuildMid10(92, Consts.OP_OK)),
            };
            return new(Consts.OP_OK, frames, [], $"[legion-battle] enter actor={actorId} bf={bf.BattlefieldId} legion={lg.Id}");
        }
    }

    /// <summary><c>mid=99 Clt_B_EnterLegionBattlefieldOk</c>：客户端加载战场场景完成确认。</summary>
    public LegionReply EnterBattlefieldOk(long actorId)
    {
        lock (_gate)
        {
            if (!TryResolveBattleLegionLocked(actorId, out var lg) || !_battlefieldsByLegion.TryGetValue(lg.Id, out var bf)
                || IsBattlefieldExpired(bf, _clock.UnixSeconds))
                return Fail(99, Consts.OP_LEGION_BATTLE_NOT_START, "[legion-battle] enter_ok no active battlefield");

            bf.Viewers.Add(actorId);
            return new(Consts.OP_OK,
                [
                    new(94, Messages.BuildMid94BattlefieldInfo(bf.ScoreA, bf.ScoreB)),
                    new(102, BuildMid102Locked(bf)),
                    new(10, Messages.BuildMid10(99, Consts.OP_OK)),
                ],
                [],
                $"[legion-battle] enter_ok actor={actorId} bf={bf.BattlefieldId}");
        }
    }

    /// <summary><c>mid=122 Clt_B_ExitLegionBattlefield</c>：离开军团战沙盘视角。</summary>
    public LegionReply ExitBattlefield(long actorId)
    {
        lock (_gate)
        {
            if (TryResolveBattleLegionLocked(actorId, out var lg) && _battlefieldsByLegion.TryGetValue(lg.Id, out var bf))
                bf.Viewers.Remove(actorId);
            return new(Consts.OP_OK, [new(10, Messages.BuildMid10(122, Consts.OP_OK))], [], $"[legion-battle] exit actor={actorId}");
        }
    }

    /// <summary><c>mid=100 Clt_B_LegionBattleCommand</c>：在沙盘执行移动、占领、攻击、撤退等指令。</summary>
    public LegionReply ExecuteBattleCommand(long actorId, Messages.LegionBattleCommandReq req)
    {
        if (req.Command is < 1 or > 7)
            return Fail(100, Consts.OP_LEGION_BATTLE_COMMAND_INVALID, $"[legion-battle] invalid cmd={req.Command}");
        if (req.Nx < 0 || req.Nx >= Consts.LEGION_BATTLE_MAP_WIDTH || req.Nz < 0 || req.Nz >= Consts.LEGION_BATTLE_MAP_HEIGHT)
            return Fail(100, Consts.OP_LEGION_BATTLE_TARGET_POS_INVALID, $"[legion-battle] invalid pos=({req.Nx},{req.Nz})");

        lock (_gate)
        {
            var nowSec = _clock.UnixSeconds;
            if (!TryResolveBattleLegionLocked(actorId, out var lg) || !_battlefieldsByLegion.TryGetValue(lg.Id, out var bf)
                || bf.Finished || IsBattlefieldExpired(bf, nowSec))
                return Fail(100, Consts.OP_LEGION_BATTLE_NOT_START, "[legion-battle] command no active battlefield");
            if (!bf.Actors.TryGetValue(actorId, out var actor))
                return Fail(100, Consts.OP_LEGION_BATTLE_MEMBER_NOT_EXIST, $"[legion-battle] command actor={actorId} not on battlefield");

            BattlefieldBuildingState? building = null;
            BattlefieldActorState? target = null;
            if (req.Command == 4)
            {
                building = bf.Buildings.FirstOrDefault(b => b.Nx == req.Nx && b.Nz == req.Nz);
                if (building is null)
                    return Fail(100, Consts.OP_LEGION_BATTLE_TARGET_POS_INVALID, "[legion-battle] occupy requires a building");
            }
            else if (req.Command == 3)
            {
                target = req.TargetActorId > 0 ? bf.Actors.GetValueOrDefault(req.TargetActorId)
                    : bf.Actors.Values.FirstOrDefault(a => a.Camp != actor.Camp && a.HpCurrent > 0);
                if (target is null || target.Camp == actor.Camp || target.HpCurrent <= 0)
                    return Fail(100, Consts.OP_LEGION_BATTLE_TARGET_ACTOR_INVALID, "[legion-battle] attack no valid enemy");
            }

            if (actor.HpCurrent <= 0)
            {
                if (nowSec >= actor.ReliveTime)
                {
                    actor.HpCurrent = actor.HpMax;
                    actor.ReliveTime = 0;
                }
                else
                {
                    return Fail(100, Consts.OP_LEGION_BATTLE_CANNOT_DO_CMD, $"[legion-battle] actor={actorId} respawning until {actor.ReliveTime}");
                }
            }
            var broadcast = new List<GachaEngine.Message>();
            var startX = (long)Math.Round(actor.Wx);
            var startZ = (long)Math.Round(actor.Wz);

            actor.Command = req.Command;
            actor.Wx = req.Nx;
            actor.Wz = req.Nz;
            actor.Hunger = Math.Max(0, actor.Hunger - 2);
            bf.HexCamps[(req.Nx, req.Nz)] = actor.Camp;

            var pathX = new[] { startX, (long)req.Nx };
            var pathZ = new[] { startZ, (long)req.Nz };
            broadcast.Add(new(104, Messages.BuildMid104BattlefieldActorCommand(actor.ActorId, actor.Command, actor.Wx, actor.Wz, pathX, pathZ, actor.ReliveTime)));

            if (building is not null)
            {
                if (!building.Actors.Contains(actor.ActorId)) building.Actors.Add(actor.ActorId);
                if (building.Camp != actor.Camp)
                {
                    building.Camp = actor.Camp;
                    var gain = building.BuildingId == 1000 ? 300L : 100L;
                    AddCampScore(bf, actor, gain, nowSec);
                    broadcast.Add(new(139, Messages.BuildMid139BuildingScore(actor.Camp, building.Nx, building.Nz, gain)));
                }
                broadcast.Add(new(109, Messages.BuildMid109BuildingUpdate(building.Index, building.Camp, building.Actors.Count, building.Actors.Count, building.Actors.ToArray())));
            }
            else if (target is not null)
            {
                var combatId = bf.NextCombatId++;
                var atkDmg = Math.Max(500L, actor.Attack * 2 - target.Defence / 2);
                var defDmg = Math.Max(200L, target.Attack - actor.Defence / 2);
                target.HpCurrent = Math.Max(0, target.HpCurrent - atkDmg);
                actor.HpCurrent = Math.Max(1, actor.HpCurrent - defDmg);

                var defAlive = target.HpCurrent > 0;
                if (!defAlive)
                {
                    actor.Kill++;
                    target.Dead++;
                    target.ReliveTime = nowSec + 30;
                    AddCampScore(bf, actor, 150L, nowSec);
                }
                else
                {
                    AddCampScore(bf, actor, 50L, nowSec);
                }

                var rec = new Messages.LbCombatRecordInfo(
                    Attack: actor.ActorId, Defence: target.ActorId, Result: defAlive ? 0.6f : 1.0f,
                    AttackIds: [actor.ActorId], DefenceIds: [target.ActorId],
                    X: req.Nx, Z: req.Nz, AttackCamp: actor.Camp, DefenceCamp: target.Camp,
                    IsAttackLiving: true, IsDefenceLiving: defAlive,
                    IsAttackEscape: false, IsDefenceEscape: false, Time: nowSec);
                bf.CombatRecords.Insert(0, rec);
                if (bf.CombatRecords.Count > 50) bf.CombatRecords.RemoveAt(bf.CombatRecords.Count - 1);

                broadcast.Add(new(105, Messages.BuildMid105CombatStart(combatId, 0, [actor.ActorId], [target.ActorId], req.Nx, req.Nz)));
                broadcast.Add(new(106, Messages.BuildMid106CombatEnd(combatId, rec)));
                broadcast.Add(new(103, Messages.BuildMid103BattlefieldActorUpdate([
                    new(actor.ActorId, actor.Attack, actor.HpCurrent, actor.HpMax, actor.Hunger, 0f, actor.Defence),
                    new(target.ActorId, target.Attack, target.HpCurrent, target.HpMax, target.Hunger, 0f, target.Defence),
                ])));
            }
            else
            {
                broadcast.Add(new(103, Messages.BuildMid103BattlefieldActorUpdate([
                    new(actor.ActorId, actor.Attack, actor.HpCurrent, actor.HpMax, actor.Hunger, 0f, actor.Defence),
                ])));
            }

            broadcast.Add(new(133, BuildMid133Locked(bf)));
            broadcast.Add(new(94, Messages.BuildMid94BattlefieldInfo(bf.ScoreA, bf.ScoreB)));

            // 检查是否达成胜利条件（500 积分或攻陷敌方主堡）
            var camp1Captured = bf.Buildings.Any(b => b.BuildingId == 1000 && b.Index == 5 && b.Camp == 1);
            var camp2Captured = bf.Buildings.Any(b => b.BuildingId == 1000 && b.Index == 1 && b.Camp == 2);
            var enemyFortressCaptured = camp1Captured || camp2Captured;
            if (bf.ScoreA >= 500 || bf.ScoreB >= 500 || enemyFortressCaptured)
            {
                var winCamp = camp1Captured ? 1 : camp2Captured ? 2 : (bf.ScoreA >= bf.ScoreB ? 1 : 2);
                var prizeType = enemyFortressCaptured ? 0 : 1; // FortressOccupy : ScoreCompare
                FinishBattlefieldLocked(bf, winCamp, prizeType, nowSec, broadcast);
            }

            var selfFrames = broadcast.Append(new GachaEngine.Message(10, Messages.BuildMid10(100, Consts.OP_OK))).ToArray();
            var pushes = bf.Viewers.Where(v => v != actorId).Select(v => new RemotePush(v, broadcast.ToArray())).ToArray();
            return new(Consts.OP_OK, selfFrames, pushes,
                $"[legion-battle] cmd={req.Command} actor={actorId} pos=({req.Nx},{req.Nz}) score={bf.ScoreA}:{bf.ScoreB}");
        }
    }

    /// <summary><c>mid=107 Clt_B_LegionBattleCaptainOrder</c>：军团官员发布沙盘战术标点指令。</summary>
    public LegionReply CaptainOrder(long actorId, Messages.LegionBattleCaptainOrderReq req)
    {
        lock (_gate)
        {
            if (!TryGetActorLegionLocked(actorId, out var lg))
                return Fail(107, Consts.OP_LEGION_NO_JOINED, "[legion-battle] captain_order not in legion");
            if (!HasOfficerPermissionLocked(lg, actorId))
                return Fail(107, Consts.OP_LEGION_POSITION_MISMATCH, "[legion-battle] captain_order no permission");
            if (!_battlefieldsByLegion.TryGetValue(lg.Id, out var bf) || IsBattlefieldExpired(bf, _clock.UnixSeconds))
                return Fail(107, Consts.OP_LEGION_BATTLE_NOT_START, "[legion-battle] captain_order no battlefield");

            var camp = bf.LegionBId == lg.Id ? 2 : 1;
            var msg108 = new GachaEngine.Message(108, Messages.BuildMid108CaptainOrder(req.X, req.Z, camp, req.OrderType));
            var pushes = bf.Viewers.Where(v => v != actorId).Select(v => new RemotePush(v, [msg108])).ToArray();
            return new(Consts.OP_OK,
                [msg108, new(10, Messages.BuildMid10(107, Consts.OP_OK))],
                pushes,
                $"[legion-battle] captain_order camp={camp} pos=({req.X},{req.Z}) type={req.OrderType}");
        }
    }

    /// <summary><c>mid=110 Clt_B_LegionBattleLog</c>：分页查询军团战历史战报。</summary>
    public LegionReply GetBattleLogs(int page)
    {
        lock (_gate)
        {
            var p = Math.Max(0, page);
            var slice = _battleLogs.Skip(p * PageSize).Take(PageSize).ToArray();
            return new(Consts.OP_OK,
                [new(111, Messages.BuildMid111BattleLog(slice)), new(10, Messages.BuildMid10(110, Consts.OP_OK))],
                [],
                $"[legion-battle] logs page={p} count={slice.Length}/{_battleLogs.Count}");
        }
    }

    private bool TryResolveBattleLegionLocked(long actorId, out LegionRecord legion)
    {
        if (TryGetActorLegionLocked(actorId, out legion)) return true;
        if (_mercenaries.TryGetValue(actorId, out var m) && m.HiredByLegionId > 0 && _legions.TryGetValue(m.HiredByLegionId, out var hired))
        {
            legion = hired;
            return true;
        }
        legion = null!;
        return false;
    }

    private (Messages.LbMemberInfo[] Members, Messages.LbMemberInfo[] Mercenaries) BuildBattleRosterLocked(LegionRecord lg)
    {
        Messages.LbMemberInfo BuildOne(long aid, int position, int teamStatus)
        {
            var p = SnapshotActorProfile(aid);
            var teams = new List<Messages.LbTeamInfo>();
            var chars = new List<(long Id, long Level)>();
            var st = _stateLookup(aid);
            if (st is not null)
            {
                var snap = st.Snapshot();
                var lbTeams = Teams.LoadLegion(snap);
                var srcTeams = lbTeams.Count > 0 ? lbTeams : Teams.Load(snap);
                foreach (var t in srcTeams.Take(3))
                    teams.Add(new(t.Name, t.Commander, t.UnitIds));
                foreach (var (k, v) in snap.Map("chars"))
                {
                    if (long.TryParse(k, out var cid) && v is List<object?> rec && rec.Count >= 2)
                        chars.Add((cid, Math.Max(1L, J.Int(rec[1]))));
                }
            }
            if (teams.Count == 0) teams.Add(new("默认编队", 100001L, [100001L]));
            var hp = 8000L + p.Level * 200L;
            var atk = 1200L + p.Level * 45L;
            var def = 600L + p.Level * 25L;
            return new(aid, p.HeadIcon, p.Nickname, p.Level, teams.ToArray(), chars.ToArray(), hp, atk, def, 0L, teamStatus, position);
        }

        var members = lg.Members.Select(m => BuildOne(m.ActorId, m.Position, m.BattleTeamStatus)).ToArray();
        var mercs = lg.Hiring.MercenaryActorIds.Select(aid => BuildOne(aid, 0, 3)).ToArray();
        return (members, mercs);
    }

    private BattlefieldInstance GetOrCreateBattlefieldLocked(LegionRecord lg)
    {
        if (_battlefieldsByLegion.TryGetValue(lg.Id, out var existing) && !existing.Finished)
            return existing;

        // 优先匹配另一支已报名且未在活跃战斗中的真实军团，否则匹配 AI 机械防卫团
        var opponent = _legions.Values.FirstOrDefault(o => o.Id != lg.Id && o.BattleSignStatus == 1
            && (!_battlefieldsByLegion.TryGetValue(o.Id, out var obf) || obf.Finished));
        var nowSec = _clock.UnixSeconds;
        var bf = new BattlefieldInstance
        {
            BattlefieldId = _nextBattlefieldId++,
            MapId = 1,
            StartTime = nowSec,
            LegionAId = lg.Id,
            LegionAName = lg.Name,
            LegionAIcon = lg.IconId,
            LegionBId = opponent?.Id ?? 999999L,
            LegionBName = opponent?.Name ?? "机械防卫团",
            LegionBIcon = opponent?.IconId ?? 2L,
        };

        // 源自 hit_1.bin LegionBattleBuilding (1000=Fortress, 1001=Granary1, 1002=Outpost)
        bf.Buildings.Add(new BattlefieldBuildingState { Index = 1, BuildingId = 1000, Nx = 4, Nz = 20, Camp = 1 });
        bf.Buildings.Add(new BattlefieldBuildingState { Index = 2, BuildingId = 1001, Nx = 15, Nz = 20, Camp = 0 });
        bf.Buildings.Add(new BattlefieldBuildingState { Index = 3, BuildingId = 1002, Nx = 20, Nz = 20, Camp = 0 });
        bf.Buildings.Add(new BattlefieldBuildingState { Index = 4, BuildingId = 1001, Nx = 25, Nz = 20, Camp = 0 });
        bf.Buildings.Add(new BattlefieldBuildingState { Index = 5, BuildingId = 1000, Nx = 36, Nz = 20, Camp = 2 });

        foreach (var b in bf.Buildings)
            if (b.Camp != 0) bf.HexCamps[(b.Nx, b.Nz)] = b.Camp;

        void SpawnLegionActors(LegionRecord src, int camp, double spawnX)
        {
            var ids = src.Members.Select(m => m.ActorId).Concat(src.Hiring.MercenaryActorIds).Distinct().ToList();
            for (var i = 0; i < ids.Count; i++)
            {
                var p = SnapshotActorProfile(ids[i]);
                bf.Actors[ids[i]] = new BattlefieldActorState
                {
                    ActorId = ids[i],
                    Camp = camp,
                    HpMax = 8000L + p.Level * 200L,
                    HpCurrent = 8000L + p.Level * 200L,
                    Attack = 1200L + p.Level * 45L,
                    Defence = 600L + p.Level * 25L,
                    Wx = spawnX,
                    Wz = 18 + (i % 5),
                };
            }
        }

        SpawnLegionActors(lg, 1, 5.0);
        if (opponent is not null)
        {
            SpawnLegionActors(opponent, 2, 35.0);
            _battlefieldsByLegion[opponent.Id] = bf;
        }
        else
        {
            bf.Actors[900001L] = new BattlefieldActorState
            {
                ActorId = 900001L, Camp = 2, HpMax = 10000L, HpCurrent = 10000L,
                Attack = 1100L, Defence = 600L, Wx = 35.0, Wz = 20.0,
            };
        }

        _battlefieldsByLegion[lg.Id] = bf;
        return bf;
    }

    private (Messages.LbLegionInfo A, Messages.LbLegionInfo B) BuildBattlefieldLegionsLocked(BattlefieldInstance bf)
    {
        Messages.LbLegionInfo BuildSide(long lid, string name, long icon)
        {
            if (_legions.TryGetValue(lid, out var lg))
            {
                var (m, merc) = BuildBattleRosterLocked(lg);
                return new(lg.Id, lg.Name, lg.IconId, m, merc);
            }
            var botMember = new Messages.LbMemberInfo(900001L, 100001L, "机械守备队长", 30L,
                [new("守备队", 100001L, [100001L, 100002L])], [(100001L, 30L)], 10000L, 1100L, 600L, 0L, 3L, 6L);
            return new(lid, name, icon, [botMember], []);
        }

        return (BuildSide(bf.LegionAId, bf.LegionAName, bf.LegionAIcon),
            BuildSide(bf.LegionBId, bf.LegionBName, bf.LegionBIcon));
    }

    private static byte[] BuildMid101Locked(BattlefieldInstance bf) =>
        Messages.BuildMid101BattlefieldBuilding(bf.Buildings.Select(b =>
            new Messages.LbBuildingInfo(b.Index, b.BuildingId, b.Nx, b.Nz, b.Actors.ToArray())).ToArray());

    private static byte[] BuildMid102Locked(BattlefieldInstance bf) =>
        Messages.BuildMid102BattlefieldActor(bf.Actors.Values.Select(a =>
            new Messages.LbActorInfo(a.ActorId, a.Hunger, a.HpMax, a.HpCurrent, a.Attack, a.Speed,
                a.Command, a.Wx, a.Wz, [], [], a.ReliveTime, a.Defence, 0, a.Attack, a.Defence)).ToArray());

    private static byte[] BuildMid133Locked(BattlefieldInstance bf)
    {
        var xs = new int[bf.HexCamps.Count];
        var zs = new int[bf.HexCamps.Count];
        var camps = new int[bf.HexCamps.Count];
        var idx = 0;
        foreach (var ((x, z), c) in bf.HexCamps)
        {
            xs[idx] = x; zs[idx] = z; camps[idx] = c; idx++;
        }
        return Messages.BuildMid133BattlefieldHexes(xs, zs, camps);
    }

    private static void AddCampScore(BattlefieldInstance bf, BattlefieldActorState actor, long gain, long nowSec)
    {
        actor.Score += gain;
        actor.ScoreTime = nowSec;
        if (actor.Camp == 1) { bf.ScoreA += gain; bf.ScoreTimeA = nowSec; }
        else { bf.ScoreB += gain; bf.ScoreTimeB = nowSec; }
    }

    private static bool IsBattlefieldExpired(BattlefieldInstance battle, long nowSec) => nowSec - battle.StartTime >= battle.TimeLength;

    public RemotePush[] FinishExpiredBattlefields()
    {
        lock (_gate)
        {
            var nowSec = _clock.UnixSeconds;
            var expired = _battlefieldsByLegion.Values.Distinct().Where(bf => IsBattlefieldExpired(bf, nowSec)).ToArray();
            var pushes = new List<RemotePush>();
            foreach (var battle in expired)
            {
                var winCamp = battle.ScoreA == battle.ScoreB ? 0 : battle.ScoreA > battle.ScoreB ? 1 : 2;
                var frames = new List<GachaEngine.Message>();
                FinishBattlefieldLocked(battle, winCamp, 1, nowSec, frames);
                var payload = frames.ToArray();
                pushes.AddRange(battle.Viewers.Select(actorId => new RemotePush(actorId, payload)));
            }
            return pushes.ToArray();
        }
    }

    private void FinishBattlefieldLocked(BattlefieldInstance bf, int winCamp, int prizeType, long nowSec, List<GachaEngine.Message> broadcast)
    {
        bf.Finished = true;
        bf.Status = 0;
        var log = new Messages.LbLogInfo(
            bf.BattlefieldId, bf.StartTime,
            bf.LegionAId, bf.LegionAName, bf.LegionAIcon, bf.ScoreA, bf.ScoreTimeA,
            bf.LegionBId, bf.LegionBName, bf.LegionBIcon, bf.ScoreB, bf.ScoreTimeB,
            winCamp);
        _battleLogs.Insert(0, log);
        if (_battleLogs.Count > 50) _battleLogs.RemoveAt(_battleLogs.Count - 1);

        var endA = bf.Actors.Values.Where(a => a.Camp == 1)
            .Select(a => new Messages.LbEndActorInfo(a.ActorId, a.Score, a.Dead, a.Kill, a.ScoreTime, true)).ToArray();
        var endB = bf.Actors.Values.Where(a => a.Camp == 2)
            .Select(a => new Messages.LbEndActorInfo(a.ActorId, a.Score, a.Dead, a.Kill, a.ScoreTime, true)).ToArray();
        broadcast.Add(new(129, Messages.BuildMid129BattleEnd(winCamp, prizeType, endA, endB)));

        // 累加雇佣兵击杀数并在战后释放已雇佣的雇佣兵，重置报名标记并落盘
        foreach (var actor in bf.Actors.Values)
        {
            if (actor.Kill > 0 && _mercenaries.TryGetValue(actor.ActorId, out var mercRec))
                mercRec.KillNum += actor.Kill;
        }
        void ResetLegionAfterBattle(long lid)
        {
            if (!_legions.TryGetValue(lid, out var lg)) return;
            lg.BattleSignStatus = 0;
            foreach (var mid in lg.Hiring.MercenaryActorIds)
                if (_mercenaries.TryGetValue(mid, out var mr) && mr.HiredByLegionId == lid)
                    mr.HiredByLegionId = 0;
            lg.Hiring.MercenaryActorIds.Clear();
        }
        ResetLegionAfterBattle(bf.LegionAId);
        ResetLegionAfterBattle(bf.LegionBId);
        _battlefieldsByLegion.Remove(bf.LegionAId);
        _battlefieldsByLegion.Remove(bf.LegionBId);
        SaveLocked();
    }
}
