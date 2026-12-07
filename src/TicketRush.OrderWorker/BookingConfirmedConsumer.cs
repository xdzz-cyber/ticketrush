using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using TicketRush.OrderWorker.Data;
using TicketRush.Shared.Messages;

namespace TicketRush.OrderWorker;

/// <summary>
/// Споживає <see cref="BookingConfirmed"/> з черги <see cref="BookingConfirmed.QueueName"/>,
/// імітує оплату і зберігає замовлення в PostgreSQL.
/// Повідомлення: JSON, серіалізація через <see cref="MessageJson.Options"/>, MessageId = ReservationId.
///
/// Ack надсилається лише після запису в БД, тому при падінні воркера повідомлення не губиться,
/// а доставляється ще раз. Повторна доставка безпечна: на одну бронь — одне замовлення.
/// </summary>
public sealed class BookingConfirmedConsumer(
    IServiceScopeFactory scopeFactory,
    IOptions<RabbitMqOptions> options,
    TimeProvider time,
    ILogger<BookingConfirmedConsumer> logger) : BackgroundService
{
    private static readonly TimeSpan PaymentDuration = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan ConnectRetryDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan RequeueDelay = TimeSpan.FromSeconds(2);

    /// <summary>Що зробити з повідомленням після обробки.</summary>
    private enum Outcome
    {
        Done,    // ack
        Discard, // nack без requeue: повтор нічого не змінить
        Retry,   // nack з requeue: тимчасова помилка
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using var connection = await ConnectAsync(stoppingToken);

        // Скільки повідомлень обробляється паралельно: інакше "оплата" по 50 мс дала б лише 20 замовлень/с.
        var prefetch = options.Value.PrefetchCount;
        await using var channel = await connection.CreateChannelAsync(
            new CreateChannelOptions(
                publisherConfirmationsEnabled: false,
                publisherConfirmationTrackingEnabled: false,
                consumerDispatchConcurrency: prefetch),
            stoppingToken);

        // Параметри черги мають збігатися з BookingPublisher, інакше PRECONDITION_FAILED.
        await channel.QueueDeclareAsync(BookingConfirmed.QueueName, durable: true, exclusive: false, autoDelete: false,
            cancellationToken: stoppingToken);
        // Брокер не віддає більше prefetch непідтверджених повідомлень одночасно.
        await channel.BasicQosAsync(prefetchSize: 0, prefetchCount: prefetch, global: false, stoppingToken);

        var consumer = new AsyncEventingBasicConsumer(channel);
        consumer.ReceivedAsync += async (_, delivery) =>
        {
            var outcome = await ProcessAsync(delivery.Body, stoppingToken);
            if (outcome == Outcome.Done)
                await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false);
            else
                await channel.BasicNackAsync(delivery.DeliveryTag, multiple: false, requeue: outcome == Outcome.Retry);
        };

        await channel.BasicConsumeAsync(BookingConfirmed.QueueName, autoAck: false, consumer, stoppingToken);
        logger.LogInformation("Consuming queue {Queue} (prefetch {Prefetch})", BookingConfirmed.QueueName, prefetch);

        // Тримаємо з'єднання відкритим, доки сервіс не зупинять.
        await Task.Delay(Timeout.Infinite, stoppingToken);
    }

    /// <summary>Чекає на RabbitMQ під час старту. Подальші обриви клієнт відновлює сам.</summary>
    private async Task<IConnection> ConnectAsync(CancellationToken stoppingToken)
    {
        var factory = new ConnectionFactory
        {
            HostName = options.Value.HostName,
            Port = options.Value.Port,
            UserName = options.Value.UserName,
            Password = options.Value.Password,
            ClientProvidedName = $"order-worker@{Environment.MachineName}",
        };

        while (true)
        {
            try
            {
                return await factory.CreateConnectionAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("RabbitMQ is not ready yet: {Message}", ex.Message);
                await Task.Delay(ConnectRetryDelay, stoppingToken);
            }
        }
    }

    private async Task<Outcome> ProcessAsync(ReadOnlyMemory<byte> body, CancellationToken stoppingToken)
    {
        var message = Parse(body.Span);
        if (message is null)
        {
            logger.LogError("Discarding invalid message: {Body}", Encoding.UTF8.GetString(body.Span));
            return Outcome.Discard;
        }

        try
        {
            await SaveOrderAsync(message, stoppingToken);
            return Outcome.Done;
        }
        // Інший обробник встиг записати це ж замовлення — повідомлення вже оброблене.
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            logger.LogInformation("Order for reservation {ReservationId} already exists", message.ReservationId);
            return Outcome.Done;
        }
        // Класи 22 (погані дані) і 23 (порушення обмежень, напр. неіснуюча подія) повтор не виправить.
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException db &&
                                           (db.SqlState.StartsWith("22") || db.SqlState.StartsWith("23")))
        {
            logger.LogError(ex.InnerException, "Discarding message for reservation {ReservationId}", message.ReservationId);
            return Outcome.Discard;
        }
        catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("Failed to save order {ReservationId}, will retry: {Message}",
                message.ReservationId, ex.GetBaseException().Message);
            // Пауза, щоб не крутити те саме повідомлення в циклі, поки БД недоступна.
            await Task.Delay(RequeueDelay, stoppingToken);
            return Outcome.Retry;
        }
    }

    /// <summary>null — якщо це не JSON або в ньому бракує обов'язкових полів.</summary>
    private static BookingConfirmed? Parse(ReadOnlySpan<byte> body)
    {
        try
        {
            var message = JsonSerializer.Deserialize<BookingConfirmed>(body, MessageJson.Options);
            return message is { EventId: > 0, Quantity: > 0, UserId.Length: > 0 } && message.ReservationId != Guid.Empty
                ? message
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task SaveOrderAsync(BookingConfirmed message, CancellationToken stoppingToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketRushDbContext>();

        // Перевірка до "оплати", щоб повторна доставка не списала гроші вдруге.
        if (await db.Orders.AnyAsync(o => o.ReservationId == message.ReservationId, stoppingToken))
            return;

        await Task.Delay(PaymentDuration, stoppingToken); // імітація звернення до платіжної системи

        db.Orders.Add(new OrderEntity
        {
            ReservationId = message.ReservationId,
            EventId = message.EventId,
            UserId = message.UserId,
            Quantity = message.Quantity,
            Status = "paid",
            ConfirmedAt = message.ConfirmedAt.ToUniversalTime(),
            PaidAt = time.GetUtcNow(),
        });
        await db.SaveChangesAsync(stoppingToken);
    }
}
