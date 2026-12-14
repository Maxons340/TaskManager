using System.Net;
using TaskManager.Api.Domain;
using TaskManager.Api.Dtos;
using TaskManager.Tests.Support;

namespace TaskManager.Tests.Integration;

public class ProjectTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Creator_becomes_owner_and_sees_project_in_list()
    {
        var owner = await factory.NewUser();
        var project = await owner.CreateProject("Alpha");
        Assert.Equal(ProjectRole.Owner, project.MyRole);

        var list = await (await owner.Client.GetAsync("/api/projects")).ReadAs<List<ProjectDto>>();
        Assert.Contains(list, p => p.Id == project.Id);
    }

    [Fact]
    public async Task Non_member_gets_404_for_project_and_its_tasks()
    {
        var owner = await factory.NewUser();
        var stranger = await factory.NewUser();
        var project = await owner.CreateProject();

        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.GetAsync($"/api/projects/{project.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.GetAsync($"/api/projects/{project.Id}/tasks")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Client.PostJson($"/api/projects/{project.Id}/tasks",
            new TaskCreateRequest { Title = "x" })).StatusCode);
    }

    [Fact]
    public async Task Create_project_with_empty_name_returns_400()
    {
        var owner = await factory.NewUser();
        var resp = await owner.Client.PostJson("/api/projects", new ProjectRequest { Name = "   " });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Owner_can_add_member_and_member_sees_project()
    {
        var owner = await factory.NewUser();
        var member = await factory.NewUser();
        var project = await owner.CreateProject();
        await owner.AddMember(project.Id, member, ProjectRole.Member);

        var resp = await member.Client.GetAsync($"/api/projects/{project.Id}");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var dto = await resp.ReadAs<ProjectDto>();
        Assert.Equal(ProjectRole.Member, dto.MyRole);
        Assert.Contains(dto.Members, m => m.UserId == member.Id && m.Role == ProjectRole.Member);
        Assert.Contains(dto.Members, m => m.UserId == owner.Id && m.Role == ProjectRole.Owner);
    }

    [Fact]
    public async Task Only_owner_can_manage_members()
    {
        var owner = await factory.NewUser();
        var manager = await factory.NewUser();
        var other = await factory.NewUser();
        var project = await owner.CreateProject();
        await owner.AddMember(project.Id, manager, ProjectRole.Manager);

        var resp = await manager.Client.PostJson($"/api/projects/{project.Id}/members",
            new AddMemberRequest { UserId = other.Id, Role = ProjectRole.Member });
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public async Task Cannot_assign_owner_role_or_add_same_user_twice()
    {
        var owner = await factory.NewUser();
        var user = await factory.NewUser();
        var project = await owner.CreateProject();

        var asOwner = await owner.Client.PostJson($"/api/projects/{project.Id}/members",
            new AddMemberRequest { UserId = user.Id, Role = ProjectRole.Owner });
        Assert.Equal(HttpStatusCode.BadRequest, asOwner.StatusCode);

        await owner.AddMember(project.Id, user, ProjectRole.Viewer);
        var twice = await owner.Client.PostJson($"/api/projects/{project.Id}/members",
            new AddMemberRequest { UserId = user.Id, Role = ProjectRole.Viewer });
        Assert.Equal(HttpStatusCode.Conflict, twice.StatusCode);
    }

    [Fact]
    public async Task Adding_nonexistent_user_returns_400()
    {
        var owner = await factory.NewUser();
        var project = await owner.CreateProject();
        var resp = await owner.Client.PostJson($"/api/projects/{project.Id}/members",
            new AddMemberRequest { UserId = 987654, Role = ProjectRole.Member });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Owner_can_change_role_but_not_owners_own_role()
    {
        var owner = await factory.NewUser();
        var user = await factory.NewUser();
        var project = await owner.CreateProject();
        await owner.AddMember(project.Id, user, ProjectRole.Member);

        var ok = await owner.Client.PutJson($"/api/projects/{project.Id}/members/{user.Id}",
            new ChangeRoleRequest { Role = ProjectRole.Manager });
        Assert.Equal(ProjectRole.Manager, (await ok.ReadAs<MemberDto>()).Role);

        var self = await owner.Client.PutJson($"/api/projects/{project.Id}/members/{owner.Id}",
            new ChangeRoleRequest { Role = ProjectRole.Viewer });
        Assert.Equal(HttpStatusCode.BadRequest, self.StatusCode);

        var asOwner = await owner.Client.PutJson($"/api/projects/{project.Id}/members/{user.Id}",
            new ChangeRoleRequest { Role = ProjectRole.Owner });
        Assert.Equal(HttpStatusCode.BadRequest, asOwner.StatusCode);

        var missing = await owner.Client.PutJson($"/api/projects/{project.Id}/members/999999",
            new ChangeRoleRequest { Role = ProjectRole.Viewer });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var byMember = await user.Client.PutJson($"/api/projects/{project.Id}/members/{owner.Id}",
            new ChangeRoleRequest { Role = ProjectRole.Viewer });
        Assert.Equal(HttpStatusCode.Forbidden, byMember.StatusCode);
    }

    [Fact]
    public async Task Member_can_leave_but_cannot_remove_others_and_owner_cannot_be_removed()
    {
        var owner = await factory.NewUser();
        var a = await factory.NewUser();
        var b = await factory.NewUser();
        var project = await owner.CreateProject();
        await owner.AddMember(project.Id, a, ProjectRole.Member);
        await owner.AddMember(project.Id, b, ProjectRole.Member);

        Assert.Equal(HttpStatusCode.Forbidden, (await a.Client.DeleteAsync($"/api/projects/{project.Id}/members/{b.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.Client.DeleteAsync($"/api/projects/{project.Id}/members/{owner.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.Client.DeleteAsync($"/api/projects/{project.Id}/members/{a.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.Client.GetAsync($"/api/projects/{project.Id}")).StatusCode);
    }

    [Fact]
    public async Task Removing_member_unassigns_their_tasks()
    {
        var owner = await factory.NewUser();
        var member = await factory.NewUser();
        var project = await owner.CreateProject();
        await owner.AddMember(project.Id, member, ProjectRole.Member);
        var task = await owner.CreateTask(project.Id, assigneeId: member.Id);
        Assert.Equal(member.Id, task.AssigneeId);

        await owner.Client.DeleteAsync($"/api/projects/{project.Id}/members/{member.Id}");

        var list = await (await owner.Client.GetAsync($"/api/projects/{project.Id}/tasks")).ReadAs<PagedResult<TaskDto>>();
        Assert.Null(Assert.Single(list.Items, t => t.Id == task.Id).AssigneeId);
    }

    [Fact]
    public async Task Manager_can_edit_project_but_member_cannot()
    {
        var owner = await factory.NewUser();
        var manager = await factory.NewUser();
        var member = await factory.NewUser();
        var project = await owner.CreateProject("Old");
        await owner.AddMember(project.Id, manager, ProjectRole.Manager);
        await owner.AddMember(project.Id, member, ProjectRole.Member);

        var byManager = await manager.Client.PutJson($"/api/projects/{project.Id}", new ProjectRequest { Name = "New" });
        Assert.Equal("New", (await byManager.ReadAs<ProjectDto>()).Name);

        var byMember = await member.Client.PutJson($"/api/projects/{project.Id}", new ProjectRequest { Name = "Hacked" });
        Assert.Equal(HttpStatusCode.Forbidden, byMember.StatusCode);
    }

    [Fact]
    public async Task Only_owner_can_delete_project_and_tasks_are_deleted_with_it()
    {
        var owner = await factory.NewUser();
        var manager = await factory.NewUser();
        var project = await owner.CreateProject();
        await owner.AddMember(project.Id, manager, ProjectRole.Manager);
        var parent = await owner.CreateTask(project.Id, "parent");
        await owner.CreateTask(project.Id, "child", parentId: parent.Id);

        Assert.Equal(HttpStatusCode.Forbidden, (await manager.Client.DeleteAsync($"/api/projects/{project.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.Client.DeleteAsync($"/api/projects/{project.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.Client.GetAsync($"/api/projects/{project.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.Client.PutJson($"/api/tasks/{parent.Id}/status",
            new StatusChangeRequest { Status = WorkStatus.InProgress })).StatusCode);
    }
}
