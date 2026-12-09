using System.Globalization;
using NldServer.Json;
using NldServer.Net;

namespace NldServer.Domain;

public sealed class HotConfig(string dataDir, long[]? battleFallback = null)
{
    public string DataDir { get; } = Path.GetFullPath(dataDir);
    /// <summary>
    /// BattleResult 是「盲发」：对区间里每个 mid 灌同一条 body。
    /// 已知非 BattleResult 的协议号必须排除，否则会把真实协议帧（如 Clt_G_Login=149、
    /// PostFightData=151、PostTask=154、CreateTrainingTeam=168、RaffleLog=176/177、
    /// BattleResult=186、FriendList=199/200 等）覆盖成乱码或污染客户端缓存。
    /// 保留 120..129 不变以维持 G2/G3 黄金向量（hot.json 的 128 与 battle_mids=120-122）逐字节等价。
    /// </summary>
    private static readonly HashSet<long> BattleMidsExcluded =
    [
        130, 131, 132, 133, 134, 135, 136, 137, 138, 139, 140, 141, 142, 143, 144, 145, 146, 147, 148, 149, 150,
        151, 152, 153, 154, 155, 156, 157, 158, 159, 160, 161, 162, 163, 164, 165,
        166, 167, 168, 169, 170, 171, 172, 173, 174, 175, 176, 177, 178, 179, 180,
        181, 182, 183, 184, 185, 186, 187, 188, 189, 190, 191, 192, 193, 194, 195,
        196, 197, 198, 199, 200,
        201, 202, 203, 204, 205, 206, 207, 208, 209, 210, 211, 212, 213, 214, 215,
        216, 217, 218, 219, 220, 221
    ];

    public long[] ReadBattleMids()
    {
        var path = Path.Combine(DataDir, "battle_mids.txt");
        if (!File.Exists(path)) return (long[])(battleFallback ?? []).Clone();
        var result = new List<long>();
        foreach (var token in Utf8.DecodeReplace(File.ReadAllBytes(path)).Replace("\n", ",", StringComparison.Ordinal).Split(','))
        {
            var part = token.Split('#')[0].Trim();
            if (part.Length == 0) continue;
            if (part.Contains('-'))
            {
                var range = part.Split('-');
                var first = long.Parse(range[0], CultureInfo.InvariantCulture); var last = long.Parse(range[1], CultureInfo.InvariantCulture);
                if (first is < 1 or > ushort.MaxValue || last is < 1 or > ushort.MaxValue) throw new FormatException($"Invalid message range: {part}");
                for (var id = first; id <= last; id++) if (!BattleMidsExcluded.Contains(id)) result.Add(id);
            }
            else
            {
                var single = long.Parse(part, CultureInfo.InvariantCulture);
                if (single is < 1 or > ushort.MaxValue) throw new FormatException($"Invalid message ID: {part}");
                if (!BattleMidsExcluded.Contains(single)) result.Add(single);
            }
        }
        return result.Count > 0 ? result.ToArray() : (long[])(battleFallback ?? []).Clone();
    }

    public long[] ReadSettlementBattleMids(Log log, bool preserveReplay)
    {
        long[] mids;
        try { mids = ReadBattleMids(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or FormatException or OverflowException or IndexOutOfRangeException)
        {
            log.Write($"  [br] battle_mids.txt unavailable, using command-line fallback: {error.Message}");
            mids = battleFallback ?? [];
        }
        return preserveReplay ? mids : mids.Where(id => id is >= 1 and <= ushort.MaxValue && !BattleMidsExcluded.Contains(id)).Distinct().ToArray();
    }
    internal string ReadRawVariants() => Utf8.DecodeStrict(File.ReadAllBytes(Path.Combine(DataDir, "raffle_variant.txt")));
    public OrderedMap ReadRaffleVariants()
    {
        var variants = new OrderedMap();
        try
        {
            foreach (var part in ReadRawVariants().Trim().Split(','))
            {
                var index = part.IndexOf('=');
                if (index >= 0) variants[part[..index].Trim()] = part[(index + 1)..].Trim();
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException) { }
        return variants;
    }
}
