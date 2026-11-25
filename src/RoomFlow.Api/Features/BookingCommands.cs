using MediatR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using RoomFlow.Core;

namespace RoomFlow.Api.Features;

public record MoveBookingCommand(Guid Id, MoveBookingRequest Time, Guid ActorId, bool IsAdmin) : IRequest<IResult>;
public sealed class MoveBookingHandler(AppDbContext db, CacheService cache, IHubContext<BookingHub> hub) : IRequestHandler<MoveBookingCommand, IResult>
{
    public async Task<IResult> Handle(MoveBookingCommand command, CancellationToken ct)
    {
        var booking = await db.Bookings.FindAsync([command.Id], ct);
        if (booking is null) return Results.NotFound();
        if (!command.IsAdmin && booking.OrganizerId != command.ActorId) return Results.Forbid();
        if (booking.Status != BookingStates.Active || !DomainOps.ValidRange(command.Time.StartUtc, command.Time.EndUtc)) return Results.BadRequest();
        if (!await DomainOps.Free(db, booking.RoomId, command.Time.StartUtc, command.Time.EndUtc, booking.Id)) return Results.Conflict(new { error = "Комната занята" });
        var attendees = await db.Participants.Where(x => x.BookingId == booking.Id).Select(x => x.UserId).ToArrayAsync(ct);
        if (!await DomainOps.ParticipantsFree(db, [booking.OrganizerId, .. attendees], command.Time.StartUtc, command.Time.EndUtc, booking.Id))
            return Results.Conflict(new { error = "Организатор или участник занят в это время" });
        var oldStart = booking.StartUtc;
        var oldEnd = booking.EndUtc;
        booking.StartUtc = command.Time.StartUtc; booking.EndUtc = command.Time.EndUtc;
        DomainOps.Audit(db, booking, command.ActorId, "moved");
        DomainOps.Event(db, "booking.moved", new { booking.Id, booking.RoomId, booking.OrganizerId, booking.StartUtc, booking.EndUtc });
        DomainOps.Event(db, "slot.released", new { booking.RoomId, StartUtc = oldStart, EndUtc = oldEnd });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException pg && pg.SqlState == "23P01")
        { return Results.Conflict(new { error = "Комната была занята другим пользователем" }); }
        await cache.Bump("availability");
        await hub.Clients.All.SendAsync("calendarChanged", new { booking.RoomId }, ct);
        return Results.Ok();
    }
}

public record CancelBookingCommand(Guid Id, Guid ActorId, bool IsAdmin) : IRequest<IResult>;
public sealed class CancelBookingHandler(AppDbContext db, CacheService cache, IHubContext<BookingHub> hub) : IRequestHandler<CancelBookingCommand, IResult>
{
    public async Task<IResult> Handle(CancelBookingCommand command, CancellationToken ct)
    {
        var booking = await db.Bookings.FindAsync([command.Id], ct);
        if (booking is null) return Results.NotFound();
        if (!command.IsAdmin && booking.OrganizerId != command.ActorId) return Results.Forbid();
        if (booking.Status != BookingStates.Active) return Results.BadRequest(new { error = "Бронь уже завершена" });
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var claimed = await db.Bookings.Where(x => x.Id == booking.Id && x.Status == BookingStates.Active)
            .ExecuteUpdateAsync(x => x.SetProperty(b => b.Status, BookingStates.Cancelled), ct);
        if (claimed == 0) return Results.Conflict(new { error = "Статус брони уже изменился" });
        DomainOps.Audit(db, booking, command.ActorId, "cancelled");
        DomainOps.Event(db, "booking.cancelled", new { booking.Id, booking.RoomId, booking.StartUtc, booking.EndUtc, booking.OrganizerId });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        await cache.Bump("availability");
        await hub.Clients.All.SendAsync("calendarChanged", new { booking.RoomId }, ct);
        return Results.NoContent();
    }
}

public record CheckInCommand(Guid Id, Guid ActorId, bool IsAdmin) : IRequest<IResult>;
public sealed class CheckInHandler(AppDbContext db, IHubContext<BookingHub> hub, TimeProvider clock) : IRequestHandler<CheckInCommand, IResult>
{
    public async Task<IResult> Handle(CheckInCommand command, CancellationToken ct)
    {
        var booking = await db.Bookings.FindAsync([command.Id], ct);
        if (booking is null) return Results.NotFound();
        if (booking.OrganizerId != command.ActorId && !command.IsAdmin) return Results.Forbid();
        var now = clock.GetUtcNow().UtcDateTime;
        if (booking.Status != BookingStates.Active || now < booking.StartUtc.AddMinutes(-10) || now > booking.StartUtc.AddMinutes(15))
            return Results.BadRequest(new { error = "Check-in доступен за 10 минут до начала и 15 минут после" });
        return await Complete(db, hub, booking, command.ActorId, now, atRoom: false, ct);
    }

    internal static async Task<IResult> Complete(AppDbContext db, IHubContext<BookingHub> hub, Booking booking,
        Guid actorId, DateTime now, bool atRoom, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var claimed = await db.Bookings.Where(x => x.Id == booking.Id && x.Status == BookingStates.Active && x.StartUtc == booking.StartUtc && x.EndUtc > now)
            .ExecuteUpdateAsync(x => x.SetProperty(b => b.Status, BookingStates.CheckedIn)
                .SetProperty(b => b.CheckedInAtUtc, now), ct);
        if (claimed == 0) return Results.Conflict(new { error = "Статус брони уже изменился" });
        DomainOps.Audit(db, booking, actorId, atRoom ? "checked_in_at_room" : "checked_in");
        DomainOps.Event(db, "booking.checked_in", new { booking.Id, booking.OrganizerId });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        await hub.Clients.All.SendAsync("calendarChanged", new { booking.RoomId }, ct);
        return atRoom ? Results.Ok(new { booking.Id, booking.RoomId, CheckedInAtUtc = now }) : Results.Ok();
    }
}
