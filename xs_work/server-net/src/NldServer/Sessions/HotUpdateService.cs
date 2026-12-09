using System.Security.Cryptography;
using NldServer.Domain;
using NldServer.Proto;

namespace NldServer.Sessions;

/// <summary>
/// 服务端热更与配置热重载协调器：
/// <list type="bullet">
/// <item>监控 <c>hotupdate.json</c>、<c>auth.json</c>、<c>gacha.json</c>、<c>activities.json</c>、<c>shop.json</c>、<c>cultivation.json</c> 文件变更；</item>
/// <item>无需重启进程即可热重载配置，并向在线会话主动推送 <c>logic[31]=FixVersion (mid=15)</c>、公告（<c>mid=64</c>）、卡池/活动/商店刷新（<c>mid=21/147/144</c>）；</item>
/// <item>当维护开关开启、强更版本递增或新增账号封禁时，通过 <c>mid=5 Gt_Clt_Disconnect</c> 实时踢下线。</item>
/// </list>
/// </summary>
public sealed class HotUpdateService
{
    public sealed record ReloadSummary(
        bool AnyChanged,
        IReadOnlyList<string> ChangedFiles,
        int FixVersion,
        bool Maintenance,
        int KickedCount,
        int PushedSessions);

    private readonly ServerRuntime _runtime;
    private readonly object _reloadGate = new();
    private readonly Dictionary<string, string> _hashes = new(StringComparer.OrdinalIgnoreCase);

    public HotUpdateConfig CurrentConfig { get; private set; }

    public HotUpdateService(ServerRuntime runtime, HotUpdateConfig initialConfig)
    {
        _runtime = runtime;
        CurrentConfig = initialConfig;
        CaptureInitialHashes();
    }

    private IEnumerable<(string Name, string Path)> WatchedFiles()
    {
        var dir = _runtime.Options.DataDir;
        yield return ("hotupdate.json", Path.GetFullPath(Path.Combine(dir, "hotupdate.json")));
        yield return ("auth.json", Path.GetFullPath(Path.Combine(dir, "auth.json")));
        yield return ("gacha.json", Path.GetFullPath(Path.Combine(dir, "gacha.json")));
        yield return ("activities.json", Path.GetFullPath(Path.Combine(dir, "activities.json")));
        yield return ("shop.json", Path.GetFullPath(Path.Combine(dir, "shop.json")));
        yield return ("cultivation.json", Path.GetFullPath(Path.Combine(dir, "cultivation.json")));
    }

    private void CaptureInitialHashes()
    {
        lock (_reloadGate)
        {
            foreach (var (name, path) in WatchedFiles())
                _hashes[name] = ComputeHash(path);
        }
    }

    private static string ComputeHash(string path)
    {
        if (!File.Exists(path)) return "";
        try { return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))); }
        catch { return ""; }
    }

    public void SyncWatchedFileHash(string fileName)
    {
        lock (_reloadGate)
        {
            foreach (var (name, path) in WatchedFiles())
            {
                if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
                {
                    _hashes[name] = ComputeHash(path);
                    return;
                }
            }
        }
    }

    public async Task<ReloadSummary> ReloadIfChangedAsync(bool forceReloadAll = false, CancellationToken cancellationToken = default, bool suppressNoticePush = false)
    {
        var changed = new List<string>();
        HotUpdateConfig prevHot;
        HotUpdateConfig nextHot;
        AuthConfig nextAuth;

        lock (_reloadGate)
        {
            foreach (var (name, path) in WatchedFiles())
            {
                var h = ComputeHash(path);
                if (forceReloadAll || !_hashes.TryGetValue(name, out var old) || !string.Equals(old, h, StringComparison.Ordinal))
                {
                    _hashes[name] = h;
                    changed.Add(name);
                }
            }

            if (changed.Count == 0)
                return new(false, [], CurrentConfig.FixVersion, CurrentConfig.Maintenance, 0, 0);

            prevHot = CurrentConfig;
            var dir = _runtime.Options.DataDir;
            nextHot = HotUpdateConfig.Load(dir, _runtime.Options.CaptureDir);
            CurrentConfig = nextHot;

            var cultivationChanged = changed.Contains("cultivation.json");
            var shopChanged = changed.Contains("shop.json");
            var actChanged = changed.Contains("activities.json");
            var gachaChanged = changed.Contains("gacha.json");
            var authChanged = changed.Contains("auth.json");

            if (cultivationChanged || shopChanged || actChanged)
                _runtime.ReloadDomainConfigs(cultivationChanged, shopChanged, actChanged);

            if (gachaChanged || cultivationChanged)
                _runtime.Gacha.Reload(_runtime.Cultivation);

            if (authChanged || changed.Contains("hotupdate.json"))
            {
                nextAuth = AuthConfig.Load(dir, _runtime.Accounts.Config.TokenSecret);
                // hotupdate.json 的 maintenance 开关联动服务器开放状态
                _runtime.Accounts.UpdateConfig(nextAuth);
            }
            else
            {
                nextAuth = _runtime.Accounts.Config;
            }
        }

        _runtime.Log.Write($"[hotupdate] reloaded files=[{string.Join(",", changed)}] fixVer={nextHot.FixVersion} maint={PyFormat.Bool(nextHot.Maintenance)}");

        var kicked = 0;
        var pushed = 0;

        // 1. 维护模式触发全服踢下线
        if (nextHot.Maintenance || !nextAuth.ServerOpen)
        {
            if (!string.IsNullOrWhiteSpace(nextHot.MaintenanceMessage))
                await BroadcastHorseLightAsync(nextHot.MaintenanceMessage, cancellationToken);
            kicked += await _runtime.Sessions.KickAllAsync(Consts.DR_SERVER_DOWN, revokeLoginKey: true);
            return new(true, changed, nextHot.FixVersion, nextHot.Maintenance, kicked, pushed);
        }

        // 2. 新封禁的在线玩家立即踢下线
        foreach (var session in _runtime.Sessions.SnapshotOnlineSessions())
        {
            if (session.ActorId > 0 && _runtime.Accounts.IsBanned(session.ActorId, session.Context?.AccountKey))
            {
                if (await _runtime.Sessions.KickActorAsync(session.ActorId, Consts.DR_ACCOUNT_IS_BAN, revokeLoginKey: true))
                    kicked++;
            }
        }

        // 3. FixVersion 递增且开启强更踢人
        var fixBumped = nextHot.FixVersion != prevHot.FixVersion;
        if (fixBumped && nextHot.ForceKickOnVersionBump)
        {
            if (!string.IsNullOrWhiteSpace(nextHot.Notice))
                await BroadcastHorseLightAsync(nextHot.Notice, cancellationToken);
            kicked += await _runtime.Sessions.KickAllAsync(Consts.DR_VERSION_ERROR, revokeLoginKey: true);
            return new(true, changed, nextHot.FixVersion, nextHot.Maintenance, kicked, pushed);
        }

        // 4. 在线增量推送（版本号、公告、卡池、活动、商店）
        var noticeChanged = !suppressNoticePush &&
                            !string.IsNullOrWhiteSpace(nextHot.Notice) &&
                            !string.Equals(nextHot.Notice, prevHot.Notice, StringComparison.Ordinal);
        var bpSeason = BattlePassService.ResolveTargetSeason(_runtime.Options);
        var now = _runtime.Clock.UtcNow;
        var nowSec = now.ToUnixTimeSeconds();
        var replay147 = _runtime.Replay.State.FirstOrDefault(f => ReplayFrames.Mid(f) == 147)?[2..] ?? [];

        foreach (var session in _runtime.Sessions.SnapshotOnlineSessions())
        {
            if (cancellationToken.IsCancellationRequested) break;
            if (session.Context is not { } ctx) continue;

            var frames = new List<GachaEngine.Message>();
            if (fixBumped)
            {
                StateAccess.Run(() =>
                {
                    ctx.State.Data.Map("logic")[PlayerState.Key(Consts.LOGIC_FIX_VERSION)] = (long)nextHot.FixVersion;
                    if (_runtime.Options.Save != 0) ctx.State.SaveUnderLock();
                });
                frames.Add(new(15, Messages.BuildMid15(new Json.OrderedMap
                {
                    [PlayerState.Key(Consts.LOGIC_FIX_VERSION)] = (long)nextHot.FixVersion
                }, isAll: 0)));
            }
            if (noticeChanged)
                frames.Add(new(64, Messages.BuildMid64HorseLight(nextHot.Notice)));
            if (changed.Contains("gacha.json"))
                frames.Add(new(21, _runtime.Gacha.BuildMid21(ctx.State)));
            if (changed.Contains("activities.json"))
            {
                var body147 = StateAccess.Run(() =>
                {
                    var activities = ctx.Activities;
                    var data = ctx.State.Data;
                    if (_runtime.Options.Save != 0 && activities.PrepareLogin(data, now, nowSec, bpSeason))
                        ctx.State.SaveUnderLock();
                    return activities.BuildLoginMid147(data, replay147, nowSec, bpSeason, _runtime.Log);
                });
                frames.Add(new(147, body147));
            }
            if (changed.Contains("shop.json") && _runtime.ShopConfig.IsLoaded)
            {
                var body144 = StateAccess.Run(() =>
                    ShopState.IsActive(ctx.State.Data) ? ShopService.BuildGetShopListWire(ctx.State.Data, _runtime.ShopConfig) : null);
                if (body144 is not null) frames.Add(new(144, body144));
            }

            if (frames.Count > 0 && await session.Writer.TrySendManyAsync(frames, cancellationToken))
                pushed++;
        }

        return new(true, changed, nextHot.FixVersion, nextHot.Maintenance, kicked, pushed);
    }

    public async Task<int> BroadcastHorseLightAsync(string content, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(content)) return 0;
        var msg = new GachaEngine.Message(64, Messages.BuildMid64HorseLight(content));
        var sent = 0;
        foreach (var s in _runtime.Sessions.SnapshotOnlineSessions())
        {
            if (await s.Writer.TrySendManyAsync([msg], cancellationToken))
                sent++;
        }
        return sent;
    }

    public async Task RunWatcherAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            var interval = CurrentConfig.WatchIntervalMs;
            try { await Task.Delay(interval, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }

            try { await ReloadIfChangedAsync(forceReloadAll: false, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
            catch (Exception ex) { _runtime.Log.Write($"[hotupdate] watcher error: {ex.Message}"); }
        }
    }
}
