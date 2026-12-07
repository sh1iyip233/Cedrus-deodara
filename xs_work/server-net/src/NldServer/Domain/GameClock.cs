using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 游戏日/周/月周期计算。
/// <para>
/// 游戏日以 <c>globalconfig.DailyChangeHour = 5</c> 为界，即 <b>UTC+8 05:00</b> 换日；
/// 客户端每日签到（<c>SignObjAccumulate._CheckIsTimeToday</c>）与跨日检测器（<c>CrossDayChecker</c>）均以此口径为准。
/// </para>
/// </summary>
public static class GameClock
{
    /// <summary>China Standard Time。跨日小时据此换算，不依赖宿主机时区设置。</summary>
    private static readonly TimeSpan ChinaOffset = TimeSpan.FromHours(8);

    /// <summary>每日切换小时（UTC+8），与 <c>globalconfig.DailyChangeHour</c> 一致。</summary>
    public const int DailyChangeHour = 5;

    /// <summary>把 UTC 瞬时换算成「游戏日」的日期（已过 05:00 就是当天，否则算前一天）。</summary>
    public static DateTime GameDate(DateTimeOffset utcNow)
    {
        var local = utcNow.ToUniversalTime() + ChinaOffset - TimeSpan.FromHours(DailyChangeHour);
        return local.Date;
    }

    /// <summary>游戏日键 <c>yyyyMMdd</c>。</summary>
    public static int DayKey(DateTimeOffset utcNow)
    {
        var d = GameDate(utcNow);
        return d.Year * 10000 + d.Month * 100 + d.Day;
    }

    /// <summary>
    /// 游戏周键 = 该游戏日所在周的周一 <c>yyyyMMdd</c>。
    /// 周一 05:00 之后才进入新的一周。
    /// </summary>
    public static int WeekKey(DateTimeOffset utcNow)
    {
        var d = GameDate(utcNow);
        var offset = ((int)d.DayOfWeek + 6) % 7;   // 周一=0 … 周日=6
        var monday = d.AddDays(-offset);
        return monday.Year * 10000 + monday.Month * 100 + monday.Day;
    }

    /// <summary>把毫秒时间戳换算成游戏日键。</summary>
    public static int DayKey(long unixMilliseconds) =>
        DayKey(DateTime.UnixEpoch.AddMilliseconds(unixMilliseconds));

    /// <summary>把毫秒时间戳换算成游戏周键。</summary>
    public static int WeekKey(long unixMilliseconds) =>
        WeekKey(DateTime.UnixEpoch.AddMilliseconds(unixMilliseconds));

    /// <summary>游戏月键 <c>yyyyMM</c>（每月 1 日 05:00 UTC+8 切换）。</summary>
    public static int MonthKey(DateTimeOffset utcNow)
    {
        var d = GameDate(utcNow);
        return d.Year * 100 + d.Month;
    }

    /// <summary>把某个游戏日（Date）换算成该游戏日 05:00 UTC+8 的 Unix 秒时间戳。</summary>
    public static long StartOfGameDayUnix(DateTime gameDate) =>
        new DateTimeOffset(gameDate.Year, gameDate.Month, gameDate.Day, DailyChangeHour, 0, 0, ChinaOffset).ToUnixTimeSeconds();

    /// <summary>当前游戏日的起止 Unix 秒时间戳 <c>[start, nextReset)</c>。</summary>
    public static (long Start, long End) DayWindowUnix(DateTimeOffset utcNow)
    {
        var d = GameDate(utcNow);
        return (StartOfGameDayUnix(d), StartOfGameDayUnix(d.AddDays(1)));
    }

    /// <summary>当前游戏周的起止 Unix 秒时间戳 <c>[monday05, nextMonday05)</c>。</summary>
    public static (long Start, long End) WeekWindowUnix(DateTimeOffset utcNow)
    {
        var d = GameDate(utcNow);
        var offset = ((int)d.DayOfWeek + 6) % 7;
        var monday = d.AddDays(-offset);
        return (StartOfGameDayUnix(monday), StartOfGameDayUnix(monday.AddDays(7)));
    }

    /// <summary>当前游戏月的起止 Unix 秒时间戳 <c>[firstDay05, nextFirstDay05)</c>。</summary>
    public static (long Start, long End) MonthWindowUnix(DateTimeOffset utcNow)
    {
        var d = GameDate(utcNow);
        var first = new DateTime(d.Year, d.Month, 1);
        return (StartOfGameDayUnix(first), StartOfGameDayUnix(first.AddMonths(1)));
    }

    /// <summary>把毫秒时间戳换算成秒（便于与存档里的秒级时间比较）。</summary>
    public static long ToSeconds(long unixMilliseconds) => unixMilliseconds / 1000;
}
