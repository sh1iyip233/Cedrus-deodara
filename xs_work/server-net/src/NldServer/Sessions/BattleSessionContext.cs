using NldServer.Domain;
using NldServer.Proto;

namespace NldServer.Sessions;

/// <summary>
/// 每连接权威战斗会话上下文：跟踪进关（<c>mid=19/159</c>）、战斗数据上报（<c>mid=151</c>）、
/// 关卡任务上报（<c>mid=154</c>）与退出结算（<c>mid=20/160</c>）之间的一致性与数值合理性校验。
/// </summary>
public sealed class BattleSessionContext
{
    public const int MaxReasonableStat = 100_000_000;
    public const long MaxReasonableKillsPerBattle = 10_000;

    public long ActiveLevelId { get; private set; }
    public bool IsTraining { get; private set; }
    public long TeamIndex { get; private set; }
    public long TaskTotal { get; private set; }
    public long EnteredAtUnix { get; private set; }
    public long[] ActiveUnitIds { get; private set; } = [];
    public bool EnterEventRecorded { get; private set; }
    public int PostFightFrames { get; private set; }
    public int LastUnitCount { get; private set; }
    public int TotalInputs { get; private set; }
    public HashSet<long> ReportedTasks { get; } = [];
    public bool SawSuccessTask { get; private set; }
    public bool SawFailTask { get; private set; }

    public void OnEnter(long levelId, long teamIndex, long taskTotal, bool isTraining, long nowUnix, long[]? unitIds = null, bool enterEventRecorded = false)
    {
        ActiveLevelId = levelId;
        IsTraining = isTraining;
        TeamIndex = teamIndex;
        TaskTotal = taskTotal;
        EnteredAtUnix = nowUnix;
        ActiveUnitIds = unitIds is { Length: > 0 } ? unitIds.ToArray() : [];
        EnterEventRecorded = enterEventRecorded;
        PostFightFrames = 0;
        LastUnitCount = 0;
        TotalInputs = 0;
        ReportedTasks.Clear();
        SawSuccessTask = false;
        SawFailTask = false;
    }

    public void Clear()
    {
        ActiveLevelId = 0;
        IsTraining = false;
        TeamIndex = 0;
        TaskTotal = 0;
        EnteredAtUnix = 0;
        ActiveUnitIds = [];
        EnterEventRecorded = false;
        PostFightFrames = 0;
        LastUnitCount = 0;
        TotalInputs = 0;
        ReportedTasks.Clear();
        SawSuccessTask = false;
        SawFailTask = false;
    }

    /// <summary>
    /// 校验并记录一次 <c>mid=151 Clt_G_PostFightData</c> 上报。
    /// 异常负属性、越界属性或无效 unitID 拒绝并返回 <see cref="Consts.OP_LEVEL_UNITS_DATA_ERROR"/>（22019）。
    /// </summary>
    public bool OnPostFightData(Messages.PostFightDataReq req, out int opResult)
    {
        opResult = Consts.OP_OK;
        foreach (var unit in req.Units)
        {
            if (unit.UnitId <= 0 || unit.Attack < 0 || unit.Defence < 0 || unit.Hp < 0 || unit.Shield < 0
                || unit.Attack > MaxReasonableStat || unit.Defence > MaxReasonableStat
                || unit.Hp > MaxReasonableStat || unit.Shield > MaxReasonableStat)
            {
                opResult = Consts.OP_LEVEL_UNITS_DATA_ERROR;
                return false;
            }
        }
        foreach (var input in req.Inputs)
        {
            if (input.Time < 0)
            {
                opResult = Consts.OP_LEVEL_UNITS_DATA_ERROR;
                return false;
            }
        }
        PostFightFrames++;
        LastUnitCount = req.Units.Length;
        TotalInputs += req.Inputs.Length;
        return true;
    }

    /// <summary>
    /// 校验并记录一次 <c>mid=154 Clt_G_PostTask</c> 上报。
    /// 未知/非本关任务返回 <see cref="Consts.OP_LEVEL_TASK_DATA_ERROR"/>（22020）。
    /// </summary>
    public bool OnPostTask(long taskId, out int opResult)
    {
        opResult = Consts.OP_OK;
        if (taskId <= 0)
        {
            opResult = Consts.OP_LEVEL_TASK_DATA_ERROR;
            return false;
        }

        if (ActiveLevelId > 0 && StageData.TryGetLevel(ActiveLevelId, out var lv))
        {
            var hasConfiguredTasks = lv.LevelTaskIds.Length > 0 || lv.SuccessTaskId > 0 || lv.FailTaskId > 0 || lv.StarTaskIds.Length > 0;
            if (hasConfiguredTasks)
            {
                var belongs = lv.LevelTaskIds.Contains(taskId)
                    || lv.SuccessTaskId == taskId
                    || lv.FailTaskId == taskId
                    || lv.StarTaskIds.Contains(taskId)
                    || StageData.IsKnownLevelTask(taskId);
                if (!belongs)
                {
                    opResult = Consts.OP_LEVEL_TASK_DATA_ERROR;
                    return false;
                }
            }
            if (lv.SuccessTaskId > 0 && taskId == lv.SuccessTaskId) SawSuccessTask = true;
            if (lv.FailTaskId > 0 && taskId == lv.FailTaskId) SawFailTask = true;
        }
        else if (!StageData.IsKnownLevelTask(taskId))
        {
            opResult = Consts.OP_LEVEL_TASK_DATA_ERROR;
            return false;
        }

        ReportedTasks.Add(taskId);
        return true;
    }

    /// <summary>
    /// 退出结算（<c>mid=20</c>）合理性复核：星级长度/取值边界、失败任务与胜利结果冲突检测。
    /// </summary>
    public bool ValidateExit(long levelId, bool isTraining, bool ok, long[] stars, out int opResult)
    {
        opResult = Consts.OP_OK;
        if (stars.Length > 3)
        {
            opResult = Consts.OP_LEVEL_STAR_TOO_LARGE;
            return false;
        }
        foreach (var s in stars)
        {
            if (s is not (0L or 1L))
            {
                opResult = Consts.OP_LEVEL_STAR_INVALID;
                return false;
            }
        }
        if (levelId <= 0 || ActiveLevelId != levelId || IsTraining != isTraining)
        {
            opResult = Consts.OP_LEVEL_EXIT_INVALID;
            return false;
        }
        if (ok && SawFailTask && !SawSuccessTask)
        {
            opResult = Consts.OP_LEVEL_TASK_DATA_ERROR;
            return false;
        }
        return true;
    }
}
