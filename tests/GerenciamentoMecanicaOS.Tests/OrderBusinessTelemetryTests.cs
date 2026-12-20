using System.Diagnostics;
using System.Net;
using Dapper;
using GerenciamentoMecanicaOS.Domain;
using GerenciamentoMecanicaOS.Infrastructure;
using GerenciamentoMecanicaOS.Infrastructure.Observability;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace GerenciamentoMecanicaOS.Tests;

public partial class OrdersFlowTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task CommittedBusinessSignalsMatchHistoryWithoutCountingRedelivery(bool zero)
    {
        using var measurements = new OrderMetricRecorder();
        using var spans = new OrderTransitionRecording();
        using var parent = new Activity("synthetic-order-flow").SetIdFormat(ActivityIdFormat.W3C).Start();
        var id = await OpenOrderAsync([new(ServiceId, 1)]);
        void Advance(int seconds) => host.Clock.Advance(TimeSpan.FromSeconds(zero ? 0 : seconds));
        Advance(2);
        await PatchAsync(id, "diagnosis/start", HttpStatusCode.NoContent);
        Advance(10);
        var operation = await LockDiagnosisAsync(id);
        Advance(7);
        var issuedMessage = Guid.NewGuid();
        Assert.That(await ConsumeObservedAsync(id, issuedMessage, new(OrderSignalKind.QuoteIssued, 1, operation)), Is.EqualTo(SignalResult.Applied));
        var count = measurements.Samples.Count;
        Assert.That(await ConsumeObservedAsync(id, issuedMessage, new(OrderSignalKind.QuoteIssued, 1, operation)), Is.EqualTo(SignalResult.Obsolete));
        Assert.That(await ConsumeObservedAsync(id, Guid.NewGuid(), new(OrderSignalKind.QuoteIssued, 1, operation)), Is.EqualTo(SignalResult.Obsolete));
        Assert.That(measurements.Samples.Count, Is.EqualTo(count));
        Advance(11);
        await ConsumeObservedAsync(id, Guid.NewGuid(), new(OrderSignalKind.QuoteApproved, 1));
        Advance(13);
        await PatchAsync(id, "execution/start", HttpStatusCode.NoContent);
        Advance(20);
        await PatchAsync(id, "execution/complete", HttpStatusCode.NoContent);
        Advance(30);
        var charge = Guid.NewGuid();
        var payment = Guid.NewGuid();
        await ConsumeObservedAsync(id, payment, new(OrderSignalKind.PaymentConfirmed, 1, ChargeId: charge));
        await ConsumeObservedAsync(id, payment, new(OrderSignalKind.PaymentConfirmed, 1, ChargeId: charge));
        Advance(40);
        await PatchAsync(id, "delivery", HttpStatusCode.NoContent);

        await using var db = new NpgsqlConnection(connectionString);
        var history = (await db.QueryAsync<OrderMetricHistory>("""
            SELECT sequence AS "Sequence", new_status AS "Status", occurred_at AS "OccurredAt", reason AS "Reason"
            FROM order_status_history WHERE order_id=@Id ORDER BY sequence
            """, new { Id = id })).ToArray();
        Assert.That(measurements.Named("created").Sum(sample => sample.Value), Is.EqualTo(1));
        Assert.That(measurements.Named("transitions").Count(), Is.EqualTo(history.Length).And.EqualTo(9));
        Assert.That(measurements.Named("transitions").Select(sample => sample.Tags["status"]), Is.EqualTo(history.Select(row => row.Status)));
        Assert.That(measurements.Named("stage.duration").Select(sample => (sample.Tags["stage"], sample.Value)),
            Is.EqualTo(new[] { ((object?)"diagnosis", zero ? 0d : 10d), ("execution", zero ? 0d : 20d), ("delivery_wait", zero ? 0d : 40d) }));
        Assert.That(measurements.Named("service.duration").Single().Value, Is.EqualTo(zero ? 0 : 63));
        Assert.That(measurements.Named("telemetry.failures"), Is.Empty);
        Assert.That(measurements.Samples.SelectMany(sample => sample.Tags.Keys),
            Is.All.Matches<string>(key => new[] { "stage", "outcome", "previous.status", "status", "completion.reason" }.Contains(key)));
        Assert.That(spans.Spans, Has.Count.EqualTo(history.Length));
        Assert.That(spans.Spans.Select(span => span.Tags["order_id"]), Is.All.EqualTo(id.ToString()));
        Assert.That(spans.Spans.Select(span => span.Tags["sequence"]), Is.EqualTo(Enumerable.Range(1, 9)));
        Assert.That(spans.Spans.Select(span => span.Status), Is.All.EqualTo("Ok"));
        Assert.That(spans.Spans.Single(span => Equals(span.Tags["reason"], "PaymentConfirmed")).Tags["charge_id"], Is.EqualTo(charge.ToString()));
        Assert.That(spans.Spans.Single(span => Equals(span.Tags["reason"], "QuoteIssued")).Tags["message_id"], Is.EqualTo(issuedMessage.ToString()));
        await using var reference = await db.QueryMultipleAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Req1005OrderStages.sql")), new { OrderId = id });
        var status = await reference.ReadSingleAsync<(Guid Id, string Status)>();
        var durations = (await reference.ReadAsync<(string Stage, double Seconds)>()).ToArray();
        var counts = (await reference.ReadAsync<(string Status, long Orders)>()).ToArray();
        Assert.That(status, Is.EqualTo((id, "Delivered")));
        Assert.That(durations.ToDictionary(row => row.Stage, row => row.Seconds), Is.EquivalentTo(new Dictionary<string, double>
        {
            ["diagnosis"] = zero ? 0 : 10, ["execution"] = zero ? 0 : 20,
            ["delivery_wait"] = zero ? 0 : 40, ["service"] = zero ? 0 : 63
        }));
        Assert.That(counts.Single(row => row.Status == "Delivered").Orders, Is.GreaterThanOrEqualTo(1));
        OrderMetricEvidence.Write(zero ? "committed-flow-zero" : "committed-flow", new { order_id = id, history,
            metrics = measurements.Samples.ToArray(), spans = spans.Spans,
            sql_reference = new { status = status.Status, durations = durations.Select(row => new { stage = row.Stage, seconds = row.Seconds }),
                state_counts = counts.Select(row => new { status = row.Status, orders = row.Orders }) } });
    }

    [Test]
    public async Task ReopenedDiagnosisMeasuresTheNewCycleAndRejectionDoesNotFinishARepair()
    {
        using var measurements = new OrderMetricRecorder();
        var id = await OpenOrderAsync([new(ServiceId, 1)]);
        await PatchAsync(id, "diagnosis/start", HttpStatusCode.NoContent);
        host.Clock.Advance(TimeSpan.FromSeconds(5));
        var first = await LockDiagnosisAsync(id);
        host.Clock.Advance(TimeSpan.FromSeconds(100));
        await ConsumeObservedAsync(id, Guid.NewGuid(), new(OrderSignalKind.QuoteIssued, 1, first));
        host.Clock.Advance(TimeSpan.FromSeconds(200));
        await ConsumeObservedAsync(id, Guid.NewGuid(), new(OrderSignalKind.ReservationReopened, 1, first));
        host.Clock.Advance(TimeSpan.FromSeconds(7));
        var second = await LockDiagnosisAsync(id);
        await ConsumeObservedAsync(id, Guid.NewGuid(), new(OrderSignalKind.QuoteIssued, 2, second));
        await ConsumeObservedAsync(id, Guid.NewGuid(), new(OrderSignalKind.ReservationReleased, 2, second));
        await VerifyStatusAsync(id, "Finished");
        Assert.That(measurements.Named("stage.duration").Select(sample => sample.Value), Is.EqualTo(new[] { 5d, 7d }));
        Assert.That(measurements.Named("stage.duration").Select(sample => sample.Tags["stage"]), Is.All.EqualTo("diagnosis"));
        Assert.That(measurements.Named("service.duration"), Is.Empty);
        Assert.That(measurements.Named("transitions").Last().Tags["outcome"], Is.EqualTo("rejected"));
        OrderMetricEvidence.Write("reopened-diagnosis", new { order_id = id, metrics = measurements.Samples.ToArray() });
    }

    [Test]
    public async Task RecreatingTheHostAndRedeliveringDoesNotReplayCommittedMetrics()
    {
        using var measurements = new OrderMetricRecorder();
        var id = await OpenOrderAsync([new(ServiceId, 1)]);
        await PatchAsync(id, "diagnosis/start", HttpStatusCode.NoContent);
        var operation = await LockDiagnosisAsync(id);
        var message = Guid.NewGuid();
        var signal = new OrderSignal(OrderSignalKind.QuoteIssued, 1, operation);
        await ConsumeObservedAsync(id, message, signal);
        var count = measurements.Samples.Count;
        using var restarted = new TestHost(connectionString);
        using var restartedClient = restarted.CreateClient();
        using var scope = restarted.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<PostgreSqlOrderStore>();
        Assert.That(await store.ConsumeAsync(id, message, signal, default), Is.EqualTo(SignalResult.Obsolete));
        Assert.That(await store.ConsumeAsync(id, Guid.NewGuid(), signal, default), Is.EqualTo(SignalResult.Obsolete));
        Assert.That(measurements.Samples.Count, Is.EqualTo(count));
    }

    [Test]
    public async Task AnObserverFailureDoesNotTurnTheCommittedOperationIntoARetry()
    {
        using var measurements = new OrderMetricRecorder();
        var id = await OpenOrderAsync([new(ServiceId, 1)]);
        measurements.AfterMeasurement = sample =>
        {
            if (sample.Name == "mecanica.orders.transitions") throw new InvalidOperationException("synthetic-observer-failure");
        };
        await PatchAsync(id, "diagnosis/start", HttpStatusCode.NoContent);
        await VerifyStatusAsync(id, "InDiagnosis");
        Assert.That(measurements.Named("telemetry.failures").Sum(sample => sample.Value), Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MissingTelemetryReadAccessNeverChangesCommitAndDisabledDurationsDoNotRead(bool durations)
    {
        using var measurements = new OrderMetricRecorder(durations);
        var id = await OpenOrderAsync([new(ServiceId, 1)]);
        await PatchAsync(id, "diagnosis/start", HttpStatusCode.NoContent);
        var operation = await LockDiagnosisAsync(id);
        await ConsumeObservedAsync(id, Guid.NewGuid(), new(OrderSignalKind.QuoteIssued, 1, operation));
        await ConsumeObservedAsync(id, Guid.NewGuid(), new(OrderSignalKind.QuoteApproved, 1));
        await PatchAsync(id, "execution/start", HttpStatusCode.NoContent);
        measurements.Samples.Clear();
        await using var administrator = new NpgsqlConnection(initializerConnectionString);
        await administrator.OpenAsync();
        measurements.AfterMeasurement = sample =>
        {
            if (sample.Name == "mecanica.orders.transitions" && Equals(sample.Tags["status"], "WaitingForPayment"))
                administrator.Execute("REVOKE SELECT ON order_status_history FROM mecanica_os_app");
        };
        try { await PatchAsync(id, "execution/complete", HttpStatusCode.NoContent); }
        finally { await administrator.ExecuteAsync("GRANT SELECT ON order_status_history TO mecanica_os_app"); }
        await VerifyStatusAsync(id, "WaitingForPayment");
        Assert.That(measurements.Named("stage.duration"), Is.Empty);
        Assert.That(measurements.Named("service.duration"), Is.Empty);
        Assert.That(measurements.Named("telemetry.failures").Sum(sample => sample.Value), Is.EqualTo(durations ? 1 : 0));
        OrderMetricEvidence.Write("duration-read-" + durations, new { order_id = id, duration_instruments_enabled = durations,
            confirmed_status = "WaitingForPayment", metrics = measurements.Samples.ToArray() });
    }

    private async Task<SignalResult> ConsumeObservedAsync(Guid id, Guid messageId, OrderSignal signal)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PostgreSqlOrderStore>().ConsumeAsync(id, messageId, signal, default);
    }
}

[TestFixture, NonParallelizable]
public sealed class OrderDurationValidationTests
{
    [TestCase("missing-origin")]
    [TestCase("missing-previous")]
    [TestCase("backwards")]
    [TestCase("non-utc")]
    public void IncompleteOrInvalidHistoryDoesNotBecomeAnArtificialZero(string failure)
    {
        using var measurements = new OrderMetricRecorder();
        using var services = new ServiceCollection().AddMetrics().AddSingleton<OrderBusinessTelemetry>().BuildServiceProvider();
        var metrics = services.GetRequiredService<OrderBusinessTelemetry>();
        var now = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        var history = new List<OrderMetricHistory> { new(1, "Received", now.AddSeconds(-10), "OrderCreated"),
            new(2, "InDiagnosis", now.AddSeconds(-5), "DiagnosisStarted"), new(3, "WaitingForQuote", now, "DiagnosisCompleted") };
        var transition = new CommittedOrderTransition(Guid.NewGuid(), Guid.NewGuid(), 3,
            new(OrderStatus.InDiagnosis, OrderStatus.WaitingForQuote, "DiagnosisCompleted"), now, 1, Guid.NewGuid(), Guid.NewGuid());
        if (failure == "missing-origin") history.RemoveAt(0);
        if (failure == "missing-previous") history.RemoveAt(1);
        if (failure == "backwards") history[1] = history[1] with { OccurredAt = now.AddSeconds(1) };
        if (failure == "non-utc") history[1] = history[1] with { OccurredAt = DateTime.SpecifyKind(now.AddSeconds(-5), DateTimeKind.Unspecified) };
        Assert.Throws<InvalidOperationException>(() => metrics.RecordDurations(transition, history));
        Assert.That(measurements.Named("stage.duration"), Is.Empty);
        Assert.That(measurements.Named("service.duration"), Is.Empty);
    }
}
