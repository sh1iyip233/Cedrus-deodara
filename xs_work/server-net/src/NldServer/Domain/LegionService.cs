#nullable enable
using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 军团系统核心（<c>mid=72..88, 96, 97</c>）、雇佣兵系统（<c>mid=112..120, 125..127, 131..132</c>）与
/// 军团战沙盘（<c>mid=89, 92, 94..95, 99..111, 121..124, 129, 133..134, 137..139</c>）统一领域服务。
/// <para>
/// 军团持久化文件位于 <c>data-dir/legions.json</c>，惰性落盘（仅发生真实变更时写入），保证 G0–G3 oracle 目录零污染。
/// 权限矩阵完全对齐 <c>hit_1.bin</c> <c>legioncfg_legionpermissions.json</c>：
/// 职位上限（团长 1 / 副团 2 / 外交官 2 / 督战官 2 / 指挥官 3 / 成员 20），
/// 审批/修改军团/军团战/雇佣兵需副团及以上，职务任免/踢人/解散仅团长可用。
/// </para>
/// </summary>
public sealed partial class LegionService
{
    public sealed record RemotePush(long TargetActorId, GachaEngine.Message[] Frames);
    public sealed record LegionReply(int OpResult, GachaEngine.Message[] SelfFrames, RemotePush[] RemotePushes, string LogLine);

    internal sealed class LegionMember
    {
        public long ActorId { get; set; }
        public int Position { get; set; } = Consts.LEGION_POS_MEMBER;
        public long JoinTime { get; set; }
        public long WeekContribution { get; set; }
        public long MonthContribution { get; set; }
        public int BattleTeamStatus { get; set; } = 1; // LBTS_Set = 1
    }

    internal sealed class LegionApplyEntry
    {
        public long ActorId { get; set; }
        public long ApplyTime { get; set; }
    }

    internal sealed class LegionLogEntry
    {
        public int LogType { get; set; }
        public string Message { get; set; } = "";
        public long Time { get; set; }
    }

    internal sealed class HiringPost
    {
        public bool Posted { get; set; }
        public int Count { get; set; }
        public int MinLevel { get; set; }
        public long Cost { get; set; }
        public bool AutoApprove { get; set; }
        public List<long> MercenaryActorIds { get; } = [];
        public List<long> ApplicantActorIds { get; } = [];
    }

    internal sealed class MercenarySignUpRecord
    {
        public long ActorId { get; set; }
        public long HireCost { get; set; }
        public int Status { get; set; } // 0=None, 1=Ok, 2=Cancel
        public long HiredByLegionId { get; set; }
        public long KillNum { get; set; }
    }

    internal sealed class LegionRecord
    {
        public long Id { get; set; }
        public string Name { get; set; } = "";
        public long Level { get; set; } = 1;
        public long CreateTime { get; set; }
        public long IconId { get; set; } = 1;
        public long[] TagIds { get; set; } = [];
        public long MinActorLevel { get; set; } = 1;
        public int ExamineType { get; set; } = Consts.LEGION_EXAMINE_MANUAL;
        public long ManifestoId { get; set; }
        public long CommanderActorId { get; set; }
        public int BattleSignStatus { get; set; } // 0=None, 1=Signed
        public List<LegionMember> Members { get; } = [];
        public List<LegionApplyEntry> Applies { get; } = [];
        public List<LegionLogEntry> Logs { get; } = [];
        public HiringPost Hiring { get; } = new();
    }

    internal sealed class ActorApplyStatus
    {
        public long LegionId { get; set; }
        public int Status { get; set; }
        public long OpTime { get; set; }
    }

    private const int PageSize = 20;
    private const int MaxLogs = 50;

    private readonly string _storePath;
    private readonly IClock _clock;
    private readonly Func<long, bool> _isOnline;
    private readonly Func<long, PlayerState?> _stateLookup;
    private readonly Func<long, MailStore?> _mailLookup;
    private readonly object _gate = new();

    private long _nextLegionId = Consts.LEGION_BEGIN_ID;
    private readonly Dictionary<long, LegionRecord> _legions = new();
    private readonly Dictionary<long, long> _actorToLegion = new();
    private readonly Dictionary<long, List<ActorApplyStatus>> _actorApplies = new();
    private readonly Dictionary<long, MercenarySignUpRecord> _mercenaries = new();

    // 源自 hit_1.bin legioncfg_legionpermissions.json row 0
    private static readonly Dictionary<int, int> PositionLimits = new()
    {
        [Consts.LEGION_POS_REGIMENTAL_COMMANDER] = 1,
        [Consts.LEGION_POS_ASSISTANT] = 2,
        [Consts.LEGION_POS_DIPLOMATIST] = 2,
        [Consts.LEGION_POS_LEROY] = 2,
        [Consts.LEGION_POS_COMMANDER] = 3,
        [Consts.LEGION_POS_MEMBER] = Consts.LEGION_MAX_MEMBERS,
    };

    public LegionService(
        string dataDir,
        IClock clock,
        Func<long, bool> isOnline,
        Func<long, PlayerState?> stateLookup,
        Func<long, MailStore?> mailLookup)
    {
        _storePath = Path.GetFullPath(Path.Combine(dataDir, "legions.json"));
        _clock = clock;
        _isOnline = isOnline;
        _stateLookup = stateLookup;
        _mailLookup = mailLookup;
        LoadIfPresent();
    }

    public bool HasStateForActor(long actorId)
    {
        lock (_gate)
        {
            return _actorToLegion.ContainsKey(actorId)
                || (_actorApplies.TryGetValue(actorId, out var list) && list.Count > 0)
                || _mercenaries.ContainsKey(actorId);
        }
    }

    public byte[] BuildLoginActorLegion(long actorId)
    {
        lock (_gate) return BuildMid88Locked(actorId);
    }

    public byte[]? BuildLoginLegionBase(long actorId)
    {
        lock (_gate)
            return TryGetActorLegionLocked(actorId, out var lg) ? BuildMid82Locked(lg) : null;
    }

    public byte[]? BuildLoginMercenaryActor(long actorId)
    {
        lock (_gate)
            return _mercenaries.ContainsKey(actorId) ? BuildMid127Locked(actorId) : null;
    }

    /// <summary><c>mid=72 Clt_Lg_LegionList</c>：分页/关键词搜索军团列表。</summary>
    public LegionReply GetLegionList(Messages.LegionListReq req)
    {
        lock (_gate)
        {
            var key = req.SearchKey.Trim();
            IEnumerable<LegionRecord> query = _legions.Values.OrderBy(l => l.Id);
            if (key.Length > 0)
            {
                query = query.Where(l =>
                    l.Name.Contains(key, StringComparison.OrdinalIgnoreCase)
                    || l.Id.ToString().Contains(key, StringComparison.Ordinal));
            }
            var all = query.ToList();
            var page = Math.Max(0, req.Page);
            var slice = all.Skip(page * PageSize).Take(PageSize).Select(ToLegionData).ToArray();
            return new(Consts.OP_OK,
                [new(73, Messages.BuildMid73LegionList(slice, all.Count)), new(10, Messages.BuildMid10(72, Consts.OP_OK))],
                [],
                $"[legion] list page={page} key='{key}' count={slice.Length}/{all.Count}");
        }
    }

    /// <summary><c>mid=74 Clt_Lg_CreateLegion</c>：创建军团。</summary>
    public LegionReply CreateLegion(long actorId, Messages.LegionDataInfo info, bool saveEnabled)
    {
        var name = info.Name.Trim();
        if (name.Length == 0 || name.Length > 24)
            return Fail(74, Consts.OP_LEGION_NAME_LEN_ERROR, $"[legion] create invalid name len={name.Length}");
        if (name.Any(char.IsControl))
            return Fail(74, Consts.OP_LEGION_NAME_INVALID_CHAR, "[legion] create invalid control char");
        if (info.TagIds.Length > Consts.LEGION_MAX_TAGS)
            return Fail(74, Consts.OP_LEGION_TAG_COUNT_LIMIT, $"[legion] create tags={info.TagIds.Length} > {Consts.LEGION_MAX_TAGS}");

        var profile = SnapshotActorProfile(actorId);
        lock (_gate)
        {
            if (_actorToLegion.ContainsKey(actorId))
                return Fail(74, Consts.OP_LEGION_ALREADY_JOINED, $"[legion] create actor={actorId} already in legion");
            if (_legions.Values.Any(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)))
                return Fail(74, Consts.OP_LEGION_NAME_EXIST, $"[legion] create duplicate name='{name}'");

            var nowSec = _clock.UnixSeconds;
            var id = _nextLegionId++;
            while (_legions.ContainsKey(id)) id = _nextLegionId++;

            var lg = new LegionRecord
            {
                Id = id,
                Name = name,
                Level = 1,
                CreateTime = nowSec,
                IconId = info.IconId > 0 ? info.IconId : 1,
                TagIds = info.TagIds.Take(Consts.LEGION_MAX_TAGS).ToArray(),
                MinActorLevel = Math.Max(1L, info.MinActorLevel),
                ExamineType = info.ExamineType is Consts.LEGION_EXAMINE_MANUAL or Consts.LEGION_EXAMINE_AUTO
                    ? (int)info.ExamineType : Consts.LEGION_EXAMINE_MANUAL,
                ManifestoId = info.ManifestoId,
                CommanderActorId = actorId,
            };
            lg.Members.Add(new LegionMember
            {
                ActorId = actorId,
                Position = Consts.LEGION_POS_REGIMENTAL_COMMANDER,
                JoinTime = nowSec,
            });
            AppendLogLocked(lg, 1, $"{profile.Nickname} 创建了军团 {name}", nowSec);

            _legions[id] = lg;
            _actorToLegion[actorId] = id;
            RemoveActorFromAllAppliesLocked(actorId);
            ClearMercenaryOnJoinLocked(actorId);
            if (saveEnabled) SaveLocked();

            var frames = new GachaEngine.Message[]
            {
                new(82, BuildMid82Locked(lg)),
                new(83, BuildMid83Locked(lg, true)),
                new(84, BuildMid84Locked(lg, true)),
                new(85, BuildMid85Locked(lg, true)),
                new(96, []),
                new(88, BuildMid88Locked(actorId)),
                new(10, Messages.BuildMid10(74, Consts.OP_OK)),
            };
            return new(Consts.OP_OK, frames, [], $"[legion] created id={id} name='{name}' commander={actorId}");
        }
    }

    /// <summary><c>mid=75 Clt_Lg_UpdateLegion</c>：更新军团基础信息。</summary>
    public LegionReply UpdateLegion(long actorId, Messages.LegionDataInfo info, bool saveEnabled)
    {
        if (info.TagIds.Length > Consts.LEGION_MAX_TAGS)
            return Fail(75, Consts.OP_LEGION_TAG_COUNT_LIMIT, "[legion] update too many tags");

        lock (_gate)
        {
            if (!TryGetActorLegionLocked(actorId, out var lg))
                return Fail(75, Consts.OP_LEGION_NO_JOINED, $"[legion] update actor={actorId} not in legion");
            if (!HasOfficerPermissionLocked(lg, actorId))
                return Fail(75, Consts.OP_LEGION_POSITION_MISMATCH, $"[legion] update actor={actorId} no permission");

            var nextName = info.Name.Trim();
            if (nextName.Length > 0)
            {
                if (nextName.Length > 24)
                    return Fail(75, Consts.OP_LEGION_NAME_LEN_ERROR, "[legion] update name too long");
                if (nextName.Any(char.IsControl))
                    return Fail(75, Consts.OP_LEGION_NAME_INVALID_CHAR, "[legion] update name invalid char");
                if (!string.Equals(lg.Name, nextName, StringComparison.OrdinalIgnoreCase)
                    && _legions.Values.Any(o => o.Id != lg.Id && string.Equals(o.Name, nextName, StringComparison.OrdinalIgnoreCase)))
                    return Fail(75, Consts.OP_LEGION_NAME_EXIST, $"[legion] update duplicate name='{nextName}'");
                lg.Name = nextName;
            }
            if (info.IconId > 0) lg.IconId = info.IconId;
            if (info.TagIds.Length > 0) lg.TagIds = info.TagIds.Take(Consts.LEGION_MAX_TAGS).ToArray();
            if (info.MinActorLevel > 0) lg.MinActorLevel = info.MinActorLevel;
            if (info.ExamineType is Consts.LEGION_EXAMINE_MANUAL or Consts.LEGION_EXAMINE_AUTO)
                lg.ExamineType = (int)info.ExamineType;
            lg.ManifestoId = info.ManifestoId;

            AppendLogLocked(lg, 2, "更新了军团信息", _clock.UnixSeconds);
            if (saveEnabled) SaveLocked();

            var body82 = BuildMid82Locked(lg);
            var pushes = NotifyOtherMembersLocked(lg, actorId, [new(82, body82)]);
            return new(Consts.OP_OK,
                [new(82, body82), new(10, Messages.BuildMid10(75, Consts.OP_OK))],
                pushes,
                $"[legion] updated id={lg.Id} name='{lg.Name}'");
        }
    }

    /// <summary><c>mid=76 Clt_Lg_JoinLegion</c>：申请或直接加入军团。</summary>
    public LegionReply JoinLegion(long actorId, long legionId, bool saveEnabled)
    {
        var profile = SnapshotActorProfile(actorId);
        lock (_gate)
        {
            if (_actorToLegion.ContainsKey(actorId))
                return Fail(76, Consts.OP_LEGION_YOU_ALREADY_JOINED, $"[legion] join actor={actorId} already joined");
            if (!_legions.TryGetValue(legionId, out var lg))
                return Fail(76, Consts.OP_LEGION_NOT_EXIST, $"[legion] join legion={legionId} not found");
            if (lg.Members.Count >= Consts.LEGION_MAX_MEMBERS)
                return Fail(76, Consts.OP_LEGION_MEMBER_FULL, $"[legion] join legion={legionId} full");
            if (profile.Level < lg.MinActorLevel)
                return Fail(76, Consts.OP_LEGION_JOIN_LEVEL_LIMIT, $"[legion] join actor={actorId} lv={profile.Level} < {lg.MinActorLevel}");

            var nowSec = _clock.UnixSeconds;
            if (lg.ExamineType == Consts.LEGION_EXAMINE_AUTO)
            {
                lg.Members.Add(new LegionMember
                {
                    ActorId = actorId,
                    Position = Consts.LEGION_POS_MEMBER,
                    JoinTime = nowSec,
                });
                _actorToLegion[actorId] = lg.Id;
                RemoveActorFromAllAppliesLocked(actorId);
                ClearMercenaryOnJoinLocked(actorId);
                RecordActorApplyStatusLocked(actorId, lg.Id, Consts.LEGION_EXAMINE_JOINED, nowSec);
                AppendLogLocked(lg, 3, $"{profile.Nickname} 加入了军团", nowSec);
                if (saveEnabled) SaveLocked();

                var body83 = BuildMid83Locked(lg, true);
                var pushes = NotifyOtherMembersLocked(lg, actorId, [new(83, body83)]);
                var selfFrames = new GachaEngine.Message[]
                {
                    new(82, BuildMid82Locked(lg)),
                    new(83, body83),
                    new(84, BuildMid84Locked(lg, true)),
                    new(96, []),
                    new(88, BuildMid88Locked(actorId)),
                    new(10, Messages.BuildMid10(76, Consts.OP_OK)),
                };
                return new(Consts.OP_OK, selfFrames, pushes, $"[legion] auto-joined actor={actorId} -> legion={lg.Id}");
            }

            if (lg.Applies.Any(a => a.ActorId == actorId))
                return Fail(76, Consts.OP_LEGION_HAVE_APPLIED, $"[legion] join actor={actorId} already applied legion={lg.Id}");

            lg.Applies.Add(new LegionApplyEntry { ActorId = actorId, ApplyTime = nowSec });
            RecordActorApplyStatusLocked(actorId, lg.Id, 0, nowSec);
            if (saveEnabled) SaveLocked();

            var body85 = BuildMid85Locked(lg, true);
            var officerPushes = NotifyOfficersLocked(lg, [new(85, body85)]);
            return new(Consts.OP_OK,
                [new(88, BuildMid88Locked(actorId)), new(10, Messages.BuildMid10(76, Consts.OP_OK))],
                officerPushes,
                $"[legion] applied actor={actorId} -> legion={lg.Id}");
        }
    }

    /// <summary><c>mid=77 Clt_Lg_ExamineJoinLegion</c>：审批入团申请（1=通过，2=拒绝）。</summary>
    public LegionReply ExamineJoinLegion(long actorId, Messages.LegionExamineReq req, bool saveEnabled)
    {
        if (req.Status is not (Consts.LEGION_EXAMINE_PASS or Consts.LEGION_EXAMINE_REJECT))
            return Fail(77, Consts.OP_LEGION_EXAMINE_STATUS_ERROR, $"[legion] examine invalid status={req.Status}");

        var targetProfile = SnapshotActorProfile(req.ActorId);
        (long MailTarget, string MailLegionName, long MailTime)? pendingMail = null;
        LegionReply reply;
        lock (_gate)
        {
            if (!TryGetActorLegionLocked(actorId, out var lg))
                return Fail(77, Consts.OP_LEGION_NO_JOINED, $"[legion] examine actor={actorId} not in legion");
            if (!HasOfficerPermissionLocked(lg, actorId))
                return Fail(77, Consts.OP_LEGION_POSITION_MISMATCH, $"[legion] examine actor={actorId} no permission");

            var idx = lg.Applies.FindIndex(a => a.ActorId == req.ActorId);
            if (idx < 0)
                return Fail(77, Consts.OP_LEGION_NOT_IN_APPLY, $"[legion] examine target={req.ActorId} not in apply list");

            var nowSec = _clock.UnixSeconds;
            var pushes = new List<RemotePush>();
            if (req.Status == Consts.LEGION_EXAMINE_PASS)
            {
                if (_actorToLegion.ContainsKey(req.ActorId))
                {
                    lg.Applies.RemoveAt(idx);
                    if (saveEnabled) SaveLocked();
                    return Fail(77, Consts.OP_LEGION_ALREADY_IN, $"[legion] examine target={req.ActorId} already joined another legion");
                }
                if (lg.Members.Count >= Consts.LEGION_MAX_MEMBERS)
                    return Fail(77, Consts.OP_LEGION_MEMBER_FULL, $"[legion] examine legion={lg.Id} full");

                lg.Applies.RemoveAt(idx);
                lg.Members.Add(new LegionMember
                {
                    ActorId = req.ActorId,
                    Position = Consts.LEGION_POS_MEMBER,
                    JoinTime = nowSec,
                });
                _actorToLegion[req.ActorId] = lg.Id;
                RemoveActorFromAllAppliesLocked(req.ActorId);
                ClearMercenaryOnJoinLocked(req.ActorId);
                RecordActorApplyStatusLocked(req.ActorId, lg.Id, Consts.LEGION_EXAMINE_PASS, nowSec);
                AppendLogLocked(lg, 3, $"{targetProfile.Nickname} 加入了军团", nowSec);
                if (saveEnabled) SaveLocked();

                pendingMail = (req.ActorId, lg.Name, nowSec);

                var body82 = BuildMid82Locked(lg);
                var body83 = BuildMid83Locked(lg, true);
                var body84 = BuildMid84Locked(lg, true);
                var body85 = BuildMid85Locked(lg, true);
                pushes.Add(new(req.ActorId, [new(82, body82), new(83, body83), new(84, body84), new(96, []), new(88, BuildMid88Locked(req.ActorId))]));
                reply = new(Consts.OP_OK,
                    [new(83, body83), new(85, body85), new(84, body84), new(10, Messages.BuildMid10(77, Consts.OP_OK))],
                    pushes.ToArray(),
                    $"[legion] examine PASS target={req.ActorId} -> legion={lg.Id}");
            }
            else
            {
                lg.Applies.RemoveAt(idx);
                RecordActorApplyStatusLocked(req.ActorId, lg.Id, Consts.LEGION_EXAMINE_REJECT, nowSec);
                if (saveEnabled) SaveLocked();

                pushes.Add(new(req.ActorId, [new(88, BuildMid88Locked(req.ActorId))]));
                reply = new(Consts.OP_OK,
                    [new(85, BuildMid85Locked(lg, true)), new(10, Messages.BuildMid10(77, Consts.OP_OK))],
                    pushes.ToArray(),
                    $"[legion] examine REJECT target={req.ActorId} legion={lg.Id}");
            }
        }
        if (pendingMail is { } pm)
            _mailLookup(pm.MailTarget)?.AddSystemMail(3000111L, "入团通知", $"您已成功加入军团「{pm.MailLegionName}」。", [], pm.MailTime);
        return reply;
    }

    /// <summary><c>mid=78 Clt_Lg_QuitLegion</c>：退出军团（若团长退出且仅剩本人则解散军团，否则顺位交接团长）。</summary>
    public LegionReply QuitLegion(long actorId, bool saveEnabled)
    {
        var profile = SnapshotActorProfile(actorId);
        lock (_gate)
        {
            if (!TryGetActorLegionLocked(actorId, out var lg))
                return Fail(78, Consts.OP_LEGION_NO_JOINED, $"[legion] quit actor={actorId} not in legion");

            var nowSec = _clock.UnixSeconds;
            lg.Members.RemoveAll(m => m.ActorId == actorId);
            _actorToLegion.Remove(actorId);

            var pushes = new List<RemotePush>();
            if (lg.Members.Count == 0)
            {
                // 解散军团时释放所有已雇佣的雇佣兵并清理战场引用，防止雇佣兵永久卡死
                foreach (var mercId in lg.Hiring.MercenaryActorIds)
                {
                    if (_mercenaries.TryGetValue(mercId, out var mercRec) && mercRec.HiredByLegionId == lg.Id)
                    {
                        mercRec.HiredByLegionId = 0;
                        pushes.Add(new(mercId, [new(127, BuildMid127Locked(mercId))]));
                    }
                }
                lg.Hiring.MercenaryActorIds.Clear();
                lg.Hiring.ApplicantActorIds.Clear();
                _battlefieldsByLegion.Remove(lg.Id);
                _legions.Remove(lg.Id);
            }
            else
            {
                if (lg.CommanderActorId == actorId)
                {
                    var successor = lg.Members.OrderByDescending(m => m.Position).ThenBy(m => m.JoinTime).First();
                    successor.Position = Consts.LEGION_POS_REGIMENTAL_COMMANDER;
                    lg.CommanderActorId = successor.ActorId;
                }
                AppendLogLocked(lg, 4, $"{profile.Nickname} 退出了军团", nowSec);
                var body82 = BuildMid82Locked(lg);
                var body83 = BuildMid83Locked(lg, true);
                pushes.AddRange(NotifyOtherMembersLocked(lg, actorId, [new(82, body82), new(83, body83)]));
            }

            if (saveEnabled) SaveLocked();
            return new(Consts.OP_OK,
                [new(97, []), new(88, BuildMid88Locked(actorId)), new(10, Messages.BuildMid10(78, Consts.OP_OK))],
                pushes.ToArray(),
                $"[legion] quit actor={actorId} from legion={lg.Id} remaining={lg.Members.Count}");
        }
    }

    /// <summary><c>mid=79 Clt_Lg_UpdateMember</c>：团长调整成员职位或转让团长。</summary>
    public LegionReply UpdateMember(long actorId, Messages.LegionUpdateMemberReq req, bool saveEnabled)
    {
        if (req.Position < Consts.LEGION_POS_MEMBER || req.Position > Consts.LEGION_POS_REGIMENTAL_COMMANDER)
            return Fail(79, Consts.OP_LEGION_UPDATE_POSITION_ERROR, $"[legion] update_member invalid pos={req.Position}");

        lock (_gate)
        {
            if (!TryGetActorLegionLocked(actorId, out var lg))
                return Fail(79, Consts.OP_LEGION_NO_JOINED, $"[legion] update_member actor={actorId} not in legion");
            if (lg.CommanderActorId != actorId)
                return Fail(79, Consts.OP_LEGION_POSITION_MISMATCH, $"[legion] update_member actor={actorId} not commander");

            var target = lg.Members.FirstOrDefault(m => m.ActorId == req.ActorId);
            if (target is null)
                return Fail(79, Consts.OP_LEGION_MEMBER_NOT_FOUND, $"[legion] update_member target={req.ActorId} not found");

            if (req.Position == Consts.LEGION_POS_REGIMENTAL_COMMANDER)
            {
                if (req.ActorId == actorId)
                    return Fail(79, Consts.OP_LEGION_TRANSFER_CMD_ERROR, "[legion] cannot transfer commander to self");
                var self = lg.Members.First(m => m.ActorId == actorId);
                self.Position = Consts.LEGION_POS_MEMBER;
                target.Position = Consts.LEGION_POS_REGIMENTAL_COMMANDER;
                lg.CommanderActorId = target.ActorId;
            }
            else
            {
                if (req.ActorId == actorId)
                    return Fail(79, Consts.OP_LEGION_UPDATE_POSITION_ERROR, "[legion] commander cannot demote self directly");
                var limit = PositionLimits.GetValueOrDefault(req.Position, Consts.LEGION_MAX_MEMBERS);
                var currentCount = lg.Members.Count(m => m.Position == req.Position && m.ActorId != req.ActorId);
                if (currentCount >= limit)
                    return Fail(79, Consts.OP_LEGION_POSITION_COUNT_LIMIT, $"[legion] pos={req.Position} limit={limit} reached");
                target.Position = req.Position;
            }

            AppendLogLocked(lg, 5, $"调整了成员 {req.ActorId} 的职务为 {req.Position}", _clock.UnixSeconds);
            if (saveEnabled) SaveLocked();

            var body82 = BuildMid82Locked(lg);
            var body83 = BuildMid83Locked(lg, true);
            var pushes = NotifyOtherMembersLocked(lg, actorId, [new(82, body82), new(83, body83)]);
            return new(Consts.OP_OK,
                [new(82, body82), new(83, body83), new(10, Messages.BuildMid10(79, Consts.OP_OK))],
                pushes,
                $"[legion] update_member legion={lg.Id} target={req.ActorId} pos={req.Position}");
        }
    }

    /// <summary><c>mid=80 Clt_Lg_DismissMember</c>：团长踢出成员。</summary>
    public LegionReply DismissMember(long actorId, long targetActorId, bool saveEnabled)
    {
        if (targetActorId == actorId)
            return Fail(80, Consts.OP_LEGION_DISMISS_SELF_ERROR, "[legion] dismiss self rejected");

        (long MailTarget, string MailLegionName, long MailTime)? pendingMail = null;
        LegionReply reply;
        lock (_gate)
        {
            if (!TryGetActorLegionLocked(actorId, out var lg))
                return Fail(80, Consts.OP_LEGION_NO_JOINED, $"[legion] dismiss actor={actorId} not in legion");
            if (lg.CommanderActorId != actorId)
                return Fail(80, Consts.OP_LEGION_POSITION_MISMATCH, $"[legion] dismiss actor={actorId} not commander");

            var target = lg.Members.FirstOrDefault(m => m.ActorId == targetActorId);
            if (target is null)
                return Fail(80, Consts.OP_LEGION_MEMBER_NOT_FOUND, $"[legion] dismiss target={targetActorId} not found");
            if (target.Position == Consts.LEGION_POS_REGIMENTAL_COMMANDER)
                return Fail(80, Consts.OP_LEGION_DISMISS_CMD_ERROR, "[legion] cannot dismiss commander");

            var nowSec = _clock.UnixSeconds;
            lg.Members.Remove(target);
            _actorToLegion.Remove(targetActorId);
            AppendLogLocked(lg, 6, $"移除了成员 {targetActorId}", nowSec);
            if (saveEnabled) SaveLocked();

            pendingMail = (targetActorId, lg.Name, nowSec);

            var body83 = BuildMid83Locked(lg, true);
            var pushes = new List<RemotePush> { new(targetActorId, [new(97, []), new(88, BuildMid88Locked(targetActorId))]) };
            pushes.AddRange(NotifyOtherMembersLocked(lg, actorId, [new(83, body83)]));
            reply = new(Consts.OP_OK,
                [new(83, body83), new(84, BuildMid84Locked(lg, true)), new(10, Messages.BuildMid10(80, Consts.OP_OK))],
                pushes.ToArray(),
                $"[legion] dismiss target={targetActorId} from legion={lg.Id}");
        }
        if (pendingMail is { } pm)
            _mailLookup(pm.MailTarget)?.AddSystemMail(3000112L, "军团移出通知", $"您已被移出军团「{pm.MailLegionName}」。", [], pm.MailTime);
        return reply;
    }

    /// <summary><c>mid=81 Clt_Lg_GetMyLegionInfo</c>：拉取我的军团完整数据。</summary>
    public LegionReply GetMyLegionInfo(long actorId)
    {
        lock (_gate)
        {
            if (!TryGetActorLegionLocked(actorId, out var lg))
            {
                return new(Consts.OP_OK,
                    [new(88, BuildMid88Locked(actorId)), new(10, Messages.BuildMid10(81, Consts.OP_OK))],
                    [],
                    $"[legion] get_my_info actor={actorId} no legion");
            }
            var frames = new GachaEngine.Message[]
            {
                new(82, BuildMid82Locked(lg)),
                new(83, BuildMid83Locked(lg, true)),
                new(84, BuildMid84Locked(lg, true)),
                new(85, BuildMid85Locked(lg, true)),
                new(88, BuildMid88Locked(actorId)),
                new(10, Messages.BuildMid10(81, Consts.OP_OK)),
            };
            return new(Consts.OP_OK, frames, [], $"[legion] get_my_info actor={actorId} legion={lg.Id} members={lg.Members.Count}");
        }
    }

    /// <summary><c>mid=86 Clt_Lg_LegionPart</c>：按页签分部拉取军团数据（0=Base,1=Member,2=Apply,3=Log）。</summary>
    public LegionReply GetLegionPart(long actorId, int partType)
    {
        lock (_gate)
        {
            if (!TryGetActorLegionLocked(actorId, out var lg))
                return Fail(86, Consts.OP_LEGION_NO_JOINED, $"[legion] part={partType} actor={actorId} not in legion");

            GachaEngine.Message partFrame = partType switch
            {
                Consts.LEGION_PART_BASE => new(82, BuildMid82Locked(lg)),
                Consts.LEGION_PART_MEMBER => new(83, BuildMid83Locked(lg, true)),
                Consts.LEGION_PART_APPLY => new(85, BuildMid85Locked(lg, true)),
                Consts.LEGION_PART_LOG => new(84, BuildMid84Locked(lg, true)),
                _ => new(-1, []),
            };
            if (partFrame.Mid < 0)
                return Fail(86, Consts.OP_LEGION_PART_TYPE_ERROR, $"[legion] invalid partType={partType}");

            return new(Consts.OP_OK,
                [partFrame, new(10, Messages.BuildMid10(86, Consts.OP_OK))],
                [],
                $"[legion] part={partType} legion={lg.Id}");
        }
    }

    // ===================== 内部辅助与持久化 =====================

    private static LegionReply Fail(int reqMid, int opResult, string logLine) =>
        new(opResult, [new(10, Messages.BuildMid10(reqMid, opResult))], [], logLine);

    private bool TryGetActorLegionLocked(long actorId, out LegionRecord legion)
    {
        if (_actorToLegion.TryGetValue(actorId, out var lgId) && _legions.TryGetValue(lgId, out var found))
        {
            legion = found;
            return true;
        }
        legion = null!;
        return false;
    }

    private static bool HasOfficerPermissionLocked(LegionRecord lg, long actorId)
    {
        var m = lg.Members.FirstOrDefault(x => x.ActorId == actorId);
        return m is not null && m.Position >= Consts.LEGION_POS_ASSISTANT;
    }

    private void RemoveActorFromAllAppliesLocked(long actorId)
    {
        foreach (var lg in _legions.Values)
            lg.Applies.RemoveAll(a => a.ActorId == actorId);
    }

    private void RecordActorApplyStatusLocked(long actorId, long legionId, int status, long nowSec)
    {
        if (!_actorApplies.TryGetValue(actorId, out var list))
        {
            list = [];
            _actorApplies[actorId] = list;
        }
        list.RemoveAll(x => x.LegionId == legionId);
        list.Add(new ActorApplyStatus { LegionId = legionId, Status = status, OpTime = nowSec });
        if (list.Count > 20) list.RemoveRange(0, list.Count - 20);
    }

    private static void AppendLogLocked(LegionRecord lg, int logType, string message, long nowSec)
    {
        lg.Logs.Insert(0, new LegionLogEntry { LogType = logType, Message = message, Time = nowSec });
        if (lg.Logs.Count > MaxLogs) lg.Logs.RemoveRange(MaxLogs, lg.Logs.Count - MaxLogs);
    }

    private static Messages.LegionDataInfo ToLegionData(LegionRecord lg) =>
        new(lg.Id, lg.IconId, lg.Level, lg.Name, lg.TagIds, lg.Members.Count, lg.MinActorLevel, lg.ExamineType, lg.ManifestoId);

    private byte[] BuildMid82Locked(LegionRecord lg) =>
        Messages.BuildMid82LegionBase(lg.Id, lg.Name, lg.Level, lg.CreateTime, lg.IconId, lg.TagIds,
            lg.MinActorLevel, lg.ExamineType, lg.ManifestoId, lg.CommanderActorId, lg.BattleSignStatus);

    private byte[] BuildMid83Locked(LegionRecord lg, bool isAll)
    {
        var list = lg.Members.Select(m =>
        {
            var p = SnapshotActorProfile(m.ActorId);
            return new Messages.LegionActorInfo(
                m.ActorId, p.Nickname, p.Level, p.LastLogout,
                m.WeekContribution, m.MonthContribution, m.Position,
                _isOnline(m.ActorId) ? 1L : 0L, 0L, 0L, p.LastLogin);
        }).ToArray();
        return Messages.BuildMid83LegionMember(isAll, list);
    }

    private static byte[] BuildMid84Locked(LegionRecord lg, bool isAll) =>
        Messages.BuildMid84LegionLog(isAll, lg.Logs.Select(l => new Messages.LegionLogInfo(l.LogType, l.Message, l.Time)).ToArray());

    private byte[] BuildMid85Locked(LegionRecord lg, bool isAll)
    {
        var list = lg.Applies.Select(a =>
        {
            var p = SnapshotActorProfile(a.ActorId);
            return new Messages.LegionActorInfo(
                a.ActorId, p.Nickname, p.Level, p.LastLogout, 0L, 0L, 0L,
                _isOnline(a.ActorId) ? 1L : 0L, 0L, 0L, p.LastLogin);
        }).ToArray();
        return Messages.BuildMid85LegionApply(isAll, list);
    }

    private byte[] BuildMid88Locked(long actorId)
    {
        var applies = _actorApplies.TryGetValue(actorId, out var list)
            ? list.Select(x => new Messages.LegionApplyRecord(x.LegionId, x.Status, x.OpTime)).ToArray()
            : [];
        return Messages.BuildMid88ActorLegion(true, applies);
    }

    private byte[] BuildMid127Locked(long actorId)
    {
        if (!_mercenaries.TryGetValue(actorId, out var rec))
            return Messages.BuildMid127MercenaryActor(0, 0, 0, 0, 0, "");
        long lgId = rec.HiredByLegionId, lgLv = 0, lgIcon = 0;
        var lgName = "";
        if (lgId > 0 && _legions.TryGetValue(lgId, out var lg))
        {
            lgLv = lg.Level;
            lgIcon = lg.IconId;
            lgName = lg.Name;
        }
        return Messages.BuildMid127MercenaryActor(rec.HireCost, rec.Status, lgId, lgLv, lgIcon, lgName);
    }

    private RemotePush[] NotifyOtherMembersLocked(LegionRecord lg, long excludeActorId, GachaEngine.Message[] frames) =>
        lg.Members.Where(m => m.ActorId != excludeActorId).Select(m => new RemotePush(m.ActorId, frames)).ToArray();

    private RemotePush[] NotifyOfficersLocked(LegionRecord lg, GachaEngine.Message[] frames) =>
        lg.Members.Where(m => m.Position >= Consts.LEGION_POS_ASSISTANT).Select(m => new RemotePush(m.ActorId, frames)).ToArray();

    private sealed record ActorProfileSnap(long ActorId, string Nickname, long Level, long HeadIcon, long LastLogin, long LastLogout);

    private void ClearMercenaryOnJoinLocked(long actorId)
    {
        if (_mercenaries.Remove(actorId))
        {
            foreach (var l in _legions.Values)
            {
                l.Hiring.ApplicantActorIds.Remove(actorId);
                l.Hiring.MercenaryActorIds.Remove(actorId);
            }
        }
    }

    private ActorProfileSnap SnapshotActorProfile(long actorId)
    {
        var st = _stateLookup(actorId);
        if (st is null) return new(actorId, $"准将{actorId}", 1L, 10000101L, 0L, 0L);
        var snap = st.Snapshot();
        var props = snap.Map("props");
        var sprops = snap.Map("sprops");
        var nick = sprops.Str("2");
        if (nick.Length == 0) nick = $"准将{actorId}";
        var lv = Math.Max(1L, props.Int(PlayerState.Key(Consts.P_LEVEL), 1L));
        var head = props.Int(PlayerState.Key(Consts.PROP_HEADICON), 10000101L);
        return new(actorId, nick, lv, head > 0 ? head : 10000101L,
            props.Int(PlayerState.Key(Consts.PROP_LASTLOGIN)),
            props.Int(PlayerState.Key(Consts.PROP_LOGOUT_TIME)));
    }

    private void LoadIfPresent()
    {
        if (!File.Exists(_storePath)) return;
        try
        {
            if (PyJson.ReadFile(_storePath) is not OrderedMap root) return;
            _nextLegionId = Math.Max(Consts.LEGION_BEGIN_ID, root.Int("nextLegionId", Consts.LEGION_BEGIN_ID));
            if (root.Get("legions") is List<object?> list)
            {
                foreach (var item in list)
                {
                    if (item is not OrderedMap row) continue;
                    var lg = new LegionRecord
                    {
                        Id = row.Int("id"),
                        Name = J.Str(row.Get("name")),
                        Level = Math.Max(1L, row.Int("level", 1L)),
                        CreateTime = row.Int("createTime"),
                        IconId = row.Int("iconId", 1L),
                        TagIds = row.Get("tagIds") is List<object?> tl ? tl.Select(J.Int).ToArray() : [],
                        MinActorLevel = Math.Max(1L, row.Int("minActorLevel", 1L)),
                        ExamineType = (int)row.Int("examineType", Consts.LEGION_EXAMINE_MANUAL),
                        ManifestoId = row.Int("manifestoId"),
                        CommanderActorId = row.Int("commanderActorId"),
                        BattleSignStatus = (int)row.Int("battleSignStatus"),
                    };
                    if (row.Get("members") is List<object?> ml)
                    {
                        foreach (var me in ml)
                        {
                            if (me is not OrderedMap mm) continue;
                            var m = new LegionMember
                            {
                                ActorId = mm.Int("actorId"),
                                Position = (int)mm.Int("position", Consts.LEGION_POS_MEMBER),
                                JoinTime = mm.Int("joinTime"),
                                WeekContribution = mm.Int("weekContribution"),
                                MonthContribution = mm.Int("monthContribution"),
                                BattleTeamStatus = (int)mm.Int("battleTeamStatus", 1L),
                            };
                            lg.Members.Add(m);
                            _actorToLegion[m.ActorId] = lg.Id;
                        }
                    }
                    if (row.Get("applies") is List<object?> al)
                    {
                        foreach (var ae in al)
                            if (ae is OrderedMap am)
                                lg.Applies.Add(new LegionApplyEntry { ActorId = am.Int("actorId"), ApplyTime = am.Int("applyTime") });
                    }
                    if (row.Get("logs") is List<object?> ll)
                    {
                        foreach (var le in ll)
                            if (le is OrderedMap lm)
                                lg.Logs.Add(new LegionLogEntry { LogType = (int)lm.Int("logType"), Message = J.Str(lm.Get("message")), Time = lm.Int("time") });
                    }
                    if (row.Get("hiring") is OrderedMap hm)
                    {
                        lg.Hiring.Posted = J.Truth(hm.Get("posted"));
                        lg.Hiring.Count = (int)hm.Int("count");
                        lg.Hiring.MinLevel = (int)hm.Int("minLevel");
                        lg.Hiring.Cost = hm.Int("cost");
                        lg.Hiring.AutoApprove = J.Truth(hm.Get("autoApprove"));
                        if (hm.Get("mercenaries") is List<object?> mms) lg.Hiring.MercenaryActorIds.AddRange(mms.Select(J.Int));
                        if (hm.Get("applicants") is List<object?> mas) lg.Hiring.ApplicantActorIds.AddRange(mas.Select(J.Int));
                    }
                    if (lg.Id > 0) _legions[lg.Id] = lg;
                }
            }
            if (root.Get("mercenaries") is List<object?> mercs)
            {
                foreach (var me in mercs)
                {
                    if (me is not OrderedMap mm) continue;
                    var rec = new MercenarySignUpRecord
                    {
                        ActorId = mm.Int("actorId"),
                        HireCost = mm.Int("hireCost"),
                        Status = (int)mm.Int("status"),
                        HiredByLegionId = mm.Int("hiredByLegionId"),
                        KillNum = mm.Int("killNum"),
                    };
                    if (rec.ActorId > 0) _mercenaries[rec.ActorId] = rec;
                }
            }
            if (root.Get("actorApplies") is OrderedMap aaMap)
            {
                foreach (var (ak, av) in aaMap)
                {
                    if (!long.TryParse(ak, out var aid) || av is not List<object?> al) continue;
                    var applyList = new List<ActorApplyStatus>();
                    foreach (var ae in al)
                    {
                        if (ae is OrderedMap am)
                            applyList.Add(new ActorApplyStatus { LegionId = am.Int("legionId"), Status = (int)am.Int("status"), OpTime = am.Int("time") });
                    }
                    if (applyList.Count > 0) _actorApplies[aid] = applyList;
                }
            }
            if (root.Get("battleLogs") is List<object?> blList)
            {
                foreach (var be in blList)
                {
                    if (be is not OrderedMap bm) continue;
                    _battleLogs.Add(new Messages.LbLogInfo(
                        bm.Int("id"), bm.Int("time"),
                        bm.Int("legionAId"), bm.Str("legionAName"), bm.Int("legionAIcon"), bm.Int("scoreA"), bm.Int("scoreTimeA"),
                        bm.Int("legionBId"), bm.Str("legionBName"), bm.Int("legionBIcon"), bm.Int("scoreB"), bm.Int("scoreTimeB"),
                        (int)bm.Int("winCamp")));
                }
                if (_battleLogs.Count > 0)
                    _nextBattlefieldId = Math.Max(_nextBattlefieldId, _battleLogs.Max(x => x.BattlefieldId) + 1);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { }
    }

    private void SaveLocked()
    {
        var legionsArr = new List<object?>();
        foreach (var lg in _legions.Values.OrderBy(l => l.Id))
        {
            legionsArr.Add(new OrderedMap
            {
                ["id"] = lg.Id,
                ["name"] = lg.Name,
                ["level"] = lg.Level,
                ["createTime"] = lg.CreateTime,
                ["iconId"] = lg.IconId,
                ["tagIds"] = lg.TagIds.Select(t => (object?)t).ToList(),
                ["minActorLevel"] = lg.MinActorLevel,
                ["examineType"] = (long)lg.ExamineType,
                ["manifestoId"] = lg.ManifestoId,
                ["commanderActorId"] = lg.CommanderActorId,
                ["battleSignStatus"] = (long)lg.BattleSignStatus,
                ["members"] = lg.Members.Select(m => (object?)new OrderedMap
                {
                    ["actorId"] = m.ActorId,
                    ["position"] = (long)m.Position,
                    ["joinTime"] = m.JoinTime,
                    ["weekContribution"] = m.WeekContribution,
                    ["monthContribution"] = m.MonthContribution,
                    ["battleTeamStatus"] = (long)m.BattleTeamStatus,
                }).ToList(),
                ["applies"] = lg.Applies.Select(a => (object?)new OrderedMap
                {
                    ["actorId"] = a.ActorId,
                    ["applyTime"] = a.ApplyTime,
                }).ToList(),
                ["logs"] = lg.Logs.Select(l => (object?)new OrderedMap
                {
                    ["logType"] = (long)l.LogType,
                    ["message"] = l.Message,
                    ["time"] = l.Time,
                }).ToList(),
                ["hiring"] = new OrderedMap
                {
                    ["posted"] = lg.Hiring.Posted,
                    ["count"] = (long)lg.Hiring.Count,
                    ["minLevel"] = (long)lg.Hiring.MinLevel,
                    ["cost"] = lg.Hiring.Cost,
                    ["autoApprove"] = lg.Hiring.AutoApprove,
                    ["mercenaries"] = lg.Hiring.MercenaryActorIds.Select(x => (object?)x).ToList(),
                    ["applicants"] = lg.Hiring.ApplicantActorIds.Select(x => (object?)x).ToList(),
                },
            });
        }

        var mercsArr = _mercenaries.Values.OrderBy(m => m.ActorId).Select(m => (object?)new OrderedMap
        {
            ["actorId"] = m.ActorId,
            ["hireCost"] = m.HireCost,
            ["status"] = (long)m.Status,
            ["hiredByLegionId"] = m.HiredByLegionId,
            ["killNum"] = m.KillNum,
        }).ToList();

        var actorAppliesMap = new OrderedMap();
        foreach (var (aid, list) in _actorApplies.OrderBy(kv => kv.Key))
        {
            if (list.Count == 0) continue;
            actorAppliesMap[PlayerState.Key(aid)] = list.Select(a => (object?)new OrderedMap
            {
                ["legionId"] = a.LegionId,
                ["status"] = (long)a.Status,
                ["time"] = a.OpTime,
            }).ToList();
        }
        var battleLogsArr = _battleLogs.Select(b => (object?)new OrderedMap
        {
            ["id"] = b.BattlefieldId,
            ["time"] = b.StartTime,
            ["legionAId"] = b.IdA,
            ["legionAName"] = b.NameA,
            ["legionAIcon"] = b.IconA,
            ["scoreA"] = b.ScoreA,
            ["scoreTimeA"] = b.ScoreTimeA,
            ["legionBId"] = b.IdB,
            ["legionBName"] = b.NameB,
            ["legionBIcon"] = b.IconB,
            ["scoreB"] = b.ScoreB,
            ["scoreTimeB"] = b.ScoreTimeB,
            ["winCamp"] = (long)b.WinCamp,
        }).ToList();

        var root = new OrderedMap
        {
            ["nextLegionId"] = _nextLegionId,
            ["legions"] = legionsArr,
            ["mercenaries"] = mercsArr,
            ["actorApplies"] = actorAppliesMap,
            ["battleLogs"] = battleLogsArr,
        };
        StateAccess.WriteAtomic(_storePath, root, 1);
    }
}
