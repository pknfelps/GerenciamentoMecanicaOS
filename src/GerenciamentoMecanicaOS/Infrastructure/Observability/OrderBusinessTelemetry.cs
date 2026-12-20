using System.Diagnostics;
using GerenciamentoMecanica.Observability;
using System.Diagnostics.Metrics;
using GerenciamentoMecanicaOS.Domain;

namespace GerenciamentoMecanicaOS.Infrastructure.Observability;

internal sealed record CommittedOrderTransition(Guid Id, Guid OrderId, int Sequence, OrderTransition Change,
    DateTime OccurredAt, int? QuoteVersion, Guid? OperationId, Guid? MessageId);

internal sealed record OrderMetricHistory(int Sequence, string Status, DateTime OccurredAt, string Reason);

// Owned by the host's IMeterFactory. No business IDs or free text are metric dimensions.
public sealed class OrderBusinessTelemetry
{
    internal const string MeterName = "Mecanica.Orders";
    private static readonly ActivitySource Source = new(MeterName);
    private readonly Counter<long> created;
    private readonly Counter<long> transitions;
    private readonly Histogram<double> stageDuration;
    private readonly Histogram<double> serviceDuration;
    private readonly Counter<long> telemetryFailures;

    public OrderBusinessTelemetry(IMeterFactory factory)
    {
        var meter = factory.Create(MeterName);
        created = meter.CreateCounter<long>("mecanica.orders.created", "{order}");
        transitions = meter.CreateCounter<long>("mecanica.orders.transitions", "{transition}");
        stageDuration = meter.CreateHistogram<double>("mecanica.orders.stage.duration", "s");
        serviceDuration = meter.CreateHistogram<double>("mecanica.orders.service.duration", "s");
        telemetryFailures = meter.CreateCounter<long>("mecanica.orders.telemetry.failures", "{failure}");
    }

    internal static string Stage(OrderStatus status) => status switch
    {
        OrderStatus.Received => "received", OrderStatus.InDiagnosis => "diagnosis",
        OrderStatus.WaitingForQuote => "quote_issue", OrderStatus.WaitingForApproval => "approval",
        OrderStatus.WaitingForExecution => "execution_wait", OrderStatus.InExecution => "execution",
        OrderStatus.WaitingForPayment => "payment", OrderStatus.WaitingForDelivery => "delivery_wait",
        OrderStatus.Finished => "finished", OrderStatus.Delivered => "delivered", _ => "other"
    };

    internal static string Outcome(string reason) => reason switch
    {
        "OrderCreated" => "created", "DiagnosisStarted" or "ExecutionStarted" => "started",
        "DiagnosisCompleted" or "ServiceCompleted" => "completed", "QuoteIssued" => "issued",
        "QuoteApproved" => "approved", "BudgetRejected" => "rejected", "ReservationReopened" => "reopened",
        "ReservationCompensated" => "compensated", "PaymentConfirmed" => "paid", "VehicleDelivered" => "delivered",
        _ => "other"
    };

    internal static Activity? StartTransition(CommittedOrderTransition transition)
    {
        var activity = Source.StartActivity("order transition", ActivityKind.Internal);
        activity?.SetTag("transition_id", transition.Id.ToString());
        activity?.SetTag("order_id", transition.OrderId.ToString());
        activity?.SetTag("sequence", transition.Sequence);
        activity?.SetTag("previous_status", transition.Change.PreviousStatus?.ToString());
        activity?.SetTag("new_status", transition.Change.NewStatus.ToString());
        activity?.SetTag("reason", transition.Change.Reason);
        activity?.SetTag("stage", Stage(transition.Change.NewStatus));
        activity?.SetTag("outcome", Outcome(transition.Change.Reason));
        if (transition.QuoteVersion is { } version) activity?.SetTag("quote_version", version);
        if (transition.OperationId is { } operation) activity?.SetTag("operation_id", operation.ToString());
        if (transition.MessageId is { } message) activity?.SetTag("message_id", message.ToString());
        if (transition.Change.ChargeId is { } charge) activity?.SetTag("charge_id", charge.ToString());
        activity?.SetStatus(ActivityStatusCode.Ok); // Business commit succeeded even if observation later fails.
        return activity;
    }

    internal void RecordCommitted(CommittedOrderTransition transition)
    {
        var change = transition.Change;
        if (change is { PreviousStatus: null, NewStatus: OrderStatus.Received, Reason: "OrderCreated" })
            created.Add(1, new KeyValuePair<string, object?>("outcome", "created"));
        transitions.Add(1, new("stage", Stage(change.NewStatus)), new("outcome", Outcome(change.Reason)),
            new("previous.status", change.PreviousStatus?.ToString() ?? "none"), new("status", change.NewStatus.ToString()));
    }

    private static string? CompletedStage(OrderTransition change) => change switch
    {
        { PreviousStatus: OrderStatus.InDiagnosis, NewStatus: OrderStatus.WaitingForQuote, Reason: "DiagnosisCompleted" } => "diagnosis",
        { PreviousStatus: OrderStatus.InExecution, NewStatus: OrderStatus.WaitingForPayment, Reason: "ServiceCompleted" } => "execution",
        { PreviousStatus: OrderStatus.WaitingForDelivery, NewStatus: OrderStatus.Delivered, Reason: "VehicleDelivered" } => "delivery_wait",
        _ => null
    };

    internal bool NeedsDuration(CommittedOrderTransition transition) =>
        (stageDuration.Enabled && CompletedStage(transition.Change) is not null) ||
        (serviceDuration.Enabled && CompletedStage(transition.Change) == "execution");

    internal void RecordDurations(CommittedOrderTransition transition, IReadOnlyList<OrderMetricHistory> history)
    {
        var stage = CompletedStage(transition.Change);
        if (stage is null) return;
        var origin = history.SingleOrDefault(row => row.Sequence == 1);
        var previous = history.SingleOrDefault(row => row.Sequence == transition.Sequence - 1);
        var current = history.SingleOrDefault(row => row.Sequence == transition.Sequence);
        if (origin is not { Status: "Received", Reason: "OrderCreated" } || previous is null || current is null ||
            previous.Status != transition.Change.PreviousStatus?.ToString() || current.Status != transition.Change.NewStatus.ToString() ||
            current.Reason != transition.Change.Reason || current.OccurredAt != transition.OccurredAt ||
            history.Any(row => row.OccurredAt.Kind != DateTimeKind.Utc || row.OccurredAt == DateTime.MinValue || row.OccurredAt == DateTime.MaxValue) ||
            origin.OccurredAt > previous.OccurredAt || previous.OccurredAt > current.OccurredAt)
            throw new InvalidOperationException("Histórico incompatível com a medição da etapa.");

        var seconds = (current.OccurredAt - previous.OccurredAt).TotalSeconds;
        if (stage == "delivery_wait")
            stageDuration.Record(seconds, new("stage", stage), new("outcome", "completed"), new("completion.reason", "service_completed"));
        else stageDuration.Record(seconds, new("stage", stage), new("outcome", "completed"));
        if (stage == "execution")
            serviceDuration.Record((current.OccurredAt - origin.OccurredAt).TotalSeconds,
                new KeyValuePair<string, object?>("outcome", "completed"));
    }

    internal void RecordFailure() => telemetryFailures.Add(1,
        new KeyValuePair<string, object?>("outcome", "failure"));
}
