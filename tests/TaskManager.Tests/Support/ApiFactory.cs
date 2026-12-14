using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using TaskManager.Api.Domain;
using TaskManager.Api.Dtos;

namespace TaskManager.Tests.Support;

/// <summary>Поднимает приложение в памяти с отдельной временной базой SQLite для каждого набора тестов.</summary>
public class ApiFactory : WebApplicationFactory<Program>
{
    public const string AdminEmail = "admin@test.local";
    public const string AdminPassword = "Admin#Passw0rd1";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"taskmanager-test-{Guid.NewGuid():N}.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = $"Data Source={_dbPath}",
            ["Jwt:Key"] = "test-only-signing-key-test-only-signing-key-1234567890",
            ["Seed:AdminEmail"] = AdminEmail,
            ["Seed:AdminPassword"] = AdminPassword,
            ["RateLimit:AuthPerMinute"] = "100000"
        }));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        SqliteConnection.ClearAllPools();
        try { File.Delete(_dbPath); } catch (IOException) { /* временный файл, не критично */ }
    }
}

/// <summary>Авторизованный тестовый пользователь.</summary>
public sealed record TestUser(HttpClient Client, int Id, string Email, string Password, TokenResponse Tokens);

public static class TestHelpers
{
    public const string DefaultPassword = "Passw0rd!123";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    public static Task<HttpResponseMessage> PostJson<T>(this HttpClient c, string url, T body) => c.PostAsJsonAsync(url, body, Json);
    public static Task<HttpResponseMessage> PutJson<T>(this HttpClient c, string url, T body) => c.PutAsJsonAsync(url, body, Json);

    public static async Task<T> ReadAs<T>(this HttpResponseMessage r)
    {
        var value = await r.Content.ReadFromJsonAsync<T>(Json);
        return value ?? throw new InvalidOperationException("Empty response body.");
    }

    /// <summary>Регистрирует нового пользователя со случайным email, входит и возвращает клиента с токеном.</summary>
    public static async Task<TestUser> NewUser(this ApiFactory factory)
    {
        var email = $"{Guid.NewGuid():N}@test.local";
        var client = factory.CreateClient();
        var reg = await client.PostJson("/api/auth/register",
            new RegisterRequest { Email = email, DisplayName = "Test User", Password = DefaultPassword });
        reg.EnsureSuccessStatusCode();
        var user = await reg.ReadAs<UserDto>();
        return await Login(factory, email, DefaultPassword, user.Id);
    }

    public static async Task<TestUser> Login(this ApiFactory factory, string email, string password, int id = 0)
    {
        var client = factory.CreateClient();
        var resp = await client.PostJson("/api/auth/login", new LoginRequest { Email = email, Password = password });
        resp.EnsureSuccessStatusCode();
        var tokens = await resp.ReadAs<TokenResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens.AccessToken);
        if (id == 0) id = (await (await client.GetAsync("/api/users/me")).ReadAs<UserDto>()).Id;
        return new TestUser(client, id, email, password, tokens);
    }

    public static async Task<ProjectDto> CreateProject(this TestUser owner, string name = "Project")
    {
        var resp = await owner.Client.PostJson("/api/projects", new ProjectRequest { Name = name });
        resp.EnsureSuccessStatusCode();
        return await resp.ReadAs<ProjectDto>();
    }

    public static async Task AddMember(this TestUser owner, int projectId, TestUser user, ProjectRole role)
    {
        var resp = await owner.Client.PostJson($"/api/projects/{projectId}/members",
            new AddMemberRequest { UserId = user.Id, Role = role });
        resp.EnsureSuccessStatusCode();
    }

    public static async Task<TaskDto> CreateTask(this TestUser user, int projectId, string title = "Task",
        int? assigneeId = null, int? parentId = null)
    {
        var resp = await user.Client.PostJson($"/api/projects/{projectId}/tasks",
            new TaskCreateRequest { Title = title, AssigneeId = assigneeId, ParentTaskId = parentId });
        resp.EnsureSuccessStatusCode();
        return await resp.ReadAs<TaskDto>();
    }

    public static Task<HttpResponseMessage> SetStatus(this TestUser user, int taskId, WorkStatus status) =>
        user.Client.PutJson($"/api/tasks/{taskId}/status", new StatusChangeRequest { Status = status });
}
