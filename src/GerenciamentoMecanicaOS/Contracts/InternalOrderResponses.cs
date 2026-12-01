namespace GerenciamentoMecanicaOS.Contracts;

public sealed record ServiceQuantity(Guid ServiceId, int Quantity);
public sealed record MaterialQuantity(Guid MaterialId, int Quantity);

public sealed record OrderDetailsResponse(
    Guid OrderId, Guid CustomerId, Guid VehicleId, string Status, DateTime CreatedAt, DateTime? RepairCompletedAt,
    long? DurationSeconds, int? ApprovedQuoteVersion, IReadOnlyList<ServiceQuantity> Services,
    IReadOnlyList<MaterialQuantity> Materials);

public sealed record OrderPaymentStateResponse(Guid OrderId, string Status, int? ApprovedQuoteVersion);

public sealed record OrderOwnershipResponse(Guid OrderId, Guid CustomerId);

public sealed record OrderSummaryResponse(Guid OrderId, Guid VehicleId, string Status, DateTime CreatedAt,
    DateTime? RepairCompletedAt, long? DurationSeconds);

public sealed record OrderSummaryPage(IReadOnlyList<OrderSummaryResponse> Items, int Page, int PageSize, long TotalCount);
