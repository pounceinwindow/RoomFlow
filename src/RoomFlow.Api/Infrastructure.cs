using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using MediatR;
using System.Diagnostics;
using RoomFlow.Core;
using StackExchange.Redis;

namespace RoomFlow.Api;

public static class Security
{
    public static string Hash(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, 120_000, HashAlgorithmName.SHA256, 32);
        return $"{Convert.ToBase64String(salt)}:{Convert.ToBase64String(hash)}";
    }

    public static bool Verify(string password, string stored)
    {
        var parts = stored.Split(':');
        if (parts.Length != 2) return false;
        var salt = Convert.FromBase64String(parts[0]);
        var expected = Convert.FromBase64String(parts[1]);
        var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, 120_000, HashAlgorithmName.SHA256, 32);
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }

    public static Guid UserId(this ClaimsPrincipal user) => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!);
    public static bool IsAdmin(this ClaimsPrincipal user) => user.IsInRole("admin");

    public static string Token(AppUser user, string key)
    {
        var claims = new[] {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim(ClaimTypes.Name, user.DisplayName),
            new Claim(ClaimTypes.Role, user.Role)
        };
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256);
        var jwt = new JwtSecurityToken(claims: claims, expires: DateTime.UtcNow.AddHours(12), signingCredentials: credentials);
        return new JwtSecurityTokenHandler().WriteToken(jwt);
    }
}

public sealed class CacheService(IConnectionMultiplexer redis)
{
    private readonly IDatabase _db = redis.GetDatabase();

    public async Task<T?> Get<T>(string key)
    {
        var json = await _db.StringGetAsync(key);
        await _db.StringIncrementAsync(json.HasValue ? "metrics:cache:hit" : "metrics:cache:miss");
        return json.HasValue ? JsonSerializer.Deserialize<T>(json.ToString()) : default;
    }

    public Task Set<T>(string key, T value, TimeSpan ttl) =>
        _db.StringSetAsync(key, JsonSerializer.Serialize(value), ttl);

    public Task<long> Version(string scope) => _db.StringIncrementAsync($"version:{scope}", 0);
    public Task Bump(string scope) => _db.StringIncrementAsync($"version:{scope}");
    public async Task<object> Metrics() => new
    {
        hits = (long)await _db.StringGetAsync("metrics:cache:hit"),
        misses = (long)await _db.StringGetAsync("metrics:cache:miss")
    };
}

public sealed class TimingBehavior<TRequest, TResponse>(ILogger<TimingBehavior<TRequest, TResponse>> log)
    : IPipelineBehavior<TRequest, TResponse> where TRequest : notnull
{
    public async Task<TResponse> Handle(TRequest request, RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)
    {
        var watch = Stopwatch.StartNew();
        try { return await next(); }
        finally { log.LogInformation("MediatR {Request} completed in {ElapsedMs} ms", typeof(TRequest).Name, watch.ElapsedMilliseconds); }
    }
}

public sealed class BookingHub : Hub
{
    public override async Task OnConnectedAsync()
    {
        var id = Context.User?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (id is not null) await Groups.AddToGroupAsync(Context.ConnectionId, $"user:{id}");
        await base.OnConnectedAsync();
    }
}

public sealed class RedisSignalBridge(IConnectionMultiplexer redis, IHubContext<BookingHub> hub) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var subscriber = redis.GetSubscriber();
        await subscriber.SubscribeAsync(RedisChannel.Literal("calendar"), (_, _) =>
            _ = hub.Clients.All.SendAsync("calendarChanged", new { }, stoppingToken));
        await subscriber.SubscribeAsync(RedisChannel.Pattern("user:*"), (channel, message) =>
        {
            var userId = channel.ToString()[5..];
            _ = hub.Clients.Group($"user:{userId}").SendAsync("notification", message.ToString(), stoppingToken);
        });
        try { await Task.Delay(Timeout.Infinite, stoppingToken); }
        catch (OperationCanceledException) { }
        await subscriber.UnsubscribeAllAsync();
    }
}

public static class DomainOps
{
    public static bool ValidRange(DateTime start, DateTime end) =>
        start.Kind == DateTimeKind.Utc && end.Kind == DateTimeKind.Utc && start < end &&
        start > DateTime.UtcNow.AddMinutes(-5) && end <= DateTime.UtcNow.AddDays(90) &&
        end - start <= TimeSpan.FromHours(8);

    public static async Task<bool> Free(AppDbContext db, Guid roomId, DateTime start, DateTime end, Guid? except = null)
    {
        var clash = await db.Bookings.AnyAsync(x => x.RoomId == roomId && x.Id != except &&
            (x.Status == BookingStates.Active || x.Status == BookingStates.CheckedIn) &&
            x.StartUtc < end && start < x.EndUtc);
        var closed = await db.Closures.AnyAsync(x => x.RoomId == roomId && x.StartUtc < end && start < x.EndUtc);
        var offered = await db.Offers.AnyAsync(x => x.RoomId == roomId && x.Status == "pending" &&
            x.ExpiresAtUtc > DateTime.UtcNow && x.StartUtc < end && start < x.EndUtc);
        return !clash && !closed && !offered;
    }

    public static async Task<bool> ParticipantsFree(AppDbContext db, Guid[] userIds, DateTime start, DateTime end, Guid? except = null)
    {
        if (userIds.Length == 0) return true;
        return !await db.Bookings.AnyAsync(x => x.Id != except &&
            (x.Status == BookingStates.Active || x.Status == BookingStates.CheckedIn) &&
            x.StartUtc < end && start < x.EndUtc &&
            (userIds.Contains(x.OrganizerId) || x.Participants.Any(p => userIds.Contains(p.UserId))));
    }

    public static void Audit(AppDbContext db, Booking booking, Guid actor, string action, string detail = "") =>
        db.Audit.Add(new AuditEntry { BookingId = booking.Id, ActorId = actor, Action = action, Detail = detail });

    public static void Event(AppDbContext db, string type, object payload) =>
        db.Outbox.Add(new OutboxEvent { Type = type, PayloadJson = JsonSerializer.Serialize(payload) });

    public static async Task<IResult> SaveBooking(AppDbContext db, CacheService cache, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            await cache.Bump("availability");
            return Results.Ok();
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException pg && pg.SqlState == "23P01")
        {
            return Results.Conflict(new { error = "Комната уже занята в это время" });
        }
    }
}

public static class Bootstrap
{
    public static async Task Initialize(WebApplication app)
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
        if (await db.Users.AnyAsync()) return;
        db.Users.AddRange(
            new AppUser { UserName = "admin", DisplayName = "Администратор", Email = "admin@roomflow.local", Role = "admin", PasswordHash = Security.Hash("demo1234") },
            new AppUser { UserName = "anna", DisplayName = "Анна", Email = "anna@roomflow.local", PasswordHash = Security.Hash("demo1234") },
            new AppUser { UserName = "max", DisplayName = "Максим", Email = "max@roomflow.local", PasswordHash = Security.Hash("demo1234") });
        db.Rooms.AddRange(
            new Room { Name = "Сосна", Floor = 2, Capacity = 4, Equipment = ["экран", "доска"], X = 12, Y = 18 },
            new Room { Name = "Байкал", Floor = 2, Capacity = 8, Equipment = ["экран", "камера", "доска"], X = 52, Y = 18 },
            new Room { Name = "Атлас", Floor = 3, Capacity = 12, Equipment = ["экран", "камера", "микрофон"], X = 28, Y = 55 });
        await db.SaveChangesAsync();
    }
}
