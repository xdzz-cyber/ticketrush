using Microsoft.EntityFrameworkCore;
using TicketRush.Shared;

namespace TicketRush.OrderWorker.Data;

/// <summary>
/// Створює схему БД і заливає події з <see cref="SeedData"/>. Виконується до старту consumer-а,
/// щоб перше повідомлення не прийшло в базу без таблиць. Повторний запуск нічого не змінює.
/// Для прототипу достатньо EnsureCreated: міграцій немає, тому після зміни моделі
/// базу треба перестворити.
/// </summary>
public static class DatabaseInitializer
{
    private const int MaxAttempts = 30;

    public static async Task InitializeAsync(IServiceProvider services, ILogger logger)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var scope = services.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TicketRushDbContext>();

                await db.Database.EnsureCreatedAsync();
                await SeedAsync(db);

                logger.LogInformation("Database is ready: {Count} events", await db.Events.CountAsync());
                return;
            }
            // PostgreSQL може ще стартувати (особливо при локальному запуску без depends_on).
            catch (Exception ex) when (attempt < MaxAttempts)
            {
                logger.LogWarning("PostgreSQL is not ready yet (attempt {Attempt}): {Message}", attempt, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }
    }

    private static async Task SeedAsync(TicketRushDbContext db)
    {
        if (await db.Events.AnyAsync())
            return;

        db.Events.AddRange(SeedData.Events.Select(e => new EventEntity
        {
            Id = e.Id,
            Name = e.Name,
            Venue = e.Venue,
            // Npgsql пише в timestamptz лише UTC, а в SeedData час київський (+02:00).
            StartsAt = e.StartsAt.ToUniversalTime(),
            Capacity = e.Capacity,
        }));
        await db.SaveChangesAsync();
    }
}
