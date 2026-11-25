using Microsoft.EntityFrameworkCore;
using RoomFlow.Core;

namespace RoomFlow.Api.Features;

public static class AuthFeatures
{
    public record LoginRequest(string UserName, string Password);

    public static void MapAuth(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/auth").WithTags("Auth");
        group.MapPost("/login", async (LoginRequest request, AppDbContext db, IConfiguration cfg) =>
        {
            var user = await db.Users.SingleOrDefaultAsync(x => x.UserName == request.UserName);
            if (user is null || !Security.Verify(request.Password, user.PasswordHash))
                return Results.Unauthorized();
            return Results.Ok(new { token = Security.Token(user, cfg["Jwt:Key"] ?? "RoomFlow-development-key-change-in-production-2026"), user = new { user.Id, user.DisplayName, user.Role } });
        });
        group.MapGet("/me", async (System.Security.Claims.ClaimsPrincipal principal, AppDbContext db) =>
        {
            var id = principal.UserId();
            var user = await db.Users.Where(x => x.Id == id).Select(x => new { x.Id, x.DisplayName, x.Email, x.Role }).FirstOrDefaultAsync();
            return user is null ? Results.NotFound() : Results.Ok(user);
        }).RequireAuthorization();
        group.MapGet("/users", async (AppDbContext db) => await db.Users.Select(x => new { x.Id, x.DisplayName }).ToListAsync()).RequireAuthorization();
    }
}
