namespace TaskManager.Api.Domain;

/// <summary>Роль пользователя внутри проекта (чем выше значение, тем больше прав).</summary>
public enum ProjectRole { Viewer = 0, Member = 1, Manager = 2, Owner = 3 }

/// <summary>Статус задачи. Допустимые переходы описаны в TaskWorkflow.</summary>
public enum WorkStatus { Todo = 0, InProgress = 1, Review = 2, Done = 3 }

public enum TaskPriority { Low = 0, Medium = 1, High = 2, Critical = 3 }

/// <summary>Глобальные роли (используются для авторизации на уровне всего приложения).</summary>
public static class Roles
{
    public const string User = "User";
    public const string Admin = "Admin";
}

public class AppUser
{
    public int Id { get; set; }
    public string Email { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string Role { get; set; } = Roles.User;
    public bool IsActive { get; set; } = true;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public class RefreshToken
{
    public int Id { get; set; }
    public int UserId { get; set; }
    /// <summary>В базе хранится только SHA-256 хэш токена, а не сам токен.</summary>
    public string TokenHash { get; set; } = "";
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

public class Project
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public int OwnerId { get; set; }
    public AppUser? Owner { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public List<ProjectMember> Members { get; set; } = new();
    public List<TaskItem> Tasks { get; set; } = new();
}

public class ProjectMember
{
    public int ProjectId { get; set; }
    public Project? Project { get; set; }
    public int UserId { get; set; }
    public AppUser? User { get; set; }
    public ProjectRole Role { get; set; }
}

public class TaskItem
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public Project? Project { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public WorkStatus Status { get; set; } = WorkStatus.Todo;
    public TaskPriority Priority { get; set; } = TaskPriority.Medium;
    public DateTime? DueDate { get; set; }
    public int? AssigneeId { get; set; }
    public AppUser? Assignee { get; set; }
    public int CreatorId { get; set; }
    public AppUser? Creator { get; set; }
    public int? ParentTaskId { get; set; }
    public TaskItem? ParentTask { get; set; }
    public List<TaskItem> Subtasks { get; set; } = new();
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? CompletedAt { get; set; }
}

/// <summary>Журнал активности. TaskId без внешнего ключа, чтобы история переживала удаление задачи.</summary>
public class ActivityLog
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public int? TaskId { get; set; }
    public int UserId { get; set; }
    public AppUser? User { get; set; }
    public string Action { get; set; } = "";
    public string? Details { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
