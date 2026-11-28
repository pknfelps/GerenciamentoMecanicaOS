namespace GerenciamentoMecanicaOS.Domain;

public enum OrderStatus
{
    Received,
    InDiagnosis,
    WaitingForQuote,
    WaitingForApproval,
    WaitingForExecution,
    InExecution,
    WaitingForPayment,
    WaitingForDelivery,
    Finished,
    Delivered
}

public sealed record OrderItem(Guid Id, int Quantity);

public sealed record OrderState(
    Guid Id, Guid CustomerId, Guid VehicleId, OrderStatus Status, bool ReservationConfirmed,
    int QuoteVersion, Guid? LockOperationId, int? ApprovedQuoteVersion);

public sealed record OrderTransition(OrderStatus? PreviousStatus, OrderStatus NewStatus, string Reason, Guid? ChargeId = null);

public enum OrderFailureKind { Invalid, NotFound, Forbidden, Conflict, Rule, Unavailable, Timeout }

public sealed class OrderFailure(OrderFailureKind kind, string message, string? code = null) : Exception(message)
{
    public OrderFailureKind Kind { get; } = kind;
    public string? Code { get; } = code;
}
