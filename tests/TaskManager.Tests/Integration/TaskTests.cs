using System.Net;
using TaskManager.Api.Domain;
using TaskManager.Api.Dtos;
using TaskManager.Tests.Support;

namespace TaskManager.Tests.Integration;

public class TaskTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private sealed record Setup(TestUser Owner, TestUser Manager, TestUser Member, TestUser Viewer, ProjectDto Project);

    private async Task<Setup> NewProject()
    {
        var owner = await factory.NewUser();
        var manager = await factory.NewUser();
        var member = await factory.NewUser();
        var viewer = await factory.NewUser();
        var project = await owner.CreateProject();
        await owner.AddMember(project.Id, manager, ProjectRole.Manager);
        await owner.AddMember(project.Id, member, ProjectRole.Member);
        await owner.AddMember(project.Id, viewer, ProjectRole.Viewer);
        return new Setup(owner, manager, member, viewer, project);
    }

    [Fact]
    public async Task Member_creates_task_with_defaults()
    {
        var s = await NewProject();
        var task = await s.Member.CreateTask(s.Project.Id, "  Write report  ");
        Assert.Equal("Write report", task.Title);
        Assert.Equal(WorkStatus.Todo, task.Status);
        Assert.Equal(TaskPriority.Medium, task.Priority);
        Assert.Equal(s.Member.Id, task.CreatorId);
    }

    [Fact]
    public async Task Viewer_cannot_create_task()
    {
        var s = await NewProject();
        var resp = await s.Viewer.Client.PostJson($"/api/projects/{s.Project.Id}/tasks", new TaskCreateRequest { Title = "x" });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public async Task Create_task_with_empty_title_or_invalid_priority_returns_400()
    {
        var s = await NewProject();
        var empty = await s.Owner.Client.PostJson($"/api/projects/{s.Project.Id}/tasks", new TaskCreateRequest { Title = "" });
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);

        var badPriority = await s.Owner.Client.PostAsync($"/api/projects/{s.Project.Id}/tasks",
            new StringContent("""{"title":"x","priority":99}""", System.Text.Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, badPriority.StatusCode);
    }

    [Fact]
    public async Task Status_follows_workflow_and_sets_completed_date()
    {
        var s = await NewProject();
        var task = await s.Owner.CreateTask(s.Project.Id);

        // Todo -> Done запрещено
        Assert.Equal(HttpStatusCode.Conflict, (await s.Owner.SetStatus(task.Id, WorkStatus.Done)).StatusCode);
        // Todo -> Todo не является переходом
        Assert.Equal(HttpStatusCode.Conflict, (await s.Owner.SetStatus(task.Id, WorkStatus.Todo)).StatusCode);

        TaskDto? done = null;
        foreach (var status in new[] { WorkStatus.InProgress, WorkStatus.Review, WorkStatus.Done })
        {
            var step = await s.Owner.SetStatus(task.Id, status);
            Assert.Equal(HttpStatusCode.OK, step.StatusCode);
            done = await step.ReadAs<TaskDto>();
        }
        Assert.NotNull(done!.CompletedAt);

        // Done -> InProgress (повторное открытие сбрасывает дату завершения)
        var reopened = await (await s.Owner.SetStatus(task.Id, WorkStatus.InProgress)).ReadAs<TaskDto>();
        Assert.Equal(WorkStatus.InProgress, reopened.Status);
        Assert.Null(reopened.CompletedAt);
    }

    [Fact]
    public async Task Only_assignee_or_manager_can_change_status()
    {
        var s = await NewProject();
        var other = await factory.NewUser();
        await s.Owner.AddMember(s.Project.Id, other, ProjectRole.Member);
        var task = await s.Manager.CreateTask(s.Project.Id, assigneeId: s.Member.Id);

        Assert.Equal(HttpStatusCode.Forbidden, (await other.SetStatus(task.Id, WorkStatus.InProgress)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Viewer.SetStatus(task.Id, WorkStatus.InProgress)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.Member.SetStatus(task.Id, WorkStatus.InProgress)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.Manager.SetStatus(task.Id, WorkStatus.Review)).StatusCode);
    }

    [Fact]
    public async Task Task_cannot_be_completed_while_subtasks_are_open()
    {
        var s = await NewProject();
        var parent = await s.Owner.CreateTask(s.Project.Id, "parent");
        var child = await s.Owner.CreateTask(s.Project.Id, "child", parentId: parent.Id);

        await s.Owner.SetStatus(parent.Id, WorkStatus.InProgress);
        await s.Owner.SetStatus(parent.Id, WorkStatus.Review);
        Assert.Equal(HttpStatusCode.Conflict, (await s.Owner.SetStatus(parent.Id, WorkStatus.Done)).StatusCode);

        foreach (var status in new[] { WorkStatus.InProgress, WorkStatus.Review, WorkStatus.Done })
            await s.Owner.SetStatus(child.Id, status);
        Assert.Equal(HttpStatusCode.OK, (await s.Owner.SetStatus(parent.Id, WorkStatus.Done)).StatusCode);

        // подзадачу завершённой родительской задачи переоткрыть нельзя
        Assert.Equal(HttpStatusCode.Conflict, (await s.Owner.SetStatus(child.Id, WorkStatus.InProgress)).StatusCode);
    }

    [Fact]
    public async Task Subtasks_are_limited_to_one_level_and_listed()
    {
        var s = await NewProject();
        var parent = await s.Owner.CreateTask(s.Project.Id, "parent");
        var child = await s.Owner.CreateTask(s.Project.Id, "child", parentId: parent.Id);

        var grandchild = await s.Owner.Client.PostJson($"/api/projects/{s.Project.Id}/tasks",
            new TaskCreateRequest { Title = "grandchild", ParentTaskId = child.Id });
        Assert.Equal(HttpStatusCode.BadRequest, grandchild.StatusCode);

        var subtasks = await Query<PagedResult<TaskDto>>(s.Owner,
            $"/api/projects/{s.Project.Id}/tasks?parentTaskId={parent.Id}");
        Assert.Equal(child.Id, Assert.Single(subtasks.Items).Id);

        foreach (var status in new[] { WorkStatus.InProgress, WorkStatus.Review, WorkStatus.Done })
            await s.Owner.SetStatus(child.Id, status);
        foreach (var status in new[] { WorkStatus.InProgress, WorkStatus.Review, WorkStatus.Done })
            Assert.Equal(HttpStatusCode.OK, (await s.Owner.SetStatus(parent.Id, status)).StatusCode);
        var onDone = await s.Owner.Client.PostJson($"/api/projects/{s.Project.Id}/tasks",
            new TaskCreateRequest { Title = "too late", ParentTaskId = parent.Id });
        Assert.Equal(HttpStatusCode.Conflict, onDone.StatusCode);
    }

    [Fact]
    public async Task Parent_from_another_project_is_rejected()
    {
        var s = await NewProject();
        var foreign = await s.Owner.CreateProject("Other");
        var foreignTask = await s.Owner.CreateTask(foreign.Id);
        var resp = await s.Owner.Client.PostJson($"/api/projects/{s.Project.Id}/tasks",
            new TaskCreateRequest { Title = "x", ParentTaskId = foreignTask.Id });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Task_with_subtasks_cannot_be_deleted()
    {
        var s = await NewProject();
        var parent = await s.Owner.CreateTask(s.Project.Id, "parent");
        var child = await s.Owner.CreateTask(s.Project.Id, "child", parentId: parent.Id);

        Assert.Equal(HttpStatusCode.Conflict, (await s.Owner.Client.DeleteAsync($"/api/tasks/{parent.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await s.Owner.Client.DeleteAsync($"/api/tasks/{child.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await s.Owner.Client.DeleteAsync($"/api/tasks/{parent.Id}")).StatusCode);
    }

    [Fact]
    public async Task Assignee_must_be_member_with_member_role_or_higher()
    {
        var s = await NewProject();
        var stranger = await factory.NewUser();
        var task = await s.Manager.CreateTask(s.Project.Id);

        Assert.Equal(HttpStatusCode.BadRequest, (await Assign(s.Manager, task, stranger.Id)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Assign(s.Manager, task, s.Viewer.Id)).StatusCode);
        var onCreate = await s.Manager.Client.PostJson($"/api/projects/{s.Project.Id}/tasks",
            new TaskCreateRequest { Title = "viewer", AssigneeId = s.Viewer.Id });
        Assert.Equal(HttpStatusCode.BadRequest, onCreate.StatusCode);

        var ok = await (await Assign(s.Manager, task, s.Member.Id)).ReadAs<TaskDto>();
        Assert.Equal(s.Member.Id, ok.AssigneeId);

        var cleared = await (await Assign(s.Manager, task, null)).ReadAs<TaskDto>();
        Assert.Null(cleared.AssigneeId);
    }

    [Fact]
    public async Task Member_cannot_assign_others_but_can_assign_self_on_create()
    {
        var s = await NewProject();
        var task = await s.Manager.CreateTask(s.Project.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await Assign(s.Member, task, s.Member.Id)).StatusCode);

        var otherOnCreate = await s.Member.Client.PostJson($"/api/projects/{s.Project.Id}/tasks",
            new TaskCreateRequest { Title = "x", AssigneeId = s.Manager.Id });
        Assert.Equal(HttpStatusCode.Forbidden, otherOnCreate.StatusCode);

        var self = await s.Member.CreateTask(s.Project.Id, assigneeId: s.Member.Id);
        Assert.Equal(s.Member.Id, self.AssigneeId);
    }

    [Fact]
    public async Task Only_manager_or_author_can_edit_task()
    {
        var s = await NewProject();
        var other = await factory.NewUser();
        await s.Owner.AddMember(s.Project.Id, other, ProjectRole.Member);
        var task = await s.Member.CreateTask(s.Project.Id, "mine");
        var update = new TaskUpdateRequest { Title = "changed", Priority = TaskPriority.High };

        Assert.Equal(HttpStatusCode.Forbidden, (await other.Client.PutJson($"/api/tasks/{task.Id}", update)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.Member.Client.PutJson($"/api/tasks/{task.Id}", update)).StatusCode);
        var byManager = await s.Manager.Client.PutJson($"/api/tasks/{task.Id}", update);
        Assert.Equal(TaskPriority.High, (await byManager.ReadAs<TaskDto>()).Priority);
    }

    [Fact]
    public async Task Filters_search_and_paging_work()
    {
        var s = await NewProject();
        var a = await s.Owner.CreateTask(s.Project.Id, "Fix login bug", assigneeId: s.Member.Id);
        await s.Owner.CreateTask(s.Project.Id, "Write docs");
        await s.Owner.CreateTask(s.Project.Id, "100% coverage");
        await s.Owner.SetStatus(a.Id, WorkStatus.InProgress);

        var inProgress = await Query<PagedResult<TaskDto>>(s.Owner, $"/api/projects/{s.Project.Id}/tasks?status=InProgress");
        Assert.Equal(1, inProgress.Total);

        var search = await Query<PagedResult<TaskDto>>(s.Owner, $"/api/projects/{s.Project.Id}/tasks?search=LOGIN");
        Assert.Equal(a.Id, Assert.Single(search.Items).Id);

        // "%" в поиске трактуется как обычный символ, а не как шаблон "любой текст"
        var percent = await Query<PagedResult<TaskDto>>(s.Owner, $"/api/projects/{s.Project.Id}/tasks?search=%25");
        Assert.Equal("100% coverage", Assert.Single(percent.Items).Title);

        var byAssignee = await Query<PagedResult<TaskDto>>(s.Owner, $"/api/projects/{s.Project.Id}/tasks?assigneeId={s.Member.Id}");
        Assert.Equal(1, byAssignee.Total);

        var byPriority = await Query<PagedResult<TaskDto>>(s.Owner, $"/api/projects/{s.Project.Id}/tasks?priority=Medium");
        Assert.Equal(3, byPriority.Total);

        await s.Owner.Client.PostJson($"/api/projects/{s.Project.Id}/tasks",
            new TaskCreateRequest { Title = "plain", Description = "hidden_note" });
        var byDescription = await Query<PagedResult<TaskDto>>(s.Owner, $"/api/projects/{s.Project.Id}/tasks?search=hidden_note");
        Assert.Equal("plain", Assert.Single(byDescription.Items).Title);

        var paged = await Query<PagedResult<TaskDto>>(s.Owner, $"/api/projects/{s.Project.Id}/tasks?page=2&pageSize=2");
        Assert.Equal(4, paged.Total);
        Assert.Equal(2, paged.Items.Count);

        var invalid = await s.Owner.Client.GetAsync($"/api/projects/{s.Project.Id}/tasks?pageSize=1000");
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }

    [Fact]
    public async Task Overdue_filter_returns_only_unfinished_tasks_with_past_due_date()
    {
        var s = await NewProject();
        var overdue = await s.Owner.Client.PostJson($"/api/projects/{s.Project.Id}/tasks",
            new TaskCreateRequest { Title = "late", DueDate = DateTime.UtcNow.AddDays(-2) });
        await s.Owner.Client.PostJson($"/api/projects/{s.Project.Id}/tasks",
            new TaskCreateRequest { Title = "future", DueDate = DateTime.UtcNow.AddDays(5) });
        Assert.Equal(HttpStatusCode.Created, overdue.StatusCode);

        var result = await Query<PagedResult<TaskDto>>(s.Owner, $"/api/projects/{s.Project.Id}/tasks?overdue=true");
        Assert.Equal("late", Assert.Single(result.Items).Title);
    }

    [Fact]
    public async Task My_tasks_returns_tasks_assigned_to_current_user()
    {
        var s = await NewProject();
        var mine = await s.Manager.CreateTask(s.Project.Id, "mine", assigneeId: s.Member.Id);
        await s.Manager.CreateTask(s.Project.Id, "not mine");

        var result = await Query<PagedResult<TaskDto>>(s.Member,
            $"/api/projects/{s.Project.Id}/tasks?assigneeId={s.Member.Id}");
        Assert.Equal(mine.Id, Assert.Single(result.Items).Id);
    }

    [Fact]
    public async Task Unassigned_task_status_can_be_changed_only_by_manager()
    {
        var s = await NewProject();
        var task = await s.Owner.CreateTask(s.Project.Id, "free");
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Member.SetStatus(task.Id, WorkStatus.InProgress)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await s.Manager.SetStatus(task.Id, WorkStatus.InProgress)).StatusCode);
    }

    [Fact]
    public async Task Other_member_cannot_edit_or_delete_someone_elses_task()
    {
        var s = await NewProject();
        var task = await s.Member.CreateTask(s.Project.Id, "mine");
        var update = new TaskUpdateRequest { Title = "nope" };
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Viewer.Client.PutJson($"/api/tasks/{task.Id}", update)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await s.Viewer.Client.DeleteAsync($"/api/tasks/{task.Id}")).StatusCode);
    }

    [Fact]
    public async Task Task_of_foreign_project_is_not_visible()
    {
        var s = await NewProject();
        var stranger = await factory.NewUser();
        var task = await s.Owner.CreateTask(s.Project.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.PutJson($"/api/tasks/{task.Id}",
            new TaskUpdateRequest { Title = "x" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.SetStatus(task.Id, WorkStatus.InProgress)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.DeleteAsync($"/api/tasks/{task.Id}")).StatusCode);
    }

    [Fact]
    public async Task Activity_log_records_changes_for_project_and_task()
    {
        var s = await NewProject();
        var task = await s.Owner.CreateTask(s.Project.Id, "logged");
        await s.Owner.SetStatus(task.Id, WorkStatus.InProgress);

        var project = await QueryProject(s.Viewer, s.Project.Id);
        Assert.Contains(project.RecentActivity, a => a.TaskId == task.Id && a.Action == "task.created");
        Assert.Contains(project.RecentActivity, a => a.Action == "task.status_changed" && a.Details == "Todo -> InProgress");
        Assert.Contains(project.RecentActivity, a => a.Action == "project.created");
        Assert.True(project.RecentActivity.Count >= 4);

        var stranger = await factory.NewUser();
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.GetAsync($"/api/projects/{s.Project.Id}")).StatusCode);
    }

    private static Task<HttpResponseMessage> Assign(TestUser user, TaskDto task, int? assigneeId) =>
        user.Client.PutJson($"/api/tasks/{task.Id}", new TaskUpdateRequest
        {
            Title = task.Title,
            ChangeAssignee = true,
            AssigneeId = assigneeId
        });

    private static async Task<ProjectDto> QueryProject(TestUser user, int projectId)
    {
        var resp = await user.Client.GetAsync($"/api/projects/{projectId}");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return await resp.ReadAs<ProjectDto>();
    }

    private static async Task<T> Query<T>(TestUser user, string url)
    {
        var resp = await user.Client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return await resp.ReadAs<T>();
    }
}
