namespace GerenciamentoMecanicaOS.Compositor.Reads;

public sealed record OrderSummaryReadModel(Guid OrderId, Guid VehicleId, string Status, DateTimeOffset CreatedAt,
    DateTimeOffset? RepairCompletedAt = null, long? DurationSeconds = null);

public sealed record OrderSummaryReadPage(IReadOnlyList<OrderSummaryReadModel> Items, int Page, int PageSize, long TotalCount);

public sealed record VehiclePlate(Guid Id, string LicensePlate);

public sealed record VehicleLookupReadModel(IReadOnlyList<VehiclePlate> Vehicles, IReadOnlyList<Guid> MissingVehicleIds);

public sealed record CompositionIssue(string Path, string Code);

public sealed record OrderDetails(OrderReadModel Order, CustomerReadModel? Customer, VehicleReadModel? Vehicle,
    ReservationDetails? Reservation, ComposedPaymentDetails? PaymentDetails, bool Partial, IReadOnlyList<CompositionIssue> Issues);

public sealed record ReservationDetails(string Status, IReadOnlyList<ServiceReference> Services, IReadOnlyList<MaterialReference> Materials);
public sealed record ServiceReference(Guid ServiceId, string Description, int Quantity, decimal Hours, decimal ReferencePricePerHour);
public sealed record MaterialReference(Guid MaterialId, string Name, int Quantity, decimal ReferenceUnitPrice);

public sealed record ComposedPaymentDetails(QuoteReadModel? Quote, ChargeReadModel? Charge, PaymentReadModel? Payment);

public sealed record OrderSummary(Guid OrderId, string Status, DateTimeOffset CreatedAt,
    DateTimeOffset? RepairCompletedAt, long? DurationSeconds, string? LicensePlate);

public sealed record OrderSummaryPage(IReadOnlyList<OrderSummary> Items, int Page, int PageSize, long TotalCount,
    bool Partial, IReadOnlyList<CompositionIssue> Issues);
