using System.ComponentModel.DataAnnotations;
using System.Linq.Expressions;
using TaskManager.Api.Domain;

namespace TaskManager.Api.Dtos;

// ---------- Auth / Users ----------

public class RegisterRequest
{
    [Required, EmailAddress, MaxLength(254)] public string Email { get; set; } = "";
    [Required, StringLength(100, MinimumLength = 2)] public string DisplayName { get; set; } = "";
    [Required, StringLength(128, MinimumLength = 8)] public string Password { get; set; } = "";
}

public class LoginRequest
{
    [Required, MaxLength(254)] public string Email { get; set; } = "";
    [Required, MaxLength(128)] public string Password { get; set; } = "";
}

public class RefreshRequest
{
    [Required, MaxLength(200)] public string RefreshToken { get; set; } = "";
}

public class TokenResponse
{
    public string AccessToken { get; set; } = "";
    public string RefreshToken { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
}

public class UserDto
{
    public int Id { get; set; }
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Role { get; set; } = "";

    public static UserDto From(AppUser u) => new()
    {
        Id = u.Id, Email = u.Email, DisplayName = u.DisplayName, Role = u.Role
    };
}

public class ChangePasswordRequest
{
    [Required, MaxLength(128)] public string CurrentPassword { get; set; } = "";
    [Required, StringLength(128, MinimumLength = 8)] public string NewPassword { get; set; } = "";
}

// ---------- Projects ----------

public class ProjectRequest
{
    [Required, StringLength(200, MinimumLength = 1)] public string Name { get; set; } = "";
    [MaxLength(2000)] public string? Description { get; set; }
}

public class ProjectDto
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public int OwnerId { get; set; }
    public DateTime CreatedAt { get; set; }
    public ProjectRole MyRole { get; set; }
    /// <summary>Заполняется в GET /api/projects/{id}. В списке проектов пустой.</summary>
    public List<MemberDto> Members { get; set; } = new();
    /// <summary>Последние записи журнала. Заполняется в GET /api/projects/{id}.</summary>
    public List<ActivityDto> RecentActivity { get; set; } = new();
}

public class MemberDto
{
    public int UserId { get; set; }
    public string DisplayName { get; set; } = "";
    public ProjectRole Role { get; set; }
}

public class AddMemberRequest
{
    [Range(1, int.MaxValue)] public int UserId { get; set; }
    [EnumDataType(typeof(ProjectRole))] public ProjectRole Role { get; set; } = ProjectRole.Member;
}

public class ChangeRoleRequest
{
    [EnumDataType(typeof(ProjectRole))] public ProjectRole Role { get; set; }
}

// ---------- Tasks ----------

public class TaskCreateRequest
{
    [Required, StringLength(300, MinimumLength = 1)] public string Title { get; set; } = "";
    [MaxLength(5000)] public string? Description { get; set; }
    [EnumDataType(typeof(TaskPriority))] public TaskPriority Priority { get; set; } = TaskPriority.Medium;
    public DateTime? DueDate { get; set; }
    public int? AssigneeId { get; set; }
    public int? ParentTaskId { get; set; }
}

public class TaskUpdateRequest
{
    [Required, StringLength(300, MinimumLength = 1)] public string Title { get; set; } = "";
    [MaxLength(5000)] public string? Description { get; set; }
    [EnumDataType(typeof(TaskPriority))] public TaskPriority Priority { get; set; } = TaskPriority.Medium;
    public DateTime? DueDate { get; set; }
    /// <summary>Если true, поле AssigneeId записывается. null снимает исполнителя. Менять исполнителя может только Manager и выше.</summary>
    public bool ChangeAssignee { get; set; }
    public int? AssigneeId { get; set; }
}

public class StatusChangeRequest
{
    [EnumDataType(typeof(WorkStatus))] public WorkStatus Status { get; set; }
}

public class TaskFilter
{
    public WorkStatus? Status { get; set; }
    public TaskPriority? Priority { get; set; }
    public int? AssigneeId { get; set; }
    public int? ParentTaskId { get; set; }
    [MaxLength(100)] public string? Search { get; set; }
    public bool? Overdue { get; set; }
    [Range(1, 100000)] public int Page { get; set; } = 1;
    [Range(1, 100)] public int PageSize { get; set; } = 20;
}

public class PagedResult<T>
{
    public List<T> Items { get; set; } = new();
    public int Total { get; set; }
    public int Page { get; set; }
    public int PageSize { get; set; }
}

public class TaskDto
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public WorkStatus Status { get; set; }
    public TaskPriority Priority { get; set; }
    public DateTime? DueDate { get; set; }
    public int? AssigneeId { get; set; }
    public int CreatorId { get; set; }
    public int? ParentTaskId { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }

    public static readonly Expression<Func<TaskItem, TaskDto>> FromEntity = t => new TaskDto
    {
        Id = t.Id,
        ProjectId = t.ProjectId,
        Title = t.Title,
        Description = t.Description,
        Status = t.Status,
        Priority = t.Priority,
        DueDate = t.DueDate,
        AssigneeId = t.AssigneeId,
        CreatorId = t.CreatorId,
        ParentTaskId = t.ParentTaskId,
        CreatedAt = t.CreatedAt,
        UpdatedAt = t.UpdatedAt,
        CompletedAt = t.CompletedAt
    };
}

public class ActivityDto
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public int? TaskId { get; set; }
    public int UserId { get; set; }
    public string UserName { get; set; } = "";
    public string Action { get; set; } = "";
    public string? Details { get; set; }
    public DateTime CreatedAt { get; set; }
}
