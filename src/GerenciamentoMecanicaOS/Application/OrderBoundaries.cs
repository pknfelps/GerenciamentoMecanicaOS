using GerenciamentoMecanicaOS.Domain;

namespace GerenciamentoMecanicaOS.Application;

public sealed record CustomerReference(Guid Id, string Document, string Status, string? Name = null, string? Email = null);
public sealed record VehicleReference(Guid Id, string CustomerDocument);

public interface IAttendance
{
    Task<CustomerReference?> GetCustomerAsync(Guid id, CancellationToken cancellationToken);
    Task<VehicleReference?> GetVehicleAsync(Guid id, CancellationToken cancellationToken);
}

public interface IOrderStore
{
    Task CreateAsync(WorkOrder order, CancellationToken cancellationToken);
    Task<OrderState?> FindAsync(Guid orderId, CancellationToken cancellationToken);
    Task<T> MutateAsync<T>(Guid orderId, Func<WorkOrder, T> mutation, CancellationToken cancellationToken);
}

// Replaced by the HTTP adapters when the integrations in REQ-03 are connected.
public sealed class UnavailableOrderDependencies : IAttendance, IReservations
{
    public Task<CustomerReference?> GetCustomerAsync(Guid id, CancellationToken cancellationToken) =>
        Unavailable<CustomerReference?>("Atendimento");

    public Task<VehicleReference?> GetVehicleAsync(Guid id, CancellationToken cancellationToken) =>
        Unavailable<VehicleReference?>("Atendimento");

    public Task<ReservationResult> ApplyAsync(Guid orderId, PendingReservation reservation, CancellationToken cancellationToken) =>
        Unavailable<ReservationResult>("Catálogo e Estoque");

    private static Task<T> Unavailable<T>(string dependency) =>
        Task.FromException<T>(new OrderFailure(OrderFailureKind.Unavailable, $"Integração com {dependency} indisponível."));
}
