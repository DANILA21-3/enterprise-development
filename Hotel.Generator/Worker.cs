using System.Text.Json;
using Bogus;
using Hotel.Contracts.Request;
using RabbitMQ.Client;

namespace Hotel.Generator;

/// <summary>
/// Генератор запросов на создание бронирований для отправки в RabbitMQ
/// </summary>
public sealed class Worker(
    IConnection connection,
    ILogger<Worker> logger) : BackgroundService
{
    private const string QueueName = "hotel-bookings";

    private readonly Faker<BookingRequest> _bookingFaker = new Faker<BookingRequest>()
        .RuleFor(b => b.DateArrival, f => f.Date.Soon(30).Date)
        .RuleFor(b => b.DayCount, f => f.Random.Int(1, 14))
        .RuleFor(b => b.ClientId, f => f.Random.Int(1, 10))
        .RuleFor(b => b.RoomId, f => f.Random.Int(1, 15));

    /// <summary>
    /// Выполнение фонового процесса генерации и отправки сообщений
    /// </summary>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        IChannel? channel = null;

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var request = _bookingFaker.Generate();
                var body = JsonSerializer.SerializeToUtf8Bytes(request);
                var published = false;

                while (!stoppingToken.IsCancellationRequested && !published)
                {
                    try
                    {
                        if (channel is null || channel.IsClosed)
                        {
                            if (channel is not null)
                                await channel.DisposeAsync();

                            channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);
                            await channel.QueueDeclareAsync(
                                queue: QueueName,
                                durable: true,
                                exclusive: false,
                                autoDelete: false,
                                cancellationToken: stoppingToken);
                        }

                        await channel.BasicPublishAsync(
                            exchange: string.Empty,
                            routingKey: QueueName,
                            mandatory: false,
                            basicProperties: new BasicProperties { Persistent = true },
                            body: body,
                            cancellationToken: stoppingToken);

                        published = true;

                        logger.LogInformation(
                            "Booking queued: ClientId = {ClientId}, RoomId = {RoomId}, DateArrival = {DateArrival:yyyy-MM-dd}, DayCount = {DayCount}",
                            request.ClientId,
                            request.RoomId,
                            request.DateArrival,
                            request.DayCount);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogWarning(ex, "Publish failed. Reconnecting in 5 seconds");

                        if (channel is not null)
                        {
                            await channel.DisposeAsync();
                            channel = null;
                        }

                        await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                    }
                }

                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
        finally
        {
            if (channel is not null)
                await channel.DisposeAsync();
        }
    }
}
