using NldServer.Json;
using NldServer.Net;

namespace NldServer.Proto;

/// <summary>
/// 编队消息族：<c>MSG_TeamInfo</c>（内层）、<c>G_Clt_ActorTeam</c>（mid=26 下发）、
/// <c>Clt_G_CreateTeam</c>（mid=27 上报）。
/// <para>
/// 字段序取自 <c>capture/api_dump.txt:68330-68449</c>，并与设备实抓字节一致：
/// f1 index / f2 name / f3 icon / f4 commander / f5 unitIds(packed) / f6 playerSkills(packed)；
/// mid=27 额外带 f7 page。<c>G_Clt_ActorTeam</c> 为 f1 isAll + repeated f2 MSG_TeamInfo。
/// </para>
/// <para>
/// <see cref="TeamInfo.Hex"/> 保存客户端原始内层字节（去掉 f7 及其它未知字段），
/// 回包优先复用它，避免重编码漂移（unitIds 的 0 占位、显式空 playerSkills 等）。
/// </para>
/// </summary>
public static class Teams
{
    public sealed class TeamInfo
    {
        public long Index { get; init; }
        public string Name { get; init; } = "";
        public long Icon { get; init; }
        public long Commander { get; init; }
        public long[] UnitIds { get; init; } = [];
        public long[] PlayerSkills { get; init; } = [];
        public string Hex { get; init; } = "";
    }

    public sealed record CreateTeamReq(TeamInfo Team, long Page);

    /// <summary>解析一条 <c>MSG_TeamInfo</c>（或 mid=27 请求体，其 f7 会被丢弃）。</summary>
    public static TeamInfo Parse(byte[] body) => ParseCreateTeam(body).Team;

    /// <summary>解析 <c>mid=27 Clt_G_CreateTeam</c>（含 <c>f7 page</c>）。</summary>
    public static CreateTeamReq ParseCreateTeam(byte[] body)
    {
        long index = 0, icon = 0, commander = 0, page = 0;
        var name = "";
        var units = new List<long>();
        var skills = new List<long>();
        var kept = new List<byte[]>();
        foreach (var field in Wire.Walk(body))
        {
            var keep = true;
            switch (field.Number)
            {
                case 1 when field.Type == 0: index = checked((long)field.NumberValue); break;
                case 2 when field.Type == 2: name = Utf8.DecodeReplace(field.Bytes); break;
                case 3 when field.Type == 0: icon = checked((long)field.NumberValue); break;
                case 4 when field.Type == 0: commander = checked((long)field.NumberValue); break;
                case 5 when field.Type == 2: units.AddRange(Wire.Unpack(field.Bytes).Select(x => unchecked((long)x))); break;
                case 5 when field.Type == 0: units.Add(unchecked((long)field.NumberValue)); break;
                case 6 when field.Type == 2: skills.AddRange(Wire.Unpack(field.Bytes).Select(x => unchecked((long)x))); break;
                case 6 when field.Type == 0: skills.Add(unchecked((long)field.NumberValue)); break;
                case 7 when field.Type == 0: page = checked((long)field.NumberValue); keep = false; break;
                default: keep = false; break;
            }
            if (keep) kept.Add(body[field.Start..Math.Min(field.End, body.Length)]);
        }
        var team = new TeamInfo
        {
            Index = index, Name = name, Icon = icon, Commander = commander,
            UnitIds = units.ToArray(), PlayerSkills = skills.ToArray(),
            Hex = kept.Count > 0 ? Convert.ToHexString(Wire.Cat(kept)).ToLowerInvariant() : ""
        };
        return new CreateTeamReq(team, page);
    }

    public static OrderedMap ToRecord(TeamInfo team) => new()
    {
        ["index"] = team.Index,
        ["name"] = team.Name,
        ["icon"] = team.Icon,
        ["commander"] = team.Commander,
        ["unitIds"] = team.UnitIds.Cast<object?>().ToList(),
        ["playerSkills"] = team.PlayerSkills.Cast<object?>().ToList(),
        ["hex"] = team.Hex
    };

    public static TeamInfo FromRecord(OrderedMap record)
    {
        static long[] Numbers(object? value) => value is List<object?> list ? list.Select(J.Int).ToArray() : [];
        return new TeamInfo
        {
            Index = record.Int("index"),
            Name = J.Str(record.Get("name", "")),
            Icon = record.Int("icon"),
            Commander = record.Int("commander"),
            UnitIds = Numbers(record.Get("unitIds")),
            PlayerSkills = Numbers(record.Get("playerSkills")),
            Hex = J.Str(record.Get("hex", ""))
        };
    }

    /// <summary>重建一条 <c>MSG_TeamInfo</c> 内层字节：优先原始 hex，缺失或损坏时按字段规范化重编。</summary>
    public static byte[] BuildInner(TeamInfo team)
    {
        if (team.Hex.Length > 0)
        {
            try { return Convert.FromHexString(team.Hex); }
            catch (FormatException) { }
        }
        var parts = new List<byte[]>();
        if (team.Index != 0) parts.Add(Wire.Vi(1, unchecked((ulong)team.Index)));
        if (team.Name.Length > 0) parts.Add(Wire.Ld(2, Utf8.Encode(team.Name)));
        if (team.Icon != 0) parts.Add(Wire.Vi(3, unchecked((ulong)team.Icon)));
        if (team.Commander != 0) parts.Add(Wire.Vi(4, unchecked((ulong)team.Commander)));
        parts.Add(Wire.Ld(5, Wire.Pack(team.UnitIds.Select(x => unchecked((ulong)x)))));
        parts.Add(Wire.Ld(6, Wire.Pack(team.PlayerSkills.Select(x => unchecked((ulong)x)))));
        return Wire.Cat(parts);
    }

    /// <summary>
    /// 构造 <c>G_Clt_ActorTeam</c>：f1 isAll（为真时显式写 1）+ 按 index 升序的 repeated f2 infos + repeated f3 lbTeams。
    /// </summary>
    public static byte[] BuildMid26(IReadOnlyList<TeamInfo> teams, bool isAll, IReadOnlyList<TeamInfo>? lbTeams = null)
    {
        var parts = new List<byte[]>();
        if (isAll) parts.Add(Wire.Vi(1, 1));
        foreach (var team in teams.OrderBy(team => team.Index)) parts.Add(Wire.Ld(2, BuildInner(team)));
        if (lbTeams is { Count: > 0 })
            foreach (var lb in lbTeams.OrderBy(team => team.Index)) parts.Add(Wire.Ld(3, BuildInner(lb)));
        return Wire.Cat(parts);
    }

    /// <summary>读取已保存的编队；<c>teams</c> 键缺失时返回空表（此时所有回包保持官方回放原样）。</summary>
    public static List<TeamInfo> Load(OrderedMap data) => LoadMap(data, "teams");

    /// <summary>读取已保存的军团战编队（惰性键 <c>legionTeams</c>）。</summary>
    public static List<TeamInfo> LoadLegion(OrderedMap data) => LoadMap(data, "legionTeams");

    private static List<TeamInfo> LoadMap(OrderedMap data, string mapKey)
    {
        var result = new List<TeamInfo>();
        if (data.Get(mapKey) is not OrderedMap map) return result;
        foreach (var key in map.Keys)
            if (map.Get(key) is OrderedMap record) result.Add(FromRecord(record));
        result.Sort((left, right) => left.Index.CompareTo(right.Index));
        return result;
    }

    /// <summary>
    /// 直接从一条 <c>G_Clt_ActorTeam</c>(mid=26) body 解出 <c>f2 infos</c>。
    /// 用于「存档里没有 teams 键」时，从官方回放帧取原始编队作为基准。
    /// </summary>
    public static List<TeamInfo> LoadFromMid26(byte[] body) => LoadFromMid26All(body).Infos;

    /// <summary>从 <c>G_Clt_ActorTeam</c>(mid=26) body 同时解出 <c>f2 infos</c> 与 <c>f3 lbTeams</c>。</summary>
    public static (List<TeamInfo> Infos, List<TeamInfo> LbTeams) LoadFromMid26All(byte[] body)
    {
        var infos = new List<TeamInfo>();
        var lbTeams = new List<TeamInfo>();
        foreach (var field in Wire.Walk(body))
        {
            if (field.Type != 2) continue;
            if (field.Number == 2) infos.Add(Parse(field.Bytes));
            else if (field.Number == 3) lbTeams.Add(Parse(field.Bytes));
        }
        infos.Sort((left, right) => left.Index.CompareTo(right.Index));
        lbTeams.Sort((left, right) => left.Index.CompareTo(right.Index));
        return (infos, lbTeams);
    }
}
