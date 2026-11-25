using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using RoomFlow.Core;

namespace RoomFlow.Api.Features;

public record SuggestRequest(DateTime FromUtc, DateTime ToUtc, int DurationMinutes, int Capacity, string[] Equipment, Guid[] ParticipantIds);
public record Suggestion(Guid RoomId, string RoomName, DateTime StartUtc, DateTime EndUtc, int Score, string[] Reasons);

public static class SchedulingFeatures
{
    public static void MapScheduling(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/scheduling").RequireAuthorization().WithTags("Scheduling");
        g.MapPost("/suggestions", async (SuggestRequest r, ClaimsPrincipal user, AppDbContext db) =>
        {
            if (r.FromUtc.Kind != DateTimeKind.Utc || r.ToUtc.Kind != DateTimeKind.Utc ||
                r.FromUtc < DateTime.UtcNow.AddMinutes(-5) || r.ToUtc > DateTime.UtcNow.AddDays(14) ||
                r.ToUtc <= r.FromUtc || r.DurationMinutes is < 15 or > 480 || r.Capacity is < 1 or > 100)
                return Results.BadRequest(new { error = "Укажите окно до 14 дней и длительность 15–480 минут" });
            var rooms = await db.Rooms.AsNoTracking().Where(x => x.IsActive && x.Capacity >= r.Capacity).ToListAsync();
            rooms = rooms.Where(x => r.Equipment.All(x.Equipment.Contains)).ToList();
            var participantIds = r.ParticipantIds.Append(user.UserId()).Distinct().ToArray();
            var suggestions = new List<Suggestion>();
            var cursor = new DateTime((r.FromUtc.Ticks + TimeSpan.FromMinutes(30).Ticks - 1) / TimeSpan.FromMinutes(30).Ticks * TimeSpan.FromMinutes(30).Ticks, DateTimeKind.Utc);
            for (; cursor.AddMinutes(r.DurationMinutes) <= r.ToUtc && suggestions.Count < 100; cursor = cursor.AddMinutes(30))
            {
                var end = cursor.AddMinutes(r.DurationMinutes);
                if (!await DomainOps.ParticipantsFree(db, participantIds, cursor, end)) continue;
                foreach (var room in rooms)
                {
                    if (!await DomainOps.Free(db, room.Id, cursor, end)) continue;
                    var score = 100 - Math.Min(30, room.Capacity - r.Capacity) - (int)Math.Min(30, (cursor - r.FromUtc).TotalHours);
                    var reasons = new List<string> { "Участники свободны", "Оборудование подходит" };
                    if (room.Capacity == r.Capacity) reasons.Add("Точная вместимость");
                    suggestions.Add(new Suggestion(room.Id, room.Name, cursor, end, score, [.. reasons]));
                }
            }
            return Results.Ok(suggestions.OrderByDescending(x => x.Score).ThenBy(x => x.StartUtc).Take(8));
        });
    }
}
