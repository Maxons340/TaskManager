using TaskManager.Api.Domain;

namespace TaskManager.Api.Services;

/// <summary>
/// Таблица допустимых переходов статуса задачи:
/// Todo -> InProgress -> Review -> Done, с возвратом на предыдущие шаги и повторным открытием (Done -> InProgress).
/// </summary>
public static class TaskWorkflow
{
    private static readonly Dictionary<WorkStatus, WorkStatus[]> Allowed = new()
    {
        [WorkStatus.Todo] = new[] { WorkStatus.InProgress },
        [WorkStatus.InProgress] = new[] { WorkStatus.Todo, WorkStatus.Review },
        [WorkStatus.Review] = new[] { WorkStatus.InProgress, WorkStatus.Done },
        [WorkStatus.Done] = new[] { WorkStatus.InProgress }
    };

    public static bool CanTransition(WorkStatus from, WorkStatus to) =>
        Allowed.TryGetValue(from, out var targets) && targets.Contains(to);
}
