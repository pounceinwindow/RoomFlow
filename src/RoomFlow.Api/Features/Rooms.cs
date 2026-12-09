using System.Security.Claims;
using System.Text.Json;
using MediatR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using RoomFlow.Core;

namespace RoomFlow.Api.Features;

public record RoomDto(Guid Id, string Name, int Floor, int Capacity, string[] Equipment, int X, int Y, bool IsActive, string CustomValuesJson);
public record SaveRoomRequest(string Name, int Floor, int Capacity, string[] Equipment, int X, int Y, string? CustomValuesJson);
public record CloseRoomRequest(DateTime StartUtc, DateTime EndUtc, string Reason);

public record ListRoomsQuery : IRequest<IReadOnlyList<RoomDto>>;
public sealed class ListRoomsHandler(AppDbContext db, CacheService cache) : IRequestHandler<ListRoomsQuery, IReadOnlyList<RoomDto>>
{
    public async Task<IReadOnlyList<RoomDto>> Handle(ListRoomsQuery request, CancellationToken ct)
    {
        var version = await cache.Version("rooms");
        var key = $"rooms:{version}";
        var hit = await cache.Get<List<RoomDto>>(key);
        if (hit is not null) return hit;
        var rooms = await db.Rooms.AsNoTracking().OrderBy(x => x.Floor).ThenBy(x => x.Name)
            .Select(x => new RoomDto(x.Id, x.Name, x.Floor, x.Capacity, x.Equipment, x.X, x.Y, x.IsActive, x.CustomValuesJson)).ToListAsync(ct);
        await cache.Set(key, rooms, TimeSpan.FromMinutes(5));
        return rooms;
    }
}

public record AvailableRoomsQuery(DateTime StartUtc, DateTime EndUtc, int Capacity, string[] Equipment) : IRequest<IReadOnlyList<RoomDto>>;
public sealed class AvailableRoomsHandler(AppDbContext db, CacheService cache) : IRequestHandler<AvailableRoomsQuery, IReadOnlyList<RoomDto>>
{
    public async Task<IReadOnlyList<RoomDto>> Handle(AvailableRoomsQuery q, CancellationToken ct)
    {
        var version = await cache.Version("availability");
        var key = $"available:{version}:{q.StartUtc.Ticks}:{q.EndUtc.Ticks}:{q.Capacity}:{string.Join(',', q.Equipment.Order())}";
        var hit = await cache.Get<List<RoomDto>>(key);
        if (hit is not null) return hit;
        var rooms = await db.Rooms.AsNoTracking().Where(x => x.IsActive && x.Capacity >= q.Capacity)
            .OrderBy(x => x.Capacity).ToListAsync(ct);
        var result = new List<RoomDto>();
        foreach (var room in rooms)
            if (q.Equipment.All(room.Equipment.Contains) && await DomainOps.Free(db, room.Id, q.StartUtc, q.EndUtc))
                result.Add(new RoomDto(room.Id, room.Name, room.Floor, room.Capacity, room.Equipment, room.X, room.Y, room.IsActive, room.CustomValuesJson));
        await cache.Set(key, result, TimeSpan.FromSeconds(15));
        return result;
    }
}

public record CreateRoomCommand(SaveRoomRequest Request) : IRequest<IResult>;
public sealed class CreateRoomHandler(AppDbContext db, CacheService cache) : IRequestHandler<CreateRoomCommand, IResult>
{
    public async Task<IResult> Handle(CreateRoomCommand command, CancellationToken ct)
    {
        var r = command.Request;
        if (!ValidRoom(r)) return Results.BadRequest(new { error = "Проверьте название, этаж, вместимость и координаты" });
        var customError = await ValidateCustom(db, r.CustomValuesJson);
        if (customError is not null) return Results.BadRequest(new { error = customError });
        var room = new Room { Name = r.Name.Trim(), Floor = r.Floor, Capacity = r.Capacity, Equipment = r.Equipment, X = r.X, Y = r.Y, CustomValuesJson = r.CustomValuesJson ?? "{}" };
        db.Rooms.Add(room);
        await db.SaveChangesAsync(ct);
        await cache.Bump("rooms");
        await cache.Bump("availability");
        return Results.Created($"/api/rooms/{room.Id}", new { room.Id });
    }

    internal static async Task<string?> ValidateCustom(AppDbContext db, string? json)
    {
        try
        {
            var values = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json ?? "{}") ?? [];
            var fields = await FieldValidation.Active(db, "room").ToListAsync();
            return FieldValidation.Check(fields, values);
        }
        catch (JsonException) { return "Некорректный JSON кастомных полей"; }
    }

    internal static bool ValidRoom(SaveRoomRequest r) =>
        !string.IsNullOrWhiteSpace(r.Name) && r.Name.Length <= 100 &&
        r.Floor is >= 1 and <= 20 && r.Capacity is >= 1 and <= 100 &&
        r.X is >= 0 and <= 85 && r.Y is >= 0 and <= 75;
}

public static class RoomFeatures
{
    public static void MapRooms(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/rooms").RequireAuthorization().WithTags("Rooms");
        g.MapGet("/", (ISender mediator) => mediator.Send(new ListRoomsQuery()));
        g.MapGet("/available", async (DateTime startUtc, DateTime endUtc, int capacity, string? equipment, ISender mediator) =>
        {
            if (!DomainOps.ValidRange(startUtc, endUtc) || capacity is < 1 or > 100)
                return Results.BadRequest(new { error = "Проверьте время и вместимость" });
            var rooms = await mediator.Send(new AvailableRoomsQuery(startUtc, endUtc, capacity,
                (equipment ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
            return Results.Ok(rooms);
        });
        g.MapGet("/{id:guid}", async (Guid id, AppDbContext db) =>
        {
            var room = await db.Rooms.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            return room is null ? Results.NotFound() : Results.Ok(room);
        });
        g.MapGet("/{id:guid}/schedule", async (Guid id, DateTime dateUtc, DateTime? untilUtc, AppDbContext db) =>
        {
            var start = untilUtc.HasValue ? dateUtc : DateTime.SpecifyKind(dateUtc.Date, DateTimeKind.Utc);
            if (start.Date == DateTime.MaxValue.Date) return Results.BadRequest();
            var end = untilUtc ?? start.AddDays(1);
            if (start.Kind != DateTimeKind.Utc || end.Kind != DateTimeKind.Utc || end <= start ||
                end - start > TimeSpan.FromHours(26)) return Results.BadRequest();
            var meetings = await db.Bookings.AsNoTracking().Where(x => x.RoomId == id && x.EndUtc > start &&
                x.StartUtc < end && x.Status != BookingStates.Cancelled && x.Status != BookingStates.NoShow)
                .OrderBy(x => x.StartUtc).Select(x => new { x.Id, x.Title, x.StartUtc, x.EndUtc, x.Status }).ToListAsync();
            return Results.Ok(meetings);
        });
        g.MapPost("/", (SaveRoomRequest request, ISender mediator) => mediator.Send(new CreateRoomCommand(request))).RequireAuthorization("admin");
        g.MapPatch("/{id:guid}", async (Guid id, SaveRoomRequest request, AppDbContext db, CacheService cache) =>
        {
            var room = await db.Rooms.FindAsync(id);
            if (room is null) return Results.NotFound();
            if (!CreateRoomHandler.ValidRoom(request)) return Results.BadRequest(new { error = "Проверьте название, этаж, вместимость и координаты" });
            var customError = await CreateRoomHandler.ValidateCustom(db, request.CustomValuesJson);
            if (customError is not null) return Results.BadRequest(new { error = customError });
            room.Name = request.Name; room.Floor = request.Floor; room.Capacity = request.Capacity;
            room.Equipment = request.Equipment; room.X = request.X; room.Y = request.Y;
            room.CustomValuesJson = request.CustomValuesJson ?? "{}";
            await db.SaveChangesAsync(); await cache.Bump("rooms"); await cache.Bump("availability");
            return Results.Ok(room);
        }).RequireAuthorization("admin");
        g.MapPost("/{id:guid}/closures", async (Guid id, CloseRoomRequest request, AppDbContext db, CacheService cache, IHubContext<BookingHub> hub) =>
        {
            if (!DomainOps.ValidRange(request.StartUtc, request.EndUtc)) return Results.BadRequest();
            if (!await db.Rooms.AnyAsync(x => x.Id == id)) return Results.NotFound();
            if (await db.Bookings.AnyAsync(x => x.RoomId == id && x.StartUtc < request.EndUtc && request.StartUtc < x.EndUtc &&
                (x.Status == BookingStates.Active || x.Status == BookingStates.CheckedIn)))
                return Results.Conflict(new { error = "Сначала перенесите встречи в этом интервале" });
            var closure = new RoomClosure { RoomId = id, StartUtc = request.StartUtc, EndUtc = request.EndUtc, Reason = request.Reason };
            db.Closures.Add(closure); await db.SaveChangesAsync(); await cache.Bump("availability");
            await hub.Clients.All.SendAsync("calendarChanged", new { RoomId = id });
            return Results.Created($"/api/rooms/{id}/closures/{closure.Id}", closure);
        }).RequireAuthorization("admin");
        g.MapGet("/{id:guid}/closures", async (Guid id, AppDbContext db) =>
            await db.Closures.AsNoTracking().Where(x => x.RoomId == id).OrderBy(x => x.StartUtc).ToListAsync()).RequireAuthorization("admin");
        g.MapDelete("/{id:guid}/closures/{closureId:guid}", async (Guid id, Guid closureId, AppDbContext db, CacheService cache, IHubContext<BookingHub> hub) =>
        {
            var closure = await db.Closures.FirstOrDefaultAsync(x => x.Id == closureId && x.RoomId == id);
            if (closure is null) return Results.NotFound();
            db.Closures.Remove(closure);
            DomainOps.Event(db, "slot.released", new { closure.RoomId, closure.StartUtc, closure.EndUtc });
            await db.SaveChangesAsync(); await cache.Bump("availability");
            await hub.Clients.All.SendAsync("calendarChanged", new { RoomId = id });
            return Results.NoContent();
        }).RequireAuthorization("admin");
    }
}
