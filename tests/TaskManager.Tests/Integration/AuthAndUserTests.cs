using System.Net;
using TaskManager.Api.Domain;
using TaskManager.Api.Dtos;
using TaskManager.Tests.Support;

namespace TaskManager.Tests.Integration;

public class AuthAndUserTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    [Fact]
    public async Task Register_login_and_me_work()
    {
        var user = await factory.NewUser();
        var resp = await user.Client.GetAsync("/api/users/me");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var me = await resp.ReadAs<UserDto>();
        Assert.Equal(user.Email, me.Email);
        Assert.Equal(Roles.User, me.Role);
    }

    [Fact]
    public async Task Register_duplicate_email_returns_409()
    {
        var user = await factory.NewUser();
        var resp = await factory.CreateClient().PostJson("/api/auth/register",
            new RegisterRequest { Email = user.Email.ToUpperInvariant(), DisplayName = "Dup", Password = TestHelpers.DefaultPassword });
        Assert.Equal(HttpStatusCode.Conflict, resp.StatusCode);
    }

    [Theory]
    [InlineData("not-an-email", "Passw0rd!123")]
    [InlineData("valid@test.local", "short")]
    public async Task Register_with_invalid_data_returns_400(string email, string password)
    {
        var resp = await factory.CreateClient().PostJson("/api/auth/register",
            new RegisterRequest { Email = email, DisplayName = "Name", Password = password });
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
    }

    [Fact]
    public async Task Login_with_wrong_password_or_unknown_user_returns_401()
    {
        var user = await factory.NewUser();
        var c = factory.CreateClient();
        var wrong = await c.PostJson("/api/auth/login", new LoginRequest { Email = user.Email, Password = "WrongPassword1" });
        var unknown = await c.PostJson("/api/auth/login", new LoginRequest { Email = "nobody@test.local", Password = "WrongPassword1" });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
    }

    [Fact]
    public async Task Protected_endpoint_without_token_returns_401()
    {
        var resp = await factory.CreateClient().GetAsync("/api/projects");
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
    }

    [Fact]
    public async Task Garbage_token_returns_401()
    {
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Authorization = new("Bearer", "not.a.jwt");
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/projects")).StatusCode);
    }

    [Fact]
    public async Task Refresh_rotates_token_and_old_one_stops_working()
    {
        var user = await factory.NewUser();
        var c = factory.CreateClient();

        var first = await c.PostJson("/api/auth/refresh", new RefreshRequest { RefreshToken = user.Tokens.RefreshToken });
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var renewed = await first.ReadAs<TokenResponse>();
        Assert.NotEqual(user.Tokens.RefreshToken, renewed.RefreshToken);

        // повторное использование старого токена отклоняется...
        var reuse = await c.PostJson("/api/auth/refresh", new RefreshRequest { RefreshToken = user.Tokens.RefreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, reuse.StatusCode);

        // ...и аннулирует всю цепочку (защита от кражи токена)
        var afterReuse = await c.PostJson("/api/auth/refresh", new RefreshRequest { RefreshToken = renewed.RefreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, afterReuse.StatusCode);
    }

    [Fact]
    public async Task Logout_revokes_refresh_token()
    {
        var user = await factory.NewUser();
        var c = factory.CreateClient();
        var logout = await c.PostJson("/api/auth/logout", new RefreshRequest { RefreshToken = user.Tokens.RefreshToken });
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        var refresh = await c.PostJson("/api/auth/refresh", new RefreshRequest { RefreshToken = user.Tokens.RefreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);
    }

    [Fact]
    public async Task Change_password_requires_current_password_and_revokes_sessions()
    {
        var user = await factory.NewUser();

        var bad = await user.Client.PostJson("/api/users/me/password",
            new ChangePasswordRequest { CurrentPassword = "Wrong-Password1", NewPassword = "NewPassw0rd!456" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var ok = await user.Client.PostJson("/api/users/me/password",
            new ChangePasswordRequest { CurrentPassword = user.Password, NewPassword = "NewPassw0rd!456" });
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);

        var oldRefresh = await factory.CreateClient().PostJson("/api/auth/refresh",
            new RefreshRequest { RefreshToken = user.Tokens.RefreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, oldRefresh.StatusCode);

        var relogin = await factory.CreateClient().PostJson("/api/auth/login",
            new LoginRequest { Email = user.Email, Password = "NewPassw0rd!456" });
        Assert.Equal(HttpStatusCode.OK, relogin.StatusCode);
    }

    [Fact]
    public async Task Unknown_refresh_token_and_logout_of_unknown_token()
    {
        var c = factory.CreateClient();
        var refresh = await c.PostJson("/api/auth/refresh", new RefreshRequest { RefreshToken = "not-a-real-token" });
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);

        var logout = await c.PostJson("/api/auth/logout", new RefreshRequest { RefreshToken = "not-a-real-token" });
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
    }

    [Fact]
    public async Task Admin_can_deactivate_user_who_then_cannot_login()
    {
        var user = await factory.NewUser();
        var admin = await factory.Login(ApiFactory.AdminEmail, ApiFactory.AdminPassword);

        var resp = await admin.Client.PutJson($"/api/users/{user.Id}/active", new SetActiveBody(false));
        Assert.Equal(HttpStatusCode.NoContent, resp.StatusCode);

        var login = await factory.CreateClient().PostJson("/api/auth/login",
            new LoginRequest { Email = user.Email, Password = user.Password });
        Assert.Equal(HttpStatusCode.Unauthorized, login.StatusCode);

        var refresh = await factory.CreateClient().PostJson("/api/auth/refresh",
            new RefreshRequest { RefreshToken = user.Tokens.RefreshToken });
        Assert.Equal(HttpStatusCode.Unauthorized, refresh.StatusCode);

        var back = await admin.Client.PutJson($"/api/users/{user.Id}/active", new SetActiveBody(true));
        Assert.Equal(HttpStatusCode.NoContent, back.StatusCode);
        var again = await factory.CreateClient().PostJson("/api/auth/login",
            new LoginRequest { Email = user.Email, Password = user.Password });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }

    [Fact]
    public async Task Admin_cannot_change_own_status_or_missing_user()
    {
        var admin = await factory.Login(ApiFactory.AdminEmail, ApiFactory.AdminPassword);
        var self = await admin.Client.PutJson($"/api/users/{admin.Id}/active", new SetActiveBody(false));
        Assert.Equal(HttpStatusCode.BadRequest, self.StatusCode);

        var missing = await admin.Client.PutJson("/api/users/999999/active", new SetActiveBody(false));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Regular_user_cannot_deactivate_users()
    {
        var a = await factory.NewUser();
        var b = await factory.NewUser();
        var resp = await a.Client.PutJson($"/api/users/{b.Id}/active", new SetActiveBody(false));
        Assert.Equal(HttpStatusCode.Forbidden, resp.StatusCode);
    }

    [Fact]
    public async Task Swagger_document_is_available_in_development()
    {
        var resp = await factory.CreateClient().GetAsync("/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Contains("Task Manager API", await resp.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Responses_contain_security_headers()
    {
        var resp = await factory.CreateClient().GetAsync("/api/projects");
        Assert.Equal("nosniff", resp.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", resp.Headers.GetValues("X-Frame-Options").Single());
    }

    private record SetActiveBody(bool IsActive);
}
