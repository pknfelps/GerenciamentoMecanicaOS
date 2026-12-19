using Dapper;
using GerenciamentoMecanicaOS.Domain;
using GerenciamentoMecanicaOS.Infrastructure;
using Npgsql;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using System.Text.Json;

namespace GerenciamentoMecanicaOS.Tests;

public partial class OrdersFlowTests
{
    [Test]
    public async Task EveryCommittedTransitionHasOneEmailIntentWithoutReplicatingCustomerContact()
    {
        var id = await OpenOrderAsync([new(ServiceId, 1)]);
        await PatchAsync(id, "diagnosis/start", HttpStatusCode.NoContent);
        var operation = await LockDiagnosisAsync(id);
        var message = Guid.NewGuid();
        await ConsumeEmailSignalAsync(id, message, new(OrderSignalKind.QuoteIssued, 1, OperationId: operation));
        await ConsumeEmailSignalAsync(id, message, new(OrderSignalKind.QuoteIssued, 1, OperationId: operation));
        await ConsumeEmailSignalAsync(id, Guid.NewGuid(), new(OrderSignalKind.QuoteIssued, 1, OperationId: operation));

        await using var db = new NpgsqlConnection(initializerConnectionString);
        var counts = await db.QueryAsync<int>("""
            SELECT count(e.message_id)::int FROM order_status_history h
            LEFT JOIN order_outbox e ON e.order_id = h.order_id AND e.message_type = 'SendEmail'
              AND (e.payload->>'transition_id')::uuid = h.id
            WHERE h.order_id = @Id GROUP BY h.id ORDER BY h.id
            """, new { Id = id });
        Assert.That(counts, Has.All.EqualTo(1));
        var intents = await db.QueryAsync<string>(
            "SELECT payload::text FROM order_outbox WHERE order_id=@Id AND message_type='SendEmail'", new { Id = id });
        Assert.That(intents.Count(), Is.EqualTo(4));
        foreach (var body in intents)
        {
            using var intent = JsonDocument.Parse(body);
            Assert.That(intent.RootElement.GetProperty("customer_id").GetGuid(), Is.EqualTo(CustomerId));
            Assert.That(intent.RootElement.TryGetProperty("email", out _), Is.False);
        }
    }

    [Test]
    public async Task FailingToRecordEmailRollsBackStatusHistoryAndInboxBeforeRetry()
    {
        var id = await OpenOrderAsync([new(ServiceId, 1)]);
        await PatchAsync(id, "diagnosis/start", HttpStatusCode.NoContent);
        var operation = await LockDiagnosisAsync(id);
        var message = Guid.NewGuid();
        using var measurements = new OrderMetricRecorder();
        using var spans = new OrderTransitionRecording();
        await using var db = new NpgsqlConnection(initializerConnectionString);
        await db.ExecuteAsync($"ALTER TABLE order_outbox ADD CONSTRAINT reject_email_test CHECK (order_id <> '{id:D}' OR message_type <> 'SendEmail' OR payload->>'status' <> 'WaitingForApproval')");
        try
        {
            using var scope = host.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<PostgreSqlOrderStore>();
            Assert.ThrowsAsync<PostgresException>(async () => await store.ConsumeAsync(id, message,
                new(OrderSignalKind.QuoteIssued, 1, OperationId: operation), default));
            Assert.That(await db.QuerySingleAsync<string>("SELECT status FROM orders WHERE id=@Id", new { Id = id }), Is.EqualTo("WaitingForQuote"));
            Assert.That(await db.QuerySingleAsync<int>("SELECT count(*)::int FROM order_processed_messages WHERE message_id=@Message", new { Message = message }), Is.Zero);
            Assert.That(await db.QuerySingleAsync<int>("SELECT count(*)::int FROM order_status_history WHERE order_id=@Id AND new_status='WaitingForApproval'", new { Id = id }), Is.Zero);
        }
        finally { await db.ExecuteAsync("ALTER TABLE order_outbox DROP CONSTRAINT reject_email_test"); }
        Assert.That(measurements.Samples, Is.Empty, "Rollback cannot produce committed metrics.");
        Assert.That(spans.Spans, Is.Empty, "Rollback cannot produce a committed transition span.");
        await ConsumeEmailSignalAsync(id, message, new(OrderSignalKind.QuoteIssued, 1, OperationId: operation));
        await VerifyStatusAsync(id, "WaitingForApproval");
        Assert.That(measurements.Named("transitions").Count(), Is.EqualTo(1));
        Assert.That(spans.Spans, Has.Count.EqualTo(1));
        Assert.That(spans.Spans.Single().Tags["message_id"], Is.EqualTo(message.ToString()));
        Assert.That(await db.QuerySingleAsync<int>("SELECT count(*)::int FROM order_outbox WHERE order_id=@Id AND message_type='SendEmail' AND payload->>'status'='WaitingForApproval'", new { Id = id }), Is.EqualTo(1));
    }

    private async Task ConsumeEmailSignalAsync(Guid id, Guid message, OrderSignal signal)
    {
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<PostgreSqlOrderStore>().ConsumeAsync(id, message, signal, default);
    }
}
