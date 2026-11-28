using GerenciamentoMecanicaOS.Domain;
using System.ComponentModel.DataAnnotations;

namespace GerenciamentoMecanicaOS.Contracts;

public sealed record CreateOrderRequest(Guid CustomerId, Guid VehicleId,
    IReadOnlyList<OrderItemRequest?>? Services = null, IReadOnlyList<OrderItemRequest?>? Materials = null)
{
    public static IReadOnlyList<OrderItem> Items(IReadOnlyList<OrderItemRequest?>? source)
    {
        if (source is null)
            return [];
        return source.Select(item => item is null
            ? throw new OrderFailure(OrderFailureKind.Invalid, "O levantamento não pode conter itens nulos")
            : new OrderItem(item.Id, item.Value)).ToArray();
    }
}

public sealed record OrderItemRequest(Guid Id, [Range(1, int.MaxValue)] int Value);
