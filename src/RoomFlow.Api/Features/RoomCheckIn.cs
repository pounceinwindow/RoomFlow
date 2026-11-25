using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using MediatR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using RoomFlow.Core;

namespace RoomFlow.Api.Features;

public record RoomCheckInRequest(string Token);
public record RoomCheckInCommand(string Token, Guid ActorId) : IRequest<IResult>;

public sealed class RoomCheckInHandler(AppDbContext db, IConfiguration config, TimeProvider clock, IHubContext<BookingHub> hub)
    : IRequestHandler<RoomCheckInCommand, IResult>
{
    public async Task<IResult> Handle(RoomCheckInCommand command, CancellationToken ct)
    {
        if (!RoomQr.TryRead(command.Token, config, out var roomId)) return Results.BadRequest(new { error = "Недействительный QR комнаты" });
        var now = clock.GetUtcNow().UtcDateTime;
        var earliestStart = now.AddMinutes(-15);
        var latestStart = now.AddMinutes(10);
        var booking = await db.Bookings.FirstOrDefaultAsync(x => x.RoomId == roomId && x.OrganizerId == command.ActorId &&
            x.Status == BookingStates.Active && x.StartUtc >= earliestStart && x.StartUtc <= latestStart, ct);
        if (booking is null) return Results.NotFound(new { error = "Нет встречи для check-in в этой комнате прямо сейчас" });
        return await CheckInHandler.Complete(db, hub, booking, command.ActorId, now, atRoom: true, ct);
    }
}

public static class RoomQr
{
    public static string Create(Guid roomId, IConfiguration config)
    {
        var data = roomId.ToString("N");
        var secret = config["Qr:Key"] ?? config["Jwt:Key"] ?? "RoomFlow-development-key-change-in-production-2026";
        var signature = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(data));
        return $"{data}.{WebEncoders.Base64UrlEncode(signature)}";
    }

    public static bool TryRead(string token, IConfiguration config, out Guid roomId)
    {
        roomId = Guid.Empty;
        var parts = token.Split('.', 2);
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out var parsed)) return false;
        try
        {
            var expected = Create(parsed, config).Split('.', 2)[1];
            var expectedBytes = WebEncoders.Base64UrlDecode(expected);
            var suppliedBytes = WebEncoders.Base64UrlDecode(parts[1]);
            if (!CryptographicOperations.FixedTimeEquals(expectedBytes, suppliedBytes)) return false;
            roomId = parsed;
            return true;
        }
        catch (FormatException) { return false; }
    }
}

public static class RoomCheckInFeatures
{
    public static void MapRoomCheckIn(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/rooms/{id:guid}/qr", async (Guid id, AppDbContext db, IConfiguration config) =>
        {
            if (!await db.Rooms.AnyAsync(x => x.Id == id && x.IsActive)) return Results.NotFound();
            return Results.Ok(new { token = RoomQr.Create(id, config) });
        }).RequireAuthorization("admin").WithTags("Check-in");
        app.MapPost("/api/check-in/room", (RoomCheckInRequest request, ClaimsPrincipal user, ISender sender) =>
            sender.Send(new RoomCheckInCommand(request.Token, user.UserId())))
            .RequireAuthorization().WithTags("Check-in");
    }
}
