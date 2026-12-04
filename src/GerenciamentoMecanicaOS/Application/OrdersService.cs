using GerenciamentoMecanicaOS.Domain;

namespace GerenciamentoMecanicaOS.Application;

public sealed class OrdersService(IOrderStore store, IAttendance attendance, IReservations reservations,
    ILogger<OrdersService>? logger = null)
{
    public async Task<Guid> OpenAsync(Guid customerId, Guid vehicleId, IReadOnlyList<OrderItem> services,
        IReadOnlyList<OrderItem> materials, CancellationToken cancellationToken)
    {
        if (customerId == Guid.Empty || vehicleId == Guid.Empty)
            throw new OrderFailure(OrderFailureKind.Invalid, "Informe a identificação do cliente e do veículo");
        ValidateItems(services);
        ValidateItems(materials);

        var customer = await attendance.GetCustomerAsync(customerId, cancellationToken);
        if (customer is null || customer.Id != customerId)
            throw new OrderFailure(OrderFailureKind.NotFound, "Cliente não encontrado");
        if (customer.Status != "Active")
            throw new OrderFailure(OrderFailureKind.Forbidden, "O cliente precisa estar ativo para abrir uma ordem");

        var vehicle = await attendance.GetVehicleAsync(vehicleId, cancellationToken);
        if (vehicle is null || vehicle.Id != vehicleId)
            throw new OrderFailure(OrderFailureKind.NotFound, "Veículo não encontrado");
        if (string.IsNullOrEmpty(customer.Document) || vehicle.CustomerDocument != customer.Document)
            throw new OrderFailure(OrderFailureKind.Invalid, "O veículo informado não pertence ao cliente");

        var order = WorkOrder.Open(customerId, vehicleId, services, materials);
        await store.CreateAsync(order, cancellationToken);
        return order.State.Id;
    }

    public async Task<OrderStatus> GetStatusAsync(Guid orderId, Guid? customerId, CancellationToken cancellationToken)
    {
        var order = await store.FindAsync(orderId, cancellationToken);
        if (order is null || (customerId.HasValue && order.CustomerId != customerId))
            throw new OrderFailure(OrderFailureKind.NotFound, "Ordem não encontrada");

        if (customerId is Guid owner)
        {
            var customer = await attendance.GetCustomerAsync(owner, cancellationToken);
            if (customer is null || customer.Id != owner)
                throw new OrderFailure(OrderFailureKind.NotFound, "Ordem não encontrada");
            if (customer.Status != "Active")
                throw new OrderFailure(OrderFailureKind.Forbidden, "Acesso não autorizado");
        }
        return order.Status;
    }

    public Task StartDiagnosisAsync(Guid orderId, CancellationToken cancellationToken) =>
        ChangeAsync(orderId, order => order.StartDiagnosis(), cancellationToken);

    public async Task EditAsync(Guid orderId, ReservationRequest request, CancellationToken cancellationToken)
    {
        var pending = await store.MutateAsync(orderId, order => order.PrepareEdit(request), cancellationToken);
        await ConfirmAsync(orderId, pending, cancellationToken);
    }

    public async Task CompleteDiagnosisAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var pending = await store.MutateAsync(orderId, order => order.PrepareDiagnosisCompletion(), cancellationToken);
        if (pending is null)
            return;

        await ConfirmAsync(orderId, pending, cancellationToken);
        if (pending.Request.Action == ReservationAction.Initialize)
        {
            var lockOperation = await store.MutateAsync(orderId, order => order.PrepareDiagnosisCompletion(), cancellationToken);
            if (lockOperation is not null)
                await ConfirmAsync(orderId, lockOperation, cancellationToken);
        }
    }

    public Task StartExecutionAsync(Guid orderId, CancellationToken cancellationToken) =>
        ChangeAsync(orderId, order => order.StartExecution(), cancellationToken);

    public Task CompleteExecutionAsync(Guid orderId, CancellationToken cancellationToken) =>
        ChangeAsync(orderId, order => order.CompleteExecution(), cancellationToken);

    public Task DeliverAsync(Guid orderId, CancellationToken cancellationToken) =>
        ChangeAsync(orderId, order => order.Deliver(), cancellationToken);

    public Task<SignalResult> ApplySignalAsync(Guid orderId, OrderSignal signal, CancellationToken cancellationToken) =>
        store.MutateAsync(orderId, order => order.ApplySignal(signal), cancellationToken);

    private Task ChangeAsync(Guid orderId, Action<WorkOrder> action, CancellationToken cancellationToken) =>
        store.MutateAsync(orderId, order =>
        {
            action(order);
            return true;
        }, cancellationToken);

    private async Task ConfirmAsync(Guid orderId, PendingReservation pending, CancellationToken cancellationToken)
    {
        ReservationResult result;
        try
        {
            result = await reservations.ApplyAsync(orderId, pending, cancellationToken);
        }
        catch (TimeoutException)
        {
            throw PendingConfirmation(orderId, pending);
        }

        if (!result.Confirmed && result.Rejection is null)
            throw PendingConfirmation(orderId, pending);

        await ChangeAsync(orderId, order => order.ApplyReservation(pending.OperationId, result.Confirmed), cancellationToken);
        if (!result.Confirmed)
        {
            logger?.LogWarning("Reserva recusada. OS {order_id}, operação {operation_id}, ação {action}, código {error_code}.",
                orderId, pending.OperationId, pending.Request.Action, result.Code);
            throw new OrderFailure(result.Rejection!.Value,
                result.Detail ?? "A operação foi recusada por Catálogo e Estoque", result.Code);
        }
    }

    private OrderFailure PendingConfirmation(Guid orderId, PendingReservation pending)
    {
        logger?.LogWarning("Confirmação da reserva pendente. OS {order_id}, operação {operation_id}, ação {action}, resultado {outcome}.",
            orderId, pending.OperationId, pending.Request.Action, "retry");
        return new(OrderFailureKind.Timeout, "A confirmação da reserva está pendente. Tente novamente.", "RESERVATION_CONFIRMATION_PENDING");
    }

    private static void ValidateItems(IReadOnlyList<OrderItem> items)
    {
        if (items.Any(item => item.Id == Guid.Empty || item.Quantity <= 0) || items.Select(item => item.Id).Distinct().Count() != items.Count)
            throw new OrderFailure(OrderFailureKind.Invalid, "Informe IDs únicos e quantidades positivas para os itens");
    }
}
