using System.Globalization;
using NldServer.Json;

namespace NldServer.Domain;

public sealed class PlayerState
{
    public string FilePath { get; }
    // Only access from an operation holding StateAccess.Gate. Public reads return copies.
    internal OrderedMap Data { get; }
    private PlayerState(string path, OrderedMap data) { FilePath = Path.GetFullPath(path); Data = data; }
    internal static string Key(long id) => id.ToString(CultureInfo.InvariantCulture);
    public static OrderedMap Defaults() => new()
    {
        ["props"] = new OrderedMap { ["1"] = 17179171L, ["3"] = 0L, ["4"] = 0L, ["5"] = 1793967095L,
            ["6"] = 1793967478L, ["8"] = 1L, ["9"] = 0L, ["13"] = 0L, ["23"] = 0L },
        ["sprops"] = new OrderedMap { ["0"] = "bilibili:177181496", ["2"] = "nld17179171", ["10"] = "bilibili:177181496",
            ["14"] = "", ["15"] = "", ["17"] = "218.202.50.157", ["18"] = "", ["19"] = "", ["20"] = "" },
        ["items"] = new OrderedMap(), ["logic"] = new OrderedMap { ["25"] = 2L }, ["levels"] = new OrderedMap(),
        ["chars"] = new OrderedMap(), ["vehicles"] = "", ["raffleNo"] = 1L, ["raffleLogs"] = new List<object?>(),
        ["rafflePity"] = new OrderedMap(), ["guide"] = 2L, ["lastEnterId"] = 0L
    };
    public static PlayerState Load(string dataDir) => LoadFromFile(Path.Combine(dataDir, "savestate.json"));

    public static PlayerState LoadFromFile(string filePath) => StateAccess.Run(() =>
    {
        var path = Path.GetFullPath(filePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path))
        {
            var fresh = new PlayerState(path, Defaults()); fresh.SaveUnderLock(); return fresh;
        }
        OrderedMap data;
        try
        {
            if (PyJson.ReadFile(path) is not OrderedMap parsed)
                throw new FormatException("savestate root must be JSON object");
            data = parsed;
            foreach (var (key, value) in Defaults()) data.SetDefault(key, value);
            foreach (var key in new[] { "props", "sprops", "items", "logic", "levels", "chars" })
            {
                var map = new OrderedMap();
                foreach (var (id, value) in data.Map(key)) map[Key(long.Parse(id, CultureInfo.InvariantCulture))] = value;
                data[key] = map;
            }
            data["raffleLogs"] = data.List("raffleLogs").ToList();
            data["rafflePity"] = StateAccess.Clone(data.Map("rafflePity"));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or InvalidCastException or NullReferenceException or System.Text.DecoderFallbackException)
        {
            // 存档读不出来时的既有语义（G2 的 corrupt 向量固化）：
            //   读盘失败 -> 内存用默认值，但**原文件保持原样不动**，只有后续显式 Save 才写盘。
            // 下面这段只额外复制一份留档副本，便于手工抢救；不改动上述语义。
            // 之前缺这个副本时，一次多余的逗号就能让 levels 11 关 -> 0 关且不可恢复。
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            var quarantine = path + ".corrupt-" + stamp;
            try { File.Copy(path, quarantine, overwrite: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            data = Defaults();
        }
        return new PlayerState(path, data);
    });
    public OrderedMap Snapshot() => StateAccess.Run(() => StateAccess.Clone(Data));
    public void Mutate(Action<OrderedMap> change, bool save = false) => StateAccess.Run(() => { change(Data); if (save) SaveUnderLock(); });
    public void Save() => StateAccess.Run(SaveUnderLock);
    internal void SaveUnderLock() => StateAccess.WriteAtomic(FilePath, Data);
    // 编队懒创建：不加进 Defaults()，否则既有 G2/G3 fixture 的存档会多一个键而破坏逐字节闸门。
    internal OrderedMap TeamsUnderLock() => (OrderedMap)Data.SetDefault("teams", new OrderedMap())!;
    internal OrderedMap LegionTeamsUnderLock() => (OrderedMap)Data.SetDefault("legionTeams", new OrderedMap())!;

    public sealed record VehicleInfoData(long Id, long[] Components, long[] PaintSet);

    /// <summary>按载具 ID 查找已解锁载具的原始 <c>MSG_VehicleInfo</c> 字节；未找到返回 null。</summary>
    public static byte[]? FindVehicleRaw(OrderedMap data, long vehicleId)
    {
        if (vehicleId <= 0) return null;
        foreach (var raw in AllVehiclesRaw(data))
            if (ParseVehicleId(raw) == vehicleId) return raw;
        return null;
    }

    /// <summary>编码单条 <c>NLDPB.MSG_VehicleInfo</c>（f1=vehicleId, f2=components, f3=4槽paint_set），无部件无涂装时与 300008 的 hex 格式逐字节一致。</summary>
    public static byte[] BuildVehicleInfo(long vehicleId, IReadOnlyList<long>? components = null, IReadOnlyList<long>? paintSet = null)
    {
        var parts = new List<byte[]> { NldServer.Proto.Wire.Vi(1, unchecked((ulong)vehicleId)) };
        if (components is { Count: > 0 })
        {
            var distinct = components.Where(c => c > 0).Distinct().Order().Select(c => unchecked((ulong)c)).ToArray();
            if (distinct.Length > 0) parts.Add(NldServer.Proto.Wire.Ld(2, NldServer.Proto.Wire.Pack(distinct)));
        }
        var slots = new ulong[4];
        if (paintSet is not null)
        {
            var n = Math.Min(4, paintSet.Count);
            for (var i = 0; i < n; i++)
                if (paintSet[i] > 0) slots[i] = unchecked((ulong)paintSet[i]);
        }
        parts.Add(NldServer.Proto.Wire.Ld(3, NldServer.Proto.Wire.Pack(slots)));
        return NldServer.Proto.Wire.Cat(parts);
    }

    /// <summary>编码默认空载具 <c>NLDPB.MSG_VehicleInfo</c>。</summary>
    public static byte[] BuildVehicleInfo(long vehicleId) => BuildVehicleInfo(vehicleId, null, null);

    /// <summary>解析单条 <c>NLDPB.MSG_VehicleInfo</c>（兼容 f2/f3 packed 与逐条 varint；paint_set 归一化为长度 4）。</summary>
    public static VehicleInfoData ParseVehicleInfo(byte[] raw)
    {
        long id = 0;
        var comps = new List<long>();
        var paints = new List<long>();
        if (raw.Length > 0)
        {
            foreach (var f in NldServer.Proto.Wire.Walk(raw))
            {
                switch (f.Number)
                {
                    case 1 when f.Type == 0:
                        id = checked((long)f.NumberValue);
                        break;
                    case 2 when f.Type == 2:
                        comps.AddRange(NldServer.Proto.Wire.Unpack(f.Bytes).Select(x => unchecked((long)x)));
                        break;
                    case 2 when f.Type == 0:
                        comps.Add(unchecked((long)f.NumberValue));
                        break;
                    case 3 when f.Type == 2:
                        paints.AddRange(NldServer.Proto.Wire.Unpack(f.Bytes).Select(x => unchecked((long)x)));
                        break;
                    case 3 when f.Type == 0:
                        paints.Add(unchecked((long)f.NumberValue));
                        break;
                }
            }
        }
        var paintSet = new long[4];
        for (var i = 0; i < Math.Min(4, paints.Count); i++)
            paintSet[i] = paints[i];
        return new(id, comps.Where(c => c > 0).Distinct().Order().ToArray(), paintSet);
    }

    /// <summary>读取已拥有载具的结构化状态；未拥有返回 false。</summary>
    public static bool TryGetVehicleInfo(OrderedMap data, long vehicleId, out VehicleInfoData info)
    {
        var raw = FindVehicleRaw(data, vehicleId);
        if (raw is not { Length: > 0 })
        {
            info = new(0, [], new long[4]);
            return false;
        }
        info = ParseVehicleInfo(raw);
        return info.Id == vehicleId;
    }

    /// <summary>原位更新已拥有载具的 <c>MSG_VehicleInfo</c> 字节（写入 vehicles 或 extraVehicles）；未拥有返回 false。</summary>
    public static bool UpdateVehicle(OrderedMap data, VehicleInfoData info, out byte[] updatedRaw)
    {
        updatedRaw = [];
        if (info.Id <= 0) return false;
        var candidate = BuildVehicleInfo(info.Id, info.Components, info.PaintSet);
        var hex = Convert.ToHexString(candidate).ToLowerInvariant();
        var primary = (string)(data.Get("vehicles") ?? "");
        if (primary.Length > 0 && ParseVehicleId(Convert.FromHexString(primary)) == info.Id)
        {
            data["vehicles"] = hex;
            updatedRaw = candidate;
            return true;
        }
        if (data.Get("extraVehicles") is List<object?> extras)
        {
            for (var i = 0; i < extras.Count; i++)
            {
                if (extras[i] is string entry && entry.Length > 0 && ParseVehicleId(Convert.FromHexString(entry)) == info.Id)
                {
                    extras[i] = hex;
                    updatedRaw = candidate;
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>按载具 ID 去重统计玩家已拥有载具数量。</summary>
    public static long DistinctVehicleCount(OrderedMap data)
    {
        var seen = new HashSet<long>();
        foreach (var raw in AllVehiclesRaw(data))
        {
            var id = ParseVehicleId(raw);
            if (id > 0) seen.Add(id);
        }
        return seen.Count;
    }

    public static long ParseVehicleId(byte[] raw)
    {
        if (raw.Length == 0) return 0;
        foreach (var f in NldServer.Proto.Wire.Walk(raw))
            if (f.Number == 1 && f.Type == 0) return checked((long)f.NumberValue);
        return 0;
    }

    /// <summary>统计单条 <c>NLDPB.MSG_VehicleInfo</c> 中已装备部件数（<c>f2 components_</c>，兼容 packed 与逐条 varint）。</summary>
    public static int ParseVehicleComponentCount(byte[] raw)
    {
        if (raw.Length == 0) return 0;
        var count = 0;
        foreach (var f in NldServer.Proto.Wire.Walk(raw))
        {
            if (f.Number != 2) continue;
            if (f.Type == 2) count += NldServer.Proto.Wire.Unpack(f.Bytes).Length;
            else if (f.Type == 0) count++;
        }
        return count;
    }

    /// <summary>读取主 <c>vehicles</c> 与扩展 <c>extraVehicles</c>（懒创建）中的全部 <c>MSG_VehicleInfo</c>。</summary>
    public static List<byte[]> AllVehiclesRaw(OrderedMap data)
    {
        var list = new List<byte[]>();
        var primary = (string)(data.Get("vehicles") ?? "");
        if (primary.Length > 0) list.Add(Convert.FromHexString(primary));
        if (data.Get("extraVehicles") is List<object?> extras)
            foreach (var entry in extras)
                if (entry is string hex && hex.Length > 0) list.Add(Convert.FromHexString(hex));
        return list;
    }

    public static bool HasVehicle(OrderedMap data, long vehicleId)
    {
        if (vehicleId <= 0) return false;
        foreach (var raw in AllVehiclesRaw(data))
            if (ParseVehicleId(raw) == vehicleId) return true;
        return false;
    }

    /// <summary>解锁一台载具；已拥有则返回 false，不重复写入。不改变空载具存档的 Defaults() 结构。</summary>
    public static bool AddVehicle(OrderedMap data, long vehicleId, out byte[] addedRaw)
    {
        addedRaw = [];
        if (vehicleId <= 0 || HasVehicle(data, vehicleId)) return false;
        addedRaw = BuildVehicleInfo(vehicleId);
        var hex = Convert.ToHexString(addedRaw).ToLowerInvariant();
        var primary = (string)(data.Get("vehicles") ?? "");
        if (primary.Length == 0)
        {
            data["vehicles"] = hex;
            return true;
        }
        var extras = (List<object?>)data.SetDefault("extraVehicles", new List<object?>())!;
        extras.Add(hex);
        return true;
    }
    public object? GetProp(long id, object? fallback = null) => StateAccess.Run(() => Data.Map("props").Get(Key(id), fallback ?? 0L));
    public void SetProp(long id, object? value) => StateAccess.Run(() => Data.Map("props")[Key(id)] = value);
    public void SetSprop(long id, string value) => StateAccess.Run(() => ((OrderedMap)Data.SetDefault("sprops", new OrderedMap())!)[Key(id)] = value);
    public void SetLogic(long id, long value) => StateAccess.Run(() =>
    {
        Data.Map("logic")[Key(id)] = value;
        if (id == Consts.L_NEWGUIDE) Data["guide"] = value;
    });
    public void MarkLevel(long id, long[]? stars = null, long[]? units = null, long passed = 1) => StateAccess.Run(() =>
    {
        var previous = Data.Map("levels").Get(Key(id)) as List<object?>;
        if (previous is not { Count: > 0 }) previous = [0L, new List<object?>(), new List<object?>(), 0L, 0L, 0L];
        Data.Map("levels")[Key(id)] = new List<object?> { passed, (stars ?? [1,1,1]).Cast<object?>().ToList(),
            (units ?? [1]).Cast<object?>().ToList(), previous[3], previous[4], previous[5] };
    });
    internal static List<object?> Item(OrderedMap data, long id, long fallbackExpiry = 0) =>
        data.Map("items").Get(Key(id)) is List<object?> { Count: > 0 } item ? item : [0L, fallbackExpiry];
    internal static long ItemCount(OrderedMap data, long id) =>
        data.Map("items").Get(Key(id)) is List<object?> { Count: > 0 } item ? J.Int(item[0]) : 0L;
    internal static bool TryConsumeItem(OrderedMap data, long id, long count)
    {
        if (count < 0) return false;
        if (count == 0) return true;
        var current = Item(data, id);
        var have = J.Int(current[0]);
        if (have < count) return false;
        data.Map("items")[Key(id)] = new List<object?> { have - count, current[1] };
        return true;
    }
    internal static void AddItem(OrderedMap data, long id, long count, long fallbackExpiry = 1796559095)
    {
        if (count == 0) return;
        if (id == ActorLevelTable.ItemActorExp)
        {
            AddActorExp(data, count, fallbackExpiry);
            return;
        }
        var current = Item(data, id, fallbackExpiry);
        var prev = J.Int(current[0]);
        if (prev <= 0 && count > 0) PlayerProfileState.ClearItemChecked(data, id);
        data.Map("items")[Key(id)] = new List<object?> { prev + count, current[1] };
    }
    /// <summary>
    /// 结算指挥官经验（props[8]=等级，props[9]=当前等级经验），并在连续升级时按经验表累计发放体力奖励（items[4]）。
    /// </summary>
    internal static ActorExpGainResult AddActorExp(OrderedMap data, long expGain, long fallbackExpiry = 1796559095)
    {
        var props = data.Map("props");
        var level = (int)(props.ContainsKey("8") ? props.Int("8") : ActorLevelTable.MinLevel);
        var exp = props.ContainsKey("9") ? props.Int("9") : 0L;
        var result = ActorLevelTable.ApplyExp(level, exp, expGain);
        props["8"] = (long)result.NewLevel;
        props["9"] = result.NewExp;
        if (result.RewardEnergy > 0)
        {
            var staminaKey = Key(ActorLevelTable.ItemStamina);
            var current = Item(data, ActorLevelTable.ItemStamina, fallbackExpiry);
            data.Map("items")[staminaKey] = new List<object?> { J.Int(current[0]) + result.RewardEnergy, current[1] };
        }
        return result;
    }
    /// <summary>
    /// 将旧版本误存入 items["1000"] 的指挥官经验迁移折算到 props["8"]/props["9"] 与体力 items["4"]。
    /// </summary>
    internal static ActorExpGainResult? MigrateLegacyActorExp(OrderedMap data, long fallbackExpiry = 1796559095)
    {
        var items = data.Map("items");
        var key = Key(ActorLevelTable.ItemActorExp);
        if (!items.ContainsKey(key)) return null;
        var legacyExp = items.Get(key) is List<object?> { Count: > 0 } list ? J.Int(list[0]) : J.Int(items.Get(key));
        items.Remove(key);
        return AddActorExp(data, legacyExp, fallbackExpiry);
    }
    internal static List<object?> NewCharacter() => [0L, 1L, 0L, 0L, 0L, 1L, new List<object?> { 1L,1L,1L }, 1L, 0L];
    internal static object?[] NormalizeCharRecord(OrderedMap data, long cid, out List<object?> skills)
    {
        var rec = data.Map("chars").List(Key(cid)).Concat(Enumerable.Repeat<object?>(0L, 9)).Take(9).ToArray();
        skills = rec[6] is List<object?> rawSkills
            ? rawSkills.Select(v => (object?)J.Int(v)).Concat(Enumerable.Repeat<object?>(1L, 3)).Take(3).ToList()
            : [1L, 1L, 1L];
        rec[0] = J.Int(rec[0]);
        rec[1] = J.Truth(rec[1]) ? J.Int(rec[1]) : 1L;
        rec[2] = J.Int(rec[2]);
        rec[3] = J.Int(rec[3]);
        rec[4] = J.Int(rec[4]);
        rec[5] = J.Truth(rec[5]) ? J.Int(rec[5]) : 1L;
        rec[6] = skills;
        rec[7] = J.Truth(rec[7]) ? J.Int(rec[7]) : 1L;
        rec[8] = J.Int(rec[8]);
        return rec;
    }
}
