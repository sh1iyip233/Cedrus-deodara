using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 载具养成与涂装核心服务：
/// <list type="bullet">
/// <item><c>mid=68 Clt_G_VehicleDevelopment</c>：载具科技树研发（<c>UnlockType=1</c>）、信用点直购金车（<c>UnlockType=2</c>）、部件研发及多节点批量路径研发，推进 <c>EV=13/25</c> 与 <c>CK=15/18/19</c>。</item>
/// <item><c>mid=69 Clt_G_VehicleBuyPaint</c>：购买载具涂装道具（<c>src=36</c>，拦截限时活动涂装 <c>UnlockType=4</c>）。</item>
/// <item><c>mid=70 Clt_G_VehicleSetPaint</c>：按槽位（1=炮塔 / 2=履带 / 3=整体）装备涂装并推 <c>mid=13</c>。</item>
/// <item><c>mid=25 Clt_G_VehicleUpgrade</c>：已废弃 v1 载具升级协议的显式参数校验与错误码应答。</item>
/// </list>
/// </summary>
public sealed class VehicleService
{
    private readonly PlayerState _state;
    private readonly IMailSink _mail;
    private readonly IClock _clock;
    private readonly long _battlePassSeason;

    public VehicleService(
        PlayerState state,
        IMailSink mail,
        IClock clock,
        long battlePassSeason = BattlePassService.CurrentSeason)
    {
        _state = state;
        _mail = mail;
        _clock = clock;
        _battlePassSeason = battlePassSeason;
    }

    public sealed record VehicleReply(int OpResult, GachaEngine.Message[] Frames, string LogLine);

    private static VehicleReply Error(int mid, int code, string logLine) =>
        new(code, [new(10, Messages.BuildMid10(mid, code))], logLine);

    // =====================================================================
    // mid=68 Clt_G_VehicleDevelopment（科技树研发 / 直购金车 / 部件研发）
    // =====================================================================

    public VehicleReply Develop(Messages.VehicleDevelopmentReq req, bool saveEnabled)
    {
        const int mid = 68;
        var paramInt = (int)Math.Clamp(req.FirstNodeType, 0, int.MaxValue);
        if (!saveEnabled)
        {
            return new(
                Consts.OP_OK,
                [new(10, Messages.BuildMid10(mid, Consts.OP_OK, paramInt))],
                $"[vehicle] dev no-save vehs={req.VehicleIds.Length} comps={req.ComponentIds.Length}");
        }

        return StateAccess.Run(() =>
        {
            if (req.VehicleIds.Length == 0 && req.ComponentIds.Length == 0)
                return Error(mid, Consts.OP_VEHICLE_DEV_PARAM_ERROR, "[vehicle] dev empty request");

            var data = _state.Data;

            var seenVehicles = new HashSet<long>();
            var vehicleDefs = new List<VehicleData.VehicleDef>(req.VehicleIds.Length);
            foreach (var vid in req.VehicleIds)
            {
                if (vid <= 0 || !seenVehicles.Add(vid))
                    return Error(mid, Consts.OP_VEHICLE_DEV_PARAM_ERROR, $"[vehicle] dev invalid/dup vid={vid}");
                if (!VehicleData.Vehicles.TryGetValue(vid, out var vDef))
                    return Error(mid, Consts.OP_VEHICLE_DEV_SCHEMA_NOT_EXIST, $"[vehicle] dev unknown vid={vid}");
                if (vDef.UnlockType is not (VehicleData.UNLOCK_EXP or VehicleData.UNLOCK_BUY) || !vDef.OpenTree)
                    return Error(mid, Consts.OP_VEHICLE_DEV_PARAM_ERROR, $"[vehicle] dev unresearchable vid={vid} type={vDef.UnlockType} open={vDef.OpenTree}");
                if (PlayerState.HasVehicle(data, vid))
                    return Error(mid, Consts.OP_VEHICLE_DEV_PARAM_ERROR, $"[vehicle] dev already owned vid={vid}");
                vehicleDefs.Add(vDef);
            }

            var seenComponents = new HashSet<long>();
            var componentDefs = new List<VehicleData.VehicleComponentDef>(req.ComponentIds.Length);
            foreach (var cid in req.ComponentIds)
            {
                if (cid <= 0 || !seenComponents.Add(cid))
                    return Error(mid, Consts.OP_VEHICLE_DEV_PARAM_ERROR, $"[vehicle] dev invalid/dup cid={cid}");
                if (!VehicleData.Components.TryGetValue(cid, out var cDef))
                    return Error(mid, Consts.OP_VEHICLE_DEV_COMPONENT_NOT_EXIST, $"[vehicle] dev unknown cid={cid}");
                if (PlayerState.TryGetVehicleInfo(data, cDef.VehicleId, out var ownedInfo) &&
                    ownedInfo.Components.Contains(cid))
                {
                    return Error(mid, Consts.OP_VEHICLE_DEV_PARAM_ERROR, $"[vehicle] dev component already owned vid={cDef.VehicleId} cid={cid}");
                }
                componentDefs.Add(cDef);
            }

            // 拓扑收敛模拟科技树前置解锁条件，支持同批先解前置节点再解后续载具/部件。
            var simVehicles = new HashSet<long>();
            var simComponents = new HashSet<long>();
            foreach (var raw in PlayerState.AllVehiclesRaw(data))
            {
                var info = PlayerState.ParseVehicleInfo(raw);
                if (info.Id <= 0) continue;
                simVehicles.Add(info.Id);
                foreach (var cid in info.Components) simComponents.Add(cid);
            }

            var pendingVehicles = new List<VehicleData.VehicleDef>(vehicleDefs);
            var pendingComponents = new List<VehicleData.VehicleComponentDef>(componentDefs);
            while (pendingVehicles.Count > 0 || pendingComponents.Count > 0)
            {
                var progressed = false;
                for (var i = pendingVehicles.Count - 1; i >= 0; i--)
                {
                    var v = pendingVehicles[i];
                    if (v.PrereqComponentId == 0 || simComponents.Contains(v.PrereqComponentId))
                    {
                        simVehicles.Add(v.Id);
                        pendingVehicles.RemoveAt(i);
                        progressed = true;
                    }
                }
                for (var i = pendingComponents.Count - 1; i >= 0; i--)
                {
                    var c = pendingComponents[i];
                    if (simVehicles.Contains(c.VehicleId) &&
                        (c.PrereqComponentId == 0 || simComponents.Contains(c.PrereqComponentId)))
                    {
                        simComponents.Add(c.ComponentId);
                        pendingComponents.RemoveAt(i);
                        progressed = true;
                    }
                }
                if (!progressed)
                {
                    return Error(
                        mid,
                        Consts.OP_VEHICLE_DEV_CHECK_NOT_UNLOCK,
                        $"[vehicle] dev prereq locked pendingV={pendingVehicles.Count} pendingC={pendingComponents.Count}");
                }
            }

            // 汇总并预检全部材料，确保原子扣费。
            var costs = new Dictionary<long, long>();
            foreach (var v in vehicleDefs)
                foreach (var c in v.UnlockCost)
                    if (c.Count > 0) costs[c.Id] = checked(costs.GetValueOrDefault(c.Id) + c.Count);
            foreach (var c in componentDefs)
                foreach (var cost in c.UpgradeCost)
                    if (cost.Count > 0) costs[cost.Id] = checked(costs.GetValueOrDefault(cost.Id) + cost.Count);

            foreach (var (itemId, need) in costs)
            {
                if (PlayerState.ItemCount(data, itemId) < need)
                    return Error(mid, Consts.OP_VEHICLE_DEV_ITEM_NOT_ENOUGH, $"[vehicle] dev item not enough item={itemId} need={need}");
            }

            var trackTasks = TaskService.IsActive(data);
            var tracker = new TaskTracker();
            var fullSync = trackTasks && TaskService.EnsureSynced(
                data, _mail, _clock.UtcNow, _clock.UnixSeconds, tracker, _battlePassSeason, evaluate: false).FullSyncNeeded;

            foreach (var (itemId, need) in costs.OrderBy(kv => kv.Key))
                ItemLedger.ConsumeItem(data, itemId, need, track: trackTasks, tracker: tracker);

            var touchedIds = new List<long>();
            var touchedSet = new HashSet<long>();
            void MarkTouched(long vid)
            {
                if (touchedSet.Add(vid)) touchedIds.Add(vid);
            }

            foreach (var v in vehicleDefs)
            {
                PlayerState.AddVehicle(data, v.Id, out _);
                MarkTouched(v.Id);
            }

            foreach (var group in componentDefs.GroupBy(c => c.VehicleId))
            {
                var vid = group.Key;
                if (!PlayerState.TryGetVehicleInfo(data, vid, out var info))
                    return Error(mid, Consts.OP_VEHICLE_DEV_CHECK_NOT_UNLOCK, $"[vehicle] dev missing vehicle after add vid={vid}");
                var mergedComps = info.Components.Concat(group.Select(c => c.ComponentId)).Distinct().Order().ToArray();
                PlayerState.UpdateVehicle(data, info with { Components = mergedComps }, out _);
                MarkTouched(vid);
            }

            var touchedRaw = new List<byte[]>(touchedIds.Count);
            foreach (var vid in touchedIds)
            {
                if (PlayerState.FindVehicleRaw(data, vid) is { Length: > 0 } raw)
                    touchedRaw.Add(raw);
            }

            if (trackTasks)
            {
                if (vehicleDefs.Count > 0) tracker.OnVehicleUpgrade(data, vehicleDefs.Count);
                if (componentDefs.Count > 0) tracker.OnVehicleComponentResearch(data, componentDefs.Count);
                TaskService.EvaluateAll(data, tracker, _battlePassSeason);
            }

            _state.SaveUnderLock();

            var frames = new List<GachaEngine.Message>();
            if (touchedRaw.Count > 0)
                frames.Add(new(13, Messages.BuildMid13(new OrderedMap(), touchedRaw, isAll: 0)));
            if (costs.Count > 0)
                frames.Add(new(12, Messages.BuildMid12ForState(data, isAll: 0, onlyIds: costs.Keys.Order().ToArray())));
            ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);
            frames.Add(new(10, Messages.BuildMid10(mid, Consts.OP_OK, paramInt)));

            return new(
                Consts.OP_OK,
                frames.ToArray(),
                $"[vehicle] dev ok vehs={vehicleDefs.Count} comps={componentDefs.Count} first={req.FirstNodeType} touched={touchedRaw.Count}");
        });
    }

    // =====================================================================
    // mid=69 Clt_G_VehicleBuyPaint（购买涂装）
    // =====================================================================

    public VehicleReply BuyPaint(Messages.VehiclePaintReq req, bool saveEnabled)
    {
        const int mid = 69;
        if (!saveEnabled)
            return new(Consts.OP_OK, [new(10, Messages.BuildMid10(mid))], $"[vehicle] buy_paint no-save vid={req.VehicleId} pid={req.PaintId}");

        return StateAccess.Run(() =>
        {
            if (req.PaintId <= 0 || !VehicleData.Paints.TryGetValue(req.PaintId, out var paint))
                return Error(mid, Consts.OP_VEHICLE_PAINT_SCHEMA_NOT_EXIST, $"[vehicle] buy_paint unknown pid={req.PaintId}");

            if (req.VehicleId <= 0 || paint.HostVehicle != req.VehicleId ||
                paint.PaintType is < VehicleData.PAINT_TYPE_FORT or > VehicleData.PAINT_TYPE_ENTIRETY)
            {
                return Error(mid, Consts.OP_VEHICLE_PAINT_PARAM_ERROR, $"[vehicle] buy_paint bad param vid={req.VehicleId} pid={req.PaintId} host={paint.HostVehicle}");
            }

            var data = _state.Data;
            if (!PlayerState.HasVehicle(data, req.VehicleId))
                return Error(mid, Consts.OP_VEHICLE_PAINT_VEHICLE_NOT_EXIST, $"[vehicle] buy_paint unowned vid={req.VehicleId}");

            if (paint.UnlockType == VehicleData.PAINT_UNLOCK_ACTIVITY ||
                paint.UnlockType is < VehicleData.PAINT_UNLOCK_DIAMOND or > VehicleData.PAINT_UNLOCK_EXP ||
                paint.PaintCost.Length == 0)
            {
                return Error(mid, Consts.OP_VEHICLE_PAINT_UNLOCK_TYPE_ERROR, $"[vehicle] buy_paint unlockType={paint.UnlockType} pid={req.PaintId}");
            }

            if (PlayerState.ItemCount(data, paint.ItemId) >= 1)
                return Error(mid, Consts.OP_VEHICLE_PAINT_PARAM_ERROR, $"[vehicle] buy_paint already owned pid={req.PaintId} item={paint.ItemId}");

            var costs = new Dictionary<long, long>();
            foreach (var c in paint.PaintCost)
                if (c.Count > 0) costs[c.Id] = checked(costs.GetValueOrDefault(c.Id) + c.Count);

            foreach (var (itemId, need) in costs)
            {
                if (PlayerState.ItemCount(data, itemId) < need)
                    return Error(mid, Consts.OP_VEHICLE_PAINT_ITEM_NOT_ENOUGH, $"[vehicle] buy_paint item not enough item={itemId} need={need}");
            }

            var trackTasks = TaskService.IsActive(data);
            var tracker = new TaskTracker();
            var fullSync = trackTasks && TaskService.EnsureSynced(
                data, _mail, _clock.UtcNow, _clock.UnixSeconds, tracker, _battlePassSeason, evaluate: false).FullSyncNeeded;

            foreach (var (itemId, need) in costs.OrderBy(kv => kv.Key))
                ItemLedger.ConsumeItem(data, itemId, need, track: trackTasks, tracker: tracker);

            ItemLedger.AddItem(data, paint.ItemId, 1, track: trackTasks, tracker: tracker);
            if (trackTasks) TaskService.EvaluateAll(data, tracker, _battlePassSeason);

            _state.SaveUnderLock();

            var changedItems = costs.Keys.Append(paint.ItemId).Distinct().Order().ToArray();
            var frames = new List<GachaEngine.Message>
            {
                new(23, Messages.BuildMid23(Consts.SRC_VEHICLE_BUY_PAINT, paint.PaintId, [paint.ItemId], [1L])),
                new(12, Messages.BuildMid12ForState(data, isAll: 0, onlyIds: changedItems))
            };
            ShopService.AppendTaskDeltaFrame(frames, data, tracker, fullSync);
            frames.Add(new(10, Messages.BuildMid10(mid)));

            return new(
                Consts.OP_OK,
                frames.ToArray(),
                $"[vehicle] buy_paint ok vid={req.VehicleId} pid={paint.PaintId} item={paint.ItemId}");
        });
    }

    // =====================================================================
    // mid=70 Clt_G_VehicleSetPaint（装备涂装）
    // =====================================================================

    public VehicleReply SetPaint(Messages.VehiclePaintReq req, bool saveEnabled)
    {
        const int mid = 70;
        if (!saveEnabled)
            return new(Consts.OP_OK, [new(10, Messages.BuildMid10(mid))], $"[vehicle] set_paint no-save vid={req.VehicleId} pid={req.PaintId}");

        return StateAccess.Run(() =>
        {
            if (req.PaintId <= 0 || !VehicleData.Paints.TryGetValue(req.PaintId, out var paint))
                return Error(mid, Consts.OP_VEHICLE_PAINT_SCHEMA_NOT_EXIST, $"[vehicle] set_paint unknown pid={req.PaintId}");

            if (req.VehicleId <= 0 || paint.HostVehicle != req.VehicleId ||
                paint.PaintType is < VehicleData.PAINT_TYPE_FORT or > VehicleData.PAINT_TYPE_ENTIRETY)
            {
                return Error(mid, Consts.OP_VEHICLE_PAINT_PARAM_ERROR, $"[vehicle] set_paint bad param vid={req.VehicleId} pid={req.PaintId} host={paint.HostVehicle}");
            }

            var data = _state.Data;
            if (!PlayerState.TryGetVehicleInfo(data, req.VehicleId, out var info))
                return Error(mid, Consts.OP_VEHICLE_PAINT_VEHICLE_NOT_EXIST, $"[vehicle] set_paint unowned vid={req.VehicleId}");

            if (PlayerState.ItemCount(data, paint.ItemId) < 1)
                return Error(mid, Consts.OP_VEHICLE_PAINT_NOT_PAINT, $"[vehicle] set_paint missing item={paint.ItemId} pid={req.PaintId}");

            var paintSet = (long[])info.PaintSet.Clone();
            paintSet[paint.PaintType] = paint.PaintId;
            PlayerState.UpdateVehicle(data, info with { PaintSet = paintSet }, out var updatedRaw);
            _state.SaveUnderLock();

            var frames = new GachaEngine.Message[]
            {
                new(13, Messages.BuildMid13(new OrderedMap(), [updatedRaw], isAll: 0)),
                new(10, Messages.BuildMid10(mid))
            };
            return new(
                Consts.OP_OK,
                frames,
                $"[vehicle] set_paint ok vid={req.VehicleId} slot={paint.PaintType} pid={paint.PaintId}");
        });
    }

    // =====================================================================
    // mid=25 Clt_G_VehicleUpgrade（已废弃 v1 升级协议的参数与错误码校验）
    // =====================================================================

    public VehicleReply UpgradeLegacy(Messages.VehicleUpgradeReq req, bool saveEnabled)
    {
        const int mid = 25;
        if (!saveEnabled)
            return new(Consts.OP_OK, [new(10, Messages.BuildMid10(mid))], $"[vehicle] upgrade_v1 no-save vid={req.VehicleId}");

        return StateAccess.Run(() =>
        {
            var data = _state.Data;
            if (req.VehicleId <= 0 || !VehicleData.Vehicles.ContainsKey(req.VehicleId) || !PlayerState.HasVehicle(data, req.VehicleId))
                return Error(mid, Consts.OP_VEHICLE_NOT_EXIST, $"[vehicle] upgrade_v1 unknown/unowned vid={req.VehicleId}");

            if (req.UpgradeTypes.Length == 0 || req.UpgradeTypes.Length != req.UpgradeCounts.Length || req.UpgradeCounts.Any(c => c <= 0))
                return Error(mid, Consts.OP_VEHICLE_UPGRADE_PARAM_ERROR, $"[vehicle] upgrade_v1 bad arrays vid={req.VehicleId}");

            if (req.UpgradeTypes.Any(t => t <= 0))
                return Error(mid, Consts.OP_VEHICLE_UPGRADE_TYPE_ERROR, $"[vehicle] upgrade_v1 bad type vid={req.VehicleId}");

            return Error(mid, Consts.OP_VEHICLE_UPGRADE_CFG_ERROR, $"[vehicle] upgrade_v1 deprecated table vid={req.VehicleId}");
        });
    }
}
