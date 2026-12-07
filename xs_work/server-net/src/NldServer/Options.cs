using System.Globalization;
using System.Text;

namespace NldServer;

public sealed class Options
{
    public int Port { get; private set; } = 32011;
    public double Hold { get; private set; } = 1200;
    public int StateFrom { get; private set; } = 2;
    public string? ReplayOverride { get; private set; }
    public string Replay => ReplayOverride ?? Path.Combine(CaptureDir, "frames_login.txt");
    public int Variant { get; private set; } = 3;
    public int Node0 { get; private set; } = 300001;
    public bool NoPatch18 { get; private set; }
    public string AvatarMode { get; private set; } = "op+base";
    public string ExitMode { get; private set; } = "op,level";
    public string BattleMids { get; private set; } = "";
    // 为兼容既有脚本保留，当前不影响行为。
    public int BattleResult { get; private set; } = 1;
    public int Guide { get; private set; }
    public int TaskState { get; private set; }
    public int ActorLevel { get; private set; }
    public int Avatar { get; private set; }
    public int Unlock { get; private set; }
    public int UnlockStar { get; private set; }
    public int ResetStars { get; private set; }
    public string ExtraLevels { get; private set; } = "";
    public int MailMode { get; private set; } = 1;
    public int LevelChapters { get; private set; }
    public int LevelPerChapter { get; private set; } = 15;
    public int RaffleMode { get; private set; } = 1;
    /// <summary>1=按官服实测表发放教程关卡奖励(mid=23/12)，0=沿用 oracle 的 P+100。</summary>
    public int TutorialReward { get; private set; } = 1;
    /// <summary>1=按关卡 id 下发官服实测的教程编队，0=沿用官方回放原样。</summary>
    public int TutorialTeam { get; private set; } = 1;
    /// <summary>1=扫荡放行后下发完整结算链（mid=23/12 + 带 items 的 BattleResult），0=只回 OpResult（oracle 行为）。</summary>
    public int SweepSettle { get; private set; } = 1;
    /// <summary>生效的战令赛季 ID（40001..40005，默认 40004）。</summary>
    public int BpSeason { get; private set; } = 40004;
    public int Save { get; private set; } = 1;
    public string DataDir { get; private set; } = "../server";
    public string CaptureDir { get; private set; } = "../capture";
    public string LogPath { get; private set; } = "srvnet.log";
    public uint? RngSeed { get; private set; }

    private sealed record Flag(string Name, string Value, string Default, string Description,
        Action<Options, string> Apply)
    {
        public bool IsSwitch => Value.Length == 0;
    }

    private static int Integer(string value) => int.Parse(value, NumberStyles.Integer, CultureInfo.InvariantCulture);

    private static readonly Flag[] Flags =
    [
        new("--port", "INT", "32011", "网关监听端口", (o, v) => o.Port = Integer(v)),
        new("--hold", "SECONDS", "1200", "运行时长（秒）", (o, v) => o.Hold = double.Parse(v, NumberStyles.Float, CultureInfo.InvariantCulture)),
        new("--state-from", "INT", "2", "登录回放的起始帧索引", (o, v) => o.StateFrom = Integer(v)),
        new("--replay", "PATH", "<capture-dir>/frames_login.txt", "登录回放文件", (o, v) => o.ReplayOverride = v),
        new("--variant", "INT", "3", "进关应答链变体 0/1/2/3", (o, v) => o.Variant = Integer(v)),
        new("--node0", "INT", "300001", "初始剧情节点", (o, v) => o.Node0 = Integer(v)),
        new("--no-patch18", "", "false", "关闭登录帧改写", (o, _) => o.NoPatch18 = true),
        new("--avatar-mode", "TEXT", "op+base", "形象应答模式：op / op+base / echo", (o, v) => o.AvatarMode = v),
        new("--exit-mode", "TEXT", "op,level", "结算应答模式，可含 echo", (o, v) => o.ExitMode = v),
        new("--battle-mids", "TEXT", "空字符串", "结算消息区间，如 120-220", (o, v) => o.BattleMids = v),
        new("--battle-result", "INT", "1", "为兼容既有脚本保留，当前不影响行为", (o, v) => o.BattleResult = Integer(v)),
        new("--guide", "INT", "0", "强制引导进度，0=不干预", (o, v) => o.Guide = Integer(v)),
        new("--task-state", "INT", "0", "任务状态覆盖", (o, v) => o.TaskState = Integer(v)),
        new("--actor-level", "INT", "0", "玩家等级覆盖", (o, v) => o.ActorLevel = Integer(v)),
        new("--avatar", "INT", "0", "形象覆盖", (o, v) => o.Avatar = Integer(v)),
        new("--unlock", "INT", "0", "标记关卡已通关", (o, v) => o.Unlock = Integer(v)),
        new("--unlock-star", "INT", "0", "1=解锁时同时标记三星", (o, v) => o.UnlockStar = Integer(v)),
        new("--reset-stars", "INT", "0", "1=清空星级并保留通关记录", (o, v) => o.ResetStars = Integer(v)),
        new("--extra-levels", "TEXT", "空字符串", "额外关卡 id 或区间", (o, v) => o.ExtraLevels = v),
        new("--mail-mode", "INT", "1", "1=自定义邮件，0=官方回放", (o, v) => o.MailMode = Integer(v)),
        new("--level-chapters", "INT", "0", "额外生成的章节数量", (o, v) => o.LevelChapters = Integer(v)),
        new("--level-per-chapter", "INT", "15", "每章关卡数量", (o, v) => o.LevelPerChapter = Integer(v)),
        new("--raffle-mode", "INT", "1", "1=接管动员请求", (o, v) => o.RaffleMode = Integer(v)),
        new("--tutorial-reward", "INT", "1", "1=按官服实测表发教程关卡奖励，0=沿用 P+100", (o, v) => o.TutorialReward = Integer(v)),
        new("--tutorial-team", "INT", "1", "1=按关卡 id 下发教程编队，0=沿用官方回放", (o, v) => o.TutorialTeam = Integer(v)),
        new("--sweep-settle", "INT", "1", "1=扫荡放行后发完整结算链，0=只回 OpResult", (o, v) => o.SweepSettle = Integer(v)),
        new("--bp-season", "INT", "40004", "生效的战令赛季 ID（40001..40005）", (o, v) => o.BpSeason = Integer(v)),
        new("--save", "INT", "1", "1=使用持久化存档", (o, v) => o.Save = Integer(v)),
        new("--data-dir", "PATH", "../server", "共用数据文件目录", (o, v) => o.DataDir = v),
        new("--capture-dir", "PATH", "../capture", "回放与握手 S-box 目录", (o, v) => o.CaptureDir = v),
        new("--log", "PATH", "srvnet.log", "日志路径", (o, v) => o.LogPath = v),
        new("--rng-seed", "UINT", "null", "仅测试用的固定随机种子", (o, v) => o.RngSeed = uint.Parse(v, NumberStyles.Integer, CultureInfo.InvariantCulture))
    ];

    public static IReadOnlyList<string> FlagNames { get; } = Array.AsReadOnly(Flags.Select(flag => flag.Name).ToArray());

    public static Options Parse(IReadOnlyList<string> args)
    {
        var options = new Options();
        for (var i = 0; i < args.Count; i++)
        {
            var token = args[i];
            var separator = token.IndexOf('=');
            var name = separator < 0 ? token : token[..separator];
            var flag = Array.Find(Flags, candidate => candidate.Name == name)
                ?? throw new ArgumentException($"未知参数：{name}");
            string value;
            if (flag.IsSwitch)
            {
                if (separator >= 0)
                    throw new ArgumentException($"{name} 不接受参数值");
                value = "";
            }
            else if (separator >= 0)
            {
                value = token[(separator + 1)..];
            }
            else
            {
                if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException($"{name} 缺少参数值");
                value = args[++i];
            }

            try
            {
                flag.Apply(options, value);
            }
            catch (Exception error) when (error is FormatException or OverflowException)
            {
                throw new ArgumentException($"{name} 的值无效：{value}（要求 {flag.Value}）", error);
            }
        }
        return options;
    }

    public static string HelpText
    {
        get
        {
            var help = new StringBuilder();
            help.AppendLine("NLD 本地网关（.NET 10）");
            help.AppendLine("监听 127.0.0.1；数据通过 --data-dir 复用，--hold 到期退出。");
            help.AppendLine("用法：NldServer [options]");
            help.AppendLine("24 个兼容参数 + 8 个新增参数：");
            foreach (var flag in Flags)
                help.AppendLine($"  {flag.Name + (flag.IsSwitch ? "" : " " + flag.Value),-34} {flag.Description}（默认：{flag.Default}）");
            help.AppendLine("  -h, --help                         显示帮助并退出");
            return help.ToString();
        }
    }
}
