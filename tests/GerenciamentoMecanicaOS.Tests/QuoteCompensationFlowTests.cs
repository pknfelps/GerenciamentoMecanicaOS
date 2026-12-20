using GerenciamentoMecanica.Observability;
using GerenciamentoMecanica.SignalTesting;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using GerenciamentoMecanicaOS.Domain;
using GerenciamentoMecanicaOS.Infrastructure.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace GerenciamentoMecanicaOS.Tests;

public partial class OrdersFlowTests
{
    [TestCase("REOPENED", true)]
    [TestCase("ABSENT", false)]
    [Category("AwsEmulator")]
    public async Task MatchingCompensationLetsTheMechanicRequestANewQuote(string outcome, bool reservationExists)
    {
        await using var transport = await SagaInboxTransport.OpenAsync("os");
        using var inbox = new SqsInbox(transport.Client, new("local-os"),
            host.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqsInbox>.Instance);
        using var measurements = new OrderMetricRecorder();
        using var signals = new SignalRecording();
        var orderId = await OpenOrderAsync([new(ServiceId, 1)]);
        var otherOrder = await OpenOrderAsync([new(ServiceId, 1)]);
        await PatchAsync(otherOrder, "diagnosis/start", HttpStatusCode.NoContent);
        await LockDiagnosisAsync(otherOrder);
        await PatchAsync(orderId, "diagnosis/start", HttpStatusCode.NoContent);
        var oldLock = await LockDiagnosisAsync(orderId);
        var operations = host.Dependencies.Operations.Count;
        var messageId = Guid.NewGuid();

        Task<bool> Poll() => inbox.PollOnceAsync(transport.QueueUrl, 1, default);
        async Task ReceiveAsync(string body)
        {
            await transport.SendAsync(body);
            Assert.That(await Poll(), Is.True);
            Assert.That(await Poll(), Is.False);
        }

        await ReceiveAsync(Compensation(otherOrder, Guid.NewGuid(), 1, oldLock, outcome));
        await VerifyStatusAsync(otherOrder, "WaitingForQuote");
        await ReceiveAsync(Compensation(orderId, Guid.NewGuid(), 1, Guid.NewGuid(), outcome));
        await ReceiveAsync(Compensation(orderId, Guid.NewGuid(), 2, oldLock, outcome));
        await VerifyStatusAsync(orderId, "WaitingForQuote");
        Assert.That(await LockDiagnosisAsync(orderId), Is.EqualTo(oldLock));
        Assert.That(host.Dependencies.Operations, Has.Count.EqualTo(operations));

        var confirmation = Compensation(orderId, messageId, 1, oldLock, outcome);
        await ReceiveAsync(confirmation);
        await VerifyStatusAsync(orderId, "InDiagnosis");
        await using var database = new NpgsqlConnection(connectionString);
        var afterCompensation = await database.QuerySingleAsync<(Guid? LockId, bool Confirmed, int Version)>(
            "SELECT lock_operation_id, reservation_confirmed, quote_version FROM orders WHERE id = @Id", new { Id = orderId });
        Assert.That(afterCompensation, Is.EqualTo(((Guid?)null, reservationExists, 1)));
        Assert.That(await database.ExecuteScalarAsync<int>(
            "SELECT quantity FROM order_services WHERE order_id = @Id AND service_id = @ServiceId",
            new { Id = orderId, ServiceId }), Is.EqualTo(1));

        await ReceiveAsync(confirmation);
        await ReceiveAsync(Compensation(orderId, Guid.NewGuid(), 1, oldLock, outcome));
        await VerifyStatusAsync(orderId, "InDiagnosis");

        var expectedAction = ReservationAction.Initialize;
        if (reservationExists)
        {
            using var edited = await client.PostAsJsonAsync($"/Orders/{orderId:D}/services", new { id = ServiceId, value = 1 });
            Assert.That(edited.StatusCode, Is.EqualTo(HttpStatusCode.OK), await edited.Content.ReadAsStringAsync());
            expectedAction = ReservationAction.AddService;
        }

        var newLock = await LockDiagnosisAsync(orderId);
        var retry = host.Dependencies.Operations.Skip(operations).ToArray();
        Assert.That(retry.Select(operation => operation.Request.Action), Is.EqualTo(new[] { expectedAction, ReservationAction.Lock }));
        Assert.That(retry[^1].Services, Is.EqualTo(new[] { new OrderItem(ServiceId, reservationExists ? 2 : 1) }));
        Assert.That(newLock, Is.Not.EqualTo(oldLock));

        await transport.VerifyRedriveAsync(confirmation, messageId, Poll);
        await ReceiveAsync(Compensation(orderId, Guid.NewGuid(), 1, oldLock, outcome));
        await VerifyStatusAsync(orderId, "WaitingForQuote");
        Assert.That(await ApplyAsync(orderId, new(OrderSignalKind.QuoteIssued, 2, newLock)), Is.EqualTo(SignalResult.Applied));
        await ReceiveAsync(Compensation(orderId, Guid.NewGuid(), 2, newLock, outcome));
        await VerifyStatusAsync(orderId, "WaitingForApproval");

        var transition = await database.QuerySingleAsync<(string Previous, string Next)>("""
            SELECT previous_status, new_status FROM order_status_history
            WHERE order_id = @Id AND reason = 'ReservationCompensated'
            """, new { Id = orderId });
        Assert.That(transition, Is.EqualTo(("WaitingForQuote", "InDiagnosis")));
        var requests = await database.QueryAsync<(int Version, Guid Operation)>("""
            SELECT (payload->>'quote_version')::int, (payload->>'operation_id')::uuid FROM order_outbox
            WHERE order_id = @Id AND message_type = 'GenerateQuote' ORDER BY 1
            """, new { Id = orderId });
        Assert.That(requests, Is.EqualTo(new[] { (1, oldLock), (2, newLock) }));
        var historyCount = await database.ExecuteScalarAsync<int>(
            "SELECT count(*)::int FROM order_status_history WHERE order_id = ANY(@Ids)", new { Ids = new[] { orderId, otherOrder } });
        Assert.That(measurements.Named("transitions").Count(), Is.EqualTo(historyCount));
        Assert.That(measurements.Named("stage.duration").Count(), Is.EqualTo(3));
        Assert.That(measurements.Named("telemetry.failures"), Is.Empty);
        Assert.That(signals.Count(OperationSignals.Events, "order.transition", "compensated"), Is.EqualTo(1));
        Assert.That(signals.Count(OperationSignals.TechnicalFailures, "order.transition"), Is.Zero);
        signals.Evidence("order-compensation-replayed-" + outcome);
        OrderMetricEvidence.Write("sqs-compensation-" + outcome, new { order_id = orderId, outcome, committed_history_count = historyCount,
            observed_transition_count = measurements.Named("transitions").Count(), metrics = measurements.Samples.ToArray() });
    }

    private static string Compensation(Guid orderId, Guid messageId, int version, Guid lockId, string outcome) =>
        JsonSerializer.Serialize(new
        {
            message_id = messageId, message_type = "ReservationCompensated", schema_version = 1, order_id = orderId,
            quote_version = version, lock_operation_id = lockId, outcome
        });
}
