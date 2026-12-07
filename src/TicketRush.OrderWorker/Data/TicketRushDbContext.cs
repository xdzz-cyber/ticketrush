using Microsoft.EntityFrameworkCore;

namespace TicketRush.OrderWorker.Data;

public sealed class EventEntity
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string Venue { get; set; } = "";
    public DateTimeOffset StartsAt { get; set; }
    public int Capacity { get; set; }
}

public sealed class OrderEntity
{
    public Guid Id { get; set; }
    public Guid ReservationId { get; set; }
    public int EventId { get; set; }
    public string UserId { get; set; } = "";
    public int Quantity { get; set; }
    public string Status { get; set; } = "";
    public DateTimeOffset ConfirmedAt { get; set; }
    public DateTimeOffset? PaidAt { get; set; }
}

public sealed class TicketRushDbContext(DbContextOptions<TicketRushDbContext> options) : DbContext(options)
{
    public DbSet<EventEntity> Events => Set<EventEntity>();
    public DbSet<OrderEntity> Orders => Set<OrderEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<EventEntity>(e =>
        {
            // Id приходить із SeedData (той самий, що в Redis), а не генерується базою.
            e.Property(x => x.Id).ValueGeneratedNever();
            e.Property(x => x.Name).HasMaxLength(200);
            e.Property(x => x.Venue).HasMaxLength(200);
        });

        modelBuilder.Entity<OrderEntity>(e =>
        {
            // Основа ідемпотентності: RabbitMQ може доставити повідомлення повторно,
            // але друге замовлення на ту саму бронь база не прийме.
            e.HasIndex(x => x.ReservationId).IsUnique();
            e.HasOne<EventEntity>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.UserId).HasMaxLength(64); // стільки ж пропускає Booking API
            e.Property(x => x.Status).HasMaxLength(20);
        });
    }
}
