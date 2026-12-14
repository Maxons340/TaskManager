using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaskManager.Api.Data;
using TaskManager.Api.Domain;
using TaskManager.Api.Dtos;
using TaskManager.Api.Services;

namespace TaskManager.Api.Controllers;

/// <summary>
/// Проекты и участники. Права по ролям: Viewer — чтение; Member — работа с задачами;
/// Manager — управление задачами, правка проекта; Owner — участники и удаление проекта.
/// Если пользователь не участник проекта, API отвечает 404 (а не 403), чтобы не раскрывать существование проекта.
/// </summary>
[Route("api/projects")]
public class ProjectsController(AppDbContext db, ProjectAccess access, ActivityService activity) : ApiBase
{
    /// <summary>Проекты, в которых состоит текущий пользователь.</summary>
    [HttpGet]
    public async Task<ActionResult<List<ProjectDto>>> List(CancellationToken ct)
    {
        var uid = CurrentUserId;
        return await db.ProjectMembers
            .Where(m => m.UserId == uid)
            .OrderBy(m => m.Project!.Name)
            .Select(m => new ProjectDto
            {
                Id = m.ProjectId,
                Name = m.Project!.Name,
                Description = m.Project.Description,
                OwnerId = m.Project.OwnerId,
                CreatedAt = m.Project.CreatedAt,
                MyRole = m.Role
            })
            .ToListAsync(ct);
    }

    /// <summary>Создать проект. Создатель становится владельцем (Owner).</summary>
    [HttpPost]
    [ProducesResponseType(typeof(ProjectDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<ProjectDto>> Create(ProjectRequest req, CancellationToken ct)
    {
        var uid = CurrentUserId;
        var project = new Project { Name = req.Name.Trim(), Description = req.Description?.Trim(), OwnerId = uid };
        project.Members.Add(new ProjectMember { UserId = uid, Role = ProjectRole.Owner });
        db.Projects.Add(project);
        await db.SaveChangesAsync(ct);

        activity.Log(project.Id, null, uid, "project.created", project.Name);
        await db.SaveChangesAsync(ct);
        return CreatedAtAction(nameof(Get), new { id = project.Id }, ToDto(project, ProjectRole.Owner));
    }

    /// <summary>Проект, его участники и последние записи журнала активности.</summary>
    [HttpGet("{id:int}")]
    public async Task<ActionResult<ProjectDto>> Get(int id, CancellationToken ct)
    {
        var role = await access.GetRoleAsync(id, CurrentUserId, ct);
        if (role is null) return Missing("Project not found.");
        var project = await db.Projects.FindAsync(new object[] { id }, ct);
        if (project is null) return Missing("Project not found.");

        var dto = ToDto(project, role.Value);
        dto.Members = await db.ProjectMembers
            .Where(m => m.ProjectId == id)
            .OrderBy(m => m.UserId)
            .Select(m => new MemberDto { UserId = m.UserId, DisplayName = m.User!.DisplayName, Role = m.Role })
            .ToListAsync(ct);
        dto.RecentActivity = await db.ActivityLogs
            .Where(a => a.ProjectId == id)
            .OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id)
            .Take(50)
            .Select(a => new ActivityDto
            {
                Id = a.Id,
                ProjectId = a.ProjectId,
                TaskId = a.TaskId,
                UserId = a.UserId,
                UserName = a.User!.DisplayName,
                Action = a.Action,
                Details = a.Details,
                CreatedAt = a.CreatedAt
            })
            .ToListAsync(ct);
        return dto;
    }

    /// <summary>Изменить название и описание проекта (Manager и выше).</summary>
    [HttpPut("{id:int}")]
    public async Task<ActionResult<ProjectDto>> Update(int id, ProjectRequest req, CancellationToken ct)
    {
        var role = await access.GetRoleAsync(id, CurrentUserId, ct);
        if (role is null) return Missing("Project not found.");
        if (role < ProjectRole.Manager) return Forbidden("Only managers and the owner can edit the project.");

        var project = await db.Projects.FindAsync(new object[] { id }, ct);
        if (project is null) return Missing("Project not found.");
        project.Name = req.Name.Trim();
        project.Description = req.Description?.Trim();
        activity.Log(id, null, CurrentUserId, "project.updated", project.Name);
        await db.SaveChangesAsync(ct);
        return ToDto(project, role.Value);
    }

    /// <summary>Удалить проект со всеми задачами (только Owner).</summary>
    [HttpDelete("{id:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Delete(int id, CancellationToken ct)
    {
        var role = await access.GetRoleAsync(id, CurrentUserId, ct);
        if (role is null) return Missing("Project not found.");
        if (role != ProjectRole.Owner) return Forbidden("Only the owner can delete the project.");

        var project = await db.Projects.FindAsync(new object[] { id }, ct);
        if (project is null) return Missing("Project not found.");
        db.Projects.Remove(project);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    // ---------- Участники ----------

    /// <summary>Добавить участника (только Owner). Назначить роль Owner нельзя: владелец у проекта один.</summary>
    [HttpPost("{id:int}/members")]
    [ProducesResponseType(typeof(MemberDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<MemberDto>> AddMember(int id, AddMemberRequest req, CancellationToken ct)
    {
        var uid = CurrentUserId;
        var role = await access.GetRoleAsync(id, uid, ct);
        if (role is null) return Missing("Project not found.");
        if (role != ProjectRole.Owner) return Forbidden("Only the owner can add members.");
        if (req.Role == ProjectRole.Owner) return BadInput("The Owner role cannot be assigned.");

        var target = await db.Users.FirstOrDefaultAsync(u => u.Id == req.UserId && u.IsActive, ct);
        if (target is null) return BadInput("User not found.");
        if (await db.ProjectMembers.AnyAsync(m => m.ProjectId == id && m.UserId == req.UserId, ct))
            return Conflicting("Already a member", "This user is already a member of the project.");

        db.ProjectMembers.Add(new ProjectMember { ProjectId = id, UserId = req.UserId, Role = req.Role });
        activity.Log(id, null, uid, "member.added", $"user {req.UserId} as {req.Role}");
        await db.SaveChangesAsync(ct);
        return Created($"/api/projects/{id}/members",
            new MemberDto { UserId = target.Id, DisplayName = target.DisplayName, Role = req.Role });
    }

    /// <summary>Изменить роль участника (только Owner).</summary>
    [HttpPut("{id:int}/members/{userId:int}")]
    public async Task<ActionResult<MemberDto>> ChangeRole(int id, int userId, ChangeRoleRequest req, CancellationToken ct)
    {
        var role = await access.GetRoleAsync(id, CurrentUserId, ct);
        if (role is null) return Missing("Project not found.");
        if (role != ProjectRole.Owner) return Forbidden("Only the owner can change roles.");
        if (req.Role == ProjectRole.Owner) return BadInput("The Owner role cannot be assigned.");

        var member = await db.ProjectMembers.Include(m => m.User)
            .FirstOrDefaultAsync(m => m.ProjectId == id && m.UserId == userId, ct);
        if (member is null) return Missing("Member not found.");
        if (member.Role == ProjectRole.Owner) return BadInput("The owner's role cannot be changed.");

        member.Role = req.Role;
        activity.Log(id, null, CurrentUserId, "member.role_changed", $"user {userId} -> {req.Role}");
        await db.SaveChangesAsync(ct);
        return new MemberDto { UserId = userId, DisplayName = member.User!.DisplayName, Role = member.Role };
    }

    /// <summary>
    /// Удалить участника: Owner — любого, любой участник — себя (выйти из проекта). Владельца удалить нельзя.
    /// Задачи, назначенные на удаляемого участника, становятся неназначенными.
    /// </summary>
    [HttpDelete("{id:int}/members/{userId:int}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> RemoveMember(int id, int userId, CancellationToken ct)
    {
        var uid = CurrentUserId;
        var role = await access.GetRoleAsync(id, uid, ct);
        if (role is null) return Missing("Project not found.");
        if (role != ProjectRole.Owner && userId != uid)
            return Forbidden("Only the owner can remove other members.");

        var member = await db.ProjectMembers.FirstOrDefaultAsync(m => m.ProjectId == id && m.UserId == userId, ct);
        if (member is null) return Missing("Member not found.");
        if (member.Role == ProjectRole.Owner) return BadInput("The owner cannot be removed from the project.");

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Tasks
            .Where(t => t.ProjectId == id && t.AssigneeId == userId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.AssigneeId, (int?)null), ct);
        db.ProjectMembers.Remove(member);
        activity.Log(id, null, uid, "member.removed", $"user {userId}");
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return NoContent();
    }

    private static ProjectDto ToDto(Project p, ProjectRole role) => new()
    {
        Id = p.Id,
        Name = p.Name,
        Description = p.Description,
        OwnerId = p.OwnerId,
        CreatedAt = p.CreatedAt,
        MyRole = role
    };
}
