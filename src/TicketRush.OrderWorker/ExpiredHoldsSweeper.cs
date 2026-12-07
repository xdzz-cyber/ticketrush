using Microsoft.Extensions.Options;
using StackExchange.Redis;
using TicketRush.Shared;

namespace TicketRush.OrderWorker;

/// <summary>
/// Повертає в продаж місця з броней, які не підтвердили вчасно.
///
/// Схема даних (див. <see cref="RedisKeys"/>):
///   ZSET <see cref="RedisKeys.ExpiringHolds"/> — member "{eventId}:{reservationId:N}", score = expiresAt (unix ms);
///   STRING <see cref="RedisKeys.Stock"/> — залишок місць події.
/// Booking API при підтвердженні робить ZREM цього ж member. Хто перший зробив ZREM — той і вирішив долю броні,
/// тому місце повертається лише якщо ZREM у воркера повернув 1. Інакше бронь уже підтверджена — чіпати не можна.
/// Уся ця логіка — в Scripts/release.lua.
/// </summary>
public sealed class ExpiredHoldsSweeper(
    IConnectionMultiplexer redis,
    IOptions<SweeperOptions> options,
    TimeProvider time,
    ILogger<ExpiredHoldsSweeper> logger) : BackgroundService
{
    private static readonly string ReleaseScript = LoadScript("release.lua");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.IntervalSeconds));

        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                var released = await ReleaseExpiredAsync();
                if (released > 0)
                    logger.LogInformation("Released {Count} expired holds", released);
            }
            // Redis може бути тимчасово недоступний — спробуємо на наступному такті.
            catch (Exception ex)
            {
                logger.LogWarning("Failed to release expired holds: {Message}", ex.Message);
            }
        }
    }

    /// <summary>
    /// Звільняє всі прострочені на цей момент броні порціями по BatchSize:
    /// один виклик скрипта лишається коротким і надовго не блокує Redis для Booking API.
    /// </summary>
    private async Task<long> ReleaseExpiredAsync()
    {
        var db = redis.GetDatabase();
        var now = time.GetUtcNow().ToUnixTimeMilliseconds();
        var batchSize = options.Value.BatchSize;

        long total = 0, released;
        do
        {
            released = (long)await db.ScriptEvaluateAsync(
                ReleaseScript,
                [RedisKeys.ExpiringHolds],
                [now, batchSize]);
            total += released;
        }
        while (released == batchSize);

        return total;
    }

    private static string LoadScript(string fileName)
    {
        var assembly = typeof(ExpiredHoldsSweeper).Assembly;
        var resource = assembly.GetManifestResourceNames().Single(n => n.EndsWith("." + fileName, StringComparison.Ordinal));
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
