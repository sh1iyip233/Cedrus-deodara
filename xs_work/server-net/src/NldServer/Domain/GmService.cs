#nullable enable
using System.Globalization;
using NldServer.Json;
using NldServer.Proto;
using NldServer.Sessions;

namespace NldServer.Domain;

/// <summary>
/// 网页版 GM 后台核心领域服务：
/// 负责运维控制、多账号/档案编辑、道具/角色/载具/关卡 GM 操作、邮件/礼包码/卡池管理，
/// 并在写盘成功后对在线玩家会话主动下发增量/全量协议帧以实现实时生效。
/// </summary>
public sealed class GmService(ServerRuntime runtime)
{
    public sealed record GmActionResult(bool Ok, string Message, bool Online, int PushedFrames, OrderedMap? Data = null);

    private long NowUnix => runtime.Clock.UnixSeconds;

    // ------------------------------------------------------------------
    // 1. 服务器总览、在线会话、广播、维护、热重载与日志
    // ------------------------------------------------------------------

    public OrderedMap GetOverview()
    {
        var hot = runtime.HotUpdate.CurrentConfig;
        var auth = runtime.Accounts.Config;
        var accounts = CollectAccountEntries();
        return new OrderedMap
        {
            ["serverPort"] = (long)runtime.Options.Port,
            ["httpPort"] = (long)hot.HttpPort,
            ["onlineCount"] = (long)runtime.Sessions.OnlineCount,
            ["totalAccounts"] = (long)accounts.Count,
            ["bannedAccounts"] = (long)accounts.Count(a => J.Truth(a.Get("banned"))),
            ["fixVersion"] = (long)hot.FixVersion,
            ["minClientVersion"] = hot.MinClientVersion,
            ["forceKickOnVersionBump"] = hot.ForceKickOnVersionBump,
            ["maintenance"] = hot.Maintenance,
            ["maintenanceMessage"] = hot.MaintenanceMessage,
            ["notice"] = hot.Notice,
            ["serverOpen"] = auth.ServerOpen,
            ["dayKey"] = (long)GameClock.DayKey(runtime.Clock.UtcNow),
            ["weekKey"] = (long)GameClock.WeekKey(runtime.Clock.UtcNow),
            ["unixSeconds"] = NowUnix,
            ["serverTime"] = runtime.Clock.UtcNow.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            ["activePoolCount"] = (long)runtime.Gacha.GetActivePools().Length,
            ["bpSeason"] = (long)BattlePassService.ResolveTargetSeason(runtime.Options),
            ["saveEnabled"] = runtime.Options.Save != 0,
            ["authRequired"] = !string.IsNullOrEmpty(hot.GmPassword),
        };
    }

    public List<object?> ListOnlineSessions()
    {
        var result = new List<object?>();
        foreach (var s in runtime.Sessions.SnapshotOnlineSessions().OrderBy(s => s.ActorId))
        {
            var nick = "";
            long level = 1;
            if (s.Context is { } ctx)
            {
                var snap = ctx.State.Snapshot();
                nick = snap.Map("sprops").Str("2");
                level = snap.Map("props").Int("8", 1);
            }
            result.Add(new OrderedMap
            {
                ["sessionId"] = s.SessionId,
                ["actorId"] = s.ActorId,
                ["accountKey"] = s.Context?.AccountKey ?? "",
                ["nickname"] = nick,
                ["level"] = level,
                ["peer"] = s.Peer,
                ["connectedAt"] = s.ConnectedAtUnix,
                ["lastHeartbeat"] = Volatile.Read(ref s.LastHeartbeatUnixRef),
            });
        }
        return result;
    }

    public async Task<GmActionResult> KickAsync(long actorId, int reason, CancellationToken ct)
    {
        if (reason <= 0) reason = Consts.DR_SERVER_DOWN;
        int kicked;
        if (actorId > 0)
            kicked = await runtime.Sessions.KickActorAsync(actorId, reason, revokeLoginKey: true) ? 1 : 0;
        else
            kicked = await runtime.Sessions.KickAllAsync(reason, revokeLoginKey: true);

        runtime.Log.Write($"[gm-web] kick actorId={actorId} reason={reason} kicked={kicked}");
        return new(true, actorId > 0 ? $"已踢下线玩家 {actorId}（影响 {kicked} 连接）" : $"已执行全服踢下线（影响 {kicked} 连接）",
            kicked > 0, kicked, new OrderedMap { ["kicked"] = (long)kicked });
    }

    public async Task<GmActionResult> BroadcastNoticeAsync(string content, bool persistToConfig, CancellationToken ct)
    {
        var text = content.Trim();
        if (text.Length == 0)
            return new(false, "公告内容不能为空", false, 0);

        var pushed = await runtime.HotUpdate.BroadcastHorseLightAsync(text, ct);
        if (persistToConfig)
        {
            runtime.HotUpdate.CurrentConfig.SavePatched(notice: text);
            await runtime.HotUpdate.ReloadIfChangedAsync(forceReloadAll: false, ct, suppressNoticePush: true);
        }
        runtime.Log.Write($"[gm-web] broadcast notice len={text.Length} pushed={pushed} persist={PyFormat.Bool(persistToConfig)}");
        return new(true, $"走马灯公告已发送（在线送达 {pushed} 人）", pushed > 0, pushed,
            new OrderedMap { ["pushed"] = (long)pushed });
    }

    public async Task<GmActionResult> UpdateServerControlAsync(
        bool? maintenance,
        string? maintenanceMessage,
        int? fixVersion,
        bool? forceKickOnVersionBump,
        CancellationToken ct)
    {
        runtime.HotUpdate.CurrentConfig.SavePatched(
            fixVersion: fixVersion,
            forceKickOnVersionBump: forceKickOnVersionBump,
            maintenance: maintenance,
            maintenanceMessage: maintenanceMessage);
        var summary = await runtime.HotUpdate.ReloadIfChangedAsync(forceReloadAll: false, ct);
        runtime.Log.Write($"[gm-web] server-control maint={PyFormat.Bool(summary.Maintenance)} fixVer={summary.FixVersion} kicked={summary.KickedCount} pushed={summary.PushedSessions}");
        return new(true,
            $"服务器运维配置已更新（维护={summary.Maintenance}，FixVersion={summary.FixVersion}，踢出={summary.KickedCount}，推送={summary.PushedSessions}）",
            summary.PushedSessions > 0 || summary.KickedCount > 0,
            summary.PushedSessions,
            new OrderedMap
            {
                ["maintenance"] = summary.Maintenance,
                ["fixVersion"] = (long)summary.FixVersion,
                ["kicked"] = (long)summary.KickedCount,
                ["pushed"] = (long)summary.PushedSessions,
            });
    }

    public async Task<GmActionResult> ReloadAllAsync(CancellationToken ct)
    {
        var summary = await runtime.HotUpdate.ReloadIfChangedAsync(forceReloadAll: false, ct);
        runtime.Log.Write($"[gm-web] reload-all files=[{string.Join(",", summary.ChangedFiles)}] kicked={summary.KickedCount} pushed={summary.PushedSessions}");
        return new(true, $"配置热重载完成（推送 {summary.PushedSessions} 在线会话）", summary.PushedSessions > 0, summary.PushedSessions,
            new OrderedMap
            {
                ["files"] = summary.ChangedFiles.Cast<object?>().ToList(),
                ["fixVersion"] = (long)summary.FixVersion,
                ["maintenance"] = summary.Maintenance,
                ["kicked"] = (long)summary.KickedCount,
                ["pushed"] = (long)summary.PushedSessions,
            });
    }

    public async Task<GmActionResult> TriggerDayChangeAsync(CancellationToken ct)
    {
        var pushed = await runtime.DayChange.CheckAndBroadcastAsync(ct);
        var onlineCount = runtime.Sessions.OnlineCount;
        runtime.Log.Write($"[gm-web] trigger-daychange pushed={pushed} online={onlineCount}");
        var msg = pushed > 0
            ? $"已触发跨日刷新（向 {pushed} 个在线会话推送 mid=155）"
            : (onlineCount > 0
                ? $"当前 {onlineCount} 个在线会话均已同步至最新游戏日（未跨越新的 05:00 边界，无需重复推送）"
                : "当前无在线游戏客户端");
        return new(true, msg, pushed > 0, pushed,
            new OrderedMap
            {
                ["dayKey"] = (long)GameClock.DayKey(runtime.Clock.UtcNow),
                ["pushed"] = (long)pushed,
            });
    }

    public OrderedMap GetLogs(int limit, long afterSeq, string? keyword)
    {
        var entries = runtime.Log.ReadRecent(Math.Clamp(limit, 1, 500), afterSeq, keyword);
        var lastSeq = entries.Length > 0 ? entries[^1].Seq : afterSeq;
        return new OrderedMap
        {
            ["lastSeq"] = lastSeq,
            ["entries"] = entries.Select(e => (object?)new OrderedMap
            {
                ["seq"] = e.Seq,
                ["line"] = e.Line,
            }).ToList(),
        };
    }

    // ------------------------------------------------------------------
    // 2. 账号与玩家档案管理
    // ------------------------------------------------------------------

    public List<OrderedMap> CollectAccountEntries()
    {
        var map = new SortedDictionary<long, OrderedMap>();

        // 始终包含主账号（即便尚未写入 accounts.json）
        var primarySnap = runtime.DefaultContext.State.Snapshot();
        var primaryProps = primarySnap.Map("props");
        var primarySprops = primarySnap.Map("sprops");
        var primaryNick = primarySprops.Str("2");
        var primaryBanned = runtime.Accounts.IsBanned(runtime.PrimaryActorId, runtime.PrimaryAccountKey);
        map[runtime.PrimaryActorId] = new OrderedMap
        {
            ["actorId"] = runtime.PrimaryActorId,
            ["accountKey"] = runtime.PrimaryAccountKey,
            ["isPrimary"] = true,
            ["nickname"] = primaryNick.Length > 0 ? primaryNick : $"nld{runtime.PrimaryActorId}",
            ["level"] = primaryProps.Int("8", 1),
            ["online"] = runtime.Sessions.FindOnlineByActor(runtime.PrimaryActorId) is not null,
            ["banned"] = primaryBanned,
            ["mail"] = primarySprops.Str("17"),
            ["lastLogin"] = primaryProps.Int(PlayerState.Key(Consts.PROP_LASTLOGIN)),
            ["lastIp"] = primarySprops.Str("15"),
            ["createdAt"] = primaryProps.Int(PlayerState.Key(Consts.PROP_CREATETIME)),
        };

        foreach (var acc in runtime.Accounts.ListAllAccounts())
        {
            var ctx = runtime.FindContextByActorId(acc.ActorId);
            var nick = acc.Nickname;
            long level = 1;
            if (ctx is not null)
            {
                var snap = ctx.State.Snapshot();
                var sNick = snap.Map("sprops").Str("2");
                if (sNick.Length > 0) nick = sNick;
                level = snap.Map("props").Int("8", 1);
            }
            map[acc.ActorId] = new OrderedMap
            {
                ["actorId"] = acc.ActorId,
                ["accountKey"] = acc.AccountKey,
                ["isPrimary"] = acc.ActorId == runtime.PrimaryActorId,
                ["nickname"] = nick.Length > 0 ? nick : $"nld{acc.ActorId}",
                ["level"] = level,
                ["online"] = runtime.Sessions.FindOnlineByActor(acc.ActorId) is not null,
                ["banned"] = runtime.Accounts.IsBanned(acc.ActorId, acc.AccountKey),
                ["mail"] = acc.Mail,
                ["lastLogin"] = acc.LastLogin,
                ["lastIp"] = acc.LastIp,
                ["createdAt"] = acc.CreatedAt,
            };
        }

        return map.Values.ToList();
    }

    public OrderedMap? GetPlayerDetail(long actorId)
    {
        var ctx = ResolveContext(actorId);
        if (ctx is null) return null;

        var snap = ctx.State.Snapshot();
        var props = snap.Map("props");
        var sprops = snap.Map("sprops");
        var logic = snap.Map("logic");
        var itemsMap = snap.Map("items");
        var charsMap = snap.Map("chars");
        var levelsMap = snap.Map("levels");
        var pityMap = snap.Get("rafflePity") as OrderedMap ?? new OrderedMap();

        var items = new List<object?>();
        foreach (var (k, v) in itemsMap)
        {
            if (!long.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)) continue;
            var count = v is List<object?> { Count: > 0 } pair ? J.Int(pair[0]) : J.Int(v);
            var expire = v is List<object?> { Count: > 1 } pair2 ? J.Int(pair2[1]) : 0L;
            items.Add(new OrderedMap
            {
                ["id"] = id,
                ["name"] = GmCatalog.ResolveItemName(id),
                ["count"] = count,
                ["expire"] = expire,
            });
        }
        items.Sort((a, b) => ((OrderedMap)a!).Int("id").CompareTo(((OrderedMap)b!).Int("id")));

        var chars = new List<object?>();
        foreach (var (k, _) in charsMap)
        {
            if (!long.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var cid)) continue;
            var rec = PlayerState.NormalizeCharRecord(snap, cid, out var skills);
            chars.Add(new OrderedMap
            {
                ["id"] = cid,
                ["star"] = (long)runtime.Cultivation.GetCharStar(cid),
                ["exp"] = J.Int(rec[0]),
                ["level"] = J.Int(rec[1]),
                ["breakLevel"] = J.Int(rec[2]),
                ["awakeLevel"] = J.Int(rec[3]),
                ["likabilityExp"] = J.Int(rec[4]),
                ["likabilityLevel"] = J.Int(rec[5]),
                ["skills"] = skills.Select(x => (object?)J.Int(x)).ToList(),
                ["skinId"] = J.Int(rec[7]),
            });
        }
        chars.Sort((a, b) => ((OrderedMap)a!).Int("id").CompareTo(((OrderedMap)b!).Int("id")));

        var vehicles = new List<object?>();
        foreach (var raw in PlayerState.AllVehiclesRaw(snap))
        {
            var vInfo = PlayerState.ParseVehicleInfo(raw);
            if (vInfo.Id <= 0) continue;
            vehicles.Add(new OrderedMap
            {
                ["id"] = vInfo.Id,
                ["componentCount"] = (long)vInfo.Components.Length,
                ["paintSet"] = vInfo.PaintSet.Select(p => (object?)p).ToList(),
            });
        }

        var levels = new List<object?>();
        foreach (var (k, v) in levelsMap)
        {
            if (!long.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lid)) continue;
            if (v is not List<object?> row || row.Count == 0) continue;
            var passed = J.Int(row[0]);
            var starList = row.Count > 1 && row[1] is List<object?> sl ? sl.Select(J.Int).ToArray() : [];
            var starCount = starList.Count(x => x > 0);
            levels.Add(new OrderedMap
            {
                ["id"] = lid,
                ["passed"] = passed,
                ["stars"] = (long)starCount,
                ["starBits"] = starList.Select(x => (object?)x).ToList(),
            });
        }
        levels.Sort((a, b) => ((OrderedMap)a!).Int("id").CompareTo(((OrderedMap)b!).Int("id")));

        var pityRows = new List<object?>();
        foreach (var (k, v) in pityMap)
        {
            if (k.StartsWith('_') || v is not OrderedMap pm) continue;
            if (!long.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid)) continue;
            var poolName = runtime.Gacha.GetPool(pid) is { } p ? p.Str("name", $"卡池 #{pid}") : $"卡池 #{pid}";
            pityRows.Add(new OrderedMap
            {
                ["poolId"] = pid,
                ["poolName"] = poolName,
                ["pityLeft"] = pm.Int("pityLeft"),
                ["guaranteedUp"] = J.Truth(pm.Get("guaranteedUp")),
                ["totalDraws"] = pm.Int("totalDraws"),
                ["firstPityDone"] = J.Truth(pm.Get("firstPityDone")),
            });
        }

        var acc = runtime.Accounts.FindByActorId(actorId);
        return new OrderedMap
        {
            ["actorId"] = ctx.ActorId,
            ["accountKey"] = ctx.AccountKey,
            ["isPrimary"] = ctx.IsPrimary,
            ["online"] = runtime.Sessions.FindOnlineByActor(ctx.ActorId) is not null,
            ["banned"] = runtime.Accounts.IsBanned(ctx.ActorId, ctx.AccountKey),
            ["mail"] = acc?.Mail ?? sprops.Str("17"),
            ["lastLogin"] = acc?.LastLogin ?? props.Int(PlayerState.Key(Consts.PROP_LASTLOGIN)),
            ["lastIp"] = acc?.LastIp ?? sprops.Str("15"),
            ["profile"] = new OrderedMap
            {
                ["nickname"] = sprops.Str("2"),
                ["level"] = props.Int("8", 1),
                ["exp"] = props.Int("9"),
                ["headIcon"] = props.Int("3"),
                ["avatar"] = props.Int("13"),
                ["background"] = props.Int("23"),
                ["guide"] = logic.ContainsKey("25") ? logic.Int("25") : snap.Int("guide"),
                ["gold"] = PlayerState.ItemCount(snap, ActorLevelTable.ItemGold),
                ["diamond"] = PlayerState.ItemCount(snap, ActorLevelTable.ItemDiamond),
                ["credit"] = PlayerState.ItemCount(snap, 11),
                ["stamina"] = PlayerState.ItemCount(snap, ActorLevelTable.ItemStamina),
                ["ticket"] = PlayerState.ItemCount(snap, Consts.TICKET_ITEM),
                ["tenTicket"] = PlayerState.ItemCount(snap, Consts.TEN_TICKET_ITEM),
                ["flareTicket"] = PlayerState.ItemCount(snap, Consts.FLARE_TICKET_ITEM),
            },
            ["items"] = items,
            ["characters"] = chars,
            ["vehicles"] = vehicles,
            ["levels"] = levels,
            ["rafflePity"] = pityRows,
            ["unreadMails"] = (long)ctx.Mail.CountUnread(),
        };
    }

    public async Task<GmActionResult> UpdatePlayerProfileAsync(
        long actorId,
        long? level,
        long? exp,
        string? nickname,
        long? guide,
        long? stamina,
        long? avatar,
        long? headIcon,
        long? background,
        CancellationToken ct)
    {
        var ctx = ResolveContext(actorId);
        if (ctx is null) return new(false, $"未找到玩家 {actorId}", false, 0);

        string? updatedNick = null;
        var frames = StateAccess.Run(() =>
        {
            var data = ctx.State.Data;
            var props = data.Map("props");
            var sprops = (OrderedMap)data.SetDefault("sprops", new OrderedMap())!;
            var logic = data.Map("logic");
            var push = new List<GachaEngine.Message>();
            var propsChanged = false;
            var itemsChanged = false;
            var levelChanged = false;
            var logicDelta = new OrderedMap();
            var prevLevel = props.Int(PlayerState.Key(Consts.P_LEVEL), ActorLevelTable.MinLevel);

            if (level.HasValue)
            {
                var clampedLv = Math.Clamp(level.Value, ActorLevelTable.MinLevel, ActorLevelTable.MaxLevel);
                props[PlayerState.Key(Consts.P_LEVEL)] = clampedLv;
                propsChanged = true;
                levelChanged = clampedLv != prevLevel;
            }
            if (exp.HasValue)
            {
                props[PlayerState.Key(Consts.P_EXP)] = Math.Max(0L, exp.Value);
                propsChanged = true;
            }
            if (nickname is not null)
            {
                var trimmed = nickname.Trim();
                if (trimmed.Length > 0 && trimmed.Length <= 32)
                {
                    sprops["2"] = trimmed;
                    propsChanged = true;
                    updatedNick = trimmed;
                }
            }
            if (avatar.HasValue && avatar.Value >= 0)
            {
                props[PlayerState.Key(Consts.P_AVATAR)] = avatar.Value;
                propsChanged = true;
            }
            if (headIcon.HasValue && headIcon.Value >= 0)
            {
                props[PlayerState.Key(Consts.PROP_HEADICON)] = headIcon.Value;
                propsChanged = true;
            }
            if (background.HasValue && background.Value >= 0)
            {
                props[PlayerState.Key(Consts.P_BACKGROUND)] = background.Value;
                propsChanged = true;
            }
            if (guide.HasValue && guide.Value >= 0)
            {
                logic[PlayerState.Key(Consts.L_NEWGUIDE)] = guide.Value;
                data["guide"] = guide.Value;
                logicDelta[PlayerState.Key(Consts.L_NEWGUIDE)] = guide.Value;
            }
            if (stamina.HasValue && stamina.Value >= 0)
            {
                var current = PlayerState.Item(data, ActorLevelTable.ItemStamina);
                var clampedStamina = Math.Min(stamina.Value, Consts.ITEM_MAX_DEFAULT);
                data.Map("items")[PlayerState.Key(ActorLevelTable.ItemStamina)] = new List<object?> { clampedStamina, current[1] };
                EnergyService.SyncTimerAfterChange(data, NowUnix);
                logicDelta[PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME)] = logic.Int(PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME));
                itemsChanged = true;
            }
            else if (levelChanged && EnergyService.SyncTimerAfterChange(data, NowUnix))
            {
                logicDelta[PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME)] = logic.Int(PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME));
            }

            List<(long Id, long Level)>? unlockedSkills = null;
            if (levelChanged && props.Int(PlayerState.Key(Consts.P_LEVEL), ActorLevelTable.MinLevel) > prevLevel)
            {
                var newlyUnlocked = PlayerSkillService.SyncUnlockedByActorLevel(data);
                if (newlyUnlocked.Count > 0)
                    unlockedSkills = newlyUnlocked;
            }

            ctx.State.SaveUnderLock();

            if (propsChanged)
                push.Add(new(11, Messages.BuildMid11(props, sprops, 1)));
            if (itemsChanged)
                push.Add(new(12, Messages.BuildMid12ForState(data)));
            if (logicDelta.Count > 0)
                push.Add(new(15, Messages.BuildMid15(logicDelta, isAll: 0)));
            if (unlockedSkills is { Count: > 0 })
                push.Add(new(44, Messages.BuildMid44ActorPlayerSkill(clear: false, unlockedSkills)));
            return push;
        });

        if (updatedNick is not null)
            runtime.Accounts.UpdateNicknameIfPresent(ctx.ActorId, updatedNick);

        var (online, pushed) = await PushFramesToActorAsync(ctx.ActorId, frames, ct);
        runtime.Log.Write($"[gm-web] profile actor={ctx.ActorId} lv={level} nick={updatedNick} guide={guide} stamina={stamina} online={PyFormat.Bool(online)}");
        return new(true, BuildResultMessage("玩家档案已更新", online, pushed), online, pushed);
    }

    public async Task<GmActionResult> SetBanStatusAsync(long actorId, bool banned, CancellationToken ct)
    {
        var ctx = ResolveContext(actorId);
        if (ctx is null) return new(false, $"未找到玩家 {actorId}", false, 0);

        var snap = ctx.State.Snapshot();
        var nick = snap.Map("sprops").Str("2");
        var ok = runtime.Accounts.SetBannedEnsureRecord(ctx.ActorId, banned, ctx.AccountKey, nick);
        if (!ok) return new(false, "更新封禁状态失败", false, 0);

        var effectiveBanned = runtime.Accounts.IsBanned(ctx.ActorId, ctx.AccountKey);
        if (!banned && effectiveBanned)
        {
            return new(false, $"账号 {ctx.ActorId} 仍位于 auth.json 静态封禁名单中，请先从 auth.json 移除后再解封", false, 0,
                new OrderedMap { ["banned"] = true, ["kicked"] = false });
        }

        var kicked = false;
        if (banned)
            kicked = await runtime.Sessions.KickActorAsync(ctx.ActorId, Consts.DR_ACCOUNT_IS_BAN, revokeLoginKey: true);

        runtime.Log.Write($"[gm-web] ban actor={ctx.ActorId} banned={PyFormat.Bool(banned)} kicked={PyFormat.Bool(kicked)}");
        var msg = banned
            ? (kicked ? $"已封禁账号 {ctx.ActorId} 并立即踢下线" : $"已封禁账号 {ctx.ActorId}（当前离线）")
            : $"已解封账号 {ctx.ActorId}";
        return new(true, msg, kicked, kicked ? 1 : 0, new OrderedMap { ["banned"] = effectiveBanned, ["kicked"] = kicked });
    }

    // ------------------------------------------------------------------
    // 3. 道具、角色、载具、关卡 GM 操作
    // ------------------------------------------------------------------

    public async Task<GmActionResult> ModifyItemsAsync(
        long actorId,
        string mode,
        IReadOnlyList<(long Id, long Count)> entries,
        bool showPopup,
        CancellationToken ct)
    {
        var ctx = ResolveContext(actorId);
        if (ctx is null) return new(false, $"未找到玩家 {actorId}", false, 0);
        if (entries.Count == 0) return new(false, "请至少指定一个有效道具", false, 0);

        var normalizedMode = mode.Trim().ToLowerInvariant();
        if (normalizedMode is not ("add" or "set"))
            return new(false, $"不支持的操作模式: {mode}", false, 0);

        if (entries.Any(e => e.Id == ActorLevelTable.ItemActorExp && (normalizedMode == "set" || e.Count < 0)))
            return new(false, "指挥官经验 (ID 1000) 不支持设为指定值或扣除，请使用“指挥官档案”页调整等级/经验", false, 0);

        var frames = StateAccess.Run(() =>
        {
            var data = ctx.State.Data;
            var grantedPopup = new List<(long Id, long Count)>();
            var expUpdated = false;
            var energyAffected = false;
            var addedChars = new List<long>();
            var prevLevel = data.Map("props").Int(PlayerState.Key(Consts.P_LEVEL), ActorLevelTable.MinLevel);

            foreach (var (id, rawCount) in entries)
            {
                if (id <= 0) continue;
                if (normalizedMode == "add")
                {
                    if (rawCount == 0) continue;
                    if (id == ActorLevelTable.ItemActorExp && rawCount > 0)
                    {
                        var safeExp = Math.Min(rawCount, Consts.ITEM_MAX_DEFAULT);
                        PlayerState.AddActorExp(data, safeExp);
                        expUpdated = true;
                        energyAffected = true;
                        grantedPopup.Add((id, safeExp));
                    }
                    else if (runtime.Cultivation.HasCharacter(id) && rawCount > 0)
                    {
                        var grants = runtime.Cultivation.GrantCharacterCopies(
                            data, id, Math.Min(rawCount, 999L), grantDefaultSkin: true,
                            (dupId, dupCnt) => PlayerState.AddItem(data, dupId, dupCnt),
                            out var unlockedNew);
                        if (unlockedNew && !addedChars.Contains(id)) addedChars.Add(id);
                        grantedPopup.AddRange(grants);
                    }
                    else
                    {
                        var cur = PlayerState.ItemCount(data, id);
                        long delta;
                        if (rawCount < 0)
                            delta = Math.Max(rawCount, -cur);
                        else
                            delta = Math.Min(rawCount, Math.Max(0L, Consts.ITEM_MAX_DEFAULT - cur));
                        if (delta != 0)
                        {
                            PlayerState.AddItem(data, id, delta);
                            if (delta > 0) grantedPopup.Add((id, delta));
                            if (id == ActorLevelTable.ItemStamina) energyAffected = true;
                        }
                    }
                }
                else
                {
                    var target = Math.Clamp(rawCount, 0L, Consts.ITEM_MAX_DEFAULT);
                    var current = PlayerState.Item(data, id);
                    data.Map("items")[PlayerState.Key(id)] = new List<object?> { target, current[1] };
                    if (id == ActorLevelTable.ItemStamina) energyAffected = true;
                }
            }

            var logicDelta = new OrderedMap();
            if (energyAffected && EnergyService.SyncTimerAfterChange(data, NowUnix))
            {
                logicDelta[PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME)] =
                    data.Map("logic").Int(PlayerState.Key(Consts.LOGIC_ENERGY_RECOVER_TIME));
            }
            List<(long Id, long Level)>? unlockedSkills = null;
            if (expUpdated && data.Map("props").Int(PlayerState.Key(Consts.P_LEVEL), ActorLevelTable.MinLevel) > prevLevel)
            {
                var newlyUnlocked = PlayerSkillService.SyncUnlockedByActorLevel(data);
                if (newlyUnlocked.Count > 0) unlockedSkills = newlyUnlocked;
            }

            ctx.State.SaveUnderLock();

            var push = new List<GachaEngine.Message>();
            if (showPopup && grantedPopup.Count > 0)
                push.Add(new(23, Messages.BuildMid23(grantedPopup.ToArray(), Consts.SRC_TEST_INIT)));
            push.Add(new(12, Messages.BuildMid12ForState(data)));
            if (expUpdated)
                push.Add(new(11, Messages.BuildMid11(data.Map("props"), data.Map("sprops"), 1)));
            if (logicDelta.Count > 0)
                push.Add(new(15, Messages.BuildMid15(logicDelta, isAll: 0)));
            if (unlockedSkills is { Count: > 0 })
                push.Add(new(44, Messages.BuildMid44ActorPlayerSkill(clear: false, unlockedSkills)));
            if (addedChars.Count > 0)
                push.Add(new(13, Messages.BuildMid13(data.Map("chars"), PlayerState.AllVehiclesRaw(data), 0, addedChars.ToArray())));
            return push;
        });

        var (online, pushed) = await PushFramesToActorAsync(ctx.ActorId, frames, ct);
        runtime.Log.Write($"[gm-web] items actor={ctx.ActorId} mode={normalizedMode} count={entries.Count} online={PyFormat.Bool(online)}");
        return new(true, BuildResultMessage($"道具操作已完成（共 {entries.Count} 项）", online, pushed), online, pushed);
    }

    public async Task<GmActionResult> UnlockCharactersAsync(long actorId, IReadOnlyList<long> charIds, bool unlockAll, CancellationToken ct)
    {
        var ctx = ResolveContext(actorId);
        if (ctx is null) return new(false, $"未找到玩家 {actorId}", false, 0);

        var targets = unlockAll
            ? runtime.Cultivation.AllCharacterIds
            : charIds.Where(id => id > 0).Distinct().ToArray();
        if (targets.Count == 0) return new(false, "未指定有效角色 ID", false, 0);

        var (unlockedCount, frames) = StateAccess.Run(() =>
        {
            var data = ctx.State.Data;
            var chars = data.Map("chars");
            var newlyUnlocked = new List<long>();
            foreach (var cid in targets)
            {
                var key = PlayerState.Key(cid);
                if (chars.ContainsKey(key)) continue;
                chars[key] = PlayerState.NewCharacter();
                var defaultSkinId = cid * 100 + 1;
                if (PlayerState.ItemCount(data, defaultSkinId) == 0)
                    PlayerState.AddItem(data, defaultSkinId, 1);
                newlyUnlocked.Add(cid);
            }

            if (newlyUnlocked.Count > 0)
                ctx.State.SaveUnderLock();

            var push = new List<GachaEngine.Message>();
            if (newlyUnlocked.Count > 0)
            {
                push.Add(new(13, Messages.BuildMid13(chars, PlayerState.AllVehiclesRaw(data), unlockAll ? 1 : 0, unlockAll ? null : newlyUnlocked.ToArray())));
                push.Add(new(12, Messages.BuildMid12ForState(data)));
            }
            return (newlyUnlocked.Count, push);
        });

        var (online, pushed) = await PushFramesToActorAsync(actorId, frames, ct);
        runtime.Log.Write($"[gm-web] unlock-chars actor={actorId} all={PyFormat.Bool(unlockAll)} added={unlockedCount} online={PyFormat.Bool(online)}");
        var text = unlockedCount > 0 ? $"已解锁 {unlockedCount} 名角色" : "目标角色均已拥有，无需重复解锁";
        return new(true, BuildResultMessage(text, online, pushed), online, pushed, new OrderedMap { ["added"] = (long)unlockedCount });
    }

    public async Task<GmActionResult> EditCharacterAsync(
        long actorId,
        long charId,
        bool maxOut,
        bool maxAllOwned,
        long? level,
        long? breakLevel,
        long? awakeLevel,
        long?[]? skills,
        long? likabilityLevel,
        long? skinId,
        CancellationToken ct)
    {
        var ctx = ResolveContext(actorId);
        if (ctx is null) return new(false, $"未找到玩家 {actorId}", false, 0);

        var (updatedCount, frames) = StateAccess.Run(() =>
        {
            var data = ctx.State.Data;
            var chars = data.Map("chars");
            var cult = runtime.Cultivation;

            long[] targets;
            if (maxAllOwned)
            {
                targets = chars.Keys.Select(k => long.Parse(k, CultureInfo.InvariantCulture)).Order().ToArray();
            }
            else
            {
                if (charId <= 0) return (0, new List<GachaEngine.Message>());
                var key = PlayerState.Key(charId);
                if (!chars.ContainsKey(key))
                {
                    chars[key] = PlayerState.NewCharacter();
                    var defaultSkinId = charId * 100 + 1;
                    if (PlayerState.ItemCount(data, defaultSkinId) == 0)
                        PlayerState.AddItem(data, defaultSkinId, 1);
                }
                targets = [charId];
            }

            foreach (var cid in targets)
            {
                var rec = PlayerState.NormalizeCharRecord(data, cid, out var sk);
                var maxLv = cult.CharacterMaxLevel;
                var maxBrk = cult.GetMaxBreakLevel(cid);
                var maxAwk = cult.GetMaxAwakeLevel(cid);
                var maxLik = cult.GetMaxLikabilityLevel(cid);

                if (maxOut || maxAllOwned)
                {
                    rec[0] = 0L;
                    rec[1] = (long)maxLv;
                    rec[2] = (long)maxBrk;
                    rec[3] = (long)maxAwk;
                    rec[4] = 0L;
                    rec[5] = (long)maxLik;
                    for (var i = 0; i < 3; i++)
                        sk[i] = (long)cult.GetMaxSkillLevel(cid, i);
                }
                else
                {
                    if (level.HasValue)
                    {
                        rec[1] = Math.Clamp(level.Value, 1L, maxLv);
                        rec[0] = 0L;
                    }
                    if (breakLevel.HasValue)
                        rec[2] = Math.Clamp(breakLevel.Value, 0L, maxBrk);
                    if (awakeLevel.HasValue)
                        rec[3] = Math.Clamp(awakeLevel.Value, 0L, maxAwk);
                    if (likabilityLevel.HasValue)
                    {
                        rec[5] = Math.Clamp(likabilityLevel.Value, 1L, maxLik);
                        rec[4] = 0L;
                    }
                    if (skills is { Length: > 0 })
                    {
                        for (var i = 0; i < Math.Min(3, skills.Length); i++)
                            if (skills[i].HasValue)
                                sk[i] = Math.Clamp(skills[i]!.Value, 1L, cult.GetMaxSkillLevel(cid, i));
                    }
                    if (skinId.HasValue && skinId.Value >= 1)
                    {
                        rec[7] = skinId.Value;
                        var skinItemId = cid * 100 + skinId.Value;
                        if (PlayerState.ItemCount(data, skinItemId) == 0)
                            PlayerState.AddItem(data, skinItemId, 1);
                    }
                }
                rec[6] = sk;
                chars[PlayerState.Key(cid)] = rec.ToList();
            }

            if (targets.Length > 0) ctx.State.SaveUnderLock();
            var push = new List<GachaEngine.Message>();
            if (targets.Length > 0)
            {
                push.Add(new(13, Messages.BuildMid13(chars, PlayerState.AllVehiclesRaw(data), maxAllOwned ? 1 : 0, maxAllOwned ? null : targets)));
                push.Add(new(12, Messages.BuildMid12ForState(data)));
            }
            return (targets.Length, push);
        });

        if (updatedCount == 0) return new(false, "未指定有效的目标角色", false, 0);
        var (online, pushed) = await PushFramesToActorAsync(actorId, frames, ct);
        runtime.Log.Write($"[gm-web] edit-char actor={actorId} cid={charId} maxOut={PyFormat.Bool(maxOut)} maxAll={PyFormat.Bool(maxAllOwned)} updated={updatedCount}");
        var label = maxAllOwned ? $"已将全部 {updatedCount} 名已拥有角色一键满配" : $"角色 #{charId} 属性已更新";
        return new(true, BuildResultMessage(label, online, pushed), online, pushed, new OrderedMap { ["updated"] = (long)updatedCount });
    }

    public async Task<GmActionResult> UnlockVehiclesAsync(long actorId, IReadOnlyList<long> vehicleIds, bool unlockAll, CancellationToken ct)
    {
        var ctx = ResolveContext(actorId);
        if (ctx is null) return new(false, $"未找到玩家 {actorId}", false, 0);

        var targets = unlockAll
            ? VehicleData.Vehicles.Keys.Order().ToArray()
            : vehicleIds.Where(id => id > 0).Distinct().ToArray();
        if (targets.Length == 0) return new(false, "未指定有效载具 ID", false, 0);

        var (addedCount, frames) = StateAccess.Run(() =>
        {
            var data = ctx.State.Data;
            var addedRaws = new List<byte[]>();
            foreach (var vid in targets)
            {
                if (PlayerState.AddVehicle(data, vid, out var raw))
                    addedRaws.Add(raw);
            }
            if (addedRaws.Count > 0) ctx.State.SaveUnderLock();

            var push = new List<GachaEngine.Message>();
            if (addedRaws.Count > 0)
                push.Add(new(13, Messages.BuildMid13(new OrderedMap(), addedRaws, isAll: 0)));
            return (addedRaws.Count, push);
        });

        var (online, pushed) = await PushFramesToActorAsync(actorId, frames, ct);
        runtime.Log.Write($"[gm-web] unlock-vehicles actor={actorId} all={PyFormat.Bool(unlockAll)} added={addedCount}");
        var text = addedCount > 0 ? $"已解锁 {addedCount} 辆载具" : "目标载具均已拥有";
        return new(true, BuildResultMessage(text, online, pushed), online, pushed, new OrderedMap { ["added"] = (long)addedCount });
    }

    public async Task<GmActionResult> ModifyLevelsAsync(
        long actorId,
        string action,
        long[] levelIds,
        long chapterId,
        int stars,
        CancellationToken ct)
    {
        var ctx = ResolveContext(actorId);
        if (ctx is null) return new(false, $"未找到玩家 {actorId}", false, 0);

        var act = action.Trim().ToLowerInvariant();
        var clampedStars = Math.Clamp(stars, 0, 3);
        long[] starArr = clampedStars switch
        {
            3 => [1L, 1L, 1L],
            2 => [1L, 1L, 0L],
            1 => [1L, 0L, 0L],
            _ => [0L, 0L, 0L],
        };

        var (affected, frames) = StateAccess.Run(() =>
        {
            var data = ctx.State.Data;
            var levels = data.Map("levels");
            var count = 0;

            if (act == "reset_stars")
            {
                foreach (var k in levels.Keys.ToArray())
                {
                    if (levels.Get(k) is List<object?> row && row.Count >= 6)
                    {
                        levels[k] = new List<object?>
                        {
                            row[0],
                            new List<object?> { 0L, 0L, 0L },
                            row[2], row[3], row[4], row[5],
                        };
                        count++;
                    }
                }
            }
            else
            {
                IEnumerable<long> targets = act switch
                {
                    "chapter" when chapterId > 0 => StageData.Levels.Values.Where(l => l.ChapterId == chapterId).Select(l => l.Id).Order(),
                    "all_main" => StageData.Levels.Values
                        .Where(l => StageData.Chapters.TryGetValue(l.ChapterId, out var ch) && ch.Type == 0)
                        .Select(l => l.Id).Order(),
                    "all" => StageData.Levels.Keys.Order(),
                    _ => levelIds.Where(id => id > 0).Distinct(),
                };

                foreach (var lid in targets)
                {
                    var key = PlayerState.Key(lid);
                    var prev = levels.Get(key) as List<object?>;
                    if (prev is not { Count: >= 6 })
                        prev = [0L, new List<object?>(), new List<object?>(), 0L, 0L, 0L];
                    levels[key] = new List<object?>
                    {
                        1L,
                        starArr.Cast<object?>().ToList(),
                        new List<object?> { 1L },
                        prev[3], prev[4], prev[5],
                    };
                    count++;
                }
            }

            if (count > 0) ctx.State.SaveUnderLock();
            var push = new List<GachaEngine.Message>();
            if (count > 0)
            {
                var lastId = data.Int("lastEnterId");
                var starRewards = runtime.Options.TutorialReward != 0;
                var chapterCounts = starRewards
                    ? StageState.GetChapterCounts(data).Select(c => (c.ChapterId, c.DayCount, c.WeeklyEnergyCount)).ToArray()
                    : null;
                push.Add(new(18, Messages.BuildMid18(
                    levels,
                    isAll: 1,
                    lastEnterId: lastId,
                    lastEnterTime: lastId != 0 ? NowUnix : 0,
                    collectState: starRewards ? id => LevelStarRewardService.CollectState(data, id) : null,
                    groups: starRewards ? LevelStarRewardService.ClaimedGroups(data) : null,
                    dayPassCount: starRewards ? id => StageState.LevelDayCount(data, id) : null,
                    sweepDayPassCount: starRewards ? id => StageState.LevelSweepDayCount(data, id) : null,
                    chapterCounts: chapterCounts is { Length: > 0 } ? chapterCounts : null)));
            }
            return (count, push);
        });

        if (affected == 0) return new(false, "没有可修改的目标关卡", false, 0);
        var (online, pushed) = await PushFramesToActorAsync(actorId, frames, ct);
        runtime.Log.Write($"[gm-web] levels actor={actorId} action={act} chapter={chapterId} stars={clampedStars} affected={affected}");
        return new(true, BuildResultMessage($"已更新 {affected} 个关卡进度", online, pushed), online, pushed,
            new OrderedMap { ["affected"] = (long)affected });
    }

    // ------------------------------------------------------------------
    // 4. 邮件、礼包码与卡池运营
    // ------------------------------------------------------------------

    public List<object?>? ListPlayerMails(long actorId)
    {
        var ctx = ResolveContext(actorId);
        if (ctx is null) return null;
        var list = ctx.Mail.Load();
        var result = new List<object?>(list.Count);
        foreach (var entry in list)
        {
            if (entry is OrderedMap map)
            {
                var copy = StateAccess.Clone(map);
                copy["idStr"] = J.UInt(copy.Get("id")).ToString(CultureInfo.InvariantCulture);
                result.Add(copy);
            }
            else
            {
                result.Add(entry);
            }
        }
        return result;
    }

    public async Task<GmActionResult> SendMailAsync(
        long actorId,
        bool sendAll,
        long templateId,
        string title,
        string body,
        IReadOnlyList<(long Id, long Count)> items,
        int expireDays,
        CancellationToken ct)
    {
        var cleanTitle = title.Trim();
        var cleanBody = body.Trim();
        if (cleanTitle.Length == 0) return new(false, "邮件标题不能为空", false, 0);
        var lifetimeSec = Math.Clamp(expireDays <= 0 ? 30 : expireDays, 1, 365) * 86400L;
        var tpl = templateId > 0 ? templateId : 3000201L;

        var targetIds = sendAll
            ? CollectAccountEntries().Select(a => a.Int("actorId")).Distinct().ToArray()
            : [actorId];

        var sentAccounts = 0;
        var pushedOnline = 0;
        long lastMailId = 0;

        foreach (var tid in targetIds)
        {
            var ctx = ResolveContext(tid);
            if (ctx is null) continue;
            var (mailId, mid31, mid33) = ctx.Mail.AddCustomMail(tpl, cleanTitle, cleanBody, items, NowUnix, lifetimeSec);
            lastMailId = mailId;
            sentAccounts++;
            var (online, _) = await PushFramesToActorAsync(ctx.ActorId, [new(31, mid31), new(33, mid33)], ct);
            if (online) pushedOnline++;
        }

        if (sentAccounts == 0) return new(false, "未找到任何有效收件玩家", false, 0);
        runtime.Log.Write($"[gm-web] mail-send all={PyFormat.Bool(sendAll)} target={actorId} sent={sentAccounts} onlinePushed={pushedOnline} title='{cleanTitle}' items={items.Count}");
        return new(true, $"邮件已发送至 {sentAccounts} 个账号（在线即时推送 {pushedOnline} 人）",
            pushedOnline > 0, pushedOnline,
            new OrderedMap
            {
                ["sent"] = (long)sentAccounts,
                ["onlinePushed"] = (long)pushedOnline,
                ["mailId"] = lastMailId,
                ["mailIdStr"] = unchecked((ulong)lastMailId).ToString(CultureInfo.InvariantCulture),
            });
    }

    public async Task<GmActionResult> DeleteMailAsync(long actorId, ulong mailId, bool forceAll, CancellationToken ct)
    {
        var ctx = ResolveContext(actorId);
        if (ctx is null) return new(false, $"未找到玩家 {actorId}", false, 0);
        var (deleted, mid31, mid33) = ctx.Mail.GmDelete(mailId, forceAll);
        var (online, pushed) = deleted > 0
            ? await PushFramesToActorAsync(ctx.ActorId, [new(31, mid31), new(33, mid33)], ct)
            : (runtime.Sessions.FindOnlineByActor(ctx.ActorId) is not null, 0);
        runtime.Log.Write($"[gm-web] mail-delete actor={actorId} mailId={mailId} forceAll={PyFormat.Bool(forceAll)} deleted={deleted}");
        return new(true, BuildResultMessage($"已删除 {deleted} 封邮件", online, pushed), online, pushed,
            new OrderedMap { ["deleted"] = (long)deleted });
    }

    public List<object?> ListGiftCodes() =>
        runtime.Misc.ListGiftCodes().Select(c => (object?)new OrderedMap
        {
            ["code"] = c.Code,
            ["title"] = c.Title,
            ["expireUnix"] = c.ExpireUnix,
            ["isBuiltin"] = c.IsBuiltin,
            ["isCustomOverride"] = c.IsCustomOverride,
            ["canDelete"] = !c.IsBuiltin || c.IsCustomOverride,
            ["rewards"] = c.Rewards.Select(r => (object?)new OrderedMap
            {
                ["id"] = r.Id,
                ["name"] = GmCatalog.ResolveItemName(r.Id),
                ["count"] = r.Count,
            }).ToList(),
        }).ToList();

    public GmActionResult UpsertGiftCode(string code, string title, long expireUnix, IReadOnlyList<(long Id, long Count)> rewards)
    {
        var ok = runtime.Misc.UpsertGiftCode(code, title, expireUnix, rewards);
        if (!ok) return new(false, "礼包码格式无效或未配置有效奖励道具", false, 0);
        runtime.Log.Write($"[gm-web] giftcode-upsert code='{code.Trim().ToUpperInvariant()}' rewards={rewards.Count}");
        return new(true, $"礼包码 {code.Trim().ToUpperInvariant()} 已保存（立即生效）", false, 0);
    }

    public GmActionResult DeleteGiftCode(string code)
    {
        var ok = runtime.Misc.DeleteGiftCode(code);
        if (!ok) return new(false, $"未在自定义 giftcodes.json 中找到礼包码 {code}（内置默认码不可直接删除，可通过同名覆盖）", false, 0);
        runtime.Log.Write($"[gm-web] giftcode-delete code='{code.Trim().ToUpperInvariant()}'");
        return new(true, $"自定义礼包码 {code.Trim().ToUpperInvariant()} 已删除", false, 0);
    }

    public OrderedMap GetGachaOverview()
    {
        var cfg = runtime.Gacha.SnapshotConfig();
        var active = runtime.Gacha.GetActivePools();
        var activeSet = new HashSet<long>(active);
        var poolsMap = cfg.Get("pools") as OrderedMap ?? new OrderedMap();
        var pools = new List<object?>();
        foreach (var (k, v) in poolsMap)
        {
            if (!long.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid) || v is not OrderedMap row) continue;
            pools.Add(new OrderedMap
            {
                ["id"] = pid,
                ["name"] = row.Str("name"),
                ["gachaGroup"] = row.Int("gachaGroup"),
                ["upCharacter"] = row.Int("up_character"),
                ["pityLimit"] = row.Int("pityLimit", 60),
                ["firstPityLimit"] = row.Int("firstPityLimit", row.Int("pityLimit", 60)),
                ["costItem"] = row.Int("costItem"),
                ["maxCount"] = row.Int("maxCount"),
                ["active"] = activeSet.Contains(pid),
            });
        }
        pools.Sort((a, b) =>
        {
            var ma = (OrderedMap)a!;
            var mb = (OrderedMap)b!;
            var ac = J.Truth(mb["active"]).CompareTo(J.Truth(ma["active"]));
            return ac != 0 ? ac : ma.Int("id").CompareTo(mb.Int("id"));
        });

        return new OrderedMap
        {
            ["activePools"] = active.Select(id => (object?)id).ToList(),
            ["pools"] = pools,
        };
    }

    public async Task<GmActionResult> SaveActivePoolsAsync(long[] poolIds, CancellationToken ct)
    {
        if (!runtime.Gacha.SaveActivePools(poolIds))
            return new(false, "请至少选择一个有效的卡池 ID", false, 0);
        runtime.HotUpdate.SyncWatchedFileHash("gacha.json");

        var pushed = 0;
        foreach (var s in runtime.Sessions.SnapshotOnlineSessions())
        {
            if (s.Context is not { } ctx) continue;
            var frame = new GachaEngine.Message(21, runtime.Gacha.BuildMid21(ctx.State));
            if (await s.Writer.TrySendManyAsync([frame], ct))
                pushed++;
        }

        runtime.Log.Write($"[gm-web] gacha-active pools=[{string.Join(",", poolIds)}] pushed={pushed}");
        return new(true, $"当前开放卡池已保存（共 {poolIds.Length} 个，在线推送 {pushed} 人）", pushed > 0, pushed);
    }

    public async Task<GmActionResult> ResetPlayerPityAsync(long actorId, long poolId, CancellationToken ct)
    {
        var ctx = ResolveContext(actorId);
        if (ctx is null) return new(false, $"未找到玩家 {actorId}", false, 0);

        var frame = StateAccess.Run(() =>
        {
            var data = ctx.State.Data;
            var pity = (OrderedMap)data.SetDefault("rafflePity", new OrderedMap())!;
            byte[] body21;
            if (poolId > 0)
            {
                pity.Remove(PlayerState.Key(poolId));
                var pool = runtime.Gacha.GetPool(poolId);
                var group = pool?.Int("gachaGroup") ?? 0;
                if (group is 2 or 3 or 5)
                {
                    pity.Remove($"_group_{group}_pityLeft");
                    foreach (var k in pity.Keys.ToArray())
                    {
                        if (k.StartsWith('_') || !long.TryParse(k, NumberStyles.Integer, CultureInfo.InvariantCulture, out var siblingId))
                            continue;
                        if (runtime.Gacha.GetPool(siblingId)?.Int("gachaGroup") == group && pity.Get(k) is OrderedMap sp)
                        {
                            var sPool = runtime.Gacha.GetPool(siblingId);
                            var sLimit = sPool?.Int("pityLimit", 60) ?? 60;
                            var sFirst = sPool?.Int("firstPityLimit", sLimit) ?? sLimit;
                            sp["pityLeft"] = sFirst;
                            sp["guaranteedUp"] = false;
                            sp["firstPityDone"] = sFirst == sLimit;
                        }
                    }
                }
                body21 = runtime.Gacha.BuildMid21UnderLock(ctx.State);
            }
            else
            {
                pity.Clear();
                body21 = runtime.Gacha.BuildMid21UnderLock(ctx.State);
                pity.Clear();
            }
            ctx.State.SaveUnderLock();
            return new GachaEngine.Message(21, body21);
        });

        var (online, pushed) = await PushFramesToActorAsync(ctx.ActorId, [frame], ct);
        runtime.Log.Write($"[gm-web] gacha-reset-pity actor={actorId} poolId={poolId} online={PyFormat.Bool(online)}");
        var msg = poolId > 0 ? $"已重置玩家 {actorId} 在卡池 #{poolId} 的保底记录" : $"已清空玩家 {actorId} 的全部卡池保底记录";
        return new(true, BuildResultMessage(msg, online, pushed), online, pushed);
    }

    // ------------------------------------------------------------------
    // 内部辅助
    // ------------------------------------------------------------------

    private PlayerContext? ResolveContext(long actorId)
    {
        if (actorId <= 0 || actorId == runtime.PrimaryActorId)
            return runtime.DefaultContext;
        return runtime.FindContextByActorId(actorId);
    }

    private async Task<(bool Online, int PushedFrames)> PushFramesToActorAsync(
        long actorId,
        IReadOnlyList<GachaEngine.Message> frames,
        CancellationToken ct)
    {
        var session = runtime.Sessions.FindOnlineByActor(actorId);
        if (session is null) return (false, 0);
        if (frames.Count == 0) return (true, 0);
        var sent = await session.Writer.TrySendManyAsync(frames, ct);
        return (sent, sent ? frames.Count : 0);
    }

    private static string BuildResultMessage(string baseMsg, bool online, int pushedFrames) =>
        online
            ? (pushedFrames > 0 ? $"{baseMsg}（已实时推送在线客户端 {pushedFrames} 帧）" : $"{baseMsg}（玩家在线）")
            : $"{baseMsg}（玩家离线，已写入存档）";
}
