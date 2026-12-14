using System.IdentityModel.Tokens.Jwt;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaskManager.Api.Data;
using TaskManager.Api.Domain;
using TaskManager.Api.Services;

namespace TaskManager.Tests.Unit;

public class TaskWorkflowTests
{
    [Theory]
    [InlineData(WorkStatus.Todo, WorkStatus.InProgress)]
    [InlineData(WorkStatus.InProgress, WorkStatus.Todo)]
    [InlineData(WorkStatus.InProgress, WorkStatus.Review)]
    [InlineData(WorkStatus.Review, WorkStatus.InProgress)]
    [InlineData(WorkStatus.Review, WorkStatus.Done)]
    [InlineData(WorkStatus.Done, WorkStatus.InProgress)]
    public void Allowed_transitions(WorkStatus from, WorkStatus to) =>
        Assert.True(TaskWorkflow.CanTransition(from, to));

    [Theory]
    [InlineData(WorkStatus.Todo, WorkStatus.Review)]
    [InlineData(WorkStatus.Todo, WorkStatus.Done)]
    [InlineData(WorkStatus.InProgress, WorkStatus.Done)]
    [InlineData(WorkStatus.Review, WorkStatus.Todo)]
    [InlineData(WorkStatus.Done, WorkStatus.Todo)]
    [InlineData(WorkStatus.Done, WorkStatus.Review)]
    public void Forbidden_transitions(WorkStatus from, WorkStatus to) =>
        Assert.False(TaskWorkflow.CanTransition(from, to));

    [Theory]
    [InlineData(WorkStatus.Todo)]
    [InlineData(WorkStatus.InProgress)]
    [InlineData(WorkStatus.Review)]
    [InlineData(WorkStatus.Done)]
    public void Same_status_is_not_a_transition(WorkStatus status) =>
        Assert.False(TaskWorkflow.CanTransition(status, status));
}

public class TokenServiceTests
{
    private static TokenService Create() => new(Options.Create(new JwtOptions
    {
        Key = "unit-test-signing-key-unit-test-signing-key-123456"
    }));

    [Fact]
    public void Access_token_contains_expected_claims()
    {
        var user = new AppUser { Id = 42, Email = "a@b.c", Role = Roles.Admin };
        var (token, expires) = Create().CreateAccessToken(user);

        var parsed = new JwtSecurityTokenHandler().ReadJwtToken(token);
        Assert.Equal("42", parsed.Subject);
        Assert.Equal("Admin", parsed.Claims.First(c => c.Type == "role").Value);
        Assert.Equal("TaskManager", parsed.Issuer);
        Assert.True(expires > DateTime.UtcNow);
    }

    [Fact]
    public void Refresh_tokens_are_unique_and_long()
    {
        var a = TokenService.NewRefreshToken();
        var b = TokenService.NewRefreshToken();
        Assert.NotEqual(a, b);
        Assert.True(a.Length >= 64);
    }

    [Fact]
    public void Hash_is_deterministic_and_does_not_reveal_token()
    {
        var h1 = TokenService.Hash("secret");
        var h2 = TokenService.Hash("secret");
        Assert.Equal(h1, h2);
        Assert.NotEqual("secret", h1);
        Assert.Equal(64, h1.Length); // SHA-256 в hex
        Assert.NotEqual(h1, TokenService.Hash("secret2"));
    }
}

public class ProjectAccessTests : IDisposable
{
    private readonly SqliteConnection _conn = new("Data Source=:memory:");
    private readonly AppDbContext _db;

    public ProjectAccessTests()
    {
        _conn.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_conn).Options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
    }

    [Fact]
    public async Task Returns_role_for_member_and_null_for_stranger()
    {
        var owner = new AppUser { Email = "o@t.l", DisplayName = "Owner" };
        var stranger = new AppUser { Email = "s@t.l", DisplayName = "Stranger" };
        _db.Users.AddRange(owner, stranger);
        await _db.SaveChangesAsync();

        var project = new Project { Name = "P", OwnerId = owner.Id };
        project.Members.Add(new ProjectMember { UserId = owner.Id, Role = ProjectRole.Owner });
        _db.Projects.Add(project);
        await _db.SaveChangesAsync();

        var access = new ProjectAccess(_db);
        Assert.Equal(ProjectRole.Owner, await access.GetRoleAsync(project.Id, owner.Id));
        Assert.Null(await access.GetRoleAsync(project.Id, stranger.Id));
        Assert.Null(await access.GetRoleAsync(9999, owner.Id));
    }

    [Fact]
    public void Role_ordering_reflects_privileges()
    {
        Assert.True(ProjectRole.Owner > ProjectRole.Manager);
        Assert.True(ProjectRole.Manager > ProjectRole.Member);
        Assert.True(ProjectRole.Member > ProjectRole.Viewer);
    }
}

public class ActivityServiceTests : IDisposable
{
    private readonly SqliteConnection _conn = new("Data Source=:memory:");
    private readonly AppDbContext _db;

    public ActivityServiceTests()
    {
        _conn.Open();
        _db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_conn).Options);
        _db.Database.EnsureCreated();
    }

    public void Dispose()
    {
        _db.Dispose();
        _conn.Dispose();
    }

    [Fact]
    public async Task Log_truncates_long_details_and_keeps_short_ones()
    {
        var user = new AppUser { Email = "a@t.l", DisplayName = "A" };
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        var project = new Project { Name = "P", OwnerId = user.Id };
        project.Members.Add(new ProjectMember { UserId = user.Id, Role = ProjectRole.Owner });
        _db.Projects.Add(project);
        await _db.SaveChangesAsync();

        var activity = new ActivityService(_db);
        activity.Log(project.Id, null, user.Id, "note", new string('x', 1200));
        activity.Log(project.Id, 5, user.Id, "short", "ok");
        await _db.SaveChangesAsync();

        var rows = await _db.ActivityLogs.OrderBy(a => a.Id).ToListAsync();
        Assert.Equal(1000, rows[0].Details!.Length);
        Assert.Equal("ok", rows[1].Details);
        Assert.Equal(5, rows[1].TaskId);
    }
}
