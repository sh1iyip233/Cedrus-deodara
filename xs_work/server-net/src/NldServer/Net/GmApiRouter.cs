#nullable enable
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Sessions;

namespace NldServer.Net;

/// <summary>
/// 网页版 GM 后台静态页面与 REST API 路由处理器。
/// </summary>
public sealed class GmApiRouter
{
    private const int MaxBodyBytes = 1024 * 1024;
    private readonly ServerRuntime _runtime;
    private readonly GmService _gm;
    private readonly GmAuth _auth;

    public GmAuth Auth => _auth;

    public GmApiRouter(ServerRuntime runtime)
    {
        _runtime = runtime;
        _gm = new GmService(runtime);
        _auth = new GmAuth(runtime);
    }

    public async Task<bool> TryHandleAsync(MiniHttpRequest req, MiniHttpResponse res, string path, CancellationToken ct)
    {
        var method = req.Method;

        if (!_runtime.HotUpdate.CurrentConfig.GmEnabled)
            return false;

        // 根路径跳转到 /gm
        if (method == "GET" && path == "/")
        {
            await res.SendRedirectAsync("/gm", ct);
            return true;
        }

        // 内嵌前端静态资源
        if (method == "GET" && (path == "/gm" || path.StartsWith("/gm/", StringComparison.OrdinalIgnoreCase)))
        {
            return await TryServeWebAssetAsync(res, path, ct);
        }

        if (!path.StartsWith("/api/gm/", StringComparison.OrdinalIgnoreCase))
            return false;

        // 写操作统一 CSRF 校验
        if (!_auth.CheckCsrf(req))
        {
            await WriteJsonAsync(res, 403, new OrderedMap
            {
                ["ok"] = false,
                ["error"] = "CSRF check failed: missing X-Nld-Gm header",
            });
            return true;
        }

        // 鉴权相关端点（登录前允许访问）
        if (method == "GET" && path == "/api/gm/auth/status")
        {
            await WriteJsonAsync(res, 200, new OrderedMap
            {
                ["ok"] = true,
                ["authRequired"] = _auth.IsPasswordRequired,
                ["authenticated"] = _auth.IsAuthenticated(req),
            });
            return true;
        }

        if (method == "POST" && path == "/api/gm/auth/login")
        {
            var body = await ReadJsonBodyAsync(req, ct);
            var pwd = body?.Str("password") ?? "";
            if (!_auth.TryVerifyPassword(pwd))
            {
                await WriteJsonAsync(res, 401, new OrderedMap
                {
                    ["ok"] = false,
                    ["error"] = "密码错误",
                });
                return true;
            }
            var (token, exp) = _auth.IssueToken();
            _auth.SetAuthCookie(res, token, _runtime.HotUpdate.CurrentConfig.GmTokenTtlSeconds);
            await WriteJsonAsync(res, 200, new OrderedMap
            {
                ["ok"] = true,
                ["authenticated"] = true,
                ["token"] = token,
                ["expiresUnix"] = exp,
            });
            return true;
        }

        if (method == "POST" && path == "/api/gm/auth/logout")
        {
            _auth.ClearAuthCookie(res);
            await WriteJsonAsync(res, 200, new OrderedMap { ["ok"] = true });
            return true;
        }

        // 其余 /api/gm/* 接口统一鉴权
        if (!_auth.IsAuthenticated(req))
        {
            await WriteJsonAsync(res, 401, new OrderedMap
            {
                ["ok"] = false,
                ["authRequired"] = true,
                ["error"] = "未登录或登录已过期，请重新输入 GM 密码",
            });
            return true;
        }

        // ---------- 1. 总览与运维 ----------
        if (method == "GET" && path == "/api/gm/overview")
        {
            await WriteJsonAsync(res, 200, new OrderedMap
            {
                ["ok"] = true,
                ["data"] = _gm.GetOverview(),
            });
            return true;
        }

        if (method == "GET" && path == "/api/gm/catalog")
        {
            await WriteJsonAsync(res, 200, new OrderedMap
            {
                ["ok"] = true,
                ["data"] = GmCatalog.BuildCatalogPayload(_runtime),
            });
            return true;
        }

        if (method == "GET" && path == "/api/gm/sessions")
        {
            await WriteJsonAsync(res, 200, new OrderedMap
            {
                ["ok"] = true,
                ["sessions"] = _gm.ListOnlineSessions(),
            });
            return true;
        }

        if (method == "POST" && path == "/api/gm/sessions/kick")
        {
            var body = await ReadJsonBodyAsync(req, ct);
            var actorId = body?.Int("actorId") ?? 0L;
            var reason = (int)(body?.Int("reason", Consts.DR_SERVER_DOWN) ?? Consts.DR_SERVER_DOWN);
            await WriteActionAsync(res, await _gm.KickAsync(actorId, reason, ct));
            return true;
        }

        if (method == "POST" && path == "/api/gm/broadcast")
        {
            var body = await ReadJsonBodyAsync(req, ct);
            var content = body?.Str("content") ?? "";
            var persist = body is not null && J.Truth(body.Get("persist"));
            await WriteActionAsync(res, await _gm.BroadcastNoticeAsync(content, persist, ct));
            return true;
        }

        if (method == "POST" && path == "/api/gm/maintenance")
        {
            var body = await ReadJsonBodyAsync(req, ct);
            if (body is null) { await WriteBadRequestAsync(res, "无效的 JSON 请求体"); return true; }
            bool? maint = body.ContainsKey("maintenance") && body.Get("maintenance") is not null ? J.Truth(body.Get("maintenance")) : null;
            string? maintMsg = body.ContainsKey("maintenanceMessage") && body.Get("maintenanceMessage") is not null ? body.Str("maintenanceMessage") : null;
            int? fixVer = body.ContainsKey("fixVersion") && body.Get("fixVersion") is not null ? (int)body.Int("fixVersion") : null;
            bool? forceKick = body.ContainsKey("forceKickOnVersionBump") && body.Get("forceKickOnVersionBump") is not null ? J.Truth(body.Get("forceKickOnVersionBump")) : null;
            await WriteActionAsync(res, await _gm.UpdateServerControlAsync(maint, maintMsg, fixVer, forceKick, ct));
            return true;
        }

        if (method == "POST" && path == "/api/gm/reload")
        {
            await WriteActionAsync(res, await _gm.ReloadAllAsync(ct));
            return true;
        }

        if (method == "POST" && path == "/api/gm/daychange")
        {
            await WriteActionAsync(res, await _gm.TriggerDayChangeAsync(ct));
            return true;
        }

        if (method == "GET" && path == "/api/gm/logs")
        {
            var limit = int.TryParse(req.GetQuery("limit"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 200;
            var afterSeq = long.TryParse(req.GetQuery("afterSeq"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var a) ? a : 0L;
            var keyword = req.GetQuery("keyword");
            await WriteJsonAsync(res, 200, new OrderedMap
            {
                ["ok"] = true,
                ["data"] = _gm.GetLogs(limit, afterSeq, keyword),
            });
            return true;
        }

        // ---------- 2. 玩家列表与单玩家操作 ----------
        if (method == "GET" && path == "/api/gm/players")
        {
            var q = req.GetQuery("q")?.Trim() ?? "";
            var list = _gm.CollectAccountEntries();
            if (q.Length > 0)
            {
                list = list.Where(a =>
                    a.Int("actorId").ToString(CultureInfo.InvariantCulture).Contains(q, StringComparison.OrdinalIgnoreCase)
                    || a.Str("accountKey").Contains(q, StringComparison.OrdinalIgnoreCase)
                    || a.Str("nickname").Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
            }
            await WriteJsonAsync(res, 200, new OrderedMap
            {
                ["ok"] = true,
                ["players"] = list.Cast<object?>().ToList(),
            });
            return true;
        }

        if (path.StartsWith("/api/gm/players/", StringComparison.OrdinalIgnoreCase))
        {
            var rest = path["/api/gm/players/".Length..];
            var slash = rest.IndexOf('/');
            var actorStr = slash < 0 ? rest : rest[..slash];
            var subPath = slash < 0 ? "" : rest[slash..];
            if (!long.TryParse(actorStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var actorId) || actorId <= 0)
            {
                await WriteBadRequestAsync(res, $"无效的 actorId: {actorStr}");
                return true;
            }

            if (method == "GET" && subPath == "")
            {
                var detail = _gm.GetPlayerDetail(actorId);
                if (detail is null)
                {
                    await WriteJsonAsync(res, 404, new OrderedMap { ["ok"] = false, ["error"] = $"未找到玩家 {actorId}" });
                    return true;
                }
                await WriteJsonAsync(res, 200, new OrderedMap { ["ok"] = true, ["data"] = detail });
                return true;
            }

            if (method == "POST" && subPath == "/profile")
            {
                var body = await ReadJsonBodyAsync(req, ct);
                if (body is null) { await WriteBadRequestAsync(res, "无效的 JSON 请求体"); return true; }
                long? OptLong(string k) => body.ContainsKey(k) && body.Get(k) is not null ? body.Int(k) : null;
                string? OptStr(string k) => body.ContainsKey(k) && body.Get(k) is not null ? body.Str(k) : null;
                await WriteActionAsync(res, await _gm.UpdatePlayerProfileAsync(
                    actorId,
                    OptLong("level"),
                    OptLong("exp"),
                    OptStr("nickname"),
                    OptLong("guide"),
                    OptLong("stamina"),
                    OptLong("avatar"),
                    OptLong("headIcon"),
                    OptLong("background"),
                    ct));
                return true;
            }

            if (method == "POST" && subPath == "/ban")
            {
                var body = await ReadJsonBodyAsync(req, ct);
                if (body is null) { await WriteBadRequestAsync(res, "无效的 JSON 请求体"); return true; }
                var banned = J.Truth(body.Get("banned"));
                await WriteActionAsync(res, await _gm.SetBanStatusAsync(actorId, banned, ct));
                return true;
            }

            if (method == "POST" && subPath == "/items")
            {
                var body = await ReadJsonBodyAsync(req, ct);
                if (body is null) { await WriteBadRequestAsync(res, "无效的 JSON 请求体"); return true; }
                var mode = body.Str("mode", "add");
                var showPopup = !body.ContainsKey("popup") || J.Truth(body.Get("popup"));
                var items = ParseItemPairs(body.Get("items"));
                if (items.Count == 0 && body.ContainsKey("id"))
                    items.Add((body.Int("id"), body.Int("count")));
                await WriteActionAsync(res, await _gm.ModifyItemsAsync(actorId, mode, items, showPopup, ct));
                return true;
            }

            if (method == "POST" && subPath == "/characters/unlock")
            {
                var body = await ReadJsonBodyAsync(req, ct);
                if (body is null) { await WriteBadRequestAsync(res, "无效的 JSON 请求体"); return true; }
                var all = J.Truth(body.Get("all"));
                var ids = ParseLongList(body.Get("ids"));
                if (ids.Length == 0 && body.ContainsKey("id"))
                    ids = [body.Int("id")];
                await WriteActionAsync(res, await _gm.UnlockCharactersAsync(actorId, ids, all, ct));
                return true;
            }

            if (method == "POST" && subPath == "/characters/edit")
            {
                var body = await ReadJsonBodyAsync(req, ct);
                if (body is null) { await WriteBadRequestAsync(res, "无效的 JSON 请求体"); return true; }
                long? OptLong(string k) => body.ContainsKey(k) && body.Get(k) is not null ? body.Int(k) : null;
                var cid = body.Int("id");
                var maxOut = J.Truth(body.Get("maxOut"));
                var maxAll = J.Truth(body.Get("maxAllOwned"));
                long?[]? skills = body.ContainsKey("skills") ? ParseNullableLongList(body.Get("skills")) : null;
                await WriteActionAsync(res, await _gm.EditCharacterAsync(
                    actorId, cid, maxOut, maxAll,
                    OptLong("level"), OptLong("breakLevel"), OptLong("awakeLevel"),
                    skills, OptLong("likabilityLevel"), OptLong("skinId"), ct));
                return true;
            }

            if (method == "POST" && subPath == "/vehicles/unlock")
            {
                var body = await ReadJsonBodyAsync(req, ct);
                if (body is null) { await WriteBadRequestAsync(res, "无效的 JSON 请求体"); return true; }
                var all = J.Truth(body.Get("all"));
                var ids = ParseLongList(body.Get("ids"));
                if (ids.Length == 0 && body.ContainsKey("id"))
                    ids = [body.Int("id")];
                await WriteActionAsync(res, await _gm.UnlockVehiclesAsync(actorId, ids, all, ct));
                return true;
            }

            if (method == "POST" && subPath == "/levels/unlock")
            {
                var body = await ReadJsonBodyAsync(req, ct);
                if (body is null) { await WriteBadRequestAsync(res, "无效的 JSON 请求体"); return true; }
                var action = body.Str("action", "ids");
                var ids = ParseLongList(body.Get("ids"));
                if (ids.Length == 0 && body.ContainsKey("id"))
                    ids = [body.Int("id")];
                var chapterId = body.Int("chapterId");
                var stars = (int)body.Int("stars", 3);
                await WriteActionAsync(res, await _gm.ModifyLevelsAsync(actorId, action, ids, chapterId, stars, ct));
                return true;
            }

            if (method == "GET" && subPath == "/mails")
            {
                var mails = _gm.ListPlayerMails(actorId);
                if (mails is null)
                {
                    await WriteJsonAsync(res, 404, new OrderedMap { ["ok"] = false, ["error"] = $"未找到玩家 {actorId}" });
                    return true;
                }
                await WriteJsonAsync(res, 200, new OrderedMap { ["ok"] = true, ["mails"] = mails });
                return true;
            }

            if (method == "POST" && subPath == "/mails/delete")
            {
                var body = await ReadJsonBodyAsync(req, ct);
                var mailId = ParseUlongField(body?.Get("mailId"));
                var forceAll = body is not null && J.Truth(body.Get("forceAll"));
                await WriteActionAsync(res, await _gm.DeleteMailAsync(actorId, mailId, forceAll, ct));
                return true;
            }

            if (method == "POST" && subPath == "/gacha/reset-pity")
            {
                var body = await ReadJsonBodyAsync(req, ct);
                var poolId = body?.Int("poolId") ?? 0L;
                await WriteActionAsync(res, await _gm.ResetPlayerPityAsync(actorId, poolId, ct));
                return true;
            }
        }

        // ---------- 3. 邮件、礼包码、卡池 ----------
        if (method == "POST" && path == "/api/gm/mails/send")
        {
            var body = await ReadJsonBodyAsync(req, ct);
            if (body is null) { await WriteBadRequestAsync(res, "无效的 JSON 请求体"); return true; }
            var actorId = body.Int("actorId");
            var sendAll = J.Truth(body.Get("sendAll"));
            var templateId = body.Int("templateId", 3000201);
            var title = body.Str("title");
            var content = body.Str("body");
            var expireDays = (int)body.Int("expireDays", 30);
            var items = ParseItemPairs(body.Get("items"));
            await WriteActionAsync(res, await _gm.SendMailAsync(actorId, sendAll, templateId, title, content, items, expireDays, ct));
            return true;
        }

        if (method == "GET" && path == "/api/gm/giftcodes")
        {
            await WriteJsonAsync(res, 200, new OrderedMap
            {
                ["ok"] = true,
                ["codes"] = _gm.ListGiftCodes(),
            });
            return true;
        }

        if (method == "POST" && path == "/api/gm/giftcodes")
        {
            var body = await ReadJsonBodyAsync(req, ct);
            if (body is null) { await WriteBadRequestAsync(res, "无效的 JSON 请求体"); return true; }
            var code = body.Str("code");
            var title = body.Str("title");
            var expireUnix = body.Int("expireUnix");
            var rewards = ParseItemPairs(body.Get("rewards"));
            await WriteActionAsync(res, _gm.UpsertGiftCode(code, title, expireUnix, rewards));
            return true;
        }

        if (method == "DELETE" && path.StartsWith("/api/gm/giftcodes/", StringComparison.OrdinalIgnoreCase))
        {
            var code = path["/api/gm/giftcodes/".Length..];
            await WriteActionAsync(res, _gm.DeleteGiftCode(code));
            return true;
        }

        if (method == "GET" && path == "/api/gm/gacha")
        {
            await WriteJsonAsync(res, 200, new OrderedMap
            {
                ["ok"] = true,
                ["data"] = _gm.GetGachaOverview(),
            });
            return true;
        }

        if (method == "POST" && path == "/api/gm/gacha/active")
        {
            var body = await ReadJsonBodyAsync(req, ct);
            if (body is null) { await WriteBadRequestAsync(res, "无效的 JSON 请求体"); return true; }
            var poolIds = ParseLongList(body.Get("activePools"));
            await WriteActionAsync(res, await _gm.SaveActivePoolsAsync(poolIds, ct));
            return true;
        }

        await WriteJsonAsync(res, 404, new OrderedMap { ["ok"] = false, ["error"] = $"未知 GM 接口: {method} {path}" });
        return true;
    }

    private static async Task<bool> TryServeWebAssetAsync(MiniHttpResponse res, string path, CancellationToken ct)
    {
        var fileName = path is "/gm" or "/gm/" ? "index.html" : path["/gm/".Length..];
        if (fileName.Contains("..") || fileName.Contains('/') || fileName.Contains('\\'))
        {
            await res.SendEmptyAsync(403, ct);
            return true;
        }

        var resourceName = $"NldServer.Web.{fileName}";
        var asm = Assembly.GetExecutingAssembly();
        using var stream = asm.GetManifestResourceStream(resourceName);
        if (stream is null)
            return false;

        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms, ct);
        var bytes = ms.ToArray();

        var contentType = fileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ? "text/html; charset=utf-8"
            : fileName.EndsWith(".css", StringComparison.OrdinalIgnoreCase) ? "text/css; charset=utf-8"
            : fileName.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ? "application/javascript; charset=utf-8"
            : "application/octet-stream";
        res.AddHeader("Cache-Control", "no-cache");
        await res.SendBytesAsync(200, contentType, bytes, ct);
        return true;
    }

    private static Task<OrderedMap?> ReadJsonBodyAsync(MiniHttpRequest req, CancellationToken _)
    {
        if (req.Body.Length == 0) return Task.FromResult<OrderedMap?>(new OrderedMap());
        if (req.Body.Length > MaxBodyBytes) throw new MiniHttpException(413, "请求体超过 1MB 限制");
        var text = Encoding.UTF8.GetString(req.Body);
        return Task.FromResult(PyJson.Loads(text) as OrderedMap);
    }

    private static ulong ParseUlongField(object? raw)
    {
        if (raw is null) return 0UL;
        if (raw is string s)
            return ulong.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0UL;
        return J.UInt(raw);
    }

    private static long?[] ParseNullableLongList(object? raw)
    {
        if (raw is not List<object?> list) return [];
        return list.Select(v => v is null ? (long?)null : J.Int(v)).ToArray();
    }

    private static List<(long Id, long Count)> ParseItemPairs(object? raw)
    {
        var result = new List<(long Id, long Count)>();
        if (raw is not List<object?> list) return result;
        foreach (var entry in list)
        {
            if (entry is OrderedMap map)
            {
                var id = map.Int("id");
                var cnt = map.Int("count");
                if (id > 0) result.Add((id, cnt));
            }
            else if (entry is List<object?> pair && pair.Count >= 2)
            {
                var id = J.Int(pair[0]);
                var cnt = J.Int(pair[1]);
                if (id > 0) result.Add((id, cnt));
            }
        }
        return result;
    }

    private static long[] ParseLongList(object? raw)
    {
        if (raw is not List<object?> list) return [];
        return list.Select(J.Int).ToArray();
    }

    private static Task WriteBadRequestAsync(MiniHttpResponse res, string message) =>
        WriteJsonAsync(res, 400, new OrderedMap { ["ok"] = false, ["error"] = message });

    private static Task WriteActionAsync(MiniHttpResponse res, GmService.GmActionResult result)
    {
        var payload = new OrderedMap
        {
            ["ok"] = result.Ok,
            ["message"] = result.Message,
            ["online"] = result.Online,
            ["pushedFrames"] = (long)result.PushedFrames,
        };
        if (result.Data is not null) payload["data"] = result.Data;
        if (!result.Ok) payload["error"] = result.Message;
        return WriteJsonAsync(res, result.Ok ? 200 : 400, payload);
    }

    private static Task WriteJsonAsync(MiniHttpResponse res, int statusCode, OrderedMap payload)
    {
        res.AddHeader("Cache-Control", "no-store");
        return res.SendJsonAsync(statusCode, payload);
    }
}
