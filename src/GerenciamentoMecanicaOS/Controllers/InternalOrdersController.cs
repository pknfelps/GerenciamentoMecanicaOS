using GerenciamentoMecanicaOS.Domain;
using GerenciamentoMecanicaOS.Infrastructure;
using GerenciamentoMecanicaOS.Infrastructure.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

namespace GerenciamentoMecanicaOS.Controllers;

[ApiController]
[Route("internal/orders")]
public sealed class InternalOrdersController(PostgreSqlOrderStore orders) : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    [HttpGet("{order_id}")]
    [Authorize(Policy = WorkloadAuthorization.OrderRead)]
    public async Task<IActionResult> Details([FromRoute(Name = "order_id")] Guid orderId, CancellationToken cancellationToken)
    {
        ValidateId(orderId, "Informe o UUID da OS.");
        var order = await orders.FindDetailsAsync(orderId, cancellationToken);
        return new JsonResult(order ?? throw OrderNotFound(), JsonOptions);
    }

    [HttpGet("{order_id}/ownership")]
    [Authorize(Policy = WorkloadAuthorization.OrderOwnershipRead)]
    public async Task<IActionResult> Ownership([FromRoute(Name = "order_id")] Guid orderId, CancellationToken cancellationToken)
    {
        ValidateId(orderId, "Informe o UUID da OS.");
        var owner = await orders.FindOwnershipAsync(orderId, cancellationToken);
        return new JsonResult(owner ?? throw OrderNotFound(), JsonOptions);
    }

    [HttpGet("{order_id}/payment-state")]
    [Authorize(Policy = WorkloadAuthorization.OrderPaymentStateRead)]
    public async Task<IActionResult> PaymentState([FromRoute(Name = "order_id")] Guid orderId, CancellationToken cancellationToken)
    {
        ValidateId(orderId, "Informe o UUID da OS.");
        var state = await orders.FindPaymentStateAsync(orderId, cancellationToken);
        return new JsonResult(state ?? throw OrderNotFound(), JsonOptions);
    }

    [HttpGet("operational")]
    [Authorize(Policy = WorkloadAuthorization.OrderRead)]
    public async Task<IActionResult> Operational(CancellationToken cancellationToken, [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20)
    {
        ValidatePage(page, pageSize);
        return new JsonResult(await orders.ListOperationalAsync(page, pageSize, cancellationToken), JsonOptions);
    }

    [HttpGet]
    [Authorize(Policy = WorkloadAuthorization.OrderRead)]
    public async Task<IActionResult> ByVehicle([FromQuery] Guid vehicleId, CancellationToken cancellationToken,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        ValidateId(vehicleId, "Informe o UUID do veículo.");
        ValidatePage(page, pageSize);
        return new JsonResult(await orders.ListByVehicleAsync(vehicleId, page, pageSize, cancellationToken), JsonOptions);
    }

    private static void ValidatePage(int page, int pageSize)
    {
        if (page < 1 || pageSize is < 1 or > 100)
            throw new OrderFailure(OrderFailureKind.Invalid, "Informe uma página positiva e um tamanho de 1 a 100.");
    }

    private static void ValidateId(Guid id, string message)
    {
        if (id == Guid.Empty)
            throw new OrderFailure(OrderFailureKind.Invalid, message);
    }

    private static OrderFailure OrderNotFound() => new(OrderFailureKind.NotFound, "Ordem não encontrada.");
}
