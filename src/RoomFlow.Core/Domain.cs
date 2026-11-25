using Microsoft.EntityFrameworkCore;

namespace RoomFlow.Core;

public static class BookingStates
{
    public const string Active = "active";
    public const string CheckedIn = "checked_in";
    public const string Cancelled = "cancelled";
    public const string NoShow = "no_show";
}

public sealed class AppUser
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserName { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Email { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public string Role { get; set; } = "employee";
}

public sealed class Room
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public int Floor { get; set; }
    public int Capacity { get; set; }
    public string[] Equipment { get; set; } = [];
    public int X { get; set; }
    public int Y { get; set; }
    public bool IsActive { get; set; } = true;
    public string CustomValuesJson { get; set; } = "{}";
}

public sealed class Booking
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RoomId { get; set; }
    public Room Room { get; set; } = null!;
    public Guid OrganizerId { get; set; }
    public AppUser Organizer { get; set; } = null!;
    public string Title { get; set; } = "";
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public string Status { get; set; } = BookingStates.Active;
    public DateTime? CheckedInAtUtc { get; set; }
    public Guid? SeriesId { get; set; }
    public string CustomValuesJson { get; set; } = "{}";
    public int FieldSchemaVersion { get; set; }
    public string FieldSnapshotJson { get; set; } = "[]";
    public List<BookingParticipant> Participants { get; set; } = [];
}

public sealed class BookingParticipant
{
    public Guid BookingId { get; set; }
    public Guid UserId { get; set; }
}

public sealed class RoomClosure
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid RoomId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public string Reason { get; set; } = "";
}

public sealed class WaitEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public Guid? RoomId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public int Capacity { get; set; }
    public string[] Equipment { get; set; } = [];
    public string Title { get; set; } = "";
    public string CustomValuesJson { get; set; } = "{}";
    public string FieldSnapshotJson { get; set; } = "[]";
    public string Status { get; set; } = "waiting";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class SlotOffer
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid WaitEntryId { get; set; }
    public Guid RoomId { get; set; }
    public DateTime StartUtc { get; set; }
    public DateTime EndUtc { get; set; }
    public DateTime ExpiresAtUtc { get; set; }
    public string Status { get; set; } = "pending";
}

public sealed class FieldDefinition
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Target { get; set; } = "booking";
    public string Key { get; set; } = "";
    public string Label { get; set; } = "";
    public string Type { get; set; } = "text";
    public bool Required { get; set; }
    public string[] Options { get; set; } = [];
    public string? ConditionKey { get; set; }
    public string? ConditionValue { get; set; }
    public int Version { get; set; } = 1;
    public bool IsActive { get; set; } = true;
}

public sealed class AuditEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid BookingId { get; set; }
    public Guid ActorId { get; set; }
    public string Action { get; set; } = "";
    public string Detail { get; set; } = "";
    public DateTime AtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class OutboxEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Type { get; set; } = "";
    public string PayloadJson { get; set; } = "{}";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime? PublishedAtUtc { get; set; }
    public int Attempts { get; set; }
}

public sealed class InboxEvent
{
    public Guid Id { get; set; }
    public DateTime ProcessedAtUtc { get; set; } = DateTime.UtcNow;
}

public sealed class Notification
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid UserId { get; set; }
    public string Text { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public bool IsRead { get; set; }
}

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<AppUser> Users => Set<AppUser>();
    public DbSet<Room> Rooms => Set<Room>();
    public DbSet<Booking> Bookings => Set<Booking>();
    public DbSet<BookingParticipant> Participants => Set<BookingParticipant>();
    public DbSet<RoomClosure> Closures => Set<RoomClosure>();
    public DbSet<WaitEntry> WaitEntries => Set<WaitEntry>();
    public DbSet<SlotOffer> Offers => Set<SlotOffer>();
    public DbSet<FieldDefinition> Fields => Set<FieldDefinition>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();
    public DbSet<OutboxEvent> Outbox => Set<OutboxEvent>();
    public DbSet<InboxEvent> Inbox => Set<InboxEvent>();
    public DbSet<Notification> Notifications => Set<Notification>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<AppUser>().HasIndex(x => x.UserName).IsUnique();
        b.Entity<Room>().Property(x => x.CustomValuesJson).HasColumnType("jsonb");
        b.Entity<Booking>().Property(x => x.CustomValuesJson).HasColumnType("jsonb");
        b.Entity<Booking>().Property(x => x.FieldSnapshotJson).HasColumnType("jsonb");
        b.Entity<WaitEntry>().Property(x => x.CustomValuesJson).HasColumnType("jsonb");
        b.Entity<WaitEntry>().Property(x => x.FieldSnapshotJson).HasColumnType("jsonb");
        b.Entity<Booking>().HasIndex(x => new { x.RoomId, x.StartUtc, x.EndUtc });
        b.Entity<Booking>().HasIndex(x => new { x.OrganizerId, x.StartUtc });
        b.Entity<BookingParticipant>().HasKey(x => new { x.BookingId, x.UserId });
        b.Entity<BookingParticipant>().HasOne<Booking>().WithMany(x => x.Participants).HasForeignKey(x => x.BookingId);
        b.Entity<FieldDefinition>().HasIndex(x => new { x.Target, x.Key, x.Version }).IsUnique();
        b.Entity<AuditEntry>().HasIndex(x => x.BookingId);
        b.Entity<WaitEntry>().HasIndex(x => new { x.Status, x.CreatedAtUtc });
        b.Entity<OutboxEvent>().HasIndex(x => x.PublishedAtUtc);
    }
}
