using GerenciamentoMecanicaOS.Application;
using GerenciamentoMecanicaOS.Domain;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace GerenciamentoMecanicaOS.Infrastructure;

internal sealed class AttendanceHttpClient(HttpClient client, string tokenFile) : IAttendance
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true
    };

    public Task<CustomerReference?> GetCustomerAsync(Guid id, CancellationToken cancellationToken) =>
        GetAsync<CustomerReference>($"Customers?id={id:D}",
            customer => customer.Id == id && !string.IsNullOrWhiteSpace(customer.Document) &&
                customer.Status is "Active" or "Inactive", cancellationToken);

    public Task<VehicleReference?> GetVehicleAsync(Guid id, CancellationToken cancellationToken) =>
        GetAsync<VehicleReference>($"Vehicles?id={id:D}",
            vehicle => vehicle.Id == id && !string.IsNullOrWhiteSpace(vehicle.CustomerDocument), cancellationToken);

    private async Task<T?> GetAsync<T>(string path, Func<T, bool> matches, CancellationToken cancellationToken)
        where T : class
    {
        try
        {
            var token = (await File.ReadAllTextAsync(tokenFile, cancellationToken)).Trim();
            if (token.Length == 0 || token.Any(char.IsWhiteSpace))
                throw Unavailable();

            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await client.SendAsync(request, cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK)
                throw Unavailable();

            var rows = await response.Content.ReadFromJsonAsync<T[]>(JsonOptions, cancellationToken);
            if (rows is { Length: 0 })
                return null;
            if (rows is not [{ } row] || !matches(row))
                throw Unavailable();

            return row;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException or UnauthorizedAccessException ||
            error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw Unavailable();
        }
    }

    private static OrderFailure Unavailable() =>
        new(OrderFailureKind.Unavailable, "Integração com Atendimento indisponível.");
}
