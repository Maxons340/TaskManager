using Microsoft.EntityFrameworkCore;
using TaskManager.Api.Data;
using TaskManager.Api.Domain;

namespace TaskManager.Api.Services;

/// <summary>Определяет роль пользователя в проекте (null, если он не участник).</summary>
public class ProjectAccess(AppDbContext db)
{
    public Task<ProjectRole?> GetRoleAsync(int projectId, int userId, CancellationToken ct = default) =>
        db.ProjectMembers
            .Where(m => m.ProjectId == projectId && m.UserId == userId)
            .Select(m => (ProjectRole?)m.Role)
            .FirstOrDefaultAsync(ct);
}

/// <summary>Добавляет запись в журнал активности. SaveChanges вызывает контроллер.</summary>
public class ActivityService(AppDbContext db)
{
    public void Log(int projectId, int? taskId, int userId, string action, string? details = null) =>
        db.ActivityLogs.Add(new ActivityLog
        {
            ProjectId = projectId,
            TaskId = taskId,
            UserId = userId,
            Action = action,
            Details = details is { Length: > 1000 } ? details[..1000] : details
        });
}
