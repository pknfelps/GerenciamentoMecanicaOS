using System.Net;
using System.Text;
using System.Text.Json;
using GerenciamentoMecanicaOS.Compositor.Reads;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace GerenciamentoMecanicaOS.Compositor.Tests;

public sealed class ReadClientsTests
{
    private static readonly Guid OrderId = Guid.Parse("d4ed5189-e88b-41d3-a74f-c1b5451e7262");
    private static readonly Guid CustomerId = Guid.Parse("c6a2c86d-1f6e-4fd5-9964-867148634401");
    private static readonly Guid VehicleId = Guid.Parse("6fb6b956-a40f-4d43-ac93-6fa85984ed24");
    private static readonly Guid ServiceId = Guid.Parse("8dcc551f-5c3a-4746-8f51-a18be6107a2f");

    [TestCase("/health/startup")]
    [TestCase("/health/live")]
    public async Task HealthEndpointsStartWithoutDatabaseOrDownstreamCalls(string path)
    {
        await using var host = new WebApplicationFactory<Program>();
        using var client = host.CreateClient();
        using var response = await client.GetAsync(path);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(await response.Content.ReadAsStringAsync(), Is.EqualTo("Healthy"));
    }

    [Test]
    public async Task ReadinessRequiresUserIdentityConfiguration()
    {
        await using var host = new WebApplicationFactory<Program>();
        using var client = host.CreateClient();
        using var response = await client.GetAsync("/health/ready");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [TestCase(HttpStatusCode.OK, HttpStatusCode.OK)]
    [TestCase(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable)]
    public async Task ReadinessChecksOnlyTheOrdersApiWithItsOwnToken(HttpStatusCode upstream, HttpStatusCode expected)
    {
        var requests = 0;
        await using var host = new CompositorHost((request, _) =>
        {
            requests++;
            Assert.That(request.RequestUri!.AbsoluteUri, Is.EqualTo("https://os.test/health/ready"));
            Assert.That(request.Headers.Authorization?.Parameter, Is.EqualTo("test-sa-os.test"));
            return Task.FromResult(new HttpResponseMessage(upstream));
        });
        using var client = host.CreateClient();
        using var response = await client.GetAsync("/health/ready");

        Assert.That(response.StatusCode, Is.EqualTo(expected));
        Assert.That(requests, Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ReadinessReportsUnavailableOnConnectionFailureOrTimeout(bool timeout)
    {
        await using var host = new CompositorHost((_, _) => Task.FromException<HttpResponseMessage>(
            timeout ? new TaskCanceledException("Upstream timeout.") : new HttpRequestException("Connection refused.")));
        using var client = host.CreateClient();
        using var response = await client.GetAsync("/health/ready");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [Test]
    public async Task HostedClientsReadFromTheFourOwnersUsingTheirOwnContracts()
    {
        var requested = new HashSet<string>(StringComparer.Ordinal);
        await using var host = new CompositorHost((request, _) =>
        {
            var url = request.RequestUri!.AbsoluteUri;
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
            Assert.That(request.Headers.Authorization?.Parameter, Is.EqualTo($"test-sa-{request.RequestUri!.Host}"));
            requested.Add(url);
            return Task.FromResult(url switch
            {
                var order when order == $"https://os.test/internal/orders/{OrderId:D}" => Json($$"""
                    {"order_id":"{{OrderId}}","customer_id":"{{CustomerId}}","vehicle_id":"{{VehicleId}}",
                     "status":"WaitingForApproval","created_at":"2026-11-28T10:00:00Z","repair_completed_at":null,
                     "duration_seconds":null,"approved_quote_version":null,
                     "services":[{"service_id":"{{ServiceId}}","quantity":2}],"materials":[]}
                    """),
                var customer when customer == $"https://atendimento.test/Customers?id={CustomerId:D}" => Json($$"""
                    [{"id":"{{CustomerId}}","name":"Cliente de teste","document":"documento de teste",
                      "email":"teste@example.com","phone":"telefone de teste","status":"Active"}]
                    """),
                var vehicle when vehicle == $"https://atendimento.test/Vehicles?id={VehicleId:D}" => Json($$"""
                    [{"id":"{{VehicleId}}","licensePlate":"ABC1D23","brand":"Marca","model":"Modelo","year":2020,
                      "customerDocument":"documento de teste"}]
                    """),
                var reservation when reservation == $"https://catalogo-estoque.test/internal/reservations/{OrderId:D}" => Json($$"""
                    {"order_id":"{{OrderId}}","status":"LOCKED","services":[
                      {"service_id":"{{ServiceId}}","quantity":2,"description":"Troca de óleo","hours":1.5,"price_per_hour":20.00}],
                      "materials":[]}
                    """),
                var payment when payment == $"https://pagamento.test/Orders/{OrderId:D}/payment-details" => Json($$"""
                    {"order_id":"{{OrderId}}","quote":{"version":1,"status":"AWAITING_DECISION",
                      "issued_at":"2026-11-28T10:30:00Z","currency":"BRL","total":60.00,
                      "items":[{"type":"SERVICE","description":"Troca de óleo","quantity":2,"unit_price":30.00,"subtotal":60.00}],
                      "decision":null},"charge":null,"payment":null,"payment_instructions":"somente para o cliente"}
                    """),
                _ => throw new AssertionException($"URL inesperada: {url}")
            });
        });

        var services = host.Services;
        var order = (await services.GetRequiredService<IOrderReader>().FindAsync(OrderId, default))!;
        var attendance = services.GetRequiredService<IAttendanceReader>();
        var customer = await attendance.FindCustomerAsync(order.CustomerId, default);
        var vehicle = await attendance.FindVehicleAsync(order.VehicleId, default);
        var reservation = await services.GetRequiredService<IReservationReader>().FindAsync(order.OrderId, default);
        var payment = await services.GetRequiredService<IPaymentReader>().GetAsync(order.OrderId, default);

        Assert.That(requested, Has.Count.EqualTo(5));
        Assert.That(order.Services.Single(), Is.EqualTo(new ServiceQuantity(ServiceId, 2)));
        Assert.That(order.RepairCompletedAt, Is.Null);
        Assert.That(customer?.Name, Is.EqualTo("Cliente de teste"));
        Assert.That(JsonSerializer.Serialize(customer), Does.Not.Contain("teste@example.com"));
        Assert.That(vehicle?.LicensePlate, Is.EqualTo("ABC1D23"));
        Assert.That(reservation?.Services.Single().PricePerHour, Is.EqualTo(20.00m));
        Assert.That(payment.Quote?.Items.Single().UnitPrice, Is.EqualTo(30.00m));
        Assert.That(payment.Charge, Is.Null);
        Assert.That(payment.Payment, Is.Null);
        Assert.That(JsonSerializer.Serialize(payment), Does.Not.Contain("somente para o cliente"));
    }

    [Test]
    public async Task AbsenceUsesEachOwnersResponseContract()
    {
        await using var host = new CompositorHost((request, _) => Task.FromResult(request.RequestUri!.Host switch
        {
            "os.test" or "catalogo-estoque.test" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "atendimento.test" => Json("[]"),
            "pagamento.test" => Json($$"""{"order_id":"{{OrderId}}","quote":null,"charge":null,"payment":null}"""),
            _ => throw new AssertionException("Destino não configurado.")
        }));
        var services = host.Services;
        var attendance = services.GetRequiredService<IAttendanceReader>();

        Assert.That(await services.GetRequiredService<IOrderReader>().FindAsync(OrderId, default), Is.Null);
        Assert.That(await attendance.FindCustomerAsync(CustomerId, default), Is.Null);
        Assert.That(await attendance.FindVehicleAsync(VehicleId, default), Is.Null);
        Assert.That(await services.GetRequiredService<IReservationReader>().FindAsync(OrderId, default), Is.Null);

        var financial = await services.GetRequiredService<IPaymentReader>().GetAsync(OrderId, default);
        Assert.That(financial, Is.EqualTo(new PaymentDetailsReadModel(OrderId, null, null, null)));
    }

    [Test]
    public async Task UnavailableOwnerIsNotTreatedAsMissingData()
    {
        await using var host = new CompositorHost((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)));
        var reader = host.Services.GetRequiredService<IOrderReader>();

        var exception = Assert.ThrowsAsync<HttpRequestException>(() => reader.FindAsync(OrderId, default));
        Assert.That(exception!.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [Test]
    public async Task UnexpectedPaymentNotFoundRemainsAnUpstreamFailure()
    {
        await using var host = new CompositorHost((_, _) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)));
        var reader = host.Services.GetRequiredService<IPaymentReader>();

        var exception = Assert.ThrowsAsync<HttpRequestException>(() => reader.GetAsync(OrderId, default));
        Assert.That(exception!.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [Test]
    public async Task AttendanceCannotReturnADifferentCustomer()
    {
        await using var host = new CompositorHost((_, _) => Task.FromResult(Json($$"""
            [{"id":"{{Guid.NewGuid()}}","name":"Outro cliente","document":"outro documento"}]
            """)));
        var reader = host.Services.GetRequiredService<IAttendanceReader>();
        Assert.ThrowsAsync<JsonException>(() => reader.FindCustomerAsync(CustomerId, default));
    }

    [Test]
    public async Task AnIncompleteFinancialBodyIsNotAnEmptySuccessfulResult()
    {
        await using var host = new CompositorHost((_, _) =>
            Task.FromResult(Json($$"""{"order_id":"{{OrderId}}","quote":null,"charge":null}""")));
        var reader = host.Services.GetRequiredService<IPaymentReader>();
        Assert.ThrowsAsync<JsonException>(() => reader.GetAsync(OrderId, default));
    }

    [Test]
    public async Task AbortingAReadCancelsTheDownstreamRequest()
    {
        TaskCompletionSource requestStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new CompositorHost(async (_, token) =>
        {
            requestStarted.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new AssertionException("A requisição deveria ter sido cancelada.");
        });
        using var request = new CancellationTokenSource();
        var pending = host.Services.GetRequiredService<IAttendanceReader>().FindVehicleAsync(VehicleId, request.Token);
        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await request.CancelAsync();

        Assert.CatchAsync<OperationCanceledException>(async () => await pending.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    private static HttpResponseMessage Json(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };
}
