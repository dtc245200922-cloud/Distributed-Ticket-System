using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Ticket.Shared;

namespace Ticket.Worker;

public sealed class BookingConsumer(IServiceScopeFactory scopes, IConfiguration config,
    ILogger<BookingConsumer> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var factory = new ConnectionFactory
                {
                    HostName = config["RabbitMQ:Host"] ?? "localhost",
                    Port = config.GetValue<int?>("RabbitMQ:Port") ?? 5672,
                    UserName = config["RabbitMQ:User"] ?? "guest",
                    Password = config["RabbitMQ:Password"] ?? "guest",
                    DispatchConsumersAsync = true,
                    AutomaticRecoveryEnabled = false
                };
                using var connection = factory.CreateConnection();
                using var channel = connection.CreateModel();
                channel.QueueDeclare(queue: "booking_requests", durable: true,
                    exclusive: false, autoDelete: false, arguments: null);
                channel.BasicQos(prefetchSize: 0, prefetchCount: 1, global: false);
                var consumer = new AsyncEventingBasicConsumer(channel);
                consumer.Received += async (_, delivery) =>
                {
                    try
                    {
                        var message = JsonSerializer.Deserialize<BookingMessage>(delivery.Body.Span);
                        if (message is null || message.BookingId < 1)
                            throw new JsonException("Invalid message");
                        await ProcessAsync(message.BookingId, stoppingToken);
                        channel.BasicAck(delivery.DeliveryTag, multiple: false);
                    }
                    catch (JsonException ex)
                    {
                        logger.LogError(ex, "Malformed booking message; discarding");
                        channel.BasicReject(delivery.DeliveryTag, requeue: false);
                    }
                    catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
                    catch (Exception ex)
                    {
                        logger.LogError(ex, "Transient processing failure; requeue booking");
                        try { channel.BasicNack(delivery.DeliveryTag, false, requeue: true); }
                        catch (Exception ackEx) { logger.LogWarning(ackEx, "Connection dropped during NACK"); }
                        await Task.Delay(1000);
                    }
                };
                channel.BasicConsume(queue: "booking_requests", autoAck: false, consumer: consumer);
                logger.LogInformation("Worker consuming booking_requests");
                while (!stoppingToken.IsCancellationRequested && connection.IsOpen && channel.IsOpen)
                    await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex) { logger.LogWarning(ex, "Worker reconnecting in 5 seconds"); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task ProcessAsync(int bookingId, CancellationToken cancellationToken)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TicketDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // SELECT FOR UPDATE locks this booking to make duplicate messages safe.
        var booking = await db.Bookings
            .FromSqlInterpolated($"SELECT * FROM \"Bookings\" WHERE \"Id\" = {bookingId} FOR UPDATE")
            .SingleOrDefaultAsync(cancellationToken);
        if (booking is null)
        {
            logger.LogWarning("Unknown booking {BookingId}", bookingId);
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        if (booking.Status != BookingStatus.Pending)
        {
            logger.LogInformation("Booking {BookingId} already processed: {Status}", bookingId, booking.Status);
            await transaction.CommitAsync(cancellationToken);
            return;
        }
        // Atomic conditional decrement prevents overselling under parallel requests.
        var reserved = await db.Events.Where(e => e.Id == booking.EventId && e.AvailableTickets > 0)
            .ExecuteUpdateAsync(setters => setters.SetProperty(e => e.AvailableTickets,
                e => e.AvailableTickets - 1), cancellationToken);
        booking.Status = reserved == 1 ? BookingStatus.Confirmed : BookingStatus.Rejected;
        booking.ProcessedAtUtc = DateTime.UtcNow;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        logger.LogInformation("Processed booking {BookingId} => {Status}", bookingId, booking.Status);
    }
}
