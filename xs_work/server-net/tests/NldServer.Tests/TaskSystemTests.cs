using NldServer.Domain;

namespace NldServer.Tests;

/// <summary>
/// 任务系统配置表与解析器的校验：先确认生成表被完整解析（缺行必须是 0），
/// 再核对量与计划中的取证结论一致，最后端到端跑任务状态机。
/// </summary>
internal static class TaskSystemTests
{
    public static IEnumerable<(string Name, Action Run)> Create(string[] args) =>
    [
        ("T1 config tables parse without loss", () =>
        {
            Require(TaskCfg.Errors == 0, $"parse errors={TaskCfg.Errors}");
            Require(TaskCfg.Tasks.Count == 544, $"tasks={TaskCfg.Tasks.Count}");
            Require(TaskCfg.Counts.Count == 274, $"counts={TaskCfg.Counts.Count}");
            Require(TaskCfg.Activities.Count == 10, $"activities={TaskCfg.Activities.Count}");
            Require(TaskCfg.MedalItems.Count == 29, $"medals={TaskCfg.MedalItems.Count}");
            Require(TaskCfg.BattlePasses.Count == 5, $"passes={TaskCfg.BattlePasses.Count}");
            Require(TaskCfg.BattlePassRewards.Count == 350, $"bp rewards={TaskCfg.BattlePassRewards.Count}");
            Require(TaskCfg.TrainingLevels.Length == 43, $"training levels={TaskCfg.TrainingLevels.Length}");
            Require(TaskCfg.TrainingClasses.Count == 5, $"training classes={TaskCfg.TrainingClasses.Count}");
        }),
        ("T2 function type split and activity totals", () =>
        {
            Require(TaskCfg.OfFunction(TaskCfg.FT_DAILY).Count() == 10, "daily count");
            Require(TaskCfg.OfFunction(TaskCfg.FT_WEEKLY).Count() == 10, "weekly count");
            Require(TaskCfg.OfFunction(TaskCfg.FT_ACHIEVEMENT).Count() == 250, "achievement count");
            Require(TaskCfg.OfFunction(TaskCfg.FT_ACHIEVEMENT_MILESTONE).Count() == 24, "milestone count");

            var daily = TaskCfg.OfFunction(TaskCfg.FT_DAILY).Sum(t => PointOf(t, TaskCfg.ITEM_DAILY_POINT));
            var weekly = TaskCfg.OfFunction(TaskCfg.FT_WEEKLY).Sum(t => PointOf(t, TaskCfg.ITEM_WEEKLY_POINT));
            Require(daily == 120, $"daily activity total={daily}");
            Require(weekly == 220, $"weekly activity total={weekly}");

            Require(TaskCfg.Chests(1).Select(c => c.Score).SequenceEqual([25L, 50, 75, 100]), "daily chest thresholds");
            Require(TaskCfg.Chests(2).Select(c => c.Score).SequenceEqual([25L, 50, 75, 100, 150, 200]), "weekly chest thresholds");
        }),
        ("T3 achievement chain and medals", () =>
        {
            var withPre = TaskCfg.Tasks.Values.Count(t => t.PreTaskId != 0);
            Require(withPre == 184, $"tasks with PreTaskID={withPre}");
            var medals = TaskCfg.Tasks.Values.Where(t => t.FunctionType == TaskCfg.FT_ACHIEVEMENT && t.SubType == 1).ToArray();
            Require(medals.Length == 22, $"medal achievements={medals.Length}");
            Require(medals.All(m => m.Rewards.Count == 1 && TaskCfg.IsMedal(m.Rewards[0].Id)),
                "medal achievement rewards must be medal items");
            // 22 枚勋章来自 SubType=1 成就；其余 7 枚（含 TaskID=0 的 1240032 特殊勋章）不挂成就。
            Require(TaskCfg.MedalItemToTask.Count(kv => kv.Value != 0) == 28, "medals bound to a task");
            Require(TaskCfg.MedalItemToTask[1240001] == 5031017, "medal 1240001 task binding");
        }),
        ("T4 level joins", () =>
        {
            Require(TaskCfg.ChapterTypeOf(100001) == 0, "100001 is mainline");
            Require(TaskCfg.LevelDifficulty[100001] == 1, "100001 normal difficulty");
            Require(TaskCfg.TrainingLevels.All(id => TaskCfg.LevelChapter.ContainsKey(id)),
                "every training level resolves to a chapter");
            Require(TaskCfg.TrainingLevels.All(id => TaskCfg.ChapterTypeOf(id) == 6),
                "training levels live in chapter type 6");
            Require(TaskCfg.CharacterFacDetail.Values.Count(v => v == 17) == 5, "FacDetail 17 squad size");
        }),
        ("T5 energy purchase ladder", () =>
        {
            Require(TaskCfg.EnergyPurchases.Count == 5, "5 ladder steps");
            Require(TaskCfg.EnergyPurchases.Values.OrderBy(d => d.Count).Select(d => d.Price)
                .SequenceEqual([20L, 40, 60, 100, 150]), "price ladder");
            Require(TaskCfg.EnergyPurchases.Values.All(d => d.EnergyPointGet == 50), "50 energy per purchase");
            Require(TaskCfg.EnergyPurchases.Values.All(d => d.PurchaseItem == 2), "paid with item 2");
        }),
        ("T6 vehicle tables", () =>
        {
            Require(TaskCfg.VehicleLevels.Count == 61, $"vehicle levels={TaskCfg.VehicleLevels.Count}");
            Require(TaskCfg.VehicleLevels[300008] == 1, $"300008 level={TaskCfg.VehicleLevels[300008]}");
            Require(TaskCfg.VehicleLevels[300087] == 4, $"300087 level={TaskCfg.VehicleLevels[300087]}");
            Require(TaskCfg.VehicleComponentCounts.Count == 50, $"vehicle components={TaskCfg.VehicleComponentCounts.Count}");
            Require(TaskCfg.VehicleComponentCounts[300008] == 5, $"300008 components={TaskCfg.VehicleComponentCounts[300008]}");
            Require(TaskCfg.VehicleItems.All(id => TaskCfg.VehicleComponentCounts.ContainsKey(id)),
                "every vehicle item must resolve its component count");
        })
    ];

    private static long PointOf(TaskDef task, long pointItem) =>
        task.Rewards.Where(r => r.Id == pointItem).Sum(r => r.Count);

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
