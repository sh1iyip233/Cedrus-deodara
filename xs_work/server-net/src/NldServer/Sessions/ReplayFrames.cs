using System.Buffers.Binary;
using System.Globalization;
using NldServer.Domain;
using NldServer.Json;
using NldServer.Net;
using NldServer.Proto;

namespace NldServer.Sessions;

public sealed class ReplayFrames
{
    public byte[][] All { get; }
    public byte[][] State { get; }
    public byte[] MailBody { get; }
    public byte[] PvpBody { get; }
    public long[] LevelIds { get; }
    public long[] ExtraIds { get; }
    private readonly long[] _legacyLevelIds;
    public List<long> LogicOrder { get; } = [];
    public static int Mid(byte[] frame) => frame.Length >= 2 ? BinaryPrimitives.ReadUInt16LittleEndian(frame) : frame[0];
    public ReplayFrames(Options options)
    {
        var frames = new List<byte[]>(); var seen = false;
        foreach (var line in Utf8.DecodeReplace(File.ReadAllBytes(options.Replay)).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            if (line.StartsWith("S->C", StringComparison.Ordinal)) { seen = true; continue; }
            if (seen && line.Trim().StartsWith("hex:", StringComparison.Ordinal))
            { var hex = line[(line.IndexOf("hex:", StringComparison.Ordinal) + 4)..].Trim(); if (hex.Length > 0) frames.Add(Convert.FromHexString(hex)); }
        }
        All = frames.ToArray(); var start = options.StateFrom < 0 ? Math.Max(0, All.Length + options.StateFrom) : options.StateFrom;
        State = All.Skip(start).ToArray(); MailBody = All.FirstOrDefault(f => Mid(f) == 33)?[2..] ?? [];
        PvpBody = All.FirstOrDefault(f => Mid(f) == 51)?[2..] ?? [];
        var idsPath = Path.Combine(options.CaptureDir, "level_ids.txt");
        _legacyLevelIds = File.Exists(idsPath) ? File.ReadAllText(idsPath).Trim().Split(',').Where(s => s.Trim().Length > 0).Select(s => long.Parse(s, CultureInfo.InvariantCulture)).ToArray() : [];
        LevelIds = options.TutorialReward != 0 ? StageData.Levels.Keys.Order().ToArray() : _legacyLevelIds;
        var extra = ParseRanges(options.ExtraLevels).ToList();
        if (options.LevelChapters > 0)
        { for (var ch = 0; ch < options.LevelChapters; ch++) for (var lv = 1; lv <= options.LevelPerChapter; lv++) extra.Add(100000 + ch * 100 + lv); extra = extra.Distinct().Order().ToList(); }
        ExtraIds = extra.ToArray();
    }
    public static long[] ParseRanges(string text)
    {
        var result = new List<long>();
        foreach (var token in text.Split(','))
        {
            var part = token.Trim(); if (part.Length == 0) continue;
            if (part.Contains('-')) { var range = part.Split('-', 2); var a = long.Parse(range[0], CultureInfo.InvariantCulture); var b = long.Parse(range[1], CultureInfo.InvariantCulture); for (var id = a; id <= b; id++) result.Add(id); }
            else result.Add(long.Parse(part, CultureInfo.InvariantCulture));
        }
        return result.ToArray();
    }
    public void SeedAccountUnderLock(PlayerState state, AccountService.AccountRecord account, Options options, Log log)
    {
        var data = state.Data;
        byte[]? First(int mid) => State.FirstOrDefault(f => Mid(f) == mid)?[2..];
        void Update(string key, OrderedMap values) { foreach (var (id, value) in values) data.Map(key)[id] = value; }
        var newlySeeded = !J.Truth(data.Get("seeded"));
        if (newlySeeded)
        {
            if (First(11) is { Length: > 0 } b11) { var d = Messages.ParseMid11(b11); Update("props", d.Map("props")); Update("sprops", d.Map("sprops")); }
            if (First(12) is { Length: > 0 } b12) data["items"] = Messages.ParseMid12(b12)["items"];
            if (First(15) is { Length: > 0 } b15) data["logic"] = Messages.ParseMid15(b15)["logic"];
            if (First(18) is { Length: > 0 } b18) Update("levels", Messages.ParseMid18(b18).Map("levels"));
            if (First(13) is { } b13) { var d = Messages.ParseMid13(b13); data["chars"] = d["chars"]; data["vehicles"] = Convert.ToHexString((byte[])d["vehicles_raw"]!).ToLowerInvariant(); }
            data["seeded"] = 1L;
        }
        var props = data.Map("props");
        var sprops = data.Map("sprops");
        props[PlayerState.Key(Consts.P_ACCOUNTID)] = account.ActorId;
        props[PlayerState.Key(Consts.PROP_LOGIN_TYPE)] = (long)account.LoginType;
        if (account.CreatedAt > 0 && (newlySeeded || props.Int(PlayerState.Key(Consts.PROP_CREATETIME)) <= 0))
            props[PlayerState.Key(Consts.PROP_CREATETIME)] = account.CreatedAt;
        sprops["0"] = account.AccountKey;
        if (sprops.Str("2").Length == 0 || sprops.Str("2") == "nld17179171")
            sprops["2"] = account.Nickname;
        sprops["10"] = account.AccountKey;
        if (account.Mail.Length > 0) sprops[PlayerState.Key(Consts.PROP_MAIL)] = account.Mail;
        if (account.LastIp.Length > 0) sprops[PlayerState.Key(Consts.PROP_IP)] = account.LastIp;
        if (options.Save != 0 && options.TutorialReward != 0) ApplyLevelUnlocks(data, options);
        if (options.Save != 0) state.SaveUnderLock();
        log.Write($"[account] seeded actor={account.ActorId} key={account.AccountKey}");
    }

    public void Initialize(PlayerState state, Options options, Log log)
    {
        log.Write($"[mail] CH33 len={MailBody.Length}"); log.Write($"[mail] MAIL_MODE={options.MailMode} mails.json={PyFormat.Bool(File.Exists(Path.Combine(options.DataDir, "mails.json")))}");
        if (options.Save != 0) state.Mutate(data =>
        {
            byte[]? First(int mid) => State.FirstOrDefault(f => Mid(f) == mid)?[2..];
            void Update(string key, OrderedMap values) { foreach (var (id, value) in values) data.Map(key)[id] = value; }
            if (!J.Truth(data.Get("seeded")))
            {
                if (First(11) is { Length: > 0 } b11) { var d = Messages.ParseMid11(b11); Update("props", d.Map("props")); Update("sprops", d.Map("sprops")); }
                if (First(12) is { Length: > 0 } b12) data["items"] = Messages.ParseMid12(b12)["items"];
                if (First(15) is { Length: > 0 } b15) data["logic"] = Messages.ParseMid15(b15)["logic"];
                if (First(18) is { Length: > 0 } b18) Update("levels", Messages.ParseMid18(b18).Map("levels"));
                if (First(13) is { } b13) { var d = Messages.ParseMid13(b13); data["chars"] = d["chars"]; data["vehicles"] = Convert.ToHexString((byte[])d["vehicles_raw"]!).ToLowerInvariant(); }
                data["seeded"] = 1L; state.SaveUnderLock();
                log.Write($"[save] seeded from replay: items={data.Map("items").Count} logic={data.Map("logic").Count} levels={data.Map("levels").Count}");
            }
            if (!J.Truth(data.Get("chars")) && First(13) is { } chars)
            {
                var d = Messages.ParseMid13(chars); data["chars"] = d["chars"]; data["vehicles"] = Convert.ToHexString((byte[])d["vehicles_raw"]!).ToLowerInvariant();
                log.Write($"[save] migrated chars={d.Map("chars").Count} from replay");
            }
            if (PlayerState.MigrateLegacyActorExp(data) is { } migrated)
                log.Write($"[save] migrated legacy item 1000={migrated.ExpGained} -> lv={migrated.NewLevel} exp={migrated.NewExp} stamina=+{migrated.RewardEnergy}");
            if (options.ActorLevel != 0)
            {
                var clampedLevel = (long)Math.Clamp(options.ActorLevel, ActorLevelTable.MinLevel, ActorLevelTable.MaxLevel);
                data.Map("props")["8"] = clampedLevel;
                if (clampedLevel >= ActorLevelTable.MaxLevel) data.Map("props")["9"] = 0L;
            }
            if (options.Avatar != 0) data.Map("props")["13"] = (long)options.Avatar;
            if (options.Guide != 0) { data.Map("logic")["25"] = (long)options.Guide; data["guide"] = (long)options.Guide; }
            if (options.ResetStars != 0)
            {
                var n = 0;
                foreach (var key in data.Map("levels").Keys.ToArray())
                {
                    var rec = data.Map("levels").List(key);
                    if (((List<object?>)rec[1]!).Any(J.Truth)) { data.Map("levels")[key] = new List<object?> { rec[0], new List<object?>(), rec[2], rec[3], rec[4], rec[5] }; n++; }
                }
                state.SaveUnderLock(); log.Write($"[save] reset-stars: cleared stars on {n} levels (passed kept)");
            }
            ApplyLevelUnlocks(data, options);
            state.SaveUnderLock();
            log.Write($"[save] props lv={data.Map("props").Get("8",0L)} avatar={data.Map("props").Get("13",0L)} levels={data.Map("levels").Count} items={data.Map("items").Count} guide={PyFormat.Value(data.Map("logic").Get("25"))}");
            if (First(15) is { } logic) foreach (var field in Wire.Walk(logic)) if (field.Number == 2 && field.Type == 2)
                LogicOrder.Add((long)Messages.Number(Messages.ParsePairs(field.Bytes),1));
            log.Write($"[save] logic order={LogicOrder.Count}");
        });
        log.Write($"[unlock] LEVEL_IDS={LevelIds.Length} EXTRA={ExtraIds.Length} unlock={options.Unlock}");
    }

    private void ApplyLevelUnlocks(OrderedMap data, Options options)
    {
        var levels = data.Map("levels");
        if (options.TutorialReward != 0)
        {
            foreach (var id in _legacyLevelIds)
                if (TaskCfg.Tasks.ContainsKey(id) && !StageData.Levels.ContainsKey(id) && !ExtraIds.Contains(id))
                    levels.Remove(PlayerState.Key(id));
        }
        if (options.Unlock == 0) return;
        foreach (var id in LevelIds.Concat(ExtraIds))
        {
            var key = PlayerState.Key(id);
            var rec = levels.Get(key) as List<object?> ?? [0L, new List<object?>(), new List<object?>(), 0L, 0L, 0L];
            var existingStars = rec[1] as List<object?> ?? [];
            var starsList = options.UnlockStar != 0
                ? Enumerable.Repeat<object?>(1L, 3).ToList()
                : existingStars.Any(J.Truth) ? existingStars.ToList() : Enumerable.Repeat<object?>(0L, 3).ToList();
            levels[key] = new List<object?> { 1L, starsList, new List<object?> { 1L }, rec[3], rec[4], rec[5] };
        }
    }
}
