using System.Security.Claims;
using GerenciamentoMecanicaOS.Application;
using GerenciamentoMecanicaOS.Contracts;
using GerenciamentoMecanicaOS.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace GerenciamentoMecanicaOS.Controllers;

[ApiController]
[Route("Orders")]
[Authorize]
public sealed class OrdersController(OrdersService orders) : ControllerBase
{
    [HttpPost]
    [Authorize(Roles = "Mechanic")]
    public async Task<IActionResult> Open([FromBody] CreateOrderRequest request, CancellationToken cancellationToken)
    {
        var id = await orders.OpenAsync(request.CustomerId, request.VehicleId, CreateOrderRequest.Items(request.Services),
            CreateOrderRequest.Items(request.Materials), cancellationToken);
        // Resolve against the caller's URL to preserve HTTPS and the Gateway stage.
        var collectionPath = Request.Path.Value?.EndsWith('/') == true ? string.Empty : "Orders/";
        return Created($"{collectionPath}{id}/status", new { id });
    }

    [HttpGet("{id}/status")]
    [Authorize(Roles = "Mechanic,Customer")]
    public async Task<IActionResult> Status(Guid id, CancellationToken cancellationToken)
    {
        ValidateId(id);

        Guid? owner = null;
        if (!User.IsInRole("Mechanic"))
        {
            var identities = User.FindAll(ClaimTypes.NameIdentifier).ToArray();
            if (identities.Length != 1 || !Guid.TryParse(identities[0].Value, out var customerId) || customerId == Guid.Empty)
                return Challenge();
            owner = customerId;
        }
        var status = await orders.GetStatusAsync(id, owner, cancellationToken);
        return Ok(new { id, status = status.ToString() });
    }

    [HttpPatch("{id}/diagnosis/start")]
    [Authorize(Roles = "Mechanic")]
    public Task<IActionResult> StartDiagnosis(Guid id, CancellationToken cancellationToken) =>
        ExecuteAsync(id, orders.StartDiagnosisAsync, cancellationToken);

    [HttpPost("{id}/services")]
    [Authorize(Roles = "Mechanic")]
    public Task<IActionResult> AddService(Guid id, OrderItemRequest request, CancellationToken cancellationToken) =>
        EditAsync(id, request, ReservationAction.AddService, cancellationToken);

    [HttpPatch("{id}/services")]
    [Authorize(Roles = "Mechanic")]
    public Task<IActionResult> RemoveService(Guid id, OrderItemRequest request, CancellationToken cancellationToken) =>
        EditAsync(id, request, ReservationAction.RemoveService, cancellationToken);

    [HttpPost("{id}/materials")]
    [Authorize(Roles = "Mechanic")]
    public Task<IActionResult> AddMaterial(Guid id, OrderItemRequest request, CancellationToken cancellationToken) =>
        EditAsync(id, request, ReservationAction.AddMaterial, cancellationToken);

    [HttpPatch("{id}/materials")]
    [Authorize(Roles = "Mechanic")]
    public Task<IActionResult> RemoveMaterial(Guid id, OrderItemRequest request, CancellationToken cancellationToken) =>
        EditAsync(id, request, ReservationAction.RemoveMaterial, cancellationToken);

    [HttpPatch("{id}/diagnosis/complete")]
    [Authorize(Roles = "Mechanic")]
    public async Task<IActionResult> CompleteDiagnosis(Guid id, CancellationToken cancellationToken)
    {
        ValidateId(id);
        await orders.CompleteDiagnosisAsync(id, cancellationToken);
        var location = Request.Path.Value?.EndsWith('/') == true ? "../../status" : "../status";
        return Accepted(location, new { order_id = id, status = OrderStatus.WaitingForQuote.ToString() });
    }

    [HttpPatch("{id}/execution/start")]
    [Authorize(Roles = "Mechanic")]
    public Task<IActionResult> StartExecution(Guid id, CancellationToken cancellationToken) =>
        ExecuteAsync(id, orders.StartExecutionAsync, cancellationToken);

    [HttpPatch("{id}/execution/complete")]
    [Authorize(Roles = "Mechanic")]
    public Task<IActionResult> CompleteExecution(Guid id, CancellationToken cancellationToken) =>
        ExecuteAsync(id, orders.CompleteExecutionAsync, cancellationToken);

    [HttpPatch("{id}/delivery")]
    [Authorize(Roles = "Mechanic")]
    public Task<IActionResult> Deliver(Guid id, CancellationToken cancellationToken) =>
        ExecuteAsync(id, orders.DeliverAsync, cancellationToken);

    private async Task<IActionResult> EditAsync(Guid id, OrderItemRequest request, ReservationAction action,
        CancellationToken cancellationToken)
    {
        ValidateId(id);
        await orders.EditAsync(id, new(action, request.Id, request.Value), cancellationToken);
        return action is ReservationAction.AddService or ReservationAction.AddMaterial ? Ok() : NoContent();
    }

    private async Task<IActionResult> ExecuteAsync(Guid id, Func<Guid, CancellationToken, Task> command,
        CancellationToken cancellationToken)
    {
        ValidateId(id);
        await command(id, cancellationToken);
        return NoContent();
    }

    private static void ValidateId(Guid id)
    {
        if (id == Guid.Empty)
            throw new OrderFailure(OrderFailureKind.Invalid, "A identificação da ordem deve ser informada");
    }

}
