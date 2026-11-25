using System.Net.Mail;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RoomFlow.Core;
using StackExchange.Redis;

namespace RoomFlow.Worker;

public sealed class RoomFlowWorker(IServiceScopeFactory scopes, IConfiguration config, IConnectionMultiplexer redis, ILogger<RoomFlowWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var factory = new ConnectionFactory { HostName = config["Rabbit:Host"] ?? "localhost", UserName = config["Rabbit:User"] ?? "roomflow", Password = config["Rabbit:Password"] ?? "roomflow_dev" };
                using var connection = factory.CreateConnection();
                using var channel = connection.CreateModel();
                channel.QueueDeclare("roomflow.events", durable: true, exclusive: false, autoDelete: false);
                channel.QueueDeclare("roomflow.dead", durable: true, exclusive: false, autoDelete: false);
                channel.ConfirmSelect();
                while (!stoppingToken.IsCancellationRequested)
                {
                    await ExpireAndRelease(stoppingToken);
                    await PublishOutbox(channel, stoppingToken);
                    var delivery = channel.BasicGet("roomflow.events", autoAck: false);
                    if (delivery is not null)
                    {
                        try
                        {
                            await ProcessMessage(delivery.Body.ToArray(), stoppingToken);
                            channel.BasicAck(delivery.DeliveryTag, false);
                        }
                        catch (Exception ex)
                        {
                            logger.LogError(ex, "Message handling failed");
                            try
                            {
                                var attempts = ReadAttempts(delivery.BasicProperties.Headers);
                                var target = attempts >= 3 ? "roomflow.dead" : "roomflow.events";
                                var props = channel.CreateBasicProperties();
                                props.Persistent = true;
                                props.Headers = new Dictionary<string, object> { ["retry-count"] = attempts + 1 };
                                channel.BasicPublish("", target, props, delivery.Body);
                                channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));
                                channel.BasicAck(delivery.DeliveryTag, false);
                                if (target == "roomflow.dead") logger.LogError("Message moved to dead queue after {Attempts} attempts", attempts + 1);
                            }
                            catch { channel.BasicNack(delivery.DeliveryTag, false, requeue: true); }
                            await Task.Delay(3000, stoppingToken);
                        }
                    }
                    else await Task.Delay(1000, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Worker reconnecting");
                await Task.Delay(5000, stoppingToken);
            }
        }
    }

    private async Task PublishOutbox(IModel channel, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var events = await db.Outbox.Where(x => x.PublishedAtUtc == null).OrderBy(x => x.CreatedAtUtc).Take(20).ToListAsync(ct);
        foreach (var item in events)
        {
            var props = channel.CreateBasicProperties(); props.Persistent = true;
            var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Envelope(item.Id, item.Type, item.PayloadJson)));
            channel.BasicPublish("", "roomflow.events", props, body);
            channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));
            item.PublishedAtUtc = DateTime.UtcNow; item.Attempts++;
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task ProcessMessage(byte[] body, CancellationToken ct)
    {
        var envelope = JsonSerializer.Deserialize<Envelope>(body)!;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (await db.Inbox.AnyAsync(x => x.Id == envelope.Id, ct)) return;
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        using var payload = JsonDocument.Parse(envelope.PayloadJson);
        var root = payload.RootElement;
        Guid? userId = null;
        string? text = null;
        switch (envelope.Type)
        {
            case "booking.created":
                userId = root.GetProperty("OrganizerId").GetGuid(); text = "Бронь создана"; break;
            case "booking.moved":
                userId = root.GetProperty("OrganizerId").GetGuid(); text = "Бронь перенесена"; break;
            case "booking.checked_in":
                userId = root.GetProperty("OrganizerId").GetGuid(); text = "Присутствие подтверждено"; break;
            case "booking.cancelled":
            case "booking.no_show":
                userId = root.GetProperty("OrganizerId").GetGuid();
                text = envelope.Type == "booking.no_show" ? "Бронь освобождена из-за неявки" : "Бронь отменена";
                await OfferNext(db, root.GetProperty("RoomId").GetGuid(), root.GetProperty("StartUtc").GetDateTime(), root.GetProperty("EndUtc").GetDateTime(), ct);
                break;
            case "slot.released":
                await OfferNext(db, root.GetProperty("RoomId").GetGuid(), root.GetProperty("StartUtc").GetDateTime(), root.GetProperty("EndUtc").GetDateTime(), ct);
                break;
            case "offer.created":
                userId = root.GetProperty("UserId").GetGuid(); text = "Освободился слот: предложение действует 10 минут"; break;
            case "offer.declined":
                await OfferNext(db, root.GetProperty("RoomId").GetGuid(), root.GetProperty("StartUtc").GetDateTime(), root.GetProperty("EndUtc").GetDateTime(), ct);
                break;
            case "booking.series_created":
                userId = root.GetProperty("UserId").GetGuid(); text = "Серия встреч создана"; break;
        }
        if (userId is not null && text is not null)
            db.Notifications.Add(new Notification { UserId = userId.Value, Text = text });
        db.Inbox.Add(new InboxEvent { Id = envelope.Id });
        var offerAdded = db.ChangeTracker.Entries<SlotOffer>().Any(x => x.State == EntityState.Added);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        if (offerAdded) await redis.GetDatabase().StringIncrementAsync("version:availability");
        if (offerAdded || envelope.Type == "booking.series_created")
            await redis.GetSubscriber().PublishAsync(RedisChannel.Literal("calendar"), "changed");
        if (userId is not null)
        {
            await redis.GetSubscriber().PublishAsync(RedisChannel.Literal($"user:{userId}"), text ?? "Обновление");
            var user = await db.Users.FindAsync([userId.Value], ct);
            if (user is not null && text is not null) await SendMail(user.Email, text);
        }
    }

    private async Task OfferNext(AppDbContext db, Guid roomId, DateTime start, DateTime end, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var effectiveStart = start <= now ? new DateTime((now.Ticks / TimeSpan.FromMinutes(5).Ticks + 1) * TimeSpan.FromMinutes(5).Ticks, DateTimeKind.Utc) : start;
        if (effectiveStart >= end || await db.Bookings.AnyAsync(x => x.RoomId == roomId && x.StartUtc < end && effectiveStart < x.EndUtc &&
            (x.Status == BookingStates.Active || x.Status == BookingStates.CheckedIn), ct)) return;
        if (await db.Offers.AnyAsync(x => x.RoomId == roomId && x.Status == "pending" && x.ExpiresAtUtc > now && x.StartUtc < end && effectiveStart < x.EndUtc, ct)) return;
        if (await db.Closures.AnyAsync(x => x.RoomId == roomId && x.StartUtc < end && effectiveStart < x.EndUtc, ct)) return;
        var room = await db.Rooms.FindAsync([roomId], ct);
        if (room is null || !room.IsActive) return;
        var isLate = start <= now;
        var candidates = await db.WaitEntries.Where(x => x.Status == "waiting" && (x.RoomId == null || x.RoomId == roomId) &&
            (isLate ? x.StartUtc <= effectiveStart : x.StartUtc == start) && x.EndUtc == end && x.Capacity <= room.Capacity).OrderBy(x => x.CreatedAtUtc).ToListAsync(ct);
        WaitEntry? entry = null;
        foreach (var candidate in candidates.Where(x => x.Equipment.All(room.Equipment.Contains)))
        {
            var busy = await db.Bookings.AnyAsync(x =>
                (x.Status == BookingStates.Active || x.Status == BookingStates.CheckedIn) &&
                x.StartUtc < end && effectiveStart < x.EndUtc &&
                (x.OrganizerId == candidate.UserId || x.Participants.Any(p => p.UserId == candidate.UserId)), ct);
            if (!busy) { entry = candidate; break; }
        }
        if (entry is null) return;
        entry.Status = "offered";
        var offer = new SlotOffer { WaitEntryId = entry.Id, RoomId = roomId, StartUtc = effectiveStart, EndUtc = end, ExpiresAtUtc = now.AddMinutes(10) };
        db.Offers.Add(offer);
        db.Outbox.Add(new OutboxEvent { Type = "offer.created", PayloadJson = JsonSerializer.Serialize(new { offer.Id, entry.UserId }) });
    }

    private async Task ExpireAndRelease(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var now = DateTime.UtcNow;
        var expired = await db.Offers.AsNoTracking().Where(x => x.Status == "pending" && x.ExpiresAtUtc <= now).ToListAsync(ct);
        var expiredCount = 0;
        foreach (var offer in expired)
        {
            var claimed = await db.Offers.Where(x => x.Id == offer.Id && x.Status == "pending")
                .ExecuteUpdateAsync(x => x.SetProperty(o => o.Status, "expired"), ct);
            if (claimed == 0) continue;
            expiredCount++;
            var entry = await db.WaitEntries.FindAsync([offer.WaitEntryId], ct);
            if (entry is not null) entry.Status = "expired";
            db.Outbox.Add(new OutboxEvent { Type = "offer.declined", PayloadJson = JsonSerializer.Serialize(new { offer.RoomId, offer.StartUtc, offer.EndUtc }) });
        }
        var noShowThreshold = now.AddMinutes(-15);
        var noShows = await db.Bookings.AsNoTracking().Where(x => x.Status == BookingStates.Active && x.StartUtc <= noShowThreshold).Take(100).ToListAsync(ct);
        var released = 0;
        foreach (var booking in noShows)
        {
            var claimed = await db.Bookings.Where(x => x.Id == booking.Id && x.Status == BookingStates.Active)
                .ExecuteUpdateAsync(x => x.SetProperty(b => b.Status, BookingStates.NoShow), ct);
            if (claimed == 0) continue;
            released++;
            db.Audit.Add(new AuditEntry { BookingId = booking.Id, ActorId = Guid.Empty, Action = "no_show_auto_release", Detail = "Не было check-in за 15 минут" });
            db.Outbox.Add(new OutboxEvent { Type = "booking.no_show", PayloadJson = JsonSerializer.Serialize(new { booking.Id, booking.RoomId, booking.OrganizerId, booking.StartUtc, booking.EndUtc }) });
        }
        if (expiredCount + released > 0)
        {
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            await redis.GetDatabase().StringIncrementAsync("version:availability");
            await redis.GetSubscriber().PublishAsync(RedisChannel.Literal("calendar"), "changed");
        }
    }

    private async Task SendMail(string email, string text)
    {
        try
        {
            using var mail = new MailMessage("roomflow@local.test", email, "RoomFlow", text);
            using var client = new SmtpClient(config["Mail:Host"] ?? "localhost", 1025);
            await client.SendMailAsync(mail);
        }
        catch (Exception ex) { logger.LogWarning(ex, "Mailpit unavailable"); }
    }

    private record Envelope(Guid Id, string Type, string PayloadJson);

    private static int ReadAttempts(IDictionary<string, object>? headers)
    {
        if (headers is null || !headers.TryGetValue("retry-count", out var raw)) return 0;
        return raw switch
        {
            int n => n,
            long n => (int)n,
            byte[] bytes when int.TryParse(Encoding.UTF8.GetString(bytes), out var n) => n,
            _ => 0
        };
    }
}
