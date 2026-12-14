using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaskManager.Api.Data;
using TaskManager.Api.Domain;
using TaskManager.Api.Dtos;
using TaskManager.Api.Services;

namespace TaskManager.Api.Controllers;

/// <summary>
/// Задачи. Основные бизнес-правила:
/// создавать задачи может Member и выше; менять статус — исполнитель или Manager и выше;
/// назначать исполнителя — Manager и выше (Member может назначить только себя при создании), исполнитель должен быть участником с ролью Member+;
/// переходы статусов ограничены таблицей TaskWorkflow; задачу нельзя завершить при незавершённых подзадачах;
/// вложенность подзадач — один уровень.
/// </summary>
[Route("api")]
public class TasksController(AppDbContext db, ProjectAccess access, ActivityService activity) : ApiBase
{
    /// <summary>Список задач проекта с фильтрами, поиском и пагинацией. Подзадачи: parentTaskId.</summary>
    [HttpGet("projects/{projectId:int}/tasks")]
    public async Task<ActionResult<PagedResult<TaskDto>>> ListByProject(int projectId, [FromQuery] TaskFilter filter, CancellationToken ct)
    {
        var role = await access.GetRoleAsync(projectId, CurrentUserId, ct);
        if (role is null) return Missing("Project not found.");
        return await Page(db.Tasks.Where(t => t.ProjectId == projectId), filter, ct);
    }

    /// <summary>Создать задачу (или подзадачу, если указан parentTaskId).</summary>
    [HttpPost("projects/{projectId:int}/tasks")]
    [ProducesResponseType(typeof(TaskDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<TaskDto>> Create(int projectId, TaskCreateRequest req, CancellationToken ct)
    {
        var uid = CurrentUserId;
        var role = await access.GetRoleAsync(projectId, uid, ct);
        if (role is null) return Missing("Project not found.");
        if (role < ProjectRole.Member) return Forbidden("Viewers cannot create tasks.");

        if (req.AssigneeId is { } assigneeId)
        {
            if (assigneeId != uid && role < ProjectRole.Manager)
                return Forbidden("Only managers can assign tasks to other users.");
            if (!await CanBeAssignee(projectId, assigneeId, ct))
                return BadInput("Assignee must be a project member with role Member or higher.");
        }

        if (req.ParentTaskId is { } parentId)
        {
            var parent = await db.Tasks.FirstOrDefaultAsync(t => t.Id == parentId && t.ProjectId == projectId, ct);
            if (parent is null) return BadInput("Parent task not found in this project.");
            if (parent.ParentTaskId is not null) return BadInput("Subtasks cannot have their own subtasks.");
            if (parent.Status == WorkStatus.Done)
                return Conflicting("Parent task is done", "Cannot add subtasks to a completed task.");
        }

        var task = new TaskItem
        {
            ProjectId = projectId,
            Title = req.Title.Trim(),
            Description = req.Description?.Trim(),
            Priority = req.Priority,
            DueDate = ToUtc(req.DueDate),
            AssigneeId = req.AssigneeId,
            ParentTaskId = req.ParentTaskId,
            CreatorId = uid
        };
        db.Tasks.Add(task);
        await db.SaveChangesAsync(ct);

        activity.Log(projectId, task.Id, uid, "task.created", task.Title);
        await db.SaveChangesAsync(ct);
        return Created($"/api/projects/{projectId}/tasks", await LoadDto(task.Id, ct));
    }

    /// <summary>Изменить название, описание, приоритет, срок и (для Manager+) исполнителя.</summary>
    [HttpPut("tasks/{id:int}")]
    public async Task<ActionResult<TaskDto>> Update(int id, TaskUpdateRequest req, CancellationToken ct)
    {
        var (task, role) = await Load(id, ct);
        if (task is null || role is null) return Missing("Task not found.");
        if (!CanEdit(task, role.Value)) return Forbidden("Only managers or the task author can edit the task.");

        if (req.ChangeAssignee)
        {
            if (role < ProjectRole.Manager) return Forbidden("Only managers can assign tasks.");
            if (req.AssigneeId is { } assigneeId && !await CanBeAssignee(task.ProjectId, assigneeId, ct))
                return BadInput("Assignee must be a project member with role Member or higher.");
            task.AssigneeId = req.AssigneeId;
            activity.Log(task.ProjectId, task.Id, CurrentUserId, "task.assigned", req.AssigneeId?.ToString() ?? "unassigned");
        }

        task.Title = req.Title.Trim();
        task.Description = req.Description?.Trim();
        task.Priority = req.Priority;
        task.DueDate = ToUtc(req.DueDate);
        task.UpdatedAt = DateTime.UtcNow;
        activity.Log(task.ProjectId, task.Id, CurrentUserId, "task.updated", task.Title);
        await db.SaveChangesAsync(ct);
        return await LoadDto(id, ct);
    }

    /// <summary>Удалить задачу (Manager и выше, либо автор). Задачу с подзадачами удалить нельзя.</summary>
    [HttpDelete("tasks/{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        var (task, role) = await Load(id, ct);
        if (task is null || role is null) return Missing("Task not found.");
        if (!CanEdit(task, role.Value)) return Forbidden("Only managers or the task author can delete the task.");
        if (await db.Tasks.AnyAsync(t => t.ParentTaskId == id, ct))
            return Conflicting("Task has subtasks", "Delete or detach the subtasks first.");

        activity.Log(task.ProjectId, task.Id, CurrentUserId, "task.deleted", task.Title);
        db.Tasks.Remove(task);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    /// <summary>Сменить статус задачи (исполнитель или Manager и выше) по таблице допустимых переходов.</summary>
    [HttpPut("tasks/{id:int}/status")]
    public async Task<ActionResult<TaskDto>> ChangeStatus(int id, StatusChangeRequest req, CancellationToken ct)
    {
        var uid = CurrentUserId;
        var (task, role) = await Load(id, ct);
        if (task is null || role is null) return Missing("Task not found.");
        if (role < ProjectRole.Member) return Forbidden("Viewers cannot change task status.");
        if (role < ProjectRole.Manager && task.AssigneeId != uid)
            return Forbidden("Only the assignee or a manager can change the task status.");

        var from = task.Status;
        var to = req.Status;
        if (!TaskWorkflow.CanTransition(from, to))
            return Conflicting("Invalid status transition", $"Cannot move a task from {from} to {to}.");

        if (to == WorkStatus.Done && await db.Tasks.AnyAsync(t => t.ParentTaskId == id && t.Status != WorkStatus.Done, ct))
            return Conflicting("Open subtasks", "All subtasks must be done before completing the task.");

        if (from == WorkStatus.Done && task.ParentTaskId is { } parentId
            && await db.Tasks.AnyAsync(t => t.Id == parentId && t.Status == WorkStatus.Done, ct))
            return Conflicting("Parent task is done", "Reopen the parent task first.");

        task.Status = to;
        task.CompletedAt = to == WorkStatus.Done ? DateTime.UtcNow : null;
        task.UpdatedAt = DateTime.UtcNow;
        activity.Log(task.ProjectId, task.Id, uid, "task.status_changed", $"{from} -> {to}");
        await db.SaveChangesAsync(ct);
        return await LoadDto(id, ct);
    }

    private bool CanEdit(TaskItem task, ProjectRole role) =>
        role >= ProjectRole.Manager || (role >= ProjectRole.Member && task.CreatorId == CurrentUserId);

    private async Task<bool> CanBeAssignee(int projectId, int userId, CancellationToken ct)
    {
        var role = await access.GetRoleAsync(projectId, userId, ct);
        return role is not null && role >= ProjectRole.Member;
    }

    private async Task<(TaskItem? Task, ProjectRole? Role)> Load(int id, CancellationToken ct)
    {
        var task = await db.Tasks.FirstOrDefaultAsync(t => t.Id == id, ct);
        if (task is null) return (null, null);
        return (task, await access.GetRoleAsync(task.ProjectId, CurrentUserId, ct));
    }

    private Task<TaskDto> LoadDto(int id, CancellationToken ct) =>
        db.Tasks.Where(t => t.Id == id).Select(TaskDto.FromEntity).FirstAsync(ct);

    private static async Task<PagedResult<TaskDto>> Page(IQueryable<TaskItem> q, TaskFilter f, CancellationToken ct)
    {
        if (f.Status is { } status) q = q.Where(t => t.Status == status);
        if (f.Priority is { } priority) q = q.Where(t => t.Priority == priority);
        if (f.AssigneeId is { } assignee) q = q.Where(t => t.AssigneeId == assignee);
        if (f.ParentTaskId is { } parentId) q = q.Where(t => t.ParentTaskId == parentId);
        if (f.Overdue == true)
        {
            var now = DateTime.UtcNow;
            q = q.Where(t => t.DueDate != null && t.DueDate < now && t.Status != WorkStatus.Done);
        }
        if (!string.IsNullOrWhiteSpace(f.Search))
        {
            // Экранируем спецсимволы LIKE, чтобы "%" и "_" в запросе искались как обычные символы.
            var pattern = "%" + f.Search.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            q = q.Where(t => EF.Functions.Like(t.Title, pattern, "\\")
                          || (t.Description != null && EF.Functions.Like(t.Description, pattern, "\\")));
        }

        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(t => t.Priority).ThenBy(t => t.Id)
            .Skip((f.Page - 1) * f.PageSize).Take(f.PageSize)
            .Select(TaskDto.FromEntity).ToListAsync(ct);
        return new PagedResult<TaskDto> { Items = items, Total = total, Page = f.Page, PageSize = f.PageSize };
    }
}
