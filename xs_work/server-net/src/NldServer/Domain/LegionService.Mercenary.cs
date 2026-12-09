#nullable enable
using NldServer.Proto;

namespace NldServer.Domain;

public sealed partial class LegionService
{
    /// <summary><c>mid=112 Clt_Lg_LegionPostHiring</c>：军团发布雇佣兵招募令。</summary>
    public LegionReply PostHiring(long actorId, Messages.LegionPostHiringReq req, bool saveEnabled)
    {
        if (req.Count <= 0)
            return Fail(112, Consts.OP_LEGION_HIRE_COUNT_EMPTY, "[mercenary] post hiring count<=0");
        if (req.Count > Consts.LEGION_BATTLE_MAX_MERCENARY)
            return Fail(112, Consts.OP_LEGION_HIRE_COUNT_ERROR, $"[mercenary] post hiring count={req.Count} > {Consts.LEGION_BATTLE_MAX_MERCENARY}");

        lock (_gate)
        {
            if (!TryGetActorLegionLocked(actorId, out var lg))
                return Fail(112, Consts.OP_LEGION_NO_JOINED, "[mercenary] post hiring not in legion");
            if (!HasOfficerPermissionLocked(lg, actorId))
                return Fail(112, Consts.OP_LEGION_POSITION_MISMATCH, "[mercenary] post hiring no permission");

            lg.Hiring.Posted = true;
            lg.Hiring.Count = req.Count;
            lg.Hiring.MinLevel = Math.Max(1, req.Level);
            lg.Hiring.Cost = Math.Max(0L, req.Cost);
            lg.Hiring.AutoApprove = req.AutoApprove;
            if (saveEnabled) SaveLocked();

            var body132 = BuildMid132Locked(lg);
            return new(Consts.OP_OK,
                [new(132, body132), new(10, Messages.BuildMid10(112, Consts.OP_OK))],
                NotifyOtherMembersLocked(lg, actorId, [new(132, body132)]),
                $"[mercenary] post hiring legion={lg.Id} count={req.Count} minLv={lg.Hiring.MinLevel} cost={lg.Hiring.Cost} auto={req.AutoApprove}");
        }
    }

    /// <summary><c>mid=113 Clt_Lg_MercenarySignUp</c>：散人玩家报名成为雇佣兵（或取消报名）。</summary>
    public LegionReply MercenarySignUp(long actorId, long hireCost, bool saveEnabled)
    {
        lock (_gate)
        {
            if (_actorToLegion.ContainsKey(actorId))
                return Fail(113, Consts.OP_LEGION_MERCENARY_CANNOT_SIGNUP, $"[mercenary] signup actor={actorId} already in legion");

            if (!_mercenaries.TryGetValue(actorId, out var rec))
            {
                rec = new MercenarySignUpRecord { ActorId = actorId };
                _mercenaries[actorId] = rec;
            }
            if (rec.HiredByLegionId > 0)
                return Fail(113, Consts.OP_LEGION_MERCENARY_DONE, $"[mercenary] signup actor={actorId} already hired");

            if (hireCost <= 0 && rec.Status == 1)
            {
                rec.Status = 2; // Cancel
                rec.HireCost = 0;
            }
            else
            {
                rec.Status = 1; // MSS_Ok
                rec.HireCost = Math.Max(0L, hireCost);
            }
            if (saveEnabled) SaveLocked();

            return new(Consts.OP_OK,
                [new(127, BuildMid127Locked(actorId)), new(10, Messages.BuildMid10(113, Consts.OP_OK))],
                [],
                $"[mercenary] signup actor={actorId} cost={rec.HireCost} status={rec.Status}");
        }
    }

    /// <summary><c>mid=114 Clt_Lg_LegionMercenaryApply</c>：雇佣兵申请应聘指定军团。</summary>
    public LegionReply MercenaryApply(long actorId, long legionId, bool saveEnabled)
    {
        var profile = SnapshotActorProfile(actorId);
        lock (_gate)
        {
            if (_actorToLegion.ContainsKey(actorId))
                return Fail(114, Consts.OP_LEGION_MERCENARY_MEMBER_CANNOT_APPLY, "[mercenary] apply rejected: member of legion");
            if (!_legions.TryGetValue(legionId, out var lg))
                return Fail(114, Consts.OP_LEGION_NOT_EXIST, $"[mercenary] apply legion={legionId} not found");
            if (!lg.Hiring.Posted)
                return Fail(114, Consts.OP_LEGION_HIRE_NOT_POST, $"[mercenary] apply legion={legionId} not hiring");
            if (lg.Hiring.MercenaryActorIds.Count >= lg.Hiring.Count)
                return Fail(114, Consts.OP_LEGION_MERCENARY_FULL, $"[mercenary] apply legion={legionId} full");
            if (profile.Level < lg.Hiring.MinLevel)
                return Fail(114, Consts.OP_LEGION_MERCENARY_LEVEL_LOW, $"[mercenary] apply lv={profile.Level} < {lg.Hiring.MinLevel}");

            if (!_mercenaries.TryGetValue(actorId, out var rec))
            {
                rec = new MercenarySignUpRecord { ActorId = actorId, Status = 1, HireCost = lg.Hiring.Cost };
                _mercenaries[actorId] = rec;
            }
            if (rec.HiredByLegionId > 0)
                return Fail(114, Consts.OP_LEGION_MERCENARY_DONE, "[mercenary] apply already hired");
            if (lg.Hiring.ApplicantActorIds.Contains(actorId))
                return Fail(114, Consts.OP_LEGION_MERCENARY_APPLY_EXIST, "[mercenary] apply duplicate");

            if (lg.Hiring.AutoApprove)
            {
                lg.Hiring.MercenaryActorIds.Add(actorId);
                rec.Status = 1;
                rec.HiredByLegionId = lg.Id;
                RemoveMercenaryFromAllApplicantsLocked(actorId);
            }
            else
            {
                rec.Status = 1;
                lg.Hiring.ApplicantActorIds.Add(actorId);
            }
            if (saveEnabled) SaveLocked();

            var body132 = BuildMid132Locked(lg);
            return new(Consts.OP_OK,
                [new(127, BuildMid127Locked(actorId)), new(10, Messages.BuildMid10(114, Consts.OP_OK))],
                NotifyOfficersLocked(lg, [new(132, body132)]),
                $"[mercenary] apply actor={actorId} -> legion={lg.Id} auto={lg.Hiring.AutoApprove}");
        }
    }

    /// <summary><c>mid=115 Clt_Lg_LegionMercenaryApprove</c>：军团审批雇佣兵申请。</summary>
    public LegionReply MercenaryApprove(long actorId, Messages.LegionMercenaryApproveReq req, bool saveEnabled)
    {
        lock (_gate)
        {
            if (!TryGetActorLegionLocked(actorId, out var lg))
                return Fail(115, Consts.OP_LEGION_NO_JOINED, "[mercenary] approve not in legion");
            if (!HasOfficerPermissionLocked(lg, actorId))
                return Fail(115, Consts.OP_LEGION_POSITION_MISMATCH, "[mercenary] approve no permission");
            if (!lg.Hiring.ApplicantActorIds.Contains(req.ActorId))
                return Fail(115, Consts.OP_LEGION_MERCENARY_APPROVE_NOT_EXIST, $"[mercenary] approve target={req.ActorId} not in applicants");

            if (req.Accept)
            {
                if (lg.Hiring.MercenaryActorIds.Count >= lg.Hiring.Count)
                    return Fail(115, Consts.OP_LEGION_MERCENARY_FULL, "[mercenary] approve full");
                if (_actorToLegion.ContainsKey(req.ActorId))
                    return Fail(115, Consts.OP_LEGION_MERCENARY_IS_MEMBER, "[mercenary] approve target already in legion");
                if (_mercenaries.TryGetValue(req.ActorId, out var existingRec) && existingRec.HiredByLegionId > 0)
                    return Fail(115, Consts.OP_LEGION_TARGET_IS_MERCENARY, "[mercenary] approve target already hired");

                var rec = existingRec ?? new MercenarySignUpRecord { ActorId = req.ActorId, Status = 1, HireCost = lg.Hiring.Cost };
                _mercenaries[req.ActorId] = rec;
                lg.Hiring.ApplicantActorIds.Remove(req.ActorId);
                lg.Hiring.MercenaryActorIds.Add(req.ActorId);
                rec.HiredByLegionId = lg.Id;
                RemoveMercenaryFromAllApplicantsLocked(req.ActorId);
            }
            else
            {
                lg.Hiring.ApplicantActorIds.Remove(req.ActorId);
            }
            if (saveEnabled) SaveLocked();

            var body132 = BuildMid132Locked(lg);
            return new(Consts.OP_OK,
                [new(132, body132), new(10, Messages.BuildMid10(115, Consts.OP_OK))],
                [new(req.ActorId, [new(127, BuildMid127Locked(req.ActorId))])],
                $"[mercenary] approve target={req.ActorId} accept={req.Accept} legion={lg.Id}");
        }
    }

    /// <summary><c>mid=116 Clt_Lg_LegionMercenaryHire</c>：军团直接雇佣已报名的雇佣兵。</summary>
    public LegionReply MercenaryHire(long actorId, long targetActorId, bool saveEnabled)
    {
        lock (_gate)
        {
            if (!TryGetActorLegionLocked(actorId, out var lg))
                return Fail(116, Consts.OP_LEGION_NO_JOINED, "[mercenary] hire not in legion");
            if (!HasOfficerPermissionLocked(lg, actorId))
                return Fail(116, Consts.OP_LEGION_POSITION_MISMATCH, "[mercenary] hire no permission");
            if (_actorToLegion.ContainsKey(targetActorId))
                return Fail(116, Consts.OP_LEGION_MERCENARY_IS_MEMBER, "[mercenary] hire target is legion member");
            if (!_mercenaries.TryGetValue(targetActorId, out var rec) || rec.Status != 1)
                return Fail(116, Consts.OP_LEGION_MERCENARY_NOT_SIGNUP, $"[mercenary] hire target={targetActorId} not signed up");
            if (rec.HiredByLegionId > 0)
                return Fail(116, Consts.OP_LEGION_TARGET_IS_MERCENARY, $"[mercenary] hire target={targetActorId} already hired");
            var cap = lg.Hiring.Posted ? lg.Hiring.Count : Consts.LEGION_BATTLE_MAX_MERCENARY;
            if (lg.Hiring.MercenaryActorIds.Count >= cap)
                return Fail(116, Consts.OP_LEGION_MERCENARY_FULL, "[mercenary] hire full");

            lg.Hiring.MercenaryActorIds.Add(targetActorId);
            rec.HiredByLegionId = lg.Id;
            RemoveMercenaryFromAllApplicantsLocked(targetActorId);
            if (saveEnabled) SaveLocked();

            var body132 = BuildMid132Locked(lg);
            return new(Consts.OP_OK,
                [new(132, body132), new(10, Messages.BuildMid10(116, Consts.OP_OK))],
                [new(targetActorId, [new(127, BuildMid127Locked(targetActorId))])],
                $"[mercenary] hired target={targetActorId} -> legion={lg.Id}");
        }
    }

    /// <summary><c>mid=117 Clt_Lg_LegionMercenaryHireDatas</c>：查询正在招募雇佣兵的军团列表。</summary>
    public LegionReply GetMercenaryHireDatas(Messages.LegionMercenaryPageReq req)
    {
        lock (_gate)
        {
            var list = _legions.Values
                .Where(l => l.Hiring.Posted)
                .Select(l => new Messages.MercenaryHireItem(
                    l.Id, l.Name, l.Level, l.Hiring.MinLevel, l.Hiring.Count,
                    l.Hiring.MercenaryActorIds.Count, l.Hiring.Cost));

            list = req.SortType switch
            {
                1 => list.OrderByDescending(x => x.Level).ThenBy(x => x.LegionId),
                2 => list.OrderByDescending(x => x.Total - x.Current).ThenBy(x => x.LegionId),
                3 => list.OrderByDescending(x => x.HireCost).ThenBy(x => x.LegionId),
                _ => list.OrderBy(x => x.LegionId),
            };
            var page = Math.Max(0, req.Page);
            var slice = list.Skip(page * PageSize).Take(PageSize).ToArray();
            return new(Consts.OP_OK,
                [new(118, Messages.BuildMid118MercenaryHireDatas(req.SortType, slice)), new(10, Messages.BuildMid10(117, Consts.OP_OK))],
                [],
                $"[mercenary] hire_datas page={page} sort={req.SortType} count={slice.Length}");
        }
    }

    /// <summary><c>mid=119 Clt_Lg_LegionMercenarySignUpDatas</c>：查询已报名的雇佣兵大厅列表。</summary>
    public LegionReply GetMercenarySignUpDatas(Messages.LegionMercenaryPageReq req)
    {
        lock (_gate)
        {
            var list = _mercenaries.Values
                .Where(m => m.Status == 1 && m.HiredByLegionId == 0)
                .Select(ToSignUpItemLocked);

            list = req.SortType switch
            {
                1 => list.OrderByDescending(x => x.Level).ThenBy(x => x.ActorId),
                2 => list.OrderByDescending(x => x.KillNum).ThenBy(x => x.ActorId),
                4 => list.OrderBy(x => x.Cost).ThenBy(x => x.ActorId),
                _ => list.OrderBy(x => x.ActorId),
            };
            var page = Math.Max(0, req.Page);
            var slice = list.Skip(page * PageSize).Take(PageSize).ToArray();
            return new(Consts.OP_OK,
                [new(120, Messages.BuildMid120MercenarySignUpDatas(req.SortType, slice)), new(10, Messages.BuildMid10(119, Consts.OP_OK))],
                [],
                $"[mercenary] signup_datas page={page} sort={req.SortType} count={slice.Length}");
        }
    }

    /// <summary><c>mid=125 Clt_Lg_LegionMercenarySearch</c>：按 ActorID 搜索雇佣兵。</summary>
    public LegionReply SearchMercenary(long targetActorId)
    {
        lock (_gate)
        {
            if (!_mercenaries.TryGetValue(targetActorId, out var rec) || rec.Status != 1)
                return Fail(125, Consts.OP_LEGION_MERCENARY_NOT_FOUND, $"[mercenary] search target={targetActorId} not found");

            return new(Consts.OP_OK,
                [new(126, Messages.BuildMid126MercenarySearch(ToSignUpItemLocked(rec))), new(10, Messages.BuildMid10(125, Consts.OP_OK))],
                [],
                $"[mercenary] search found target={targetActorId}");
        }
    }

    /// <summary><c>mid=131 Clt_Lg_LegionMercenaryDatas</c>：拉取本军团雇佣兵与待审批列表。</summary>
    public LegionReply GetMyLegionMercenaryDatas(long actorId)
    {
        lock (_gate)
        {
            if (!TryGetActorLegionLocked(actorId, out var lg))
                return Fail(131, Consts.OP_LEGION_NO_JOINED, "[mercenary] datas not in legion");

            return new(Consts.OP_OK,
                [new(132, BuildMid132Locked(lg)), new(10, Messages.BuildMid10(131, Consts.OP_OK))],
                [],
                $"[mercenary] datas legion={lg.Id} hired={lg.Hiring.MercenaryActorIds.Count} applies={lg.Hiring.ApplicantActorIds.Count}");
        }
    }

    private void RemoveMercenaryFromAllApplicantsLocked(long actorId)
    {
        foreach (var lg in _legions.Values)
            lg.Hiring.ApplicantActorIds.Remove(actorId);
    }

    private Messages.MercenarySignUpItem ToSignUpItemLocked(MercenarySignUpRecord rec)
    {
        var p = SnapshotActorProfile(rec.ActorId);
        return new(rec.ActorId, p.Nickname, p.Level, rec.KillNum, rec.HireCost, rec.Status);
    }

    private byte[] BuildMid132Locked(LegionRecord lg)
    {
        Messages.MercenaryMemberItem BuildMember(long aid)
        {
            var p = SnapshotActorProfile(aid);
            var cost = _mercenaries.TryGetValue(aid, out var m) ? m.HireCost : lg.Hiring.Cost;
            return new(aid, p.Nickname, p.Level, cost);
        }

        var hired = lg.Hiring.MercenaryActorIds.Select(BuildMember).ToArray();
        var applies = lg.Hiring.ApplicantActorIds.Select(BuildMember).ToArray();
        return Messages.BuildMid132MercenaryDatas(lg.Hiring.Cost, lg.Hiring.Count, hired, applies);
    }
}
