using System.Text.RegularExpressions;
using GerenciamentoMecanicaOS.Compositor.Reads;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace GerenciamentoMecanicaOS.Compositor;

internal static partial class OrderEndpoints
{
    public static void MapOrderComposition(this WebApplication app)
    {
        var orders = app.MapGroup("/Orders").RequireAuthorization(CompositorIdentity.MechanicPolicy);
        orders.MapGet("/{id:guid}/details", GetDetailsAsync)
            .WithName(OrderOpenApi.DetailsOperation).Produces(401).Produces(403).ProducesProblem(400).ProducesProblem(404).ProducesProblem(503);
        orders.MapGet("/operational", ListOperationalAsync)
            .WithName("ListOperationalOrders").Produces(401).Produces(403).ProducesProblem(400).ProducesProblem(503);
        orders.MapGet("", FindByPlateAsync)
            .WithName("FindOrdersByPlate").Produces(401).Produces(403).ProducesProblem(400).ProducesProblem(503);
    }

    private static async Task<Results<Ok<OrderDetails>, ProblemHttpResult>> GetDetailsAsync(Guid id,
        OrderComposition composition, CancellationToken cancellationToken)
    {
        if (id == Guid.Empty)
            return TypedResults.Problem(statusCode: 400, title: "Informe o UUID da ordem.");

        var result = await composition.FindAsync(id, cancellationToken);
        if (result.Unavailable)
            return Unavailable();
        return result.Value is { } order
            ? TypedResults.Ok(order)
            : TypedResults.Problem(statusCode: 404, title: "Ordem não encontrada.");
    }

    private static async Task<Results<Ok<OrderSummaryPage>, ProblemHttpResult>> ListOperationalAsync(
        [FromQuery] int? page, [FromQuery] int? pageSize, OrderComposition composition, CancellationToken cancellationToken)
    {
        var number = page ?? 1;
        var size = pageSize ?? 20;
        if (!IsValidPage(number, size))
            return InvalidPage();

        var result = await composition.ListOperationalAsync(number, size, cancellationToken);
        return result is null ? Unavailable() : TypedResults.Ok(result);
    }

    private static async Task<Results<Ok<OrderSummaryPage>, ProblemHttpResult>> FindByPlateAsync([FromQuery] string? vehicleLicensePlate,
        [FromQuery] int? page, [FromQuery] int? pageSize, OrderComposition composition, CancellationToken cancellationToken)
    {
        var number = page ?? 1;
        var size = pageSize ?? 20;
        if (!IsValidPage(number, size))
            return InvalidPage();

        var plate = vehicleLicensePlate?.Trim().ToUpperInvariant();
        if (plate is null || !PlatePattern().IsMatch(plate))
            return TypedResults.Problem(statusCode: 400, title: "Informe uma placa brasileira válida com sete caracteres.");

        var result = await composition.FindByPlateAsync(plate, number, size, cancellationToken);
        return result is null ? Unavailable() : TypedResults.Ok(result);
    }

    private static bool IsValidPage(int page, int pageSize) => page > 0 && pageSize is >= 1 and <= 100;

    private static ProblemHttpResult InvalidPage() =>
        TypedResults.Problem(statusCode: 400, title: "Informe uma página positiva e um tamanho de 1 a 100.");

    private static ProblemHttpResult Unavailable() =>
        TypedResults.Problem(statusCode: 503, title: "A consulta de ordens está temporariamente indisponível.");

    [GeneratedRegex(@"\A[A-Z]{3}[0-9][A-Z0-9][0-9]{2}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PlatePattern();
}
