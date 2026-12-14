using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using TaskManager.Api.Data;
using TaskManager.Api.Domain;
using TaskManager.Api.Services;

var builder = WebApplication.CreateBuilder(args);

// ---------- Конфигурация JWT ----------
// Всё, что зависит от конфигурации, читается лениво (через IConfiguration из DI),
// чтобы тесты (WebApplicationFactory) могли подменять настройки.
var devKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)); // только для Development, меняется при каждом запуске

builder.Services.AddOptions<JwtOptions>().Configure<IConfiguration, IHostEnvironment>((o, cfg, env) =>
{
    cfg.GetSection("Jwt").Bind(o);
    if (string.IsNullOrWhiteSpace(o.Key))
    {
        if (!env.IsDevelopment())
            throw new InvalidOperationException("Jwt:Key is not configured. Use user-secrets or an environment variable (Jwt__Key).");
        o.Key = devKey;
    }
    if (o.Key.Length < 32)
        throw new InvalidOperationException("Jwt:Key must be at least 32 characters long.");
});

// ---------- База данных ----------
builder.Services.AddDbContext<AppDbContext>((sp, o) =>
    o.UseSqlite(sp.GetRequiredService<IConfiguration>().GetConnectionString("Default") ?? "Data Source=taskmanager.db"));

// ---------- Сервисы приложения ----------
builder.Services.AddSingleton<TokenService>();
builder.Services.AddScoped<ProjectAccess>();
builder.Services.AddScoped<ActivityService>();

// ---------- Аутентификация (JWT Bearer) и авторизация ----------
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer();
builder.Services.AddOptions<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme)
    .Configure<Microsoft.Extensions.Options.IOptions<JwtOptions>>((o, jwt) =>
    {
        var j = jwt.Value;
        o.MapInboundClaims = false; // оставляем короткие имена claim-ов: "sub", "role"
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = j.Issuer,
            ValidateAudience = true,
            ValidAudience = j.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(j.Key)),
            ValidAlgorithms = new[] { SecurityAlgorithms.HmacSha256 },
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromSeconds(30),
            NameClaimType = "sub",
            RoleClaimType = "role"
        };
    });
builder.Services.AddAuthorization();

// ---------- Ограничение частоты запросов (защита от перебора паролей) ----------
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy("auth", ctx =>
    {
        var limit = ctx.RequestServices.GetRequiredService<IConfiguration>().GetValue("RateLimit:AuthPerMinute", 20);
        return RateLimitPartition.GetFixedWindowLimiter(
            ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    });
});

// ---------- MVC, JSON, Swagger ----------
builder.Services.AddControllers()
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    c.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "Task Manager API",
        Version = "v1",
        Description = "Система управления задачами: проекты, участники, задачи и журнал активности."
    });
    c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
    {
        Type = SecuritySchemeType.Http,
        Scheme = "bearer",
        BearerFormat = "JWT",
        In = ParameterLocation.Header,
        Description = "Вставьте access-токен, полученный из /api/auth/login (без слова Bearer)."
    });
    c.AddSecurityRequirement(new OpenApiSecurityRequirement
    {
        [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = "Bearer" } }] = Array.Empty<string>()
    });
    var xml = Path.Combine(AppContext.BaseDirectory, "TaskManager.Api.xml");
    if (File.Exists(xml)) c.IncludeXmlComments(xml);
});

var app = builder.Build();

// ---------- Инициализация БД и начальный администратор ----------
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.EnsureCreated();

    // Администратор создаётся только если заданы Seed:AdminEmail и Seed:AdminPassword (user-secrets / env).
    var adminEmail = app.Configuration["Seed:AdminEmail"]?.Trim().ToLowerInvariant();
    var adminPassword = app.Configuration["Seed:AdminPassword"];
    if (!string.IsNullOrWhiteSpace(adminEmail) && !string.IsNullOrWhiteSpace(adminPassword)
        && !db.Users.Any(u => u.Email == adminEmail))
    {
        db.Users.Add(new AppUser
        {
            Email = adminEmail,
            DisplayName = "Administrator",
            PasswordHash = BCrypt.Net.BCrypt.EnhancedHashPassword(adminPassword, 11),
            Role = Roles.Admin
        });
        db.SaveChanges();
    }
}

// ---------- Конвейер запросов ----------
app.UseExceptionHandler(errorApp => errorApp.Run(async ctx =>
{
    ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
    await ctx.Response.WriteAsJsonAsync(new ProblemDetails
    {
        Status = StatusCodes.Status500InternalServerError,
        Title = "Internal server error"
    });
}));

if (!app.Environment.IsDevelopment()) app.UseHsts();

app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["X-Content-Type-Options"] = "nosniff";
    h["X-Frame-Options"] = "DENY";
    h["Referrer-Policy"] = "no-referrer";
    h["Cache-Control"] = "no-store";
    if (!ctx.Request.Path.StartsWithSegments("/swagger"))
        h["Content-Security-Policy"] = "default-src 'none'; frame-ancestors 'none'";
    await next();
});

if (app.Environment.IsDevelopment() || app.Configuration.GetValue("Swagger:Enabled", false))
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseHttpsRedirection();
app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();

app.Run();

/// <summary>Нужен, чтобы интеграционные тесты могли подключиться через WebApplicationFactory&lt;Program&gt;.</summary>
public partial class Program { }
