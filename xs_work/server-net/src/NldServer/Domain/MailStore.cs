using NldServer.Json;
using NldServer.Proto;

namespace NldServer.Domain;

/// <summary>
/// 系统邮件的投递口。抽成接口只是为了让任务系统的跨日/跨周补发能在测试里
/// 用一个只记录、不落盘的实现，而不必真的写 <c>mails.json</c>。
/// </summary>
public interface IMailSink
{
    void AddSystemMail(long mailTemplateId, string title, string body,
        IReadOnlyList<(long Id, long Count)> items, long nowSec, long lifetimeSeconds = 20 * 86400);
}

public sealed class MailStore : IMailSink
{
    private readonly IClock clock;
    private CultivationConfig? cultivation;
    public string FilePath { get; }
    private readonly List<object?> defaults = Consts.CreateDefaultMails();

    public MailStore(string dataDir, IClock clock, CultivationConfig? cultivation = null)
        : this(Path.GetFullPath(Path.Combine(dataDir, "mails.json")), clock, cultivation, isFullPath: true)
    { }

    private MailStore(string filePath, IClock clock, CultivationConfig? cultivation, bool isFullPath)
    {
        FilePath = isFullPath ? Path.GetFullPath(filePath) : Path.GetFullPath(Path.Combine(filePath, "mails.json"));
        this.clock = clock;
        this.cultivation = cultivation;
    }

    public void RefreshConfig(CultivationConfig? nextCultivation) => Volatile.Write(ref cultivation, nextCultivation);

    public static MailStore ForFile(string filePath, IClock clock, CultivationConfig? cultivation = null)
    {
        var full = Path.GetFullPath(filePath);
        var dir = Path.GetDirectoryName(full)!;
        Directory.CreateDirectory(dir);
        return new MailStore(full, clock, cultivation, isFullPath: true);
    }
    private List<object?> LoadUnderLock()
    {
        if (File.Exists(FilePath))
        {
            try { var data = (OrderedMap)PyJson.ReadFile(FilePath)!; return J.Truth(data.Get("mails")) ? data.List("mails") : []; }
            catch (Exception) { }
        }
        return StateAccess.Clone(defaults);
    }
    public List<object?> Load() => StateAccess.Run(() => StateAccess.Clone(LoadUnderLock()));
    public void Save(List<object?> mails) => StateAccess.Run(() => SaveUnderLock(mails));
    private void SaveUnderLock(List<object?> mails) => StateAccess.WriteAtomic(FilePath, new OrderedMap { ["mails"] = mails }, 2);
    public byte[] BuildMid33(bool clean = true) => StateAccess.Run(() => BuildMid33UnderLock(clean));
    public int CountUnread() => StateAccess.Run(CountUnreadUnderLock);
    public byte[] BuildMid31() => StateAccess.Run(BuildMid31UnderLock);

    internal int CountUnreadUnderLock()
    {
        var count = 0;
        foreach (var mail in LoadUnderLock().Cast<OrderedMap>())
            if (mail.Int("status") == 0) count++;
        return count;
    }

    internal byte[] BuildMid31UnderLock() => Messages.BuildMid31(CountUnreadUnderLock());
    internal byte[] BuildMid33UnderLock(bool clean = true) => Messages.BuildMid33(LoadUnderLock(), clock, clean);

    internal (int Total, int Unread, byte[] Mid31, byte[] Mid33) BuildLoginMailFramesUnderLock()
    {
        var mails = LoadUnderLock();
        var unread = 0;
        foreach (var mail in mails.Cast<OrderedMap>())
            if (mail.Int("status") == 0) unread++;
        return (mails.Count, unread, Messages.BuildMid31(unread), Messages.BuildMid33(mails, clock, true));
    }

    private static bool HasItems(OrderedMap mail) => mail.Get("items") is List<object?> { Count: > 0 };

    private static bool IsDeletable(OrderedMap mail)
    {
        var status = mail.Int("status");
        return status == 2 || (status == 1 && !HasItems(mail));
    }

    public void MarkRead(ulong id) => StateAccess.Run(() =>
    {
        var mails = LoadUnderLock();
        foreach (var mail in mails.Cast<OrderedMap>())
        {
            if (J.UInt(mail.Get("id", 0L)) == id)
                mail["status"] = HasItems(mail) ? 1L : 2L;
        }
        SaveUnderLock(mails);
    });
    public sealed record ClaimResult((long Id, long Count)[] Granted, byte[]? Items, byte[]? Mails, byte[]? Props = null, byte[]? Vehicles = null, byte[]? Characters = null);
    public sealed record DeleteResult(ulong[] DeletedIds, byte[] Mails);

    /// <summary>
    /// 删除单封邮件（<paramref name="mailId"/> &gt; 0）或一键删除所有已领/可删邮件（<paramref name="mailId"/> == 0）。
    /// <para>
    /// 仅允许删除已领取（<c>status == 2</c>）或无附件且已读（<c>status == 1 &amp;&amp; items 为空</c>）的邮件，
    /// 防止客户端或异常请求误删含未领附件的邮件。
    /// </para>
    /// </summary>
    public DeleteResult Delete(ulong mailId) => StateAccess.Run(() =>
    {
        var mails = LoadUnderLock();
        var remaining = new List<object?>(mails.Count);
        var deletedIds = new List<ulong>();
        foreach (var mailObj in mails)
        {
            var mail = (OrderedMap)mailObj!;
            var id = J.UInt(mail.Get("id", 0L));
            var shouldDelete = IsDeletable(mail) && (mailId == 0 || id == mailId);
            if (shouldDelete)
                deletedIds.Add(id);
            else
                remaining.Add(mailObj);
        }
        if (deletedIds.Count > 0)
            SaveUnderLock(remaining);
        return new DeleteResult(deletedIds.ToArray(), Messages.BuildMid33(remaining, clock, true));
    });

    /// <summary>
    /// 追加一封系统邮件（任务奖励跨日/跨周补发、训练关超限补偿等）。
    /// <para>
    /// <c>status = 0</c> 表示「未读未领」，<paramref name="mailTemplateId"/> 落在
    /// <c>mailId</c> 上，客户端据此选本地化标题与图标；<c>id</c> 取当前最大值 +1 保证唯一。
    /// 过期时间默认 20 天，够玩家跨一个假期回来领。
    /// </para>
    /// </summary>
    public void AddSystemMail(long mailTemplateId, string title, string body,
        IReadOnlyList<(long Id, long Count)> items, long nowSec, long lifetimeSeconds = 20 * 86400)
    {
        if (items.Count == 0 && mailTemplateId is not (3000006 or 3000007 or 3000111 or 3000112 or 4000000)) return;
        if (StateAccess.IsHeldByCurrentFlow)
        {
            AddSystemMailUnderLock(mailTemplateId, title, body, items, nowSec, lifetimeSeconds);
            return;
        }
        StateAccess.Run(() => AddSystemMailUnderLock(mailTemplateId, title, body, items, nowSec, lifetimeSeconds));
    }
    internal void AddSystemMailUnderLock(long mailTemplateId, string title, string body,
        IReadOnlyList<(long Id, long Count)> items, long nowSec, long lifetimeSeconds = 20 * 86400)
    {
        var mails = LoadUnderLock();
        var nextId = 73783979411358700L;
        foreach (var mail in mails.Cast<OrderedMap>())
            nextId = Math.Max(nextId, J.Int(mail.Get("id", 0L)) + 1);
        mails.Add(new OrderedMap
        {
            ["id"] = nextId,
            ["mailId"] = mailTemplateId,
            ["sendTime"] = nowSec,
            ["status"] = 0L,
            ["expireTime"] = nowSec + lifetimeSeconds,
            ["title"] = title,
            ["body"] = body,
            ["items"] = items.Select(i => (object?)new List<object?> { i.Id, i.Count }).ToList()
        });
        SaveUnderLock(mails);
    }

    /// <summary>GM 后台发送自定义邮件（允许纯文本无附件或带任意附件），返回生成的邮件 ID 与推送帧。</summary>
    public (long MailId, byte[] Mid31, byte[] Mid33) AddCustomMail(
        long mailTemplateId,
        string title,
        string body,
        IReadOnlyList<(long Id, long Count)> items,
        long nowSec,
        long lifetimeSeconds = 30 * 86400) => StateAccess.Run(() =>
    {
        var mails = LoadUnderLock();
        var nextId = 80000000000000001L;
        foreach (var mail in mails.Cast<OrderedMap>())
            nextId = Math.Max(nextId, J.Int(mail.Get("id", 0L)) + 1);
        mails.Add(new OrderedMap
        {
            ["id"] = nextId,
            ["mailId"] = mailTemplateId,
            ["sendTime"] = nowSec,
            ["status"] = 0L,
            ["expireTime"] = nowSec + Math.Max(60L, lifetimeSeconds),
            ["title"] = title,
            ["body"] = body,
            ["items"] = items.Where(i => i.Id > 0 && i.Count > 0)
                .Select(i => (object?)new List<object?> { i.Id, i.Count }).ToList(),
        });
        SaveUnderLock(mails);
        return (nextId, BuildMid31UnderLock(), BuildMid33UnderLock(true));
    });

    /// <summary>GM 后台强制删除指定邮件（或 mailId==0 时清空所有已领取/已读无附件邮件）。</summary>
    public (int DeletedCount, byte[] Mid31, byte[] Mid33) GmDelete(ulong mailId, bool forceAll = false) => StateAccess.Run(() =>
    {
        var mails = LoadUnderLock();
        var remaining = new List<object?>(mails.Count);
        var deleted = 0;
        foreach (var mailObj in mails)
        {
            var mail = (OrderedMap)mailObj!;
            var id = J.UInt(mail.Get("id", 0L));
            var remove = forceAll
                ? (mailId == 0 || id == mailId)
                : (mailId > 0 ? id == mailId : IsDeletable(mail));
            if (remove) deleted++;
            else remaining.Add(mailObj);
        }
        if (deleted > 0) SaveUnderLock(remaining);
        return (deleted, BuildMid31UnderLock(), BuildMid33UnderLock(true));
    });
    public ClaimResult Claim(PlayerState state, IReadOnlyCollection<ulong> ids, bool convertVehicles = false) => StateAccess.Run(() =>
    {
        if (ids.Count == 0) return new ClaimResult([], null, null);
        var mails = LoadUnderLock();
        return ClaimMatchingUnderLock(state, mails,
            mail => ids.Contains(J.UInt(mail.Get("id", 0L))) && mail.Int("status") != 2,
            convertVehicles: convertVehicles, includeMedalPos: convertVehicles, saveEvenIfEmpty: !convertVehicles);
    });

    /// <summary>按邮件模板 id（如战令未领奖励补发邮件 <c>3000005</c>）领取所有未领邮件。</summary>
    public ClaimResult ClaimByTemplate(PlayerState state, long mailTemplateId) => StateAccess.Run(() =>
    {
        var mails = LoadUnderLock();
        return ClaimMatchingUnderLock(state, mails,
            mail => mail.Int("mailId") == mailTemplateId && mail.Int("status") != 2,
            convertVehicles: true, includeMedalPos: true, saveEvenIfEmpty: false);
    });

    private ClaimResult ClaimMatchingUnderLock(
        PlayerState state,
        List<object?> mails,
        Func<OrderedMap, bool> predicate,
        bool convertVehicles,
        bool includeMedalPos,
        bool saveEvenIfEmpty)
    {
        var granted = new List<(long, long)>();
        var itemsChanged = false;
        long expGained = 0;
        ActorExpGainResult? lastExp = null;
        var addedVehicles = new List<byte[]>();
        var addedChars = new List<long>();
        var claimedAny = false;

        foreach (var mail in mails.Cast<OrderedMap>())
        {
            if (!predicate(mail)) continue;
            claimedAny = true;
            if (mail.Get("items") is List<object?> items)
            {
                foreach (var item in items)
                {
                    var map = item as OrderedMap;
                    var list = item as List<object?>;
                    var id = map is not null ? J.Int(map["id"]) : J.Int(list![0]);
                    var count = map is not null ? J.Int(map["count"]) : J.Int(list![1]);
                    if (id == ActorLevelTable.ItemActorExp)
                    {
                        var res = PlayerState.AddActorExp(state.Data, count);
                        expGained += res.ExpGained;
                        lastExp = res;
                        if (res.RewardEnergy > 0) itemsChanged = true;
                    }
                    else if (convertVehicles && TaskCfg.IsVehicleItem(id))
                    {
                        if (PlayerState.AddVehicle(state.Data, id, out var vRaw))
                            addedVehicles.Add(vRaw);
                        granted.Add((id, count));
                        continue;
                    }
                    else if (Volatile.Read(ref cultivation) is { Strict: true } cult && cult.HasCharacter(id))
                    {
                        var copies = cult.GrantCharacterCopies(
                            state.Data,
                            id,
                            count,
                            grantDefaultSkin: true,
                            (dupOrItemId, dupCount) => PlayerState.AddItem(state.Data, dupOrItemId, dupCount),
                            out var unlockedNew);
                        if (unlockedNew && !addedChars.Contains(id))
                            addedChars.Add(id);
                        itemsChanged = true;
                        granted.AddRange(copies);
                        continue;
                    }
                    else
                    {
                        PlayerState.AddItem(state.Data, id, count);
                        itemsChanged = true;
                    }
                    granted.Add((id, count));
                }
            }
            mail["status"] = 2L;
        }

        if (!claimedAny && !saveEvenIfEmpty)
            return new ClaimResult([], null, null);

        SaveUnderLock(mails);
        state.SaveUnderLock();
        return new ClaimResult(
            granted.ToArray(),
            itemsChanged
                ? (includeMedalPos ? Messages.BuildMid12ForState(state.Data) : Messages.BuildMid12(state.Data.Map("items")))
                : null,
            Messages.BuildMid33(LoadUnderLock(), clock, true),
            expGained > 0 && lastExp is not null ? Messages.BuildMid11ActorProgress(lastExp.NewLevel, lastExp.NewExp) : null,
            addedVehicles.Count > 0 ? Messages.BuildMid13(new OrderedMap(), addedVehicles, isAll: 0) : null,
            addedChars.Count > 0
                ? Messages.BuildMid13(state.Data.Map("chars"), Convert.FromHexString((string)(state.Data.Get("vehicles") ?? "")), isAll: 0, addedChars.ToArray())
                : null);
    }
}
