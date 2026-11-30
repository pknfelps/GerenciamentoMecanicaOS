using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using GerenciamentoMecanicaOS.Domain;

namespace GerenciamentoMecanicaOS.Infrastructure;

internal sealed class CatalogStockHttpClient(HttpClient client, string tokenFile) : IReservations
{
    internal const string ClientName = "CatalogStock";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    public async Task<ReservationResult> ApplyAsync(Guid orderId, PendingReservation reservation, CancellationToken cancellationToken)
    {
        var token = await ReadTokenAsync(cancellationToken);
        var locking = reservation.Request.Action == ReservationAction.Lock;
        var path = $"internal/reservations/{orderId:D}" + (locking ? "/lock" : "");
        var items = new ReservationItems(reservation.OperationId,
            reservation.Services.Select(item => new ServiceQuantity(item.Id, item.Quantity)).ToArray(),
            reservation.Materials.Select(item => new MaterialQuantity(item.Id, item.Quantity)).ToArray());

        try
        {
            using var request = new HttpRequestMessage(locking ? HttpMethod.Post : HttpMethod.Put, path)
            {
                Content = JsonContent.Create(items, options: JsonOptions)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var response = await client.SendAsync(request, cancellationToken);
            return response.IsSuccessStatusCode
                ? new(await MatchesConfirmationAsync(response, orderId, items, locking, cancellationToken))
                : await ReadRejectionAsync(response, locking, cancellationToken);
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            // The owner may have committed before OS lost the response.
            return new(false);
        }
    }

    private async Task<string> ReadTokenAsync(CancellationToken cancellationToken)
    {
        try
        {
            var token = (await File.ReadAllTextAsync(tokenFile, cancellationToken)).Trim();
            if (token.Length > 0 && !token.Any(char.IsWhiteSpace))
                return token;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // Preserve the operation so the same action can be retried when the token is available.
        }

        throw new OrderFailure(OrderFailureKind.Unavailable, "Integração com Catálogo e Estoque indisponível.");
    }

    private static async Task<bool> MatchesConfirmationAsync(HttpResponseMessage response, Guid orderId,
        ReservationItems items, bool locking, CancellationToken cancellationToken)
    {
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            return false;

        if (locking)
        {
            if (response.StatusCode != HttpStatusCode.OK)
                return false;
            var confirmation = await response.Content.ReadFromJsonAsync<LockConfirmation>(JsonOptions, cancellationToken);
            return confirmation is { Status: "LOCKED" } && confirmation.OrderId == orderId &&
                confirmation.LockOperationId == items.OperationId;
        }

        if (response.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Created))
            return false;
        var adjusted = await response.Content.ReadFromJsonAsync<AdjustmentConfirmation>(JsonOptions, cancellationToken);
        return adjusted is { Status: "EDITABLE" } && adjusted.OrderId == orderId &&
            adjusted.OperationId == items.OperationId &&
            items.Services.OrderBy(item => item.ServiceId).SequenceEqual(adjusted.Services.OrderBy(item => item?.ServiceId)) &&
            items.Materials.OrderBy(item => item.MaterialId).SequenceEqual(adjusted.Materials.OrderBy(item => item?.MaterialId));
    }

    private static async Task<ReservationResult> ReadRejectionAsync(HttpResponseMessage response, bool locking,
        CancellationToken cancellationToken)
    {
        if (response.StatusCode is not (HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Conflict or
            HttpStatusCode.UnprocessableEntity) ||
            !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/problem+json", StringComparison.OrdinalIgnoreCase))
            return new(false);

        var problem = await response.Content.ReadFromJsonAsync<ReservationProblem>(JsonOptions, cancellationToken);
        if (problem is null || problem.Status != (int)response.StatusCode || string.IsNullOrWhiteSpace(problem.Detail))
            return new(false);

        OrderFailureKind? reason = (response.StatusCode, problem.Code) switch
        {
            (HttpStatusCode.BadRequest, "INVALID_ORDER_ID" or "INVALID_RESERVATION_ITEMS") => OrderFailureKind.Invalid,
            (HttpStatusCode.NotFound, "RESERVATION_NOT_FOUND") when locking => OrderFailureKind.NotFound,
            (HttpStatusCode.Conflict, "RESERVATION_LOCKED" or "RESERVATION_OPERATION_CONFLICT") => OrderFailureKind.Conflict,
            (HttpStatusCode.Conflict, "RESERVATION_ITEMS_MISMATCH") when locking => OrderFailureKind.Conflict,
            (HttpStatusCode.UnprocessableEntity, "INSUFFICIENT_STOCK" or "SERVICE_UNAVAILABLE" or "MATERIAL_UNAVAILABLE")
                when !locking => OrderFailureKind.Rule,
            _ => null
        };
        return reason is null ? new(false) : new(false, reason, problem.Code, problem.Detail);
    }

    private sealed record ServiceQuantity(Guid ServiceId, int Quantity);
    private sealed record MaterialQuantity(Guid MaterialId, int Quantity);
    private sealed record ReservationItems(Guid OperationId, ServiceQuantity[] Services, MaterialQuantity[] Materials);
    private sealed record AdjustmentConfirmation(
        Guid OrderId, Guid OperationId, string Status, ServiceQuantity[] Services, MaterialQuantity[] Materials);
    private sealed record LockConfirmation(Guid OrderId, string Status, Guid LockOperationId);
    private sealed record ReservationProblem(int Status, string Code, string Detail);
}
