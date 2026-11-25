using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using RoomFlow.Core;

namespace RoomFlow.Api.Features;

public static class ExtraFeatures
{
    public static void MapExtras(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api").RequireAuthorization();
        g.MapGet("/notifications", async (ClaimsPrincipal user, AppDbContext db) =>
        {
            var id = user.UserId();
            return await db.Notifications.AsNoTracking().Where(x => x.UserId == id).OrderByDescending(x => x.CreatedAtUtc).Take(100).ToListAsync();
        });
        g.MapPatch("/notifications/{id:guid}/read", async (Guid id, ClaimsPrincipal user, AppDbContext db) =>
        {
            var note = await db.Notifications.FindAsync(id);
            if (note is null) return Results.NotFound();
            if (note.UserId != user.UserId()) return Results.Forbid();
            note.IsRead = true; await db.SaveChangesAsync(); return Results.Ok();
        });
        g.MapGet("/floors/{floor:int}/live", async (int floor, AppDbContext db) =>
        {
            var rooms = await db.Rooms.AsNoTracking().Where(x => x.Floor == floor && x.IsActive).ToListAsync();
            var now = DateTime.UtcNow;
            var ids = rooms.Select(x => x.Id).ToArray();
            var busy = await db.Bookings.AsNoTracking().Where(x => ids.Contains(x.RoomId) && x.StartUtc <= now && now < x.EndUtc &&
                (x.Status == BookingStates.Active || x.Status == BookingStates.CheckedIn))
                .Select(x => new { x.RoomId, x.Status, x.EndUtc }).ToListAsync();
            var closed = await db.Closures.AsNoTracking().Where(x => ids.Contains(x.RoomId) && x.StartUtc <= now && now < x.EndUtc)
                .Select(x => new { x.RoomId, x.EndUtc }).ToListAsync();
            var offered = await db.Offers.AsNoTracking().Where(x => ids.Contains(x.RoomId) && x.Status == "pending" && x.ExpiresAtUtc > now && x.StartUtc <= now && now < x.EndUtc)
                .Select(x => new { x.RoomId, x.EndUtc }).ToListAsync();
            return rooms.Select(room => new { room.Id, room.Name, room.Floor, room.X, room.Y, room.Capacity,
                status = busy.FirstOrDefault(x => x.RoomId == room.Id)?.Status ??
                    (closed.Any(x => x.RoomId == room.Id) ? "closed" : offered.Any(x => x.RoomId == room.Id) ? "offered" : "free"),
                busyUntilUtc = busy.FirstOrDefault(x => x.RoomId == room.Id)?.EndUtc ??
                    closed.FirstOrDefault(x => x.RoomId == room.Id)?.EndUtc ?? offered.FirstOrDefault(x => x.RoomId == room.Id)?.EndUtc });
        });
        g.MapGet("/analytics/utilization", async (AppDbContext db) =>
        {
            var now = DateTime.UtcNow;
            var since = now.AddDays(-30);
            var bookings = await db.Bookings.AsNoTracking().Where(x => x.StartUtc >= since && x.StartUtc <= now &&
                (x.Status == BookingStates.Active || x.Status == BookingStates.CheckedIn))
                .Select(x => new { x.RoomId, x.StartUtc, x.EndUtc }).ToListAsync();
            var data = bookings.GroupBy(x => x.RoomId).Select(x => new { roomId = x.Key, bookings = x.Count(), minutes = x.Sum(b => (b.EndUtc - b.StartUtc).TotalMinutes) }).ToList();
            return Results.Ok(data);
        }).RequireAuthorization("admin");
        g.MapGet("/analytics/popular-times", async (AppDbContext db) =>
        {
            var now = DateTime.UtcNow;
            var since = now.AddDays(-30);
            var starts = await db.Bookings.AsNoTracking().Where(x => x.StartUtc >= since && x.StartUtc <= now &&
                (x.Status == BookingStates.Active || x.Status == BookingStates.CheckedIn))
                .Select(x => x.StartUtc).ToListAsync();
            return starts.GroupBy(x => x.Hour).OrderBy(x => x.Key).Select(x => new { hour = x.Key, count = x.Count() });
        }).RequireAuthorization("admin");
        g.MapGet("/analytics/cache", (CacheService cache) => cache.Metrics()).RequireAuthorization("admin");
    }
}
