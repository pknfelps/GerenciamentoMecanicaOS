using System.Net;
using System.Text.Json;

namespace GerenciamentoMecanicaOS.Compositor.Reads;

internal sealed class OrderHttpReader(HttpClient client) : IOrderReader
{
    public async Task<bool> IsReadyAsync(CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync("health/ready", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        return response.StatusCode == HttpStatusCode.OK;
    }

    public async Task<OrderReadModel?> FindAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var order = await ReadHttp.FindAsync<OrderReadModel>(client, $"internal/orders/{orderId:D}", orderId,
            value => value.OrderId, cancellationToken);
        if (order is not null && (order.CustomerId == Guid.Empty || order.VehicleId == Guid.Empty ||
                order.Services.Any(item => item is null) || order.Materials.Any(item => item is null)))
            throw new JsonException("A API de OS devolveu referências obrigatórias inválidas.");
        return order;
    }

    public Task<OrderSummaryReadPage> ListOperationalAsync(int page, int pageSize, CancellationToken cancellationToken) =>
        ReadPageAsync($"internal/orders/operational?page={page}&pageSize={pageSize}", page, pageSize, null, cancellationToken);

    public Task<OrderSummaryReadPage> FindByVehicleAsync(Guid vehicleId, int page, int pageSize, CancellationToken cancellationToken) =>
        ReadPageAsync($"internal/orders?vehicleId={vehicleId:D}&page={page}&pageSize={pageSize}", page, pageSize, vehicleId, cancellationToken);

    private async Task<OrderSummaryReadPage> ReadPageAsync(string path, int page, int pageSize, Guid? vehicleId,
        CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync(path, cancellationToken);
        var body = await ReadHttp.RequireBodyAsync<OrderSummaryReadPage>(response, ReadHttp.InternalJson, cancellationToken);
        if (body.Page != page || body.PageSize != pageSize || body.Items.Count > pageSize || body.TotalCount < body.Items.Count ||
            body.Items.Any(row => row is null || row.OrderId == Guid.Empty || row.VehicleId == Guid.Empty ||
                (vehicleId.HasValue && row.VehicleId != vehicleId.Value)) ||
            body.Items.Select(row => row.OrderId).Distinct().Count() != body.Items.Count)
            throw new JsonException("A API de OS devolveu uma página incompatível com a consulta.");
        return body;
    }
}

internal sealed class AttendanceHttpReader(HttpClient client) : IAttendanceReader
{
    public Task<CustomerReadModel?> FindCustomerAsync(Guid customerId, CancellationToken cancellationToken) =>
        FindAsync<CustomerReadModel>($"Customers?id={customerId:D}", customer => customer.Id == customerId, cancellationToken);

    public Task<VehicleReadModel?> FindVehicleAsync(Guid vehicleId, CancellationToken cancellationToken) =>
        FindAsync<VehicleReadModel>($"Vehicles?id={vehicleId:D}", vehicle => vehicle.Id == vehicleId, cancellationToken);

    public Task<VehicleReadModel?> FindVehicleByPlateAsync(string licensePlate, CancellationToken cancellationToken) =>
        FindAsync<VehicleReadModel>($"Vehicles?licensePlate={Uri.EscapeDataString(licensePlate)}",
            vehicle => vehicle.Id != Guid.Empty && vehicle.LicensePlate.Equals(licensePlate, StringComparison.OrdinalIgnoreCase),
            cancellationToken);

    public async Task<VehicleLookupReadModel> LookupVehiclesAsync(IReadOnlyList<Guid> vehicleIds, CancellationToken cancellationToken)
    {
        using var response = await client.PostAsJsonAsync("internal/vehicles/lookup", new { VehicleIds = vehicleIds },
            ReadHttp.InternalJson, cancellationToken);
        var lookup = await ReadHttp.RequireBodyAsync<VehicleLookupReadModel>(response, ReadHttp.InternalJson, cancellationToken);

        var remaining = vehicleIds.ToHashSet();
        if (lookup.Vehicles.Any(vehicle => vehicle is null || string.IsNullOrWhiteSpace(vehicle.LicensePlate) || !remaining.Remove(vehicle.Id)) ||
            lookup.MissingVehicleIds.Any(id => !remaining.Remove(id)) || remaining.Count != 0)
            throw new JsonException("O lookup de Atendimento devolveu referências incompatíveis com a consulta.");
        return lookup;
    }

    private async Task<T?> FindAsync<T>(string path, Func<T, bool> matches, CancellationToken cancellationToken) where T : class
    {
        using var response = await client.GetAsync(path, cancellationToken);
        var rows = await ReadHttp.RequireBodyAsync<T[]>(response, ReadHttp.AttendanceJson, cancellationToken);
        if (rows.Length == 0)
            return null;
        if (rows is not [{ } row] || !matches(row))
            throw new JsonException("A resposta de Atendimento deve conter apenas o cadastro solicitado.");
        return row;
    }
}

internal sealed class ReservationHttpReader(HttpClient client) : IReservationReader
{
    public async Task<ReservationReadModel?> FindAsync(Guid orderId, CancellationToken cancellationToken)
    {
        var reservation = await ReadHttp.FindAsync<ReservationReadModel>(client, $"internal/reservations/{orderId:D}", orderId,
            value => value.OrderId, cancellationToken);
        if (reservation is not null && (reservation.Services.Any(item => item is null) || reservation.Materials.Any(item => item is null)))
            throw new JsonException("A API de reservas devolveu itens inválidos.");
        return reservation;
    }
}

internal sealed class PaymentHttpReader(HttpClient client) : IPaymentReader
{
    public async Task<PaymentDetailsReadModel> GetAsync(Guid orderId, CancellationToken cancellationToken)
    {
        using var response = await client.GetAsync($"Orders/{orderId:D}/payment-details", cancellationToken);
        var details = await ReadHttp.RequireBodyAsync<PaymentDetailsReadModel>(
            response, ReadHttp.InternalJson, cancellationToken);
        if (details.Quote is { } quote && (quote.Version < 1 || quote.Items.Any(item => item is null)))
            throw new JsonException("A API de Pagamento devolveu uma versão ou itens inválidos.");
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
