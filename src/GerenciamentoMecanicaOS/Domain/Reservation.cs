namespace GerenciamentoMecanicaOS.Domain;

public enum ReservationAction { AddService, RemoveService, AddMaterial, RemoveMaterial, Initialize, Lock }

public sealed record ReservationRequest(ReservationAction Action, Guid ItemId = default, int Quantity = 0);

public sealed record PendingReservation(
    Guid OperationId, ReservationRequest Request, IReadOnlyList<OrderItem> Services, IReadOnlyList<OrderItem> Materials);

public sealed record ReservationResult(bool Confirmed, OrderFailureKind? Rejection = null, string? Code = null, string? Detail = null);

public interface IReservations
{
    // A result without confirmation or an explicit rejection leaves the operation pending.
    Task<ReservationResult> ApplyAsync(Guid orderId, PendingReservation reservation, CancellationToken cancellationToken);
}
