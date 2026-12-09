#nullable enable
using System.Globalization;
using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 专辑购买（<c>mid=61</c>）、音乐盒收藏（<c>mid=152/153</c>）、阵营图鉴收集奖励（<c>mid=158</c>）、
/// 礼包码兑换（<c>mid=30/141</c>）、敏感词校验（<c>mid=66</c>）、实名认证（<c>mid=62</c>）、
/// GM 指令（<c>mid=189</c>）与测试初始化（<c>mid=29</c>）统一领域服务。
/// </summary>
public sealed class MiscService
{
    public const string KeyMusicBox = "musicBox";
    public const string KeyRedeemedCodes = "redeemedCodes";
    private const int MaxMusicBoxItems = 200;
    private const int MaxStringCheckLen = 256;

    public sealed record MiscReply(int OpResult, GachaEngine.Message[] Frames, string LogLine);

    private readonly string _giftCodesPath;
    private readonly IClock _clock;

    public MiscService(string dataDir, IClock clock)
    {
        _giftCodesPath = Path.GetFullPath(Path.Combine(dataDir, "giftcodes.json"));
        _clock = clock;
    }

    public static bool HasMusicBox(OrderedMap data) =>
        data.ContainsKey(KeyMusicBox) && data.Get(KeyMusicBox) is List<object?>;

    public static List<long> GetMusicBoxIds(OrderedMap data)
    {
        var result = new List<long>();
        if (data.Get(KeyMusicBox) is not List<object?> raw) return result;
        foreach (var entry in raw)
        {
            var id = J.Int(entry);
            if (id > 0 && !result.Contains(id)) result.Add(id);
        }
        return result;
    }

    public static byte[] BuildLoginMid152(OrderedMap data) =>
        Messages.BuildMid152MusicBox(GetMusicBoxIds(data));

    /// <summary><c>mid=61 Clt_G_BuyAlbum</c>：购买并解锁专辑。</summary>
    public MiscReply BuyAlbum(PlayerState state, long albumId, bool saveEnabled)
    {
        if (!MiscData.AlbumsById.TryGetValue(albumId, out var album))
        {
            return new(Consts.OP_ITEM_ALBUM_NOT_EXIST,
                [new(10, Messages.BuildMid10(61, Consts.OP_ITEM_ALBUM_NOT_EXIST))],
                $"[album] buy id={albumId} not found");
        }

        if (album.DefaultUnlock || album.ItemId <= 0)
        {
            return new(Consts.OP_ITEM_ALBUM_IS_UNLOCKED,
                [new(10, Messages.BuildMid10(61, Consts.OP_ITEM_ALBUM_IS_UNLOCKED))],
                $"[album] buy id={albumId} already unlocked (default)");
        }

        return StateAccess.Run(() =>
        {
            var data = state.Data;
            if (PlayerState.ItemCount(data, album.ItemId) > 0)
            {
                return new MiscReply(Consts.OP_ITEM_ALBUM_IS_UNLOCKED,
                    [new(10, Messages.BuildMid10(61, Consts.OP_ITEM_ALBUM_IS_UNLOCKED))],
                    $"[album] buy id={albumId} already owned item={album.ItemId}");
            }

            foreach (var cost in album.CostItems)
            {
                if (PlayerState.ItemCount(data, cost.Id) < cost.Count)
                {
                    return new MiscReply(Consts.OP_ITEM_NOT_ENOUGH,
                        [new(10, Messages.BuildMid10(61, Consts.OP_ITEM_NOT_ENOUGH))],
                        $"[album] buy id={albumId} cost item={cost.Id} need={cost.Count}");
                }
            }

            if (saveEnabled)
            {
                foreach (var cost in album.CostItems)
                    PlayerState.AddItem(data, cost.Id, -cost.Count, 0);
                PlayerState.AddItem(data, album.ItemId, 1, 0);
                state.SaveUnderLock();
            }

            var frames = new List<GachaEngine.Message>
            {
                new(23, Messages.BuildMid23([(album.ItemId, 1L)], Consts.SRC_BUY_ALBUM)),
                new(12, Messages.BuildMid12ForState(data)),
                new(10, Messages.BuildMid10(61, Consts.OP_OK)),
            };
            return new MiscReply(Consts.OP_OK, frames.ToArray(),
                $"[album] buy ok id={albumId} item={album.ItemId}");
        });
    }

    /// <summary><c>mid=153 Clt_G_ActorMusicBoxCollect</c>：收藏或取消收藏音乐盒曲目并推送 <c>mid=152</c>。</summary>
    public MiscReply MusicBoxCollect(PlayerState state, Messages.MusicBoxCollectReq req, bool saveEnabled)
    {
        if (req.Id <= 0)
        {
            return new(Consts.OP_ITEM_USE_PARAM_ERROR,
                [new(10, Messages.BuildMid10(153, Consts.OP_ITEM_USE_PARAM_ERROR))],
                $"[musicbox] invalid id={req.Id}");
        }

        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var ids = GetMusicBoxIds(data);
            if (req.IsCollect)
            {
                if (!ids.Contains(req.Id) && ids.Count < MaxMusicBoxItems)
                    ids.Add(req.Id);
            }
            else
            {
                ids.Remove(req.Id);
            }

            if (saveEnabled)
            {
                data[KeyMusicBox] = ids.Select(x => (object?)x).ToList();
                state.SaveUnderLock();
            }

            var body152 = Messages.BuildMid152MusicBox(ids);
            return new MiscReply(Consts.OP_OK,
                [new(152, body152), new(10, Messages.BuildMid10(153, Consts.OP_OK))],
                $"[musicbox] id={req.Id} collect={PyFormat.Bool(req.IsCollect)} total={ids.Count}");
        });
    }

    /// <summary><c>mid=158 Clt_G_CharacterCollectReward</c>：领取阵营角色图鉴收集奖励。</summary>
    public MiscReply ClaimCharacterCollectReward(PlayerState state, long factionId, bool saveEnabled)
    {
        if (!MiscData.FactionsById.TryGetValue(factionId, out var faction)
            || Consts.LOGIC_FACTION_REWARD_START + factionId > Consts.LOGIC_FACTION_REWARD_END)
        {
            return new(Consts.OP_CHAR_COLLECT_PARAM_ERROR,
                [new(10, Messages.BuildMid10(158, Consts.OP_CHAR_COLLECT_PARAM_ERROR))],
                $"[collect] invalid faction={factionId}");
        }

        if (faction.CollectRewards.Length == 0)
        {
            return new(Consts.OP_CHAR_COLLECT_CONFIG_ERROR,
                [new(10, Messages.BuildMid10(158, Consts.OP_CHAR_COLLECT_CONFIG_ERROR))],
                $"[collect] faction={factionId} no configured rewards");
        }

        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var logicId = Consts.LOGIC_FACTION_REWARD_START + factionId;
            var logicKey = PlayerState.Key(logicId);
            var claimed = data.Map("logic").Int(logicKey);
            var ownedChars = data.Map("chars");
            var ownedInFaction = faction.CharacterIds.Count(cid => ownedChars.ContainsKey(PlayerState.Key(cid)));
            if (ownedInFaction <= 0 || claimed > 0)
            {
                var err = claimed > 0 ? Consts.OP_CHAR_COLLECT_ALREADY_CLAIMED : Consts.OP_CHAR_COLLECT_PARAM_ERROR;
                return new MiscReply(err,
                    [new(10, Messages.BuildMid10(158, err))],
                    $"[collect] faction={factionId} owned={ownedInFaction} claimed={claimed} -> rc={err}");
            }

            var rewards = faction.CollectRewards.Select(r => (r.Id, r.Count)).ToArray();
            if (saveEnabled)
            {
                foreach (var (rid, rcnt) in rewards)
                    PlayerState.AddItem(data, rid, rcnt, 0);
                data.Map("logic")[logicKey] = 1L;
                state.SaveUnderLock();
            }

            var logicDelta = new OrderedMap { [logicKey] = 1L };
            var frames = new List<GachaEngine.Message>
            {
                new(23, Messages.BuildMid23(rewards, Consts.SRC_CHARACTER_COLLECT)),
                new(12, Messages.BuildMid12ForState(data)),
                new(15, Messages.BuildMid15(logicDelta, isAll: 0)),
                new(10, Messages.BuildMid10(158, Consts.OP_OK)),
            };
            return new MiscReply(Consts.OP_OK, frames.ToArray(),
                $"[collect] claimed faction={factionId} owned={ownedInFaction} rewards={rewards.Length}");
        });
    }

    /// <summary><c>mid=30 Clt_G_GiftCode</c> / <c>mid=141 Clt_G_PhxhGiftCode</c>：礼包码兑换。</summary>
    public MiscReply RedeemGiftCode(PlayerState state, int reqMid, string rawCode, bool saveEnabled)
    {
        var code = rawCode.Trim().ToUpperInvariant();
        if (code.Length == 0 || code.Length > 64)
        {
            return new(Consts.OP_GIFTCODE_PARAM_ERROR,
                [new(10, Messages.BuildMid10(reqMid, Consts.OP_GIFTCODE_PARAM_ERROR))],
                $"[giftcode] mid={reqMid} invalid empty/long code");
        }

        var catalog = LoadGiftCodes();
        if (!catalog.TryGetValue(code, out var def))
        {
            return new(Consts.OP_GIFTCODE_CODE_ERROR,
                [new(10, Messages.BuildMid10(reqMid, Consts.OP_GIFTCODE_CODE_ERROR))],
                $"[giftcode] mid={reqMid} unknown code='{code}'");
        }

        var nowSec = _clock.UnixSeconds;
        if (def.ExpireUnix > 0 && nowSec > def.ExpireUnix)
        {
            return new(Consts.OP_GIFTCODE_OUT_OF_DATE,
                [new(10, Messages.BuildMid10(reqMid, Consts.OP_GIFTCODE_OUT_OF_DATE))],
                $"[giftcode] mid={reqMid} expired code='{code}'");
        }

        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var redeemed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (data.Get(KeyRedeemedCodes) is List<object?> list)
            {
                foreach (var entry in list)
                {
                    var s = J.Str(entry);
                    if (s.Length > 0) redeemed.Add(s);
                }
            }

            if (redeemed.Contains(code))
            {
                return new MiscReply(Consts.OP_GIFTCODE_COUNT_LIMIT,
                    [new(10, Messages.BuildMid10(reqMid, Consts.OP_GIFTCODE_COUNT_LIMIT))],
                    $"[giftcode] mid={reqMid} already redeemed code='{code}'");
            }

            var rewards = def.Rewards.Select(r => (r.Id, r.Count)).ToArray();
            var addedChars = false;
            if (saveEnabled)
            {
                foreach (var (rid, rcnt) in rewards)
                {
                    if (rid is >= 100001 and <= 100999)
                    {
                        var chars = data.Map("chars");
                        var k = PlayerState.Key(rid);
                        if (!chars.ContainsKey(k))
                        {
                            chars[k] = PlayerState.NewCharacter();
                            addedChars = true;
                        }
                        else
                        {
                            PlayerState.AddItem(data, ActorLevelTable.ItemGold, 500L, 0);
                        }
                    }
                    else
                    {
                        PlayerState.AddItem(data, rid, rcnt, 0);
                    }
                }
                redeemed.Add(code);
                data[KeyRedeemedCodes] = redeemed.OrderBy(s => s, StringComparer.Ordinal).Select(s => (object?)s).ToList();
                state.SaveUnderLock();
            }

            var src = reqMid == 141 ? Consts.SRC_PHXH_GIFT_CODE : Consts.SRC_GIFT_CODE;
            var frames = new List<GachaEngine.Message>
            {
                new(23, Messages.BuildMid23(rewards, src)),
                new(12, Messages.BuildMid12ForState(data)),
            };
            if (addedChars)
                frames.Add(new(13, Messages.BuildMid13(data.Map("chars"), PlayerState.AllVehiclesRaw(data), 1)));
            frames.Add(new(10, Messages.BuildMid10(reqMid, Consts.OP_OK)));
            return new MiscReply(Consts.OP_OK, frames.ToArray(),
                $"[giftcode] mid={reqMid} redeemed code='{code}' rewards={rewards.Length}");
        });
    }

    /// <summary><c>mid=66 Clt_G_StringCheck</c>：客户端文本合法性校验。</summary>
    public static MiscReply StringCheck(string content)
    {
        var invalid = content.Length > MaxStringCheckLen
            || content.Any(ch => char.IsControl(ch) && ch is not ('\n' or '\r' or '\t'));
        var rc = invalid ? Consts.OP_TXT_INVALID : Consts.OP_OK;
        return new(rc, [new(10, Messages.BuildMid10(66, rc))],
            $"[strcheck] len={content.Length} rc={rc}");
    }

    /// <summary><c>mid=62 Clt_G_AdultAuth</c>：实名防沉迷认证。</summary>
    public MiscReply AdultAuth(PlayerState state, Messages.AdultAuthReq req, bool saveEnabled)
    {
        var name = req.Name.Trim();
        var idCard = req.IdCard.Trim().ToUpperInvariant();
        if (name.Length < 2 || name.Length > 32)
        {
            return new(Consts.OP_IDENTITY_AUTH_NAME_ERROR,
                [new(10, Messages.BuildMid10(62, Consts.OP_IDENTITY_AUTH_NAME_ERROR))],
                $"[auth] adult auth invalid name len={name.Length}");
        }

        var now = _clock.UtcNow;
        if (!TryParseBirthDate(idCard, now.Year, out var birthYear, out var birthMonth, out var birthDay))
        {
            return new(Consts.OP_IDENTITY_AUTH_IDNUM_ERROR,
                [new(10, Messages.BuildMid10(62, Consts.OP_IDENTITY_AUTH_IDNUM_ERROR))],
                $"[auth] adult auth invalid id len={idCard.Length}");
        }

        var age = now.Year - birthYear - (now.Month < birthMonth || (now.Month == birthMonth && now.Day < birthDay) ? 1 : 0);
        var status = age >= 18 ? (long)Consts.AAS_ADULT : (long)Consts.AAS_UNDER_EIGHTEEN;
        var nowSec = _clock.UnixSeconds;

        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var kStatus = PlayerState.Key(Consts.LOGIC_ADULT_AUTH_STATUS);
            var kTime = PlayerState.Key(Consts.LOGIC_ADULT_TIME);
            var kIdent = PlayerState.Key(Consts.LOGIC_IDENTITY_AUTH_STATUS);
            var pi = $"local_{idCard[^Math.Min(4, idCard.Length)..]}";
            if (saveEnabled)
            {
                var logic = data.Map("logic");
                logic[kStatus] = status;
                logic[kTime] = nowSec;
                logic[kIdent] = status;
                data.Map("sprops")[PlayerState.Key(Consts.PROP_AUTH_PI)] = pi;
                state.SaveUnderLock();
            }

            var delta = new OrderedMap
            {
                [kStatus] = status,
                [kTime] = nowSec,
                [kIdent] = status,
            };
            var spropsDelta = new OrderedMap { [PlayerState.Key(Consts.PROP_AUTH_PI)] = pi };
            return new MiscReply(Consts.OP_OK,
                [
                    new(11, Messages.BuildMid11(new OrderedMap(), spropsDelta, isAll: 0)),
                    new(15, Messages.BuildMid15(delta, isAll: 0)),
                    new(10, Messages.BuildMid10(62, Consts.OP_OK))
                ],
                $"[auth] adult auth ok age={age} status={status}");
        });
    }

    /// <summary><c>mid=189 Clt_G_GmCommand</c>：GM 调试指令（支持 <c>CGC_SetLevel=1</c> 与扩展字符串命令）。</summary>
    public MiscReply ExecuteGmCommand(PlayerState state, Messages.GmCommandReq req, bool saveEnabled)
    {
        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var frames = new List<GachaEngine.Message>();
            var summary = $"cmd={req.Command} params=[{string.Join(",", req.Params)}]";

            if (req.Command == 1) // CltCommand.CGC_SetLevel
            {
                var targetLv = req.Params.Length > 0 && long.TryParse(req.Params[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? Math.Clamp(parsed, 1L, ActorLevelTable.MaxLevel)
                    : 60L;
                if (saveEnabled)
                {
                    data.Map("props")[PlayerState.Key(Consts.P_LEVEL)] = targetLv;
                    data.Map("props")[PlayerState.Key(Consts.P_EXP)] = 0L;
                    state.SaveUnderLock();
                }
                frames.Add(new(11, Messages.BuildMid11(data.Map("props"), data.Map("sprops"), 1)));
            }
            else if (req.Params.Length > 0)
            {
                var verb = req.Params[0].Trim().ToLowerInvariant();
                if (verb is "add_item" or "item" && req.Params.Length >= 3
                    && long.TryParse(req.Params[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var itemId)
                    && long.TryParse(req.Params[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var itemCount)
                    && itemId > 0 && itemCount > 0)
                {
                    if (saveEnabled)
                    {
                        PlayerState.AddItem(data, itemId, itemCount, 0);
                        state.SaveUnderLock();
                    }
                    frames.Add(new(23, Messages.BuildMid23([(itemId, itemCount)], Consts.SRC_TEST_INIT)));
                    frames.Add(new(12, Messages.BuildMid12ForState(data)));
                }
                else if (verb is "set_level" or "level" && req.Params.Length >= 2
                    && long.TryParse(req.Params[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var lv))
                {
                    var clamped = Math.Clamp(lv, 1L, ActorLevelTable.MaxLevel);
                    if (saveEnabled)
                    {
                        data.Map("props")[PlayerState.Key(Consts.P_LEVEL)] = clamped;
                        state.SaveUnderLock();
                    }
                    frames.Add(new(11, Messages.BuildMid11(data.Map("props"), data.Map("sprops"), 1)));
                }
                else if (verb is "add_char" or "char" && req.Params.Length >= 2
                    && long.TryParse(req.Params[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var cid) && cid > 0)
                {
                    if (saveEnabled)
                    {
                        var chars = data.Map("chars");
                        var k = PlayerState.Key(cid);
                        if (!chars.ContainsKey(k))
                            chars[k] = PlayerState.NewCharacter();
                        state.SaveUnderLock();
                    }
                    frames.Add(new(13, Messages.BuildMid13(data.Map("chars"), PlayerState.AllVehiclesRaw(data), 1)));
                }
            }

            frames.Add(new(10, Messages.BuildMid10(189, Consts.OP_OK)));
            return new MiscReply(Consts.OP_OK, frames.ToArray(), $"[gm] {summary}");
        });
    }

    /// <summary><c>mid=29 Clt_G_TestInit</c>：测试账号一键初始化（发基础测试资源与初始载具/角色补齐）。</summary>
    public MiscReply TestInit(PlayerState state, bool saveEnabled)
    {
        return StateAccess.Run(() =>
        {
            var data = state.Data;
            var grants = new (long Id, long Count)[]
            {
                (ActorLevelTable.ItemGold, 500000L),
                (ActorLevelTable.ItemDiamond, 10000L),
                (ActorLevelTable.ItemStamina, 200L),
                (Consts.TICKET_ITEM, 30L),
            };

            if (saveEnabled)
            {
                foreach (var (id, cnt) in grants)
                    PlayerState.AddItem(data, id, cnt, 0);
                var props = data.Map("props");
                if (props.Int(PlayerState.Key(Consts.P_LEVEL)) < 20)
                    props[PlayerState.Key(Consts.P_LEVEL)] = 20L;
                state.SaveUnderLock();
            }

            var frames = new List<GachaEngine.Message>
            {
                new(23, Messages.BuildMid23(grants, Consts.SRC_TEST_INIT)),
                new(11, Messages.BuildMid11(data.Map("props"), data.Map("sprops"), 1)),
                new(12, Messages.BuildMid12ForState(data)),
                new(10, Messages.BuildMid10(29, Consts.OP_OK)),
            };
            return new MiscReply(Consts.OP_OK, frames.ToArray(), "[testinit] initialized starter resources");
        });
    }

    public sealed record GiftCodeView(string Code, MiscData.ItemStack[] Rewards, long ExpireUnix, string Title, bool IsBuiltin, bool IsCustomOverride = false);

    public IReadOnlyList<GiftCodeView> ListGiftCodes()
    {
        var builtins = new HashSet<string>(MiscData.DefaultGiftCodes.Select(d => d.Code), StringComparer.OrdinalIgnoreCase);
        var customKeys = new HashSet<string>(ReadCustomGiftCodesMap().Keys.Select(k => k.Trim()), StringComparer.OrdinalIgnoreCase);
        var map = LoadGiftCodes();
        return map.Values
            .OrderBy(d => d.Code, StringComparer.OrdinalIgnoreCase)
            .Select(d => new GiftCodeView(
                d.Code, d.Rewards, d.ExpireUnix, d.Title,
                IsBuiltin: builtins.Contains(d.Code),
                IsCustomOverride: customKeys.Contains(d.Code)))
            .ToArray();
    }

    public bool UpsertGiftCode(string rawCode, string title, long expireUnix, IReadOnlyList<(long Id, long Count)> rewards)
    {
        var code = rawCode.Trim().ToUpperInvariant();
        if (code.Length == 0 || code.Length > 64 || rewards.Count == 0) return false;
        var cleanRewards = rewards.Where(r => r.Id > 0 && r.Count > 0).ToArray();
        if (cleanRewards.Length == 0) return false;

        return StateAccess.Run(() =>
        {
            var root = ReadCustomGiftCodesMap();
            root[code] = new OrderedMap
            {
                ["title"] = title.Trim(),
                ["expireUnix"] = Math.Max(0L, expireUnix),
                ["rewards"] = cleanRewards.Select(r => (object?)new List<object?> { r.Id, r.Count }).ToList(),
            };
            StateAccess.WriteAtomic(_giftCodesPath, root, 2);
            return true;
        });
    }

    public bool DeleteGiftCode(string rawCode)
    {
        var code = rawCode.Trim().ToUpperInvariant();
        if (code.Length == 0) return false;
        return StateAccess.Run(() =>
        {
            var root = ReadCustomGiftCodesMap();
            var match = root.Keys.FirstOrDefault(k => string.Equals(k.Trim(), code, StringComparison.OrdinalIgnoreCase));
            if (match is null) return false;
            root.Remove(match);
            StateAccess.WriteAtomic(_giftCodesPath, root, 2);
            return true;
        });
    }

    private OrderedMap ReadCustomGiftCodesMap()
    {
        if (!File.Exists(_giftCodesPath)) return new OrderedMap();
        try { return PyJson.ReadFile(_giftCodesPath) as OrderedMap ?? new OrderedMap(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { return new OrderedMap(); }
    }

    private Dictionary<string, MiscData.GiftCodeDef> LoadGiftCodes()
    {
        var map = new Dictionary<string, MiscData.GiftCodeDef>(StringComparer.OrdinalIgnoreCase);
        foreach (var d in MiscData.DefaultGiftCodes)
            map[d.Code] = d;

        if (!File.Exists(_giftCodesPath)) return map;
        try
        {
            if (PyJson.ReadFile(_giftCodesPath) is not OrderedMap root) return map;
            foreach (var (codeKey, rawVal) in root)
            {
                if (rawVal is not OrderedMap row) continue;
                var code = codeKey.Trim().ToUpperInvariant();
                if (code.Length == 0) continue;
                var rewards = new List<MiscData.ItemStack>();
                if (row.Get("rewards") is List<object?> list)
                {
                    foreach (var entry in list)
                    {
                        if (entry is List<object?> pair && pair.Count >= 2)
                            rewards.Add(new(J.Int(pair[0]), J.Int(pair[1])));
                        else if (entry is OrderedMap obj)
                            rewards.Add(new(obj.Int("id"), obj.Int("count")));
                    }
                }
                if (rewards.Count > 0)
                    map[code] = new(code, rewards.ToArray(), row.Int("expireUnix"), row.Str("title"));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException) { }
        return map;
    }

    private static bool TryParseBirthDate(string idCard, int maxYear, out int birthYear, out int birthMonth, out int birthDay)
    {
        birthYear = 0; birthMonth = 1; birthDay = 1;
        var upper = Math.Max(2026, maxYear);
        if (idCard.Length == 18)
        {
            for (var i = 0; i < 17; i++)
                if (!char.IsAsciiDigit(idCard[i])) return false;
            if (!char.IsAsciiDigit(idCard[17]) && idCard[17] != 'X') return false;
            if (!int.TryParse(idCard.AsSpan(6, 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out birthYear)) return false;
            if (!int.TryParse(idCard.AsSpan(10, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out birthMonth)) return false;
            if (!int.TryParse(idCard.AsSpan(12, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out birthDay)) return false;
            return birthYear >= 1900 && birthYear <= upper && birthMonth is >= 1 and <= 12 && birthDay is >= 1 and <= 31;
        }
        if (idCard.Length == 15)
        {
            foreach (var c in idCard)
                if (!char.IsAsciiDigit(c)) return false;
            if (!int.TryParse(idCard.AsSpan(6, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out var yy)) return false;
            if (!int.TryParse(idCard.AsSpan(8, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out birthMonth)) return false;
            if (!int.TryParse(idCard.AsSpan(10, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out birthDay)) return false;
            birthYear = 1900 + yy;
            return birthMonth is >= 1 and <= 12 && birthDay is >= 1 and <= 31;
        }
        return false;
    }
}
