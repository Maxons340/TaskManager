using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TaskManager.Api.Data;
using TaskManager.Api.Domain;
using TaskManager.Api.Dtos;
using TaskManager.Api.Services;

namespace TaskManager.Api.Controllers;

/// <summary>
/// Аутентификация: установление личности пользователя ("кто ты?").
/// Права доступа ("что тебе можно?") проверяются отдельно, в остальных контроллерах.
/// </summary>
[Route("api/auth")]
[AllowAnonymous]
[EnableRateLimiting("auth")]
public class AuthController(AppDbContext db, TokenService tokens, IOptions<JwtOptions> jwt) : ApiBase
{
    // Хэш-пустышка: при несуществующем email проверка пароля занимает столько же времени,
    // поэтому по времени ответа нельзя определить, зарегистрирован ли email.
    private static readonly string DummyHash = BCrypt.Net.BCrypt.EnhancedHashPassword("dummy-password", 11);

    /// <summary>Регистрация нового пользователя.</summary>
    [HttpPost("register")]
    [ProducesResponseType(typeof(UserDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<UserDto>> Register(RegisterRequest req, CancellationToken ct)
    {
        var email = req.Email.Trim().ToLowerInvariant();
        if (await db.Users.AnyAsync(u => u.Email == email, ct))
            return Conflicting("Email already registered", "A user with this email already exists.");

        var user = new AppUser
        {
            Email = email,
            DisplayName = req.DisplayName.Trim(),
            PasswordHash = BCrypt.Net.BCrypt.EnhancedHashPassword(req.Password, 11)
        };
        db.Users.Add(user);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) // гонка: тот же email успели зарегистрировать параллельно
        {
            return Conflicting("Email already registered", "A user with this email already exists.");
        }
        return Created("/api/auth/login", UserDto.From(user));
    }

    /// <summary>Вход по email и паролю. Возвращает пару access/refresh токенов.</summary>
    [HttpPost("login")]
    public async Task<ActionResult<TokenResponse>> Login(LoginRequest req, CancellationToken ct)
    {
        var email = req.Email.Trim().ToLowerInvariant();
        var user = await db.Users.FirstOrDefaultAsync(u => u.Email == email, ct);
        var passwordOk = BCrypt.Net.BCrypt.EnhancedVerify(req.Password, user?.PasswordHash ?? DummyHash);
        if (user is null || !passwordOk || !user.IsActive)
            return Unauthenticated("Invalid email or password.");
        return await IssueTokens(user, ct);
    }

    /// <summary>Обмен refresh-токена на новую пару токенов (старый refresh-токен аннулируется).</summary>
    [HttpPost("refresh")]
    public async Task<ActionResult<TokenResponse>> Refresh(RefreshRequest req, CancellationToken ct)
    {
        var hash = TokenService.Hash(req.RefreshToken);
        var stored = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (stored is null) return Unauthenticated("Invalid refresh token.");

        if (stored.RevokedAt is not null)
        {
            // Повторное использование уже погашенного токена — признак кражи: закрываем все сессии пользователя.
            var now = DateTime.UtcNow;
            await db.RefreshTokens
                .Where(t => t.UserId == stored.UserId && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
            return Unauthenticated("Refresh token was already used.");
        }
        if (stored.ExpiresAt <= DateTime.UtcNow) return Unauthenticated("Refresh token expired.");

        var user = await db.Users.FindAsync(new object[] { stored.UserId }, ct);
        if (user is null || !user.IsActive) return Unauthenticated("User is not active.");

        stored.RevokedAt = DateTime.UtcNow; // сохранится вместе с новым токеном
        return await IssueTokens(user, ct);
    }

    /// <summary>Выход: аннулирует переданный refresh-токен.</summary>
    [HttpPost("logout")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Logout(RefreshRequest req, CancellationToken ct)
    {
        var hash = TokenService.Hash(req.RefreshToken);
        var stored = await db.RefreshTokens.FirstOrDefaultAsync(t => t.TokenHash == hash && t.RevokedAt == null, ct);
        if (stored is not null)
        {
            stored.RevokedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        return NoContent();
    }

    private async Task<TokenResponse> IssueTokens(AppUser user, CancellationToken ct)
    {
        var (access, expires) = tokens.CreateAccessToken(user);
        var refresh = TokenService.NewRefreshToken();
        db.RefreshTokens.Add(new RefreshToken
        {
            UserId = user.Id,
            TokenHash = TokenService.Hash(refresh),
            ExpiresAt = DateTime.UtcNow.AddDays(jwt.Value.RefreshDays)
        });
        await db.SaveChangesAsync(ct);
        return new TokenResponse { AccessToken = access, RefreshToken = refresh, ExpiresAt = expires };
    }
}
