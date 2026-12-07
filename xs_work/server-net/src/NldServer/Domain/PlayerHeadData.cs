using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// Head icon unlock catalog extracted from DataPlayerHead (152 entries).
/// </summary>
public static class PlayerHeadData
{
    public sealed record HeadEntry(long Id, long[] UnlockChars, long[] UnlockItems, long OpenTimeUnix);

    public const long DefaultHeadId = 10000000;

    public static readonly IReadOnlyList<HeadEntry> Entries = Array.AsReadOnly(new HeadEntry[]
    {
        new(10000000, [], [], 0), // Default
        new(10000101, [100001], [], 0), // Character(100001)
        new(10000102, [], [10000102], 0), // Item(10000102)
        new(10000103, [], [10000103], 0), // Item(10000103)
        new(10000201, [100002], [], 0), // Character(100002)
        new(10000202, [], [10000202], 0), // Item(10000202)
        new(10000301, [100003], [], 0), // Character(100003)
        new(10000302, [], [10000302], 0), // Item(10000302)
        new(10000401, [100004], [], 0), // Character(100004)
        new(10000402, [], [10000402], 0), // Item(10000402)
        new(10000501, [100005], [], 0), // Character(100005)
        new(10000502, [], [10000502], 0), // Item(10000502)
        new(10000601, [100006], [], 0), // Character(100006)
        new(10000602, [], [10000602], 0), // Item(10000602)
        new(10040601, [100406], [], 1785988800), // Character(100406) @ 2026-08-06 12:00:00
        new(10040602, [], [10040602], 1785988800), // Item(10040602) @ 2026-08-06 12:00:00
        new(10000603, [], [10000603, 10040603], 0), // Item(10000603)|Item(10040603)
        new(30000601, [], [30000601], 1790283600), // Item(30000601) @ 2026-09-25 05:00:00
        new(10000701, [100007], [], 0), // Character(100007)
        new(10000702, [], [10000702], 0), // Item(10000702)
        new(10040701, [100407], [], 1785988800), // Character(100407) @ 2026-08-06 12:00:00
        new(10040702, [], [10040702], 1785988800), // Item(10040702) @ 2026-08-06 12:00:00
        new(10000703, [], [10000703, 10040703], 1785988800), // Item(10000703)|Item(10040703) @ 2026-08-06 12:00:00
        new(30000701, [], [30000701], 1790283600), // Item(30000701) @ 2026-09-25 05:00:00
        new(10000801, [100008], [], 0), // Character(100008)
        new(10000802, [], [10000802], 0), // Item(10000802)
        new(10040801, [100408], [], 1785988800), // Character(100408) @ 2026-08-06 12:00:00
        new(10040802, [], [10040802], 1785988800), // Item(10040802) @ 2026-08-06 12:00:00
        new(30000801, [], [30000801], 1790283600), // Item(30000801) @ 2026-09-25 05:00:00
        new(10000901, [100009], [], 0), // Character(100009)
        new(10000902, [], [10000902], 0), // Item(10000902)
        new(10040901, [100409], [], 1785988800), // Character(100409) @ 2026-08-06 12:00:00
        new(10040902, [], [10040902], 1785988800), // Item(10040902) @ 2026-08-06 12:00:00
        new(30000901, [], [30000901], 1790283600), // Item(30000901) @ 2026-09-25 05:00:00
        new(10001001, [100010], [], 0), // Character(100010)
        new(10001002, [], [10001002], 0), // Item(10001002)
        new(10041001, [100410], [], 1785988800), // Character(100410) @ 2026-08-06 12:00:00
        new(10041002, [], [10041002], 1785988800), // Item(10041002) @ 2026-08-06 12:00:00
        new(30001001, [], [30001001], 1790283600), // Item(30001001) @ 2026-09-25 05:00:00
        new(10001101, [100011], [], 0), // Character(100011)
        new(10001102, [], [10001102], 0), // Item(10001102)
        new(10001201, [100012], [], 0), // Character(100012)
        new(10001202, [], [10001202], 0), // Item(10001202)
        new(10001301, [100013], [], 0), // Character(100013)
        new(10001302, [], [10001302], 0), // Item(10001302)
        new(10001401, [100014], [], 0), // Character(100014)
        new(10001402, [], [10001402], 0), // Item(10001402)
        new(10001501, [100015], [], 1790888400), // Character(100015) @ 2026-10-02 05:00:00
        new(10001502, [], [10001502], 1790888400), // Item(10001502) @ 2026-10-02 05:00:00
        new(10001503, [], [10001503], 1794171600), // Item(10001503) @ 2026-11-09 05:00:00
        new(10001601, [100016], [], 0), // Character(100016)
        new(10001602, [], [10001602], 0), // Item(10001602)
        new(10001603, [], [10001603], 0), // Item(10001603)
        new(10002101, [100021], [], 0), // Character(100021)
        new(10002102, [], [10002102], 0), // Item(10002102)
        new(10002201, [100022], [], 0), // Character(100022)
        new(10002202, [], [10002202], 0), // Item(10002202)
        new(10002401, [100024], [], 0), // Character(100024)
        new(10002402, [], [10002402], 0), // Item(10002402)
        new(10002501, [100025], [], 0), // Character(100025)
        new(10002502, [], [10002502], 0), // Item(10002502)
        new(10002503, [], [10002503], 1788123600), // Item(10002503) @ 2026-08-31 05:00:00
        new(10002601, [100026], [], 0), // Character(100026)
        new(10002602, [], [10002602], 0), // Item(10002602)
        new(10002701, [100027], [], 0), // Character(100027)
        new(10002702, [], [10002702], 0), // Item(10002702)
        new(10002801, [100028], [], 0), // Character(100028)
        new(10002802, [], [10002802], 0), // Item(10002802)
        new(10002901, [100029], [], 0), // Character(100029)
        new(10002902, [], [10002902], 0), // Item(10002902)
        new(10003001, [100030], [], 0), // Character(100030)
        new(10003002, [], [10003002], 0), // Item(10003002)
        new(10003101, [100031], [], 0), // Character(100031)
        new(10003102, [], [10003102], 0), // Item(10003102)
        new(10003201, [100032], [], 0), // Character(100032)
        new(10003202, [], [10003202], 0), // Item(10003202)
        new(10003301, [100033], [], 0), // Character(100033)
        new(10003302, [], [10003302], 0), // Item(10003302)
        new(10003401, [100034], [], 0), // Character(100034)
        new(10003402, [], [10003402], 0), // Item(10003402)
        new(10003501, [100035], [], 0), // Character(100035)
        new(10003502, [], [10003502], 0), // Item(10003502)
        new(10004701, [100047], [], 0), // Character(100047)
        new(10004702, [], [10004702], 1783890000), // Item(10004702) @ 2026-07-13 05:00:00
        new(10005101, [100051], [], 0), // Character(100051)
        new(10005102, [], [10005102], 0), // Item(10005102)
        new(10005201, [100052], [], 0), // Character(100052)
        new(10005202, [], [10005202], 0), // Item(10005202)
        new(10005301, [100053], [], 0), // Character(100053)
        new(10005302, [], [10005302], 0), // Item(10005302)
        new(10005401, [100054], [], 0), // Character(100054)
        new(10005402, [], [10005402], 0), // Item(10005402)
        new(10006101, [100061], [], 0), // Character(100061)
        new(10006102, [], [10006102], 0), // Item(10006102)
        new(10006201, [100062], [], 0), // Character(100062)
        new(10006202, [], [10006202], 0), // Item(10006202)
        new(10006301, [100063], [], 0), // Character(100063)
        new(10006302, [], [10006302], 0), // Item(10006302)
        new(10006401, [100064], [], 0), // Character(100064)
        new(10006402, [], [10006402], 0), // Item(10006402)
        new(10007101, [100071], [], 0), // Character(100071)
        new(10007102, [], [10007102], 0), // Item(10007102)
        new(10007201, [100072], [], 0), // Character(100072)
        new(10007202, [], [10007202], 0), // Item(10007202)
        new(10007801, [100078], [], 0), // Character(100078)
        new(10007802, [], [10007802], 0), // Item(10007802)
        new(10008101, [100081], [], 0), // Character(100081)
        new(10008102, [], [10008102], 0), // Item(10008102)
        new(10008201, [100082], [], 0), // Character(100082)
        new(10008202, [], [10008202], 0), // Item(10008202)
        new(10008301, [100083], [], 0), // Character(100083)
        new(10008302, [], [10008302], 0), // Item(10008302)
        new(10008401, [100084], [], 0), // Character(100084)
        new(10008402, [], [10008402], 0), // Item(10008402)
        new(10008403, [], [10008403], 0), // Item(10008403)
        new(10008501, [100085], [], 1789074000), // Character(100085) @ 2026-09-11 05:00:00
        new(10008502, [], [10008502], 1789074000), // Item(10008502) @ 2026-09-11 05:00:00
        new(10008601, [100086], [], 0), // Character(100086)
        new(10008602, [], [10008602], 0), // Item(10008602)
        new(10008701, [100087], [], 0), // Character(100087)
        new(10008702, [], [10008702], 0), // Item(10008702)
        new(10008801, [100088], [], 0), // Character(100088)
        new(10008802, [], [10008802], 1783285200), // Item(10008802) @ 2026-07-06 05:00:00
        new(10008901, [100089], [], 0), // Character(100089)
        new(10008902, [], [10008902], 0), // Item(10008902)
        new(10009001, [100090], [], 0), // Character(100090)
        new(10009002, [], [10009002], 0), // Item(10009002)
        new(10009301, [100093], [], 0), // Character(100093)
        new(10009302, [], [10009302], 0), // Item(10009302)
        new(10009401, [100094], [], 0), // Character(100094)
        new(10009402, [], [10009402], 0), // Item(10009402)
        new(10009501, [100095], [], 0), // Character(100095)
        new(10009502, [], [10009502], 1784494800), // Item(10009502) @ 2026-07-20 05:00:00
        new(10009601, [100096], [], 0), // Character(100096)
        new(10009602, [], [10009602], 0), // Item(10009602)
        new(10009801, [100098], [], 0), // Character(100098)
        new(10009802, [], [10009802], 0), // Item(10009802)
        new(10009901, [100099], [], 0), // Character(100099)
        new(10009902, [], [10009902], 0), // Item(10009902)
        new(10010101, [100101], [], 0), // Character(100101)
        new(10010102, [], [10010102], 0), // Item(10010102)
        new(10010301, [100103], [], 0), // Character(100103)
        new(10010302, [], [10010302], 0), // Item(10010302)
        new(10010501, [100105], [], 0), // Character(100105)
        new(10010502, [], [10010502], 0), // Item(10010502)
        new(10010601, [100106], [], 0), // Character(100106)
        new(10010602, [], [10010602], 0), // Item(10010602)
        new(10010701, [100107], [], 0), // Character(100107)
        new(10010702, [], [10010702], 0), // Item(10010702)
        new(10010801, [100108], [], 0), // Character(100108)
        new(10010802, [], [10010802], 0), // Item(10010802)
        new(90000001, [], [90000001], 1793998800), // Item(90000001) @ 2026-11-07 05:00:00
    });

    private static readonly Dictionary<long, HeadEntry> ById = Entries.ToDictionary(e => e.Id);
    private static readonly Dictionary<long, List<long>> ByChar = BuildCharIndex();
    private static readonly Dictionary<long, List<long>> ByItem = BuildItemIndex();

    public static bool Exists(long headId) => ById.ContainsKey(headId);

    public static HeadEntry? Find(long headId) => ById.GetValueOrDefault(headId);

    public static bool IsOpenAt(HeadEntry entry, long nowUnix)
        => entry.OpenTimeUnix == 0 || nowUnix >= entry.OpenTimeUnix;

    public static bool IsUnlocked(HeadEntry entry, OrderedMap chars, OrderedMap items, long nowUnix)
    {
        if (!IsOpenAt(entry, nowUnix)) return false;
        if (entry.UnlockChars.Length == 0 && entry.UnlockItems.Length == 0) return true;
        foreach (var cid in entry.UnlockChars)
            if (chars.ContainsKey(PlayerState.Key(cid))) return true;
        foreach (var iid in entry.UnlockItems)
            if (items.Get(PlayerState.Key(iid)) is List<object?> { Count: > 0 } rec && J.Int(rec[0]) > 0) return true;
        return false;
    }

    public static bool IsUnlocked(long headId, OrderedMap data, long nowUnix)
        => ById.TryGetValue(headId, out var entry) && IsUnlocked(entry, data.Map("chars"), data.Map("items"), nowUnix);

    public static List<long> GetUnlockedHeadIds(OrderedMap data, long nowUnix)
    {
        var chars = data.Map("chars");
        var items = data.Map("items");
        var ids = new List<long>();
        foreach (var entry in Entries)
            if (IsUnlocked(entry, chars, items, nowUnix))
                ids.Add(entry.Id);
        return ids;
    }

    public static List<long> GetOpenedTimedHeadIds(long nowUnix)
    {
        var ids = new List<long>();
        foreach (var entry in Entries)
            if (entry.OpenTimeUnix > 0 && nowUnix >= entry.OpenTimeUnix)
                ids.Add(entry.Id);
        return ids;
    }

    public static IReadOnlyList<long> HeadsForChar(long charId)
        => ByChar.TryGetValue(charId, out var list) ? list : Array.Empty<long>();

    public static IReadOnlyList<long> HeadsForItem(long itemId)
        => ByItem.TryGetValue(itemId, out var list) ? list : Array.Empty<long>();

    private static Dictionary<long, List<long>> BuildCharIndex()
    {
        var map = new Dictionary<long, List<long>>();
        foreach (var e in Entries)
            foreach (var c in e.UnlockChars)
            {
                if (!map.TryGetValue(c, out var list)) map[c] = list = new List<long>();
                list.Add(e.Id);
            }
        return map;
    }

    private static Dictionary<long, List<long>> BuildItemIndex()
    {
        var map = new Dictionary<long, List<long>>();
        foreach (var e in Entries)
            foreach (var i in e.UnlockItems)
            {
                if (!map.TryGetValue(i, out var list)) map[i] = list = new List<long>();
                list.Add(e.Id);
            }
        return map;
    }
}
