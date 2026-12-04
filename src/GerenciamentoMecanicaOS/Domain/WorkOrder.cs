namespace GerenciamentoMecanicaOS.Domain;

public sealed class WorkOrder(
    OrderState state, IReadOnlyList<OrderItem> services, IReadOnlyList<OrderItem> materials, PendingReservation? pending)
{
    public OrderState State { get; private set; } = state;
    public IReadOnlyList<OrderItem> Services { get; private set; } = services;
    public IReadOnlyList<OrderItem> Materials { get; private set; } = materials;
    public PendingReservation? Pending { get; private set; } = pending;
    public OrderTransition? Transition { get; private set; }
    public OrderMessage? Message { get; private set; }

    public static WorkOrder Open(Guid customerId, Guid vehicleId, IReadOnlyList<OrderItem> services, IReadOnlyList<OrderItem> materials)
    {
        var order = new WorkOrder(new(Guid.NewGuid(), customerId, vehicleId, OrderStatus.Received, false, 0, null, null),
            services, materials, null);
        order.Transition = new(null, OrderStatus.Received, "OrderCreated");
        return order;
    }

    public void StartDiagnosis()
    {
        Require(OrderStatus.Received, "Só é possível iniciar o diagnóstico após o recebimento da ordem");
        Move(OrderStatus.InDiagnosis, "DiagnosisStarted");
    }

    public PendingReservation PrepareEdit(ReservationRequest request)
    {
        Require(OrderStatus.InDiagnosis, "O levantamento só pode ser alterado em diagnóstico");
        if (Pending is not null)
            return Retry(request);

        var changed = request.Action switch
        {
            ReservationAction.AddService => (Adjust(Services, request, false), Materials),
            ReservationAction.RemoveService => (Adjust(Services, request, true), Materials),
            ReservationAction.AddMaterial => (Services, Adjust(Materials, request, false)),
            ReservationAction.RemoveMaterial => (Services, Adjust(Materials, request, true)),
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        };
        return Pending = new(Guid.NewGuid(), request, changed.Item1, changed.Item2);
    }

    public PendingReservation? PrepareDiagnosisCompletion()
    {
        if (State.Status == OrderStatus.WaitingForQuote)
            return null;

        Require(OrderStatus.InDiagnosis, "Só é possível finalizar o diagnóstico enquanto a ordem estiver em diagnóstico");
        var request = new ReservationRequest(State.ReservationConfirmed ? ReservationAction.Lock : ReservationAction.Initialize);
        if (Pending is not null)
            return Retry(request);
        if (Services.Count == 0 && Materials.Count == 0)
            throw new OrderFailure(OrderFailureKind.Rule, "Adicione pelo menos um serviço ou material para concluir o diagnóstico");

        return Pending = new(Guid.NewGuid(), request, Services, Materials);
    }

    public void ApplyReservation(Guid operationId, bool confirmed)
    {
        var operation = Pending;
        if (operation is null || operation.OperationId != operationId)
            return;

        Pending = null;
        if (!confirmed)
            return;

        if (operation.Request.Action != ReservationAction.Lock)
        {
            Services = operation.Services;
            Materials = operation.Materials;
            State = State with { ReservationConfirmed = true };
            return;
        }

        State = State with { QuoteVersion = checked(State.QuoteVersion + 1), LockOperationId = operationId };
        Move(OrderStatus.WaitingForQuote, "DiagnosisCompleted");
        Message = new("GenerateQuote", State.QuoteVersion, operationId);
    }

    public SignalResult ApplySignal(OrderSignal signal)
    {
        if (signal.QuoteVersion != State.QuoteVersion || State.QuoteVersion == 0)
            return SignalResult.Obsolete;

        switch (signal.Kind)
        {
            case OrderSignalKind.QuoteIssued:
                if (!MatchesLock(signal) || State.Status != OrderStatus.WaitingForQuote)
                    return SignalResult.Obsolete;
                Move(OrderStatus.WaitingForApproval, "QuoteIssued");
                break;
            case OrderSignalKind.QuoteApproved:
                if (State.Status == OrderStatus.WaitingForQuote)
                    return SignalResult.AwaitingPrerequisite;
                if (State.Status != OrderStatus.WaitingForApproval || State.LockOperationId is null)
                    return SignalResult.Obsolete;
                State = State with { ApprovedQuoteVersion = signal.QuoteVersion };
                Move(OrderStatus.WaitingForExecution, "QuoteApproved");
                break;
            case OrderSignalKind.ReservationReleased:
            case OrderSignalKind.ReservationReopened:
                if (!MatchesLock(signal))
                    return SignalResult.Obsolete;
                if (State.Status == OrderStatus.WaitingForQuote)
                    return SignalResult.AwaitingPrerequisite;
                if (State.Status != OrderStatus.WaitingForApproval)
                    return SignalResult.Obsolete;
                var reopened = signal.Kind == OrderSignalKind.ReservationReopened;
                State = State with { ReservationConfirmed = reopened, LockOperationId = null };
                Move(reopened ? OrderStatus.InDiagnosis : OrderStatus.Finished,
                    reopened ? "ReservationReopened" : "BudgetRejected");
                break;
            case OrderSignalKind.ReservationCompensated:
                if (State.Status != OrderStatus.WaitingForQuote || !MatchesLock(signal) ||
                    signal.CompensationOutcome is not (ReservationCompensationOutcome.Reopened or ReservationCompensationOutcome.Absent))
                    return SignalResult.Obsolete;
                State = State with
                {
                    ReservationConfirmed = signal.CompensationOutcome == ReservationCompensationOutcome.Reopened,
                    LockOperationId = null
                };
                Move(OrderStatus.InDiagnosis, "ReservationCompensated");
                break;
            case OrderSignalKind.PaymentConfirmed:
                if (signal.ChargeId is not Guid charge || charge == Guid.Empty)
                    return SignalResult.Obsolete;
                if (State.LockOperationId is not null && State.Status is (OrderStatus.WaitingForQuote or
                    OrderStatus.WaitingForApproval or OrderStatus.WaitingForExecution or OrderStatus.InExecution))
                    return SignalResult.AwaitingPrerequisite;
                if (State.Status != OrderStatus.WaitingForPayment || State.ApprovedQuoteVersion != signal.QuoteVersion)
                    return SignalResult.Obsolete;
                Move(OrderStatus.WaitingForDelivery, "PaymentConfirmed", charge);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(signal));
        }
        return SignalResult.Applied;
    }

    public void StartExecution()
    {
        Require(OrderStatus.WaitingForExecution, "O orçamento aprovado é necessário para iniciar a execução");
        Move(OrderStatus.InExecution, "ExecutionStarted");
    }

    public void CompleteExecution()
    {
        Require(OrderStatus.InExecution, "Só é possível concluir o reparo enquanto a ordem estiver em execução");
        var quote = State.ApprovedQuoteVersion ?? throw new InvalidOperationException("Versão aprovada ausente.");
        var operation = State.LockOperationId ?? throw new InvalidOperationException("Bloqueio aprovado ausente.");
        Move(OrderStatus.WaitingForPayment, "ServiceCompleted");
        Message = new("RepairCompleted", quote, operation);
    }

    public void Deliver()
    {
        Require(OrderStatus.WaitingForDelivery, "O pagamento confirmado é necessário para entregar o veículo");
        Move(OrderStatus.Delivered, "VehicleDelivered");
    }

    private PendingReservation Retry(ReservationRequest request)
    {
        if (Pending is null || Pending.Request != request)
            throw new OrderFailure(OrderFailureKind.Conflict, "Há outra operação de reserva pendente", "RESERVATION_OPERATION_PENDING");

        return Pending;
    }

    private bool MatchesLock(OrderSignal signal) =>
        State.LockOperationId is not null && State.LockOperationId == signal.OperationId;

    private static IReadOnlyList<OrderItem> Adjust(IReadOnlyList<OrderItem> items, ReservationRequest request, bool remove)
    {
        if (request.ItemId == Guid.Empty || request.Quantity <= 0)
            throw new OrderFailure(OrderFailureKind.Invalid, "Informe um item válido e uma quantidade positiva");

        var existing = items.FirstOrDefault(item => item.Id == request.ItemId);
        var current = existing?.Quantity ?? 0;
        if (remove && existing is null)
            throw new OrderFailure(OrderFailureKind.NotFound, "Item não encontrado na ordem");
        if (remove && request.Quantity > current)
            throw new OrderFailure(OrderFailureKind.Rule, "Quantidade superior à disponível no levantamento");
        if (!remove && request.Quantity > int.MaxValue - current)
            throw new OrderFailure(OrderFailureKind.Invalid, "Quantidade superior ao limite permitido");

        var remaining = items.Where(item => item.Id != request.ItemId).ToList();
        var quantity = remove ? current - request.Quantity : current + request.Quantity;
        if (quantity > 0)
            remaining.Add(new(request.ItemId, quantity));
        return remaining;
    }

    private void Require(OrderStatus expected, string message)
    {
        if (State.Status != expected)
            throw new OrderFailure(OrderFailureKind.Rule, message);
    }

    private void Move(OrderStatus next, string reason, Guid? chargeId = null)
    {
        Transition = new(State.Status, next, reason, chargeId);
        State = State with { Status = next };
    }
}
