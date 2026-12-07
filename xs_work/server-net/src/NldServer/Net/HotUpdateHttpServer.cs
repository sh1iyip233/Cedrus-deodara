using System.Globalization;
using System.Net;
using System.Net.Sockets;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Sessions;

namespace NldServer.Net;

/// <summary>
/// 可选的本地热更资源、运维与网页 GM HTTP 服务（基于纯用户态 <see cref="TcpListener"/> 监听 <c>127.0.0.1:{httpPort}</c>，
/// 零外部 NuGet 依赖，不依赖 Windows <c>HTTP.sys</c> / URLACL，非管理员双击启动同样稳定可用）。
/// </summary>
public sealed class HotUpdateHttpServer
{
    private readonly ServerRuntime _runtime;
    private readonly GmApiRouter _gmRouter;
    private TcpListener? _listener;
    public int Port { get; }

    public HotUpdateHttpServer(ServerRuntime runtime, int port)
    {
        _runtime = runtime;
        _gmRouter = new GmApiRouter(runtime);
        Port = port;
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        if (Port <= 0) return;
        _listener = new TcpListener(IPAddress.Loopback, Port);
        try
        {
            _listener.Start();
            _runtime.Log.Write($"[http] listening on http://127.0.0.1:{Port}/");
            if (_runtime.HotUpdate.CurrentConfig.GmEnabled)
                _runtime.Log.Write($"[http] GM panel: http://127.0.0.1:{Port}/gm");
        }
        catch (Exception ex)
        {
            _runtime.Log.Write($"[http] failed to bind port {Port}: {ex.Message}");
            return;
        }

        using var reg = cancellationToken.Register(() =>
        {
            try { _listener.Stop(); } catch { }
        });

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(cancellationToken); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
                catch (SocketException) when (cancellationToken.IsCancellationRequested) { break; }
                catch (ObjectDisposedException) { break; }

                client.NoDelay = true;
                _ = HandleSafeAsync(client, cancellationToken);
            }
        }
        finally
        {
            try { _listener.Stop(); } catch { }
        }
    }

    private async Task HandleSafeAsync(TcpClient client, CancellationToken cancellationToken)
    {
        using (client)
        {
            using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            reqCts.CancelAfter(TimeSpan.FromSeconds(15));
            var stream = client.GetStream();
            var res = new MiniHttpResponse(stream);
            try
            {
                var req = await MiniHttpParser.ReadRequestAsync(stream, reqCts.Token);
                if (req is null) return;
                await HandleAsync(req, res, reqCts.Token);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                try
                {
                    await res.SendJsonAsync(500, new OrderedMap { ["code"] = 500L, ["error"] = ex.Message }, CancellationToken.None);
                }
                catch { }
            }
        }
    }

    private async Task HandleAsync(MiniHttpRequest req, MiniHttpResponse res, CancellationToken cancellationToken)
    {
        var path = req.Path.TrimEnd('/');
        if (path.Length == 0) path = "/";

        if (await _gmRouter.TryHandleAsync(req, res, path, cancellationToken))
            return;

        if (req.Method == "GET" && path == "/health")
        {
            var cfg = _runtime.HotUpdate.CurrentConfig;
            await res.SendJsonAsync(200, new OrderedMap
            {
                ["status"] = "ok",
                ["online"] = (long)_runtime.Sessions.OnlineCount,
                ["fixVersion"] = (long)cfg.FixVersion,
                ["maintenance"] = cfg.Maintenance,
                ["serverOpen"] = _runtime.Accounts.Config.ServerOpen,
                ["dayKey"] = (long)GameClock.DayKey(_runtime.Clock.UtcNow),
                ["unixSeconds"] = _runtime.Clock.UnixSeconds,
            }, cancellationToken);
            return;
        }

        if (req.Method == "GET" && path is "/server_status" or "/api/server/status")
        {
            var cfg = _runtime.HotUpdate.CurrentConfig;
            var isOpen = !cfg.Maintenance && _runtime.Accounts.Config.ServerOpen;
            await res.SendJsonAsync(200, new OrderedMap
            {
                ["code"] = 0L,
                ["trace_id"] = Guid.NewGuid().ToString("N"),
                ["message"] = isOpen ? "ok" : cfg.MaintenanceMessage,
                ["data"] = new OrderedMap
                {
                    ["is_open"] = isOpen ? 1L : 0L,
                    ["status"] = isOpen ? 1L : 0L,
                },
            }, cancellationToken);
            return;
        }

        if (req.Method == "GET" && (path == "/_ExtBuildInfo.json" || path.EndsWith("/_ExtBuildInfo.json", StringComparison.OrdinalIgnoreCase)))
        {
            await res.SendJsonAsync(200, _runtime.HotUpdate.CurrentConfig.ToExtBuildJson(), cancellationToken);
            return;
        }

        if (req.Method == "POST" && path == "/admin/reload")
        {
            var summary = await _runtime.HotUpdate.ReloadIfChangedAsync(forceReloadAll: true, cancellationToken);
            await res.SendJsonAsync(200, new OrderedMap
            {
                ["ok"] = true,
                ["changed"] = summary.AnyChanged,
                ["files"] = summary.ChangedFiles.Cast<object?>().ToList(),
                ["fixVersion"] = (long)summary.FixVersion,
                ["maintenance"] = summary.Maintenance,
                ["kicked"] = (long)summary.KickedCount,
                ["pushed"] = (long)summary.PushedSessions,
            }, cancellationToken);
            return;
        }

        if (req.Method == "POST" && path == "/admin/daychange")
        {
            var pushed = await _runtime.DayChange.CheckAndBroadcastAsync(cancellationToken);
            await res.SendJsonAsync(200, new OrderedMap
            {
                ["ok"] = true,
                ["dayKey"] = (long)GameClock.DayKey(_runtime.Clock.UtcNow),
                ["pushed"] = (long)pushed,
            }, cancellationToken);
            return;
        }

        if (req.Method == "POST" && path == "/admin/kick")
        {
            var qActor = req.GetQuery("actorId");
            var qReason = req.GetQuery("reason");
            var actorId = long.TryParse(qActor, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedActor) ? parsedActor : 0L;
            var reason = int.TryParse(qReason, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedReason) ? parsedReason : Consts.DR_SERVER_DOWN;

            var kicked = actorId > 0
                ? (await _runtime.Sessions.KickActorAsync(actorId, reason, revokeLoginKey: true) ? 1 : 0)
                : await _runtime.Sessions.KickAllAsync(reason, revokeLoginKey: true);

            await res.SendJsonAsync(200, new OrderedMap
            {
                ["ok"] = true,
                ["actorId"] = actorId,
                ["reason"] = (long)reason,
                ["kicked"] = (long)kicked,
            }, cancellationToken);
            return;
        }

        if (req.Method == "GET" && (path.StartsWith("/yoo/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/client_res/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/config/", StringComparison.OrdinalIgnoreCase)))
        {
            if (await TryServeStaticAsync(res, path, cancellationToken))
                return;
        }

        await res.SendJsonAsync(404, new OrderedMap { ["code"] = 404L, ["error"] = "not found" }, cancellationToken);
    }

    private async Task<bool> TryServeStaticAsync(MiniHttpResponse res, string requestPath, CancellationToken cancellationToken)
    {
        var cfg = _runtime.HotUpdate.CurrentConfig;
        string rootDir;
        string relPath;
        if (requestPath.StartsWith("/yoo/", StringComparison.OrdinalIgnoreCase))
        {
            rootDir = cfg.YooAssetRoot;
            relPath = requestPath["/yoo/".Length..];
        }
        else if (requestPath.StartsWith("/client_res/", StringComparison.OrdinalIgnoreCase))
        {
            rootDir = Directory.Exists(cfg.YooAssetRoot) ? cfg.YooAssetRoot : cfg.CdnRoot;
            relPath = requestPath["/client_res/".Length..];
        }
        else
        {
            rootDir = cfg.CdnRoot;
            relPath = requestPath["/config/".Length..];
        }

        var fullRoot = Path.GetFullPath(rootDir);
        if (!Directory.Exists(fullRoot)) return false;

        var safeRel = relPath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, safeRel));
        if (!candidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(candidate, fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            await res.SendEmptyAsync(403, cancellationToken);
            return true;
        }

        if (!File.Exists(candidate))
        {
            if (requestPath.StartsWith("/client_res/", StringComparison.OrdinalIgnoreCase) && Directory.Exists(cfg.CdnRoot))
            {
                var cdnFull = Path.GetFullPath(cfg.CdnRoot);
                var cdnCand = Path.GetFullPath(Path.Combine(cdnFull, safeRel));
                if (cdnCand.StartsWith(cdnFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && File.Exists(cdnCand))
                    candidate = cdnCand;
                else
                    return false;
            }
            else
            {
                return false;
            }
        }

        var bytes = await File.ReadAllBytesAsync(candidate, cancellationToken);
        var contentType = candidate.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "application/json; charset=utf-8"
            : candidate.EndsWith(".xml", StringComparison.OrdinalIgnoreCase) ? "application/xml; charset=utf-8"
            : candidate.EndsWith(".hash", StringComparison.OrdinalIgnoreCase) ? "text/plain; charset=utf-8"
            : "application/octet-stream";
        await res.SendBytesAsync(200, contentType, bytes, cancellationToken);
        return true;
    }
}
