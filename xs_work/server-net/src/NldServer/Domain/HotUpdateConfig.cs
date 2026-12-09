using System.Globalization;
using NldServer.Json;

namespace NldServer.Domain;

/// <summary>
/// 客户端热更版本、配置热重载、维护/公告广播及本地 HTTP 资源托管配置（可选 <c>data-dir/hotupdate.json</c>）。
/// </summary>
public sealed class HotUpdateConfig
{
    public const int DefaultFixVersion = 4;
    public const int DefaultWatchIntervalMs = 2000;
    public const long DefaultGmTokenTtlSeconds = 86400;

    public sealed record ExtBuildSnapshot(
        long AotBuildTicks,
        long UpdateBuildCount,
        long DefaultUpdateTicks,
        long DllUpdateTicks,
        long ConfigUpdateTicks,
        string Version,
        string WorkSpace,
        string BuildCode,
        bool IsDebugBuild,
        string DefineList);

    public string FilePath { get; }
    public bool IsLoadedFromFile { get; }
    public int FixVersion { get; }
    public string MinClientVersion { get; }
    public bool ForceKickOnVersionBump { get; }
    public bool Maintenance { get; }
    public string MaintenanceMessage { get; }
    public string Notice { get; }
    public int HttpPort { get; }
    public bool GmEnabled { get; }
    public string GmPassword { get; }
    public long GmTokenTtlSeconds { get; }
    public string YooAssetRoot { get; }
    public string CdnRoot { get; }
    public int WatchIntervalMs { get; }
    public ExtBuildSnapshot ExtBuildInfo { get; }

    private HotUpdateConfig(
        string filePath,
        bool isLoadedFromFile,
        int fixVersion,
        string minClientVersion,
        bool forceKickOnVersionBump,
        bool maintenance,
        string maintenanceMessage,
        string notice,
        int httpPort,
        bool gmEnabled,
        string gmPassword,
        long gmTokenTtlSeconds,
        string yooAssetRoot,
        string cdnRoot,
        int watchIntervalMs,
        ExtBuildSnapshot extBuildInfo)
    {
        FilePath = filePath;
        IsLoadedFromFile = isLoadedFromFile;
        FixVersion = fixVersion > 0 ? fixVersion : DefaultFixVersion;
        MinClientVersion = minClientVersion;
        ForceKickOnVersionBump = forceKickOnVersionBump;
        Maintenance = maintenance;
        MaintenanceMessage = maintenanceMessage;
        Notice = notice;
        HttpPort = Math.Max(0, httpPort);
        GmEnabled = gmEnabled;
        GmPassword = gmPassword;
        GmTokenTtlSeconds = gmTokenTtlSeconds > 0 ? gmTokenTtlSeconds : DefaultGmTokenTtlSeconds;
        YooAssetRoot = yooAssetRoot;
        CdnRoot = cdnRoot;
        WatchIntervalMs = Math.Clamp(watchIntervalMs, 200, 60_000);
        ExtBuildInfo = extBuildInfo;
    }

    public static ExtBuildSnapshot LoadDefaultExtBuild(string captureDir)
    {
        var fallback = new ExtBuildSnapshot(
            639208615962198570L, 48L, 639294835239337310L, 639294916543081310L, 639294916543081310L,
            "1.1.0", "Bilibili", "76", true,
            "ODIN_INSPECTOR;USE_HCLR;USE_YOO;SDK_BILIBILI;USE_OBFUZ");
        var cdnExt = Path.GetFullPath(Path.Combine(captureDir, "cdn", "_ExtBuildInfo.json"));
        if (!File.Exists(cdnExt)) return fallback;
        try
        {
            if (PyJson.ReadFile(cdnExt) is not OrderedMap m) return fallback;
            return new ExtBuildSnapshot(
                m.Int("aotBuildTicks", fallback.AotBuildTicks),
                m.Int("updateBuildCount", fallback.UpdateBuildCount),
                m.Int("defaultUpdateTicks", fallback.DefaultUpdateTicks),
                m.Int("dllUpdateTicks", fallback.DllUpdateTicks),
                m.Int("configUpdateTicks", fallback.ConfigUpdateTicks),
                m.Str("version", fallback.Version),
                m.Str("workSpace", fallback.WorkSpace),
                m.Str("buildCode", fallback.BuildCode),
                !m.ContainsKey("isDebugBuild") || J.Truth(m.Get("isDebugBuild")),
                m.Str("defineList", fallback.DefineList));
        }
        catch { return fallback; }
    }

    public static HotUpdateConfig CreateDefault(string dataDir = "", string captureDir = "../capture")
    {
        var filePath = dataDir.Length > 0 ? Path.GetFullPath(Path.Combine(dataDir, "hotupdate.json")) : "";
        var yoo = Path.GetFullPath(Path.Combine(dataDir.Length > 0 ? dataDir : ".", "..", "dll_hot", "yoo"));
        var cdn = Path.GetFullPath(Path.Combine(captureDir, "cdn"));
        return new HotUpdateConfig(
            filePath,
            isLoadedFromFile: false,
            fixVersion: DefaultFixVersion,
            minClientVersion: "1.1.0",
            forceKickOnVersionBump: false,
            maintenance: false,
            maintenanceMessage: "服务器维护中，请稍后再试。",
            notice: "",
            httpPort: 0,
            gmEnabled: true,
            gmPassword: "",
            gmTokenTtlSeconds: DefaultGmTokenTtlSeconds,
            yooAssetRoot: yoo,
            cdnRoot: cdn,
            watchIntervalMs: DefaultWatchIntervalMs,
            extBuildInfo: LoadDefaultExtBuild(captureDir));
    }

    public static HotUpdateConfig Load(string dataDir, string captureDir)
    {
        var path = Path.GetFullPath(Path.Combine(dataDir, "hotupdate.json"));
        var def = CreateDefault(dataDir, captureDir);
        if (!File.Exists(path)) return def;

        OrderedMap? root;
        try { root = PyJson.ReadFile(path) as OrderedMap; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or System.Text.DecoderFallbackException)
        { return def; }

        if (root is null) return def;

        var fixVersion = root.ContainsKey("fixVersion") ? (int)root.Int("fixVersion", DefaultFixVersion) : DefaultFixVersion;
        var minVer = root.ContainsKey("minClientVersion") ? root.Str("minClientVersion", def.MinClientVersion) : def.MinClientVersion;
        var forceKick = root.ContainsKey("forceKickOnVersionBump") && J.Truth(root.Get("forceKickOnVersionBump"));
        var maintenance = root.ContainsKey("maintenance") && J.Truth(root.Get("maintenance"));
        var maintMsg = root.ContainsKey("maintenanceMessage") ? root.Str("maintenanceMessage", def.MaintenanceMessage) : def.MaintenanceMessage;
        var notice = root.ContainsKey("notice") ? root.Str("notice") : "";
        var httpPort = root.ContainsKey("httpPort") ? (int)root.Int("httpPort", 0) : 0;
        var gmEnabled = !root.ContainsKey("gmEnabled") || J.Truth(root.Get("gmEnabled"));
        var gmPassword = root.ContainsKey("gmPassword") ? root.Str("gmPassword") : "";
        var gmTokenTtl = root.ContainsKey("gmTokenTtlSeconds") ? root.Int("gmTokenTtlSeconds", DefaultGmTokenTtlSeconds) : DefaultGmTokenTtlSeconds;
        var watchMs = root.ContainsKey("watchIntervalMs") ? (int)root.Int("watchIntervalMs", DefaultWatchIntervalMs) : DefaultWatchIntervalMs;

        var yooRoot = def.YooAssetRoot;
        if (root.ContainsKey("yooAssetRoot") && root.Str("yooAssetRoot") is { Length: > 0 } yRaw)
            yooRoot = Path.IsPathRooted(yRaw) ? Path.GetFullPath(yRaw) : Path.GetFullPath(Path.Combine(dataDir, yRaw));

        var cdnRoot = def.CdnRoot;
        if (root.ContainsKey("cdnRoot") && root.Str("cdnRoot") is { Length: > 0 } cRaw)
            cdnRoot = Path.IsPathRooted(cRaw) ? Path.GetFullPath(cRaw) : Path.GetFullPath(Path.Combine(dataDir, cRaw));

        var ext = def.ExtBuildInfo;
        if (root.Get("extBuildInfo") is OrderedMap em)
        {
            ext = new ExtBuildSnapshot(
                em.ContainsKey("aotBuildTicks") ? em.Int("aotBuildTicks", ext.AotBuildTicks) : ext.AotBuildTicks,
                em.ContainsKey("updateBuildCount") ? em.Int("updateBuildCount", ext.UpdateBuildCount) : ext.UpdateBuildCount,
                em.ContainsKey("defaultUpdateTicks") ? em.Int("defaultUpdateTicks", ext.DefaultUpdateTicks) : ext.DefaultUpdateTicks,
                em.ContainsKey("dllUpdateTicks") ? em.Int("dllUpdateTicks", ext.DllUpdateTicks) : ext.DllUpdateTicks,
                em.ContainsKey("configUpdateTicks") ? em.Int("configUpdateTicks", ext.ConfigUpdateTicks) : ext.ConfigUpdateTicks,
                em.ContainsKey("version") ? em.Str("version", ext.Version) : ext.Version,
                em.ContainsKey("workSpace") ? em.Str("workSpace", ext.WorkSpace) : ext.WorkSpace,
                em.ContainsKey("buildCode") ? em.Str("buildCode", ext.BuildCode) : ext.BuildCode,
                em.ContainsKey("isDebugBuild") ? J.Truth(em.Get("isDebugBuild")) : ext.IsDebugBuild,
                em.ContainsKey("defineList") ? em.Str("defineList", ext.DefineList) : ext.DefineList);
        }

        return new HotUpdateConfig(
            path,
            isLoadedFromFile: true,
            fixVersion,
            minVer,
            forceKick,
            maintenance,
            maintMsg,
            notice,
            httpPort,
            gmEnabled,
            gmPassword,
            gmTokenTtl,
            yooRoot,
            cdnRoot,
            watchMs,
            ext);
    }

    public OrderedMap ToJsonMap()
    {
        var map = new OrderedMap
        {
            ["fixVersion"] = (long)FixVersion,
            ["minClientVersion"] = MinClientVersion,
            ["forceKickOnVersionBump"] = ForceKickOnVersionBump,
            ["maintenance"] = Maintenance,
            ["maintenanceMessage"] = MaintenanceMessage,
            ["notice"] = Notice,
            ["httpPort"] = (long)HttpPort,
            ["gmEnabled"] = GmEnabled,
            ["gmPassword"] = GmPassword,
            ["gmTokenTtlSeconds"] = GmTokenTtlSeconds,
            ["watchIntervalMs"] = (long)WatchIntervalMs,
            ["extBuildInfo"] = ToExtBuildJson(),
        };
        return map;
    }

    private static readonly object SaveGate = new();

    public void SavePatched(
        int? fixVersion = null,
        bool? forceKickOnVersionBump = null,
        bool? maintenance = null,
        string? maintenanceMessage = null,
        string? notice = null)
    {
        if (string.IsNullOrWhiteSpace(FilePath)) return;
        lock (SaveGate)
        {
            OrderedMap root;
            if (File.Exists(FilePath) && PyJson.ReadFile(FilePath) is OrderedMap existing)
                root = existing;
            else
                root = ToJsonMap();

            if (fixVersion.HasValue) root["fixVersion"] = (long)Math.Max(1, fixVersion.Value);
            if (forceKickOnVersionBump.HasValue) root["forceKickOnVersionBump"] = forceKickOnVersionBump.Value;
            if (maintenance.HasValue) root["maintenance"] = maintenance.Value;
            if (maintenanceMessage is not null) root["maintenanceMessage"] = maintenanceMessage;
            if (notice is not null) root["notice"] = notice;
            StateAccess.WriteAtomic(FilePath, root, 2);
        }
    }

    public OrderedMap ToExtBuildJson() => new()
    {
        ["aotBuildTicks"] = ExtBuildInfo.AotBuildTicks,
        ["updateBuildCount"] = ExtBuildInfo.UpdateBuildCount,
        ["defaultUpdateTicks"] = ExtBuildInfo.DefaultUpdateTicks,
        ["dllUpdateTicks"] = ExtBuildInfo.DllUpdateTicks,
        ["configUpdateTicks"] = ExtBuildInfo.ConfigUpdateTicks,
        ["version"] = ExtBuildInfo.Version,
        ["workSpace"] = ExtBuildInfo.WorkSpace,
        ["buildCode"] = ExtBuildInfo.BuildCode,
        ["isDebugBuild"] = ExtBuildInfo.IsDebugBuild,
        ["defineList"] = ExtBuildInfo.DefineList,
    };

    public static bool IsVersionAtLeast(string clientVersion, string minVersion)
    {
        if (string.IsNullOrWhiteSpace(minVersion) || string.IsNullOrWhiteSpace(clientVersion))
            return true;
        var a = ParseVersionSegments(clientVersion);
        var b = ParseVersionSegments(minVersion);
        var len = Math.Max(a.Length, b.Length);
        for (var i = 0; i < len; i++)
        {
            var va = i < a.Length ? a[i] : 0;
            var vb = i < b.Length ? b[i] : 0;
            if (va != vb) return va > vb;
        }
        return true;
    }

    private static int[] ParseVersionSegments(string version) =>
        version.Trim().Split('.', '-', '_').Select(s => int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : 0).ToArray();
}
