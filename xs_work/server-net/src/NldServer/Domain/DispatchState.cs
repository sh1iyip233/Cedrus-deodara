using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 营地资源派遣的存档读写视图（惰性根键 <c>dispatch</c>）。
/// <para>
/// <see cref="PlayerState.Defaults"/> 保持不变，从未触碰派遣功能的存档不含 <c>dispatch</c> 键，
/// 从而确保 G0/G1/G2/G3 oracle 存档逐字节等价。
/// </para>
/// </summary>
public static class DispatchState
{
    public sealed class DispatchTaskRecord
    {
        public long Id { get; init; }
        public int Status { get; set; }
        public long StartTime { get; set; }
        public long EndTime { get; set; }
        public bool IsFirst { get; set; }
        public List<long> BuffIds { get; set; } = [];
        public List<long> RunTeamsIdx { get; set; } = [];
        public List<Teams.TeamInfo> Teams { get; set; } = [];

        public Messages.DispatchInfoWire ToWire() =>
            new(Id, Status, Teams.ToArray(), BuffIds.Where(b => b > 0).ToArray(), EndTime, RunTeamsIdx.ToArray(), IsFirst, StartTime);
    }

    public static bool IsActive(OrderedMap data) => data.Get("dispatch") is OrderedMap;

    public static OrderedMap Root(OrderedMap data, bool create = false)
    {
        if (data.Get("dispatch") is OrderedMap existing) return existing;
        var root = new OrderedMap();
        if (create) data["dispatch"] = root;
        return root;
    }

    public static OrderedMap TasksMap(OrderedMap data, bool create = false)
    {
        var root = Root(data, create);
        if (root.Get("tasks") is OrderedMap existing) return existing;
        var tasks = new OrderedMap();
        if (create) root["tasks"] = tasks;
        return tasks;
    }

    public static DispatchTaskRecord? GetTask(OrderedMap data, long taskId)
    {
        if (!IsActive(data)) return null;
        var tasks = TasksMap(data, create: false);
        return tasks.Get(PlayerState.Key(taskId)) is OrderedMap raw ? FromRecord(taskId, raw) : null;
    }

    public static void SetTask(OrderedMap data, DispatchTaskRecord record)
    {
        var tasks = TasksMap(data, create: true);
        tasks[PlayerState.Key(record.Id)] = ToRecord(record);
    }

    public static List<DispatchTaskRecord> AllTasks(OrderedMap data)
    {
        var result = new List<DispatchTaskRecord>();
        if (!IsActive(data)) return result;
        var tasks = TasksMap(data, create: false);
        foreach (var key in tasks.Keys)
        {
            if (tasks.Get(key) is OrderedMap raw && long.TryParse(key, out var id))
                result.Add(FromRecord(id, raw));
        }
        result.Sort((a, b) => a.Id.CompareTo(b.Id));
        return result;
    }

    private static OrderedMap ToRecord(DispatchTaskRecord record) => new()
    {
        ["id"] = record.Id,
        ["status"] = (long)record.Status,
        ["startTime"] = record.StartTime,
        ["endTime"] = record.EndTime,
        ["isFirst"] = record.IsFirst ? 1L : 0L,
        ["buffs"] = record.BuffIds.Where(b => b > 0).Select(b => (object?)b).ToList(),
        ["runTeamsIdx"] = record.RunTeamsIdx.Select(i => (object?)i).ToList(),
        ["teams"] = record.Teams.Select(t => (object?)Teams.ToRecord(t)).ToList()
    };

    private static DispatchTaskRecord FromRecord(long fallbackId, OrderedMap raw)
    {
        static List<long> ReadNumbers(object? value) =>
            value is List<object?> list ? list.Select(J.Int).ToList() : [];

        var teams = new List<Teams.TeamInfo>();
        if (raw.Get("teams") is List<object?> rawTeams)
        {
            foreach (var entry in rawTeams)
                if (entry is OrderedMap map) teams.Add(Teams.FromRecord(map));
        }
        teams.Sort((a, b) => a.Index.CompareTo(b.Index));

        var id = raw.Int("id", fallbackId);
        return new DispatchTaskRecord
        {
            Id = id > 0 ? id : fallbackId,
            Status = (int)raw.Int("status"),
            StartTime = raw.Int("startTime"),
            EndTime = raw.Int("endTime"),
            IsFirst = raw.Int("isFirst") != 0,
            BuffIds = ReadNumbers(raw.Get("buffs")),
            RunTeamsIdx = ReadNumbers(raw.Get("runTeamsIdx")),
            Teams = teams
        };
    }
}
