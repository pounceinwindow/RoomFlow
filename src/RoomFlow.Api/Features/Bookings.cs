using System.Security.Claims;
using System.Text.Json;
using MediatR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using RoomFlow.Core;

namespace RoomFlow.Api.Features;

public record BookingRequest(Guid RoomId, string Title, DateTime StartUtc, DateTime EndUtc, Guid[] ParticipantIds, Dictionary<string, JsonElement>? CustomValues);
public record MoveBookingRequest(DateTime StartUtc, DateTime EndUtc);
public record SeriesRequest(BookingRequest Booking, int Occurrences, int IntervalDays, bool SkipConflicts);

public record CreateBookingCommand(BookingRequest Request, Guid ActorId) : IRequest<IResult>;
public sealed class CreateBookingHandler(AppDbContext db, CacheService cache, IHubContext<BookingHub> hub) : IRequestHandler<CreateBookingCommand, IResult>
{
    public async Task<IResult> Handle(CreateBookingCommand command, CancellationToken ct)
    {
        var r = command.Request;
        if (!DomainOps.ValidRange(r.StartUtc, r.EndUtc) || string.IsNullOrWhiteSpace(r.Title))
            return Results.BadRequest(new { error = "Некорректные время или название" });
        var room = await db.Rooms.FindAsync([r.RoomId], ct);
        if (room is null || !room.IsActive) return Results.NotFound(new { error = "Комната недоступна" });
        var participantIds = r.ParticipantIds.Distinct().Where(x => x != command.ActorId).ToArray();
        if (participantIds.Length + 1 > room.Capacity) return Results.BadRequest(new { error = "Недостаточно мест для участников" });
        if (await db.Users.CountAsync(x => participantIds.Contains(x.Id), ct) != participantIds.Length) return Results.BadRequest(new { error = "Участник не найден" });
        var fields = await FieldValidation.Check(db, "booking", r.CustomValues);
        if (fields is not null) return Results.BadRequest(new { error = fields });
        var fieldSnapshot = await db.Fields.AsNoTracking().Where(x => x.Target == "booking" && x.IsActive).ToListAsync(ct);
        if (!await DomainOps.Free(db, r.RoomId, r.StartUtc, r.EndUtc)) return Results.Conflict(new { error = "Комната занята" });
        if (!await DomainOps.ParticipantsFree(db, [command.ActorId, .. participantIds], r.StartUtc, r.EndUtc))
            return Results.Conflict(new { error = "Организатор или участник занят в это время" });
        var booking = new Booking
        {
            RoomId = r.RoomId, OrganizerId = command.ActorId, Title = r.Title.Trim(),
            StartUtc = r.StartUtc, EndUtc = r.EndUtc,
            CustomValuesJson = JsonSerializer.Serialize(r.CustomValues ?? []),
            FieldSchemaVersion = await db.Fields.Where(x => x.Target == "booking").MaxAsync(x => (int?)x.Version, ct) ?? 0,
            FieldSnapshotJson = JsonSerializer.Serialize(fieldSnapshot),
            Participants = participantIds.Select(x => new BookingParticipant { UserId = x }).ToList()
        };
        db.Bookings.Add(booking);
        DomainOps.Audit(db, booking, command.ActorId, "created");
        DomainOps.Event(db, "booking.created", new { booking.Id, booking.RoomId, booking.OrganizerId, booking.StartUtc, booking.EndUtc, booking.Title });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException pg && pg.SqlState == "23P01")
        { return Results.Conflict(new { error = "Комната была занята другим пользователем" }); }
        await cache.Bump("availability");
        await hub.Clients.All.SendAsync("calendarChanged", new { booking.RoomId, booking.StartUtc, booking.EndUtc }, ct);
        return Results.Created($"/api/bookings/{booking.Id}", new { booking.Id });
    }
}

public static class BookingFeatures
{
    public static void MapBookings(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/bookings").RequireAuthorization().WithTags("Bookings");
        g.MapPost("/", (BookingRequest r, ClaimsPrincipal user, ISender mediator) => mediator.Send(new CreateBookingCommand(r, user.UserId())));
        g.MapGet("/my", async (ClaimsPrincipal user, AppDbContext db) =>
        {
            var id = user.UserId();
            return await db.Bookings.AsNoTracking().Include(x => x.Room).Where(x => x.OrganizerId == id || x.Participants.Any(p => p.UserId == id))
                .OrderByDescending(x => x.StartUtc).Take(100)
                .Select(x => new { x.Id, x.Title, x.StartUtc, x.EndUtc, x.Status, x.RoomId, RoomName = x.Room.Name, x.OrganizerId, x.CheckedInAtUtc, x.SeriesId }).ToListAsync();
        });
        g.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, AppDbContext db) =>
        {
            var booking = await db.Bookings.AsNoTracking().Include(x => x.Room).Include(x => x.Participants).FirstOrDefaultAsync(x => x.Id == id);
            if (booking is null) return Results.NotFound();
            if (!user.IsAdmin() && booking.OrganizerId != user.UserId() && !booking.Participants.Any(x => x.UserId == user.UserId())) return Results.Forbid();
            return Results.Ok(new { booking.Id, booking.RoomId, RoomName = booking.Room.Name, booking.Title, booking.StartUtc, booking.EndUtc, booking.Status, booking.OrganizerId, booking.CheckedInAtUtc, booking.CustomValuesJson, booking.FieldSchemaVersion, booking.FieldSnapshotJson, Participants = booking.Participants.Select(x => x.UserId) });
        });
        g.MapPatch("/{id:guid}/time", (Guid id, MoveBookingRequest r, ClaimsPrincipal user, ISender sender) =>
            sender.Send(new MoveBookingCommand(id, r, user.UserId(), user.IsAdmin())));
        g.MapDelete("/{id:guid}", (Guid id, ClaimsPrincipal user, ISender sender) =>
            sender.Send(new CancelBookingCommand(id, user.UserId(), user.IsAdmin())));
        g.MapPost("/{id:guid}/check-in", (Guid id, ClaimsPrincipal user, ISender sender) =>
            sender.Send(new CheckInCommand(id, user.UserId(), user.IsAdmin())));
        g.MapGet("/{id:guid}/history", async (Guid id, ClaimsPrincipal user, AppDbContext db) =>
        {
            var booking = await db.Bookings.FindAsync(id);
            if (booking is null) return Results.NotFound();
            if (!user.IsAdmin() && booking.OrganizerId != user.UserId() &&
                !await db.Participants.AnyAsync(x => x.BookingId == id && x.UserId == user.UserId())) return Results.Forbid();
            var entries = await db.Audit.AsNoTracking().Where(x => x.BookingId == id).OrderBy(x => x.AtUtc).ToListAsync();
            var actorIds = entries.Select(x => x.ActorId).Distinct().ToArray();
            var names = await db.Users.Where(x => actorIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, x => x.DisplayName);
            return Results.Ok(entries.Select(x => new { x.Action, x.Detail, x.AtUtc, x.ActorId,
                ActorName = names.GetValueOrDefault(x.ActorId, "Система") }));
        });
        g.MapPost("/series/preview", async (SeriesRequest r, ClaimsPrincipal user, AppDbContext db) =>
        {
            if (!ValidSeries(r)) return Results.BadRequest(new { error = "Серия должна целиком помещаться в горизонт 90 дней" });
            if (!await db.Rooms.AnyAsync(x => x.Id == r.Booking.RoomId && x.IsActive)) return Results.NotFound();
            return Results.Ok(await SeriesPreview(r, user.UserId(), db));
        });
        g.MapPost("/series", async (SeriesRequest r, ClaimsPrincipal user, AppDbContext db, CacheService cache) =>
        {
            if (!ValidSeries(r)) return Results.BadRequest(new { error = "Серия должна целиком помещаться в горизонт 90 дней" });
            if (string.IsNullOrWhiteSpace(r.Booking.Title) || !await db.Rooms.AnyAsync(x => x.Id == r.Booking.RoomId && x.IsActive)) return Results.BadRequest(new { error = "Проверьте название и комнату" });
            var room = await db.Rooms.FindAsync(r.Booking.RoomId);
            var participantIds = r.Booking.ParticipantIds.Distinct().Where(x => x != user.UserId()).ToArray();
            if (participantIds.Length + 1 > room!.Capacity || await db.Users.CountAsync(x => participantIds.Contains(x.Id)) != participantIds.Length)
                return Results.BadRequest(new { error = "Проверьте участников" });
            var fieldError = await FieldValidation.Check(db, "booking", r.Booking.CustomValues);
            if (fieldError is not null) return Results.BadRequest(new { error = fieldError });
            var preview = await SeriesPreview(r, user.UserId(), db);
            if (preview.Count == 0) return Results.BadRequest();
            if (!r.SkipConflicts && preview.Any(x => !x.Available)) return Results.Conflict(new { dates = preview });
            if (preview.All(x => !x.Available)) return Results.Conflict(new { error = "В серии нет свободных дат", dates = preview });
            var fieldSnapshot = await db.Fields.AsNoTracking().Where(x => x.Target == "booking" && x.IsActive).ToListAsync();
            var fieldSnapshotJson = JsonSerializer.Serialize(fieldSnapshot);
            var fieldSchemaVersion = fieldSnapshot.Select(x => x.Version).DefaultIfEmpty(0).Max();
            var seriesId = Guid.NewGuid();
            var made = new List<Guid>();
            foreach (var item in preview.Where(x => x.Available))
            {
                var b = new Booking { RoomId = r.Booking.RoomId, OrganizerId = user.UserId(), Title = r.Booking.Title,
                    StartUtc = item.StartUtc, EndUtc = item.EndUtc, SeriesId = seriesId,
                    CustomValuesJson = JsonSerializer.Serialize(r.Booking.CustomValues ?? []),
                    FieldSnapshotJson = fieldSnapshotJson, FieldSchemaVersion = fieldSchemaVersion,
                    Participants = participantIds.Select(x => new BookingParticipant { UserId = x }).ToList() };
                db.Bookings.Add(b); DomainOps.Audit(db, b, user.UserId(), "created_in_series"); made.Add(b.Id);
            }
            DomainOps.Event(db, "booking.series_created", new { seriesId, UserId = user.UserId(), Count = made.Count });
            try { await db.SaveChangesAsync(); }
            catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException pg && pg.SqlState == "23P01")
            { return Results.Conflict(new { error = "Один из слотов был занят параллельно" }); }
            await cache.Bump("availability");
            return Results.Created($"/api/bookings/series/{seriesId}", new { seriesId, bookingIds = made, skipped = preview.Where(x => !x.Available) });
        });
        g.MapDelete("/series/{id:guid}", async (Guid id, ClaimsPrincipal user, AppDbContext db, CacheService cache) =>
        {
            var bookings = await db.Bookings.Where(x => x.SeriesId == id && x.StartUtc > DateTime.UtcNow && x.Status == BookingStates.Active).ToListAsync();
            foreach (var booking in bookings)
            {
                if (!user.IsAdmin() && booking.OrganizerId != user.UserId()) return Results.Forbid();
                booking.Status = BookingStates.Cancelled;
                DomainOps.Audit(db, booking, user.UserId(), "series_cancelled");
                DomainOps.Event(db, "booking.cancelled", new { booking.Id, booking.RoomId, booking.StartUtc, booking.EndUtc, booking.OrganizerId });
            }
            await db.SaveChangesAsync(); await cache.Bump("availability");
            return Results.Ok(new { cancelled = bookings.Count });
        });
    }

    private static async Task<List<SeriesSlot>> SeriesPreview(SeriesRequest r, Guid organizerId, AppDbContext db)
    {
        var slots = new List<SeriesSlot>();
        var attendees = r.Booking.ParticipantIds.Distinct().Append(organizerId).Distinct().ToArray();
        for (var i = 0; i < r.Occurrences; i++)
        {
            var start = r.Booking.StartUtc.AddDays(i * r.IntervalDays);
            var end = r.Booking.EndUtc.AddDays(i * r.IntervalDays);
            slots.Add(new SeriesSlot(start, end, await DomainOps.Free(db, r.Booking.RoomId, start, end) &&
                await DomainOps.ParticipantsFree(db, attendees, start, end)));
        }
        return slots;
    }
    private static bool ValidSeries(SeriesRequest r) =>
        r.Occurrences is >= 1 and <= 13 && r.IntervalDays is >= 1 and <= 30 &&
        DomainOps.ValidRange(r.Booking.StartUtc, r.Booking.EndUtc) &&
        r.Booking.EndUtc.AddDays((r.Occurrences - 1) * r.IntervalDays) <= DateTime.UtcNow.AddDays(90);
    private record SeriesSlot(DateTime StartUtc, DateTime EndUtc, bool Available);
}
