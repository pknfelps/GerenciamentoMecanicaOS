using System.Net;
using System.Text.Json;

namespace GerenciamentoMecanicaOS.Compositor.Reads;

internal sealed class OrderHttpReader(HttpClient client) : IOrderReader
{
    public Task<OrderReadModel?> FindAsync(Guid orderId, CancellationToken cancellationToken) =>
        ReadHttp.FindAsync<OrderReadModel>(client, $"internal/orders/{orderId:D}", orderId,
            order => order.OrderId, cancellationToken);
}

internal sealed class AttendanceHttpReader(HttpClient client) : IAttendanceReader
{
    public Task<CustomerReadModel?> FindCustomerAsync(Guid customerId, CancellationToken cancellationToken) =>
        FindAsync<CustomerReadModel>($"Customers?id={customerId:D}", customerId, customer => customer.Id, cancellationToken);

    public Task<VehicleReadModel?> FindVehicleAsync(Guid vehicleId, CancellationToken cancellationToken) =>
        FindAsync<VehicleReadModel>($"Vehicles?id={vehicleId:D}", vehicleId, vehicle => vehicle.Id, cancellationToken);

    private async Task<T?> FindAsync<T>(string path, Guid id, Func<T, Guid> idFrom, CancellationToken cancellationToken)
        where T : class
    {
        using var response = await client.GetAsync(path, cancellationToken);
        var rows = await ReadHttp.RequireBodyAsync<T[]>(response, ReadHttp.AttendanceJson, cancellationToken);
        if (rows.Length == 0)
            return null;
        if (rows.Length != 1 || rows[0] is null)
            throw new JsonException("A resposta de Atendimento deve conter apenas o cadastro solicitado.");

        return ReadHttp.RequireId(rows[0], id, idFrom);
    }
}

internal sealed class ReservationHttpReader(HttpClient client) : IReservationReader
{
    public Task<ReservationReadModel?> FindAsync(Guid orderId, CancellationToken cancellationToken) =>
        ReadHttp.FindAsync<ReservationReadModel>(client, $"internal/reservations/{orderId:D}", orderId,
            reservation => reservation.OrderId, cancellationToken);
}

internal sealed class PaymentHttpReader(HttpClient client) : IPaymentReader
{
    public async Task<PaymentDetailsReadModel> GetAsync(Guid orderId, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync($"Orders/{orderId:D}/payment-details", cancellationToken);
        var details = await ReadHttp.RequireBodyAsync<PaymentDetailsReadModel>(
            response, ReadHttp.InternalJson, cancellationToken);
        return ReadHttp.RequireId(details, orderId, payment => payment.OrderId);
    }
}

internal static class ReadHttp
{
    internal static readonly JsonSerializerOptions AttendanceJson = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    internal static readonly JsonSerializerOptions InternalJson = new(AttendanceJson)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    public static async Task<T?> FindAsync<T>(HttpClient client, string path, Guid id, Func<T, Guid> idFrom,
        CancellationToken cancellationToken) where T : class
    {
        using var response = await client.GetAsync(path, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;

        var body = await RequireBodyAsync<T>(response, InternalJson, cancellationToken);
        return RequireId(body, id, idFrom);
    }

    public static async Task<T> RequireBodyAsync<T>(HttpResponseMessage response, JsonSerializerOptions options,
        CancellationToken cancellationToken) where T : class
    {
        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.OK)
            throw new HttpRequestException("A API de leitura retornou um status inesperado.", null, response.StatusCode);

        return await response.Content.ReadFromJsonAsync<T>(options, cancellationToken)
            ?? throw new JsonException("A API de leitura retornou um corpo nulo.");
    }

    public static T RequireId<T>(T value, Guid id, Func<T, Guid> idFrom)
    {
        if (idFrom(value) != id)
            throw new JsonException("A API de leitura retornou um identificador diferente do solicitado.");
        return value;
    }
}
