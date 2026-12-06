using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using RabbitMQ.Client;
using Ticket.Shared;

namespace Ticket.Api;

// Simplified reliable publisher: re-publishes Pending bookings until worker processes them.
// At-least-once delivery is safe because the worker checks the booking state under a DB lock.
public sealed class PendingBookingPublisher(IServiceScopeFactory scopes, IConfiguration config,
    ILogger<PendingBookingPublisher> logger) : BackgroundService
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
                    DispatchConsumersAsync = true
                };
                using var connection = factory.CreateConnection();
                using var channel = connection.CreateModel();
                channel.QueueDeclare(queue: "booking_requests", durable: true, exclusive: false,
                    autoDelete: false, arguments: null);
                channel.ConfirmSelect();
                while (!stoppingToken.IsCancellationRequested)
                {
                    using var scope = scopes.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<TicketDbContext>();
                    var ids = await db.Bookings.AsNoTracking()
                        .Where(x => x.Status == BookingStatus.Pending)
                        .OrderBy(x => x.Id).Select(x => x.Id)
                        .Take(100).ToListAsync(stoppingToken);
                    foreach (var id in ids)
                    {
                        var payload = JsonSerializer.Serialize(new BookingMessage(id));
                        var properties = channel.CreateBasicProperties();
                        properties.Persistent = true;
                        properties.ContentType = "application/json";
                        properties.MessageId = id.ToString();
                        channel.BasicPublish(exchange: "", routingKey: "booking_requests", mandatory: false,
                            basicProperties: properties, body: Encoding.UTF8.GetBytes(payload));
                        logger.LogInformation("Published booking {BookingId}", id);
                    }
                    if (ids.Count > 0 && !channel.WaitForConfirms(TimeSpan.FromSeconds(10)))
                        throw new IOException("RabbitMQ did not confirm publish");
                    await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Publisher unavailable; retrying in 5 seconds");
                try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }
    }
}
