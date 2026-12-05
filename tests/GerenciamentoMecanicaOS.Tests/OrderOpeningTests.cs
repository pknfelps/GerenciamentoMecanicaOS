using GerenciamentoMecanicaOS.Application;
using GerenciamentoMecanicaOS.Domain;

namespace GerenciamentoMecanicaOS.Tests;

public sealed class OrderOpeningTests
{
    private const string CustomerDocument = "529.982.247-25";
    private static readonly Guid CustomerId = Guid.NewGuid();
    private static readonly Guid VehicleId = Guid.NewGuid();

    [Test]
    public async Task OpenPreservesValidatedReferencesAndInitialSurvey()
    {
        var store = new RecordingOrderStore();
        var attendance = new AttendanceStub(
            new(CustomerId, CustomerDocument, "Active"), new(VehicleId, CustomerDocument));
        var service = new OrdersService(store, attendance, new UnavailableOrderDependencies());
        var services = new[] { new OrderItem(Guid.NewGuid(), 2) };
        var materials = new[] { new OrderItem(Guid.NewGuid(), 3) };

        var id = await service.OpenAsync(CustomerId, VehicleId, services, materials, default);

        var created = store.Created.Single();
        Assert.Multiple(() =>
        {
            Assert.That(id, Is.Not.EqualTo(Guid.Empty));
            Assert.That(attendance.CustomerLookups, Is.EqualTo(new[] { CustomerId }));
            Assert.That(attendance.VehicleLookups, Is.EqualTo(new[] { VehicleId }));
            Assert.That(created.State, Is.EqualTo(new OrderState(
                id, CustomerId, VehicleId, OrderStatus.Received, false, 0, null, null)));
            Assert.That(created.Transition, Is.EqualTo(new OrderTransition(null, OrderStatus.Received, "OrderCreated")));
            Assert.That(created.Services, Is.EqualTo(services));
            Assert.That(created.Materials, Is.EqualTo(materials));
        });
    }

    [TestCase(null, null, OrderFailureKind.NotFound)]
    [TestCase("Inactive", CustomerDocument, OrderFailureKind.Forbidden)]
    [TestCase("Active", null, OrderFailureKind.NotFound)]
    [TestCase("Active", "111.444.777-35", OrderFailureKind.Invalid)]
    public void OpenRejectsUnusableReferences(string? customerStatus, string? vehicleOwner, OrderFailureKind expected)
    {
        var store = new RecordingOrderStore();
        var attendance = new AttendanceStub(
            customerStatus is null ? null : new(CustomerId, CustomerDocument, customerStatus),
            vehicleOwner is null ? null : new(VehicleId, vehicleOwner));
        var service = new OrdersService(store, attendance, new UnavailableOrderDependencies());

        var failure = Assert.ThrowsAsync<OrderFailure>(() => service.OpenAsync(CustomerId, VehicleId, [], [], default));

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Kind, Is.EqualTo(expected));
            Assert.That(attendance.CustomerLookups, Is.EqualTo(new[] { CustomerId }));
            Assert.That(attendance.VehicleLookups, Is.EqualTo(customerStatus == "Active" ? new[] { VehicleId } : []));
            Assert.That(store.Created, Is.Empty);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void OpenRejectsAnEmptyReferenceBeforeConsultingAttendance(bool emptyCustomer)
    {
        var store = new RecordingOrderStore();
        var attendance = new AttendanceStub(null, null);
        var service = new OrdersService(store, attendance, new UnavailableOrderDependencies());
        var customerId = emptyCustomer ? Guid.Empty : CustomerId;
        var vehicleId = emptyCustomer ? VehicleId : Guid.Empty;

        var failure = Assert.ThrowsAsync<OrderFailure>(() => service.OpenAsync(customerId, vehicleId, [], [], default));

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Kind, Is.EqualTo(OrderFailureKind.Invalid));
            Assert.That(attendance.CustomerLookups, Is.Empty);
            Assert.That(attendance.VehicleLookups, Is.Empty);
            Assert.That(store.Created, Is.Empty);
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void OpenRejectsDuplicateItemsBeforeConsultingAttendance(bool duplicateServices)
    {
        var store = new RecordingOrderStore();
        var attendance = new AttendanceStub(null, null);
        var service = new OrdersService(store, attendance, new UnavailableOrderDependencies());
        var item = new OrderItem(Guid.NewGuid(), 1);
        var duplicateItems = new[] { item, item with { Quantity = 2 } };

        var failure = Assert.ThrowsAsync<OrderFailure>(() => service.OpenAsync(CustomerId, VehicleId,
            duplicateServices ? duplicateItems : [], duplicateServices ? [] : duplicateItems, default));

        Assert.Multiple(() =>
        {
            Assert.That(failure!.Kind, Is.EqualTo(OrderFailureKind.Invalid));
            Assert.That(attendance.CustomerLookups, Is.Empty);
            Assert.That(attendance.VehicleLookups, Is.Empty);
            Assert.That(store.Created, Is.Empty);
        });
    }

    private sealed class AttendanceStub(CustomerReference? customer, VehicleReference? vehicle) : IAttendance
    {
        public List<Guid> CustomerLookups { get; } = [];
        public List<Guid> VehicleLookups { get; } = [];

        public Task<CustomerReference?> GetCustomerAsync(Guid id, CancellationToken cancellationToken)
        {
            CustomerLookups.Add(id);
            return Task.FromResult(customer);
        }

        public Task<VehicleReference?> GetVehicleAsync(Guid id, CancellationToken cancellationToken)
        {
            VehicleLookups.Add(id);
            return Task.FromResult(vehicle);
        }
    }

    private sealed class RecordingOrderStore : IOrderStore
    {
        public List<WorkOrder> Created { get; } = [];

        public Task CreateAsync(WorkOrder order, CancellationToken cancellationToken)
        {
            Created.Add(order);
            return Task.CompletedTask;
        }

        public Task<OrderState?> FindAsync(Guid orderId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<T> MutateAsync<T>(Guid orderId, Func<WorkOrder, T> mutation, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
