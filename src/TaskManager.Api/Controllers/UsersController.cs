using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using TaskManager.Api.Data;
using TaskManager.Api.Domain;
using TaskManager.Api.Dtos;

namespace TaskManager.Api.Controllers;

public class SetActiveRequest
{
    public bool IsActive { get; set; }
}

[Route("api/users")]
public class UsersController(AppDbContext db) : ApiBase
{
    /// <summary>Профиль текущего пользователя.</summary>
    [HttpGet("me")]
    public async Task<ActionResult<UserDto>> Me(CancellationToken ct)
    {
        var user = await db.Users.FindAsync(new object[] { CurrentUserId }, ct);
        if (user is null) return Unauthenticated("User no longer exists.");
        return UserDto.From(user);
    }

    /// <summary>Сменить пароль. Все refresh-токены пользователя аннулируются.</summary>
    [HttpPost("me/password")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> ChangePassword(ChangePasswordRequest req, CancellationToken ct)
    {
        var user = await db.Users.FindAsync(new object[] { CurrentUserId }, ct);
        if (user is null) return Unauthenticated("User no longer exists.");
        if (!BCrypt.Net.BCrypt.EnhancedVerify(req.CurrentPassword, user.PasswordHash))
            return BadInput("Current password is incorrect.");

        user.PasswordHash = BCrypt.Net.BCrypt.EnhancedHashPassword(req.NewPassword, 11);
        var now = DateTime.UtcNow;
        await db.RefreshTokens
            .Where(t => t.UserId == user.Id && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
        await db.SaveChangesAsync(ct);
        return NoContent();
    }

    /// <summary>Заблокировать или разблокировать пользователя (только администратор).</summary>
    [HttpPut("{id:int}/active")]
    [Authorize(Roles = Roles.Admin)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> SetActive(int id, SetActiveRequest req, CancellationToken ct)
    {
        if (id == CurrentUserId) return BadInput("You cannot change your own active status.");
        var user = await db.Users.FindAsync(new object[] { id }, ct);
        if (user is null) return Missing("User not found.");

        user.IsActive = req.IsActive;
        if (!req.IsActive)
        {
            var now = DateTime.UtcNow;
            await db.RefreshTokens
                .Where(t => t.UserId == id && t.RevokedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), ct);
        }
        await db.SaveChangesAsync(ct);
        return NoContent();
    }
}
