using NldServer;
using NldServer.Tests;

var cases = new (string Name, Action Run)[]
{
    ("G0 flag inventory", () =>
    {
        string[] expected = ["--port", "--hold", "--state-from", "--replay", "--variant", "--node0",
            "--no-patch18", "--avatar-mode", "--exit-mode", "--battle-mids", "--battle-result",
            "--guide", "--task-state", "--actor-level", "--avatar", "--unlock", "--unlock-star",
            "--reset-stars", "--extra-levels", "--mail-mode", "--level-chapters", "--level-per-chapter",
            "--raffle-mode", "--tutorial-reward", "--tutorial-team", "--sweep-settle", "--bp-season", "--save", "--data-dir", "--capture-dir", "--log", "--rng-seed"];
        Require(Options.FlagNames.SequenceEqual(expected), "expected the specified 32 flags in order");
        Require(expected.All(name => Options.HelpText.Contains(name, StringComparison.Ordinal)), "help omits a flag");
        Require(Options.HelpText.Contains("为兼容既有脚本保留，当前不影响行为", StringComparison.Ordinal), "missing battle-result no-op disclosure");
    }),
    ("G0 CLI defaults", () =>
    {
        var o = Options.Parse([]);
        Require(o.Port == 32011 && o.Hold == 1200 && o.StateFrom == 2 && o.Variant == 3 && o.Node0 == 300001, "numeric defaults differ");
        Require(o.AvatarMode == "op+base" && o.ExitMode == "op,level" && o.BattleResult == 1 && !o.NoPatch18, "mode defaults differ");
        Require(o.MailMode == 1 && o.RaffleMode == 1 && o.Save == 1 && o.LevelPerChapter == 15 && o.BpSeason == 40004, "domain defaults differ");
        Require(o.DataDir == "../server" && o.CaptureDir == "../capture" && o.LogPath == "srvnet.log" && o.RngSeed is null, "new defaults differ");
        Require(o.Replay == Path.Combine("../capture", "frames_login.txt"), "default replay path differs");
    }),
    ("G0 all flags accepted", () =>
    {
        var o = Options.Parse(["--port", "32012", "--hold", "60.5", "--state-from", "-1", "--replay", "custom replay.txt",
            "--variant", "0", "--node0", "100002", "--no-patch18", "--avatar-mode", "op+base", "--exit-mode", "echo",
            "--battle-mids", "120-220", "--battle-result", "0", "--guide", "4", "--task-state", "2", "--actor-level", "60",
            "--avatar", "2", "--unlock", "1", "--unlock-star", "1", "--reset-stars", "1", "--extra-levels", "100001-100015",
            "--mail-mode", "0", "--level-chapters", "12", "--level-per-chapter", "16", "--raffle-mode", "0",
            "--bp-season", "40005", "--save", "0",
            "--data-dir", "D:/data dir", "--capture-dir", "D:/capture dir", "--log", "custom.log", "--rng-seed", "4294967295"]);
        Require(o.Port == 32012 && o.Hold == 60.5 && o.StateFrom == -1 && o.Variant == 0 && o.Node0 == 100002, "numeric overrides differ");
        Require(o.NoPatch18 && o.AvatarMode == "op+base" && o.ExitMode == "echo" && o.BattleMids == "120-220" && o.BattleResult == 0, "mode overrides differ");
        Require(o.Guide == 4 && o.TaskState == 2 && o.ActorLevel == 60 && o.Avatar == 2 && o.Unlock == 1 && o.UnlockStar == 1 && o.ResetStars == 1, "state overrides differ");
        Require(o.ExtraLevels == "100001-100015" && o.MailMode == 0 && o.LevelChapters == 12 && o.LevelPerChapter == 16 && o.RaffleMode == 0 && o.BpSeason == 40005 && o.Save == 0, "domain overrides differ");
        Require(o.Replay == "custom replay.txt" && o.DataDir == "D:/data dir" && o.CaptureDir == "D:/capture dir" && o.LogPath == "custom.log" && o.RngSeed == uint.MaxValue, "path/seed overrides differ");
    }),
    ("G0 CLI forms and errors", () =>
    {
        var o = Options.Parse(["--port=32012", "--port", "32013", "--capture-dir=other capture", "--extra-levels=", "--rng-seed=0"]);
        Require(o.Port == 32013 && o.Replay == Path.Combine("other capture", "frames_login.txt") && o.ExtraLevels == "" && o.RngSeed == 0, "equals/repeated/path parsing differs");
        string[][] invalid = [["--unknown"], ["--port"], ["--port", "--hold", "1"], ["--port=oops"], ["--port=2147483648"], ["--no-patch18=1"], ["--rng-seed=-1"]];
        foreach (var input in invalid)
        {
            try { Options.Parse(input); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException($"accepted invalid arguments: {string.Join(' ', input)}");
        }
    })
};

cases = cases.Concat(GoldenTests.Create(args)).Concat(DomainTests.Create(args)).Concat(SessionTests.Create(args)).Concat(ActorLevelTests.Create(args)).Concat(CultivationTests.Create(args)).Concat(DailySignTests.Create(args)).Concat(StarRewardTests.Create(args)).Concat(TaskSystemTests.Create(args)).Concat(TaskStateTests.Create(args)).Concat(TaskWireTests.Create(args)).Concat(ShopTests.Create(args)).Concat(BattlePassTests.Create(args)).Concat(DispatchTests.Create(args)).Concat(PlayerProfileAndEnergyTests.Create(args)).Concat(MailSystemTests.Create(args)).Concat(StageAndBattleTests.Create(args)).Concat(TeamSystemTests.Create(args)).Concat(PlayerSkillTests.Create(args)).Concat(ActivitySystemTests.Create(args)).Concat(VehicleSystemTests.Create(args)).Concat(LoginReconnectHotUpdateTests.Create(args)).Concat(FriendSystemTests.Create(args)).Concat(RemainingSystemsTests.Create(args)).Concat(GmWebTests.Create(args)).Concat(AuditRegressionTests.Create(args)).ToArray();
var failed = 0;
foreach (var test in cases)
{
    try { test.Run(); Console.WriteLine($"PASS {test.Name}"); }
    catch (Exception error) { failed++; Console.Error.WriteLine($"FAIL {test.Name}: {error.Message}"); }
}
Console.WriteLine($"G0/G1/G2/G3 checks: {cases.Length - failed}/{cases.Length} PASS; failed={failed}.");
return failed == 0 ? 0 : 1;

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}
