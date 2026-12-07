#nullable enable
using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 玩家个人 PVP 状态持久化访问器（存储于 <c>savestate["pvp"]</c>，未激活前保持零写入以确保 G0–G3 oracle 隔离）。
/// </summary>
public static class PvpState
{
    public const string RootKey = "pvp";
    public const string KeySeason = "season";
    public const string KeyScore = "score";
    public const string KeyDay = "day";
    public const string KeyCount = "count";
    public const string KeyWinStreak = "winStreak";
    public const string KeyLastEnemyPower = "lastEnemyPower";
    public const string KeyLastSeason = "lastSeason";
    public const string KeyLastWinCount = "lastWinCount";
    public const string KeyLastDefWinCount = "lastDefWinCount";
    public const string KeyLastMedalGold = "lastMedalGold";
    public const string KeyLastMedalSilver = "lastMedalSilver";
    public const string KeyLastMedalCopper = "lastMedalCopper";
    public const string KeyLastSeasonOrder = "lastSeasonOrder";
    public const string KeyLastSeasonScore = "lastSeasonScore";
    public const string KeySeasonView = "seasonView";
    public const string KeyRecords = "records";
    public const string KeyRivals = "rivals";
    public const string KeyActiveBattle = "activeBattle";
    public const string KeyDefWinScore = "defWinScore";
    public const string KeyDefLossScore = "defLossScore";

    public static bool IsActive(OrderedMap data) =>
        data.ContainsKey(RootKey) && data.Get(RootKey) is OrderedMap;

    public static OrderedMap? Root(OrderedMap data, bool create)
    {
        if (data.Get(RootKey) is OrderedMap existing) return existing;
        if (!create) return null;
        var created = new OrderedMap
        {
            [KeySeason] = (long)Consts.PVP_DEFAULT_SEASON,
            [KeyScore] = (long)Consts.PVP_NEW_SCORE,
            [KeyDay] = 0L,
            [KeyCount] = 0L,
            [KeyWinStreak] = 0L,
            [KeyLastEnemyPower] = 0L,
            [KeyLastSeason] = 0L,
            [KeyLastWinCount] = 0L,
            [KeyLastDefWinCount] = 0L,
            [KeyLastMedalGold] = 0L,
            [KeyLastMedalSilver] = 0L,
            [KeyLastMedalCopper] = 0L,
            [KeyLastSeasonOrder] = 0L,
            [KeyLastSeasonScore] = 0L,
            [KeySeasonView] = (long)Consts.PVP_DEFAULT_SEASON,
            [KeyDefWinScore] = 0L,
            [KeyDefLossScore] = 0L,
            [KeyRecords] = new List<object?>(),
        };
        data[RootKey] = created;
        return created;
    }

    public static bool EnsureDaySynced(OrderedMap data, DateTimeOffset utcNow)
    {
        var root = Root(data, false);
        if (root is null) return false;
        var today = GameClock.DayKey(utcNow);
        if (root.Int(KeyDay) == today) return false;
        root[KeyDay] = today;
        root[KeyCount] = 0L;
        return true;
    }

    public static long GetScore(OrderedMap data) =>
        Root(data, false)?.Int(KeyScore, Consts.PVP_NEW_SCORE) ?? Consts.PVP_NEW_SCORE;
}
