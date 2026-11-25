using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using RoomFlow.Core;

namespace RoomFlow.Api.Features;

public record WaitRequest(Guid? RoomId, DateTime StartUtc, DateTime EndUtc, int Capacity, string[] Equipment, string Title, Dictionary<string, JsonElement>? CustomValues);

public static class WaitlistFeatures
{
    public static void MapWaitlist(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/waitlist").RequireAuthorization().WithTags("Waitlist");
        g.MapPost("/", async (WaitRequest r, ClaimsPrincipal user, AppDbContext db) =>
        {
            if (!DomainOps.ValidRange(r.StartUtc, r.EndUtc) || r.Capacity < 1 || string.IsNullOrWhiteSpace(r.Title)) return Results.BadRequest();
            if (r.RoomId is not null && !await db.Rooms.AnyAsync(x => x.Id == r.RoomId && x.IsActive)) return Results.NotFound();
            var fieldError = await FieldValidation.Check(db, "booking", r.CustomValues);
            if (fieldError is not null) return Results.BadRequest(new { error = fieldError });
            var fieldSnapshot = await db.Fields.AsNoTracking().Where(x => x.Target == "booking" && x.IsActive).ToListAsync();
            var entry = new WaitEntry { UserId = user.UserId(), RoomId = r.RoomId, StartUtc = r.StartUtc,
                EndUtc = r.EndUtc, Capacity = r.Capacity, Equipment = r.Equipment, Title = r.Title.Trim(),
                CustomValuesJson = JsonSerializer.Serialize(r.CustomValues ?? []), FieldSnapshotJson = JsonSerializer.Serialize(fieldSnapshot) };
            db.WaitEntries.Add(entry); await db.SaveChangesAsync();
            return Results.Created($"/api/waitlist/{entry.Id}", entry);
        });
        g.MapGet("/my", async (ClaimsPrincipal user, AppDbContext db) =>
        {
            var id = user.UserId();
            var entries = await db.WaitEntries.AsNoTracking().Where(x => x.UserId == id).OrderByDescending(x => x.CreatedAtUtc).ToListAsync();
            var ids = entries.Select(x => x.Id).ToArray();
            var offers = await db.Offers.AsNoTracking().Where(x => ids.Contains(x.WaitEntryId)).ToListAsync();
            return new { entries, offers };
        });
        g.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal user, AppDbContext db, CacheService cache) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var entry = await db.WaitEntries.FindAsync(id);
            if (entry is null) return Results.NotFound();
            if (entry.UserId != user.UserId()) return Results.Forbid();
            if (entry.Status == "fulfilled") return Results.Conflict(new { error = "Предложение уже принято" });
            if (entry.Status == "cancelled") return Results.NoContent();
            var pendingOffers = await db.Offers.AsNoTracking().Where(x => x.WaitEntryId == id && x.Status == "pending").ToListAsync();
            if (entry.Status == "offered" && pendingOffers.Count == 0)
                return Results.Conflict(new { error = "Предложение уже обработано" });
            foreach (var offer in pendingOffers)
            {
                var claimed = await db.Offers.Where(x => x.Id == offer.Id && x.Status == "pending")
                    .ExecuteUpdateAsync(x => x.SetProperty(o => o.Status, "declined"));
                if (claimed == 0) return Results.Conflict(new { error = "Предложение уже обработано" });
                DomainOps.Event(db, "offer.declined", new { offer.RoomId, offer.StartUtc, offer.EndUtc });
            }
            entry.Status = "cancelled";
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            if (pendingOffers.Count > 0) await cache.Bump("availability");
            return Results.NoContent();
        });

        var offersGroup = app.MapGroup("/api/offers").RequireAuthorization().WithTags("Offers");
        offersGroup.MapPost("/{id:guid}/accept", async (Guid id, ClaimsPrincipal user, AppDbContext db, CacheService cache, IHubContext<BookingHub> hub) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var offer = await db.Offers.FirstOrDefaultAsync(x => x.Id == id);
            if (offer is null) return Results.NotFound();
            var entry = await db.WaitEntries.FindAsync(offer.WaitEntryId);
            if (entry is null || entry.UserId != user.UserId()) return Results.Forbid();
            if (entry.Status != "offered") return Results.Conflict(new { error = "Запись больше не ожидает ответа" });
            var room = await db.Rooms.FindAsync(offer.RoomId);
            if (room is null || !room.IsActive || room.Capacity < entry.Capacity || !entry.Equipment.All(room.Equipment.Contains))
                return Results.Conflict(new { error = "Комната больше не подходит" });
            if (offer.StartUtc <= DateTime.UtcNow || await db.Closures.AnyAsync(x => x.RoomId == offer.RoomId && x.StartUtc < offer.EndUtc && offer.StartUtc < x.EndUtc))
                return Results.Conflict(new { error = "Слот больше недоступен" });
            if (!await DomainOps.ParticipantsFree(db, [entry.UserId], offer.StartUtc, offer.EndUtc))
                return Results.Conflict(new { error = "У вас уже есть встреча в это время" });
            var claimed = await db.Offers.Where(x => x.Id == id && x.Status == "pending" && x.ExpiresAtUtc > DateTime.UtcNow)
                .ExecuteUpdateAsync(x => x.SetProperty(o => o.Status, "accepted"));
            if (claimed == 0) return Results.Conflict(new { error = "Предложение истекло" });
            var booking = new Booking { RoomId = offer.RoomId, OrganizerId = user.UserId(), Title = entry.Title,
                StartUtc = offer.StartUtc, EndUtc = offer.EndUtc, CustomValuesJson = entry.CustomValuesJson,
                FieldSnapshotJson = entry.FieldSnapshotJson,
                FieldSchemaVersion = (JsonSerializer.Deserialize<List<FieldDefinition>>(entry.FieldSnapshotJson) ?? [])
                    .Select(x => x.Version).DefaultIfEmpty(0).Max() };
            db.Bookings.Add(booking); entry.Status = "fulfilled";
            DomainOps.Audit(db, booking, user.UserId(), "created_from_waitlist");
            DomainOps.Event(db, "booking.created", new { booking.Id, booking.RoomId, booking.OrganizerId, booking.StartUtc, booking.EndUtc, booking.Title });
            try { await db.SaveChangesAsync(); await tx.CommitAsync(); }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException pg && pg.SqlState == "23P01")
            { await tx.RollbackAsync(); return Results.Conflict(new { error = "Слот уже занят" }); }
            await cache.Bump("availability"); await hub.Clients.All.SendAsync("calendarChanged", new { booking.RoomId });
            return Results.Created($"/api/bookings/{booking.Id}", new { booking.Id });
        });
        offersGroup.MapPost("/{id:guid}/decline", async (Guid id, ClaimsPrincipal user, AppDbContext db, CacheService cache, IHubContext<BookingHub> hub) =>
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var offer = await db.Offers.FindAsync(id);
            if (offer is null) return Results.NotFound();
            var entry = await db.WaitEntries.FindAsync(offer.WaitEntryId);
            if (entry is null || entry.UserId != user.UserId()) return Results.Forbid();
            var claimed = await db.Offers.Where(x => x.Id == id && x.Status == "pending")
                .ExecuteUpdateAsync(x => x.SetProperty(o => o.Status, "declined"));
            if (claimed == 0) return Results.Conflict(new { error = "Предложение уже обработано" });
            entry.Status = "cancelled";
            DomainOps.Event(db, "offer.declined", new { offer.RoomId, offer.StartUtc, offer.EndUtc });
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            await cache.Bump("availability");
            await hub.Clients.All.SendAsync("calendarChanged", new { offer.RoomId });
            return Results.Ok();
        });
    }
}
