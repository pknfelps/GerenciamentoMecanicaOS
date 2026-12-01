using Dapper;
using GerenciamentoMecanicaOS.Domain;
using GerenciamentoMecanicaOS.Infrastructure.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace GerenciamentoMecanicaOS.Tests;

public partial class OrdersFlowTests
{
    [Test]
    public async Task InternalOrderDetailsReadTheTimelineAndKeepOwnershipRestrictedToPayment()
    {
        var opened = host.Clock.GetUtcNow();
        var id = await OpenOrderAsync([new(ServiceId, 2)]);
        await PatchAsync(id, "diagnosis/start", HttpStatusCode.NoContent);
        using var added = await client.PostAsJsonAsync($"/Orders/{id:D}/materials", new { id = MaterialId, value = 3 });
        Assert.That(added.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        var path = $"/internal/orders/{id:D}";
        var reviewerFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(reviewerFile, "test-reviewer-token");
            var compositorToken = WorkloadAuthorizationTests.CreateToken("compositor");
            using var compositorHost = ReadHost("compositor", compositorToken, reviewerFile);
            using var compositor = ServiceClient(compositorHost, compositorToken);
            var before = await compositor.GetFromJsonAsync<JsonElement>(path);
            Assert.Multiple(() =>
            {
                Assert.That(before.GetProperty("order_id").GetGuid(), Is.EqualTo(id));
                Assert.That(before.GetProperty("customer_id").GetGuid(), Is.EqualTo(CustomerId));
                Assert.That(before.GetProperty("vehicle_id").GetGuid(), Is.EqualTo(VehicleId));
                Assert.That(before.GetProperty("status").GetString(), Is.EqualTo("InDiagnosis"));
                Assert.That(before.GetProperty("created_at").GetDateTimeOffset(), Is.EqualTo(opened));
                Assert.That(before.GetProperty("repair_completed_at").ValueKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(before.GetProperty("duration_seconds").ValueKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(before.GetProperty("approved_quote_version").ValueKind, Is.EqualTo(JsonValueKind.Null));
                Assert.That(before.GetProperty("services")[0].GetProperty("service_id").GetGuid(), Is.EqualTo(ServiceId));
                Assert.That(before.GetProperty("services")[0].GetProperty("quantity").GetInt32(), Is.EqualTo(2));
                Assert.That(before.GetProperty("materials")[0].GetProperty("material_id").GetGuid(), Is.EqualTo(MaterialId));
                Assert.That(before.GetProperty("materials")[0].GetProperty("quantity").GetInt32(), Is.EqualTo(3));
            });

            var paymentToken = WorkloadAuthorizationTests.CreateToken("pagamento");
            using var paymentHost = ReadHost("pagamento", paymentToken, reviewerFile);
            using var payment = ServiceClient(paymentHost, paymentToken);
            var ownership = await payment.GetFromJsonAsync<JsonElement>(path + "/ownership");
            Assert.That(ownership.GetProperty("order_id").GetGuid(), Is.EqualTo(id));
            Assert.That(ownership.GetProperty("customer_id").GetGuid(), Is.EqualTo(CustomerId));
            Assert.That(ownership.EnumerateObject().Count(), Is.EqualTo(2));

            using var deniedOwner = await compositor.GetAsync(path + "/ownership");
            using var deniedDetail = await payment.GetAsync(path);
            using var deniedHuman = await client.GetAsync(path);
            Assert.That(deniedOwner.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(deniedDetail.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(deniedHuman.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));

            var lockId = await LockDiagnosisAsync(id);
            await ApplyAsync(id, new(OrderSignalKind.QuoteIssued, 1, lockId));
            await ApplyAsync(id, new(OrderSignalKind.QuoteApproved, 1));
            await PatchAsync(id, "execution/start", HttpStatusCode.NoContent);
            host.Clock.Advance(TimeSpan.FromSeconds(84.75));
            await PatchAsync(id, "execution/complete", HttpStatusCode.NoContent);
            var repaired = await compositor.GetFromJsonAsync<JsonElement>(path);
            Assert.That(repaired.GetProperty("repair_completed_at").GetDateTimeOffset(), Is.EqualTo(host.Clock.GetUtcNow()));
            Assert.That(repaired.GetProperty("duration_seconds").GetInt64(), Is.EqualTo(84));
            Assert.That(repaired.GetProperty("approved_quote_version").GetInt32(), Is.EqualTo(1));

            var paymentState = await payment.GetFromJsonAsync<JsonElement>(path + "/payment-state");
            Assert.That(paymentState.GetProperty("order_id").GetGuid(), Is.EqualTo(id));
            Assert.That(paymentState.GetProperty("status").GetString(), Is.EqualTo("WaitingForPayment"));
            Assert.That(paymentState.GetProperty("approved_quote_version").GetInt32(), Is.EqualTo(1));
            Assert.That(paymentState.EnumerateObject().Count(), Is.EqualTo(3));
            using var deniedPaymentState = await compositor.GetAsync(path + "/payment-state");
            Assert.That(deniedPaymentState.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        }
        finally
        {
            File.Delete(reviewerFile);
        }
    }

    [Test]
    public async Task InternalQueuePaginatesByPriorityAndVehicleSearchIncludesTerminalOrders()
    {
        var vehicle = Guid.NewGuid();
        var start = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var received = Guid.NewGuid();
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var delivered = Guid.NewGuid();
        var reviewerFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(reviewerFile, "test-reviewer-token");
            var token = WorkloadAuthorizationTests.CreateToken("compositor");
            using var readHost = ReadHost("compositor", token, reviewerFile);
            using var compositor = ServiceClient(readHost, token);
            const string operational = "/internal/orders/operational";
            var baseline = (await compositor.GetFromJsonAsync<JsonElement>(operational)).GetProperty("total_count").GetInt64();

            await using var database = new NpgsqlConnection(initializerConnectionString);
            await database.ExecuteAsync("""
                INSERT INTO orders (id, customer_id, vehicle_id, status, reservation_confirmed, quote_version)
                VALUES (@Id, @CustomerId, @VehicleId, @Status, false, 0);
                INSERT INTO order_status_history (id, order_id, sequence, new_status, occurred_at, reason)
                VALUES (@HistoryId, @Id, 1, 'Received', @CreatedAt, 'OrderCreated');
                """, new[]
                {
                    Row(received, "Received", start),
                    Row(first, "InExecution", start.AddDays(1)),
                    Row(second, "InExecution", start.AddDays(2)),
                    Row(delivered, "Delivered", start.AddDays(3))
                });

            var page1 = await compositor.GetFromJsonAsync<JsonElement>(operational + "?page=1&pageSize=1");
            var page2 = await compositor.GetFromJsonAsync<JsonElement>(operational + "?page=2&pageSize=1");
            Assert.That(page1.GetProperty("items")[0].GetProperty("order_id").GetGuid(), Is.EqualTo(first));
            Assert.That(page2.GetProperty("items")[0].GetProperty("order_id").GetGuid(), Is.EqualTo(second));
            Assert.That(page2.GetProperty("page").GetInt32(), Is.EqualTo(2));
            Assert.That(page2.GetProperty("page_size").GetInt32(), Is.EqualTo(1));
            Assert.That(page2.GetProperty("total_count").GetInt64(), Is.EqualTo(baseline + 3));

            var filter = $"/internal/orders?vehicleId={vehicle:D}";
            var found = await compositor.GetFromJsonAsync<JsonElement>(filter);
            Assert.That(found.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("order_id").GetGuid()),
                Is.EqualTo(new[] { delivered, second, first, received }));
            Assert.That(found.GetProperty("total_count").GetInt64(), Is.EqualTo(4L));
            var beyond = await compositor.GetFromJsonAsync<JsonElement>(filter + "&page=2147483647&pageSize=100");
            Assert.That(beyond.GetProperty("items").GetArrayLength(), Is.Zero);
            Assert.That(beyond.GetProperty("total_count").GetInt64(), Is.EqualTo(4L));

            using var invalid = await compositor.GetAsync(operational + "?pageSize=101");
            using var missingVehicle = await compositor.GetAsync("/internal/orders");
            Assert.That(invalid.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(missingVehicle.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));

            object Row(Guid id, string status, DateTime createdAt) => new
            { Id = id, CustomerId, VehicleId = vehicle, Status = status, CreatedAt = createdAt, HistoryId = Guid.NewGuid() };
        }
        finally
        {
            File.Delete(reviewerFile);
        }
    }

    [Test]
    public async Task InternalOrderReadDistinguishesAbsentOrderFromUnavailableDatabase()
    {
        var path = $"/internal/orders/{Guid.NewGuid():D}";
        var reviewerFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(reviewerFile, "test-reviewer-token");
            var token = WorkloadAuthorizationTests.CreateToken("compositor");
            using var availableHost = ReadHost("compositor", token, reviewerFile);
            using var available = ServiceClient(availableHost, token);
            using var absent = await available.GetAsync(path);
            Assert.That(absent.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));

            using var failedHost = ReadHost("compositor", token, reviewerFile,
                "Host=127.0.0.1;Port=1;Timeout=1;Username=local;Database=os_tests");
            using var failed = ServiceClient(failedHost, token);
            using var unavailable = await failed.GetAsync(path);
            Assert.That(unavailable.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
        }
        finally
        {
            File.Delete(reviewerFile);
        }
    }

    private WebApplicationFactory<Program> ReadHost(string caller, string token, string reviewerFile, string? database = null) =>
        host.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("WorkloadIdentity:ReviewerTokenFile", reviewerFile);
            if (database is not null)
                builder.UseSetting("ConnectionStrings:DefaultConnection", database);
            builder.ConfigureServices(services => services.AddHttpClient(TokenReviewer.ClientName)
                .ConfigurePrimaryHttpMessageHandler(() => new WorkloadAuthorizationTests.ReviewEndpoint(token, caller, "valid")));
        });

    private static HttpClient ServiceClient(WebApplicationFactory<Program> factory, string token)
    {
        var http = factory.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }
}
