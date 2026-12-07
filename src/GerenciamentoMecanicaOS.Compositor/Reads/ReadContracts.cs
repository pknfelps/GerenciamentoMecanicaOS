namespace GerenciamentoMecanicaOS.Compositor.Reads;

public interface IOrderReader
{
    Task<bool> IsReadyAsync(CancellationToken cancellationToken);
    Task<OrderReadModel?> FindAsync(Guid orderId, CancellationToken cancellationToken);
    Task<OrderSummaryReadPage> ListOperationalAsync(int page, int pageSize, CancellationToken cancellationToken);
    Task<OrderSummaryReadPage> FindByVehicleAsync(Guid vehicleId, int page, int pageSize, CancellationToken cancellationToken);
}

public interface IAttendanceReader
{
    Task<CustomerReadModel?> FindCustomerAsync(Guid customerId, CancellationToken cancellationToken);
    Task<VehicleReadModel?> FindVehicleAsync(Guid vehicleId, CancellationToken cancellationToken);
    Task<VehicleReadModel?> FindVehicleByPlateAsync(string licensePlate, CancellationToken cancellationToken);
    Task<VehicleLookupReadModel> LookupVehiclesAsync(IReadOnlyList<Guid> vehicleIds, CancellationToken cancellationToken);
}

public interface IReservationReader
{
    Task<ReservationReadModel?> FindAsync(Guid orderId, CancellationToken cancellationToken);
}

public interface IPaymentReader
{
    Task<PaymentDetailsReadModel> GetAsync(Guid orderId, CancellationToken cancellationToken);
}

public sealed record OrderReadModel(
    Guid OrderId, Guid CustomerId, Guid VehicleId, string Status, DateTimeOffset CreatedAt,
    IReadOnlyList<ServiceQuantity> Services, IReadOnlyList<MaterialQuantity> Materials,
    DateTimeOffset? RepairCompletedAt = null, long? DurationSeconds = null, int? ApprovedQuoteVersion = null);

public sealed record ServiceQuantity(Guid ServiceId, int Quantity);
public sealed record MaterialQuantity(Guid MaterialId, int Quantity);

public sealed record CustomerReadModel(Guid Id, string Name, string Document);
public sealed record VehicleReadModel(Guid Id, string LicensePlate, string Brand, string Model, int Year);

public sealed record ReservationReadModel(
    Guid OrderId, string Status, IReadOnlyList<ReservedService> Services, IReadOnlyList<ReservedMaterial> Materials,
    Guid? LockOperationId = null);

public sealed record ReservedService(Guid ServiceId, int Quantity, string Description, decimal Hours, decimal PricePerHour);
public sealed record ReservedMaterial(Guid MaterialId, int Quantity, string Name, decimal UnitPrice);

public sealed record PaymentDetailsReadModel(
    Guid OrderId, QuoteReadModel? Quote, ChargeReadModel? Charge, PaymentReadModel? Payment);

public sealed record QuoteReadModel(int Version, string Status, DateTimeOffset IssuedAt, string Currency,
    IReadOnlyList<QuoteItemReadModel> Items, decimal Total, QuoteDecisionReadModel? Decision = null);

public sealed record QuoteItemReadModel(string Type, string Description, int Quantity, decimal UnitPrice, decimal Subtotal);

public sealed record QuoteDecisionReadModel(DateTimeOffset RecordedAt, string? Comment = null);

public sealed record ChargeReadModel(Guid ChargeId, int QuoteVersion, string Status, decimal Amount, string Currency,
    DateTimeOffset? ExpiresAt = null);

public sealed record PaymentReadModel(string Status, DateTimeOffset ConfirmedAt, string? Method = null);
