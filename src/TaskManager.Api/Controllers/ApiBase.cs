using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace TaskManager.Api.Controllers;

/// <summary>Базовый контроллер: по умолчанию все эндпоинты требуют аутентификации.</summary>
[ApiController]
[Authorize]
public abstract class ApiBase : ControllerBase
{
    /// <summary>Id текущего пользователя из claim "sub" (маппинг claim-ов отключён в Program.cs).</summary>
    protected int CurrentUserId => int.Parse(User.FindFirstValue("sub")!);

    protected ObjectResult Unauthenticated(string detail) =>
        Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Unauthorized", detail: detail);

    protected ObjectResult Forbidden(string detail) =>
        Problem(statusCode: StatusCodes.Status403Forbidden, title: "Forbidden", detail: detail);

    protected ObjectResult Missing(string detail) =>
        Problem(statusCode: StatusCodes.Status404NotFound, title: "Not found", detail: detail);

    protected ObjectResult Conflicting(string title, string detail) =>
        Problem(statusCode: StatusCodes.Status409Conflict, title: title, detail: detail);

    protected ObjectResult BadInput(string detail) =>
        Problem(statusCode: StatusCodes.Status400BadRequest, title: "Invalid request", detail: detail);

    protected static DateTime? ToUtc(DateTime? value)
    {
        if (value is not { } v) return null;
        return v.Kind == DateTimeKind.Unspecified
            ? DateTime.SpecifyKind(v, DateTimeKind.Utc)
            : v.ToUniversalTime();
    }
}
