using Dapper;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using RabbitMQ.Client;
using System.Text;
using System.Text.Json;

namespace Transport;

public record Intent(Guid AttemptId, string ProductId, int Quantity);
public record Outcome(Guid AttemptId, string Status, Guid? ReservationId);
public static class Mail
{
    public const string Intents = "reserve.v1";
    public const string Outcomes = "reserved.v1";
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS outbox (
            id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            body text NOT NULL);
        """;
    public static Task Queue(NpgsqlConnection db, NpgsqlTransaction tx, object body) =>
        db.ExecuteAsync("INSERT INTO outbox(body) VALUES (@body)", new { body = JsonSerializer.Serialize(body) }, tx);
}

// Each service runs one relay. Publisher confirms precede deletion and consumer ACK follows commit.
public sealed class Relay(NpgsqlDataSource data, string broker, string incoming, string outgoing,
    Func<string, Task> receive, ILogger<Relay> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await Task.Yield();
        while (!stop.IsCancellationRequested)
        {
            try
            {
                var factory = new ConnectionFactory { Uri = new Uri(broker), AutomaticRecoveryEnabled = false };
                using var connection = factory.CreateConnection();
                using var channel = connection.CreateModel();
                foreach (var queue in new[] { incoming, outgoing })
                    channel.QueueDeclare(queue, durable: true, exclusive: false, autoDelete: false);
                channel.ConfirmSelect();
                while (!stop.IsCancellationRequested)
                {
                    await using var db = await data.OpenConnectionAsync(stop);
                    await using (var tx = await db.BeginTransactionAsync(stop))
                    {
                        var row = await db.QuerySingleOrDefaultAsync<Envelope>(
                            "SELECT id, body FROM outbox ORDER BY id LIMIT 1 FOR UPDATE SKIP LOCKED", transaction: tx);
                        if (row != null)
                        {
                            var props = channel.CreateBasicProperties();
                            props.Persistent = true;
                            channel.BasicPublish("", outgoing, props, Encoding.UTF8.GetBytes(row.Body));
                            channel.WaitForConfirmsOrDie(TimeSpan.FromSeconds(5));
                            await db.ExecuteAsync("DELETE FROM outbox WHERE id=@Id", row, tx);
                        }
                        await tx.CommitAsync(stop);
                    }
                    var message = channel.BasicGet(incoming, autoAck: false);
                    if (message != null)
                    {
                        await receive(Encoding.UTF8.GetString(message.Body.Span));
                        channel.BasicAck(message.DeliveryTag, false);
                    }
                    else await Task.Delay(150, stop);
                }
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                log.LogWarning("Relay retry after {Kind}", ex.GetType().Name);
                await Task.Delay(1000, stop);
            }
        }
    }
    private sealed class Envelope { public long Id { get; set; } public string Body { get; set; } = ""; }
}
