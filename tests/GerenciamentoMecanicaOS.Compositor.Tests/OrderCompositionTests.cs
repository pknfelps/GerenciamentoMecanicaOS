using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace GerenciamentoMecanicaOS.Compositor.Tests;

public sealed class OrderCompositionTests
{
    private static readonly Guid OrderId = Guid.Parse("c18db444-93c8-453f-abae-682777633194");
    private static readonly Guid CustomerId = Guid.Parse("d6221a66-8114-4d0b-b088-397b8d0d5393");
    private static readonly Guid VehicleId = Guid.Parse("f9138532-dd33-4120-b9d4-c44ad82f7aaf");
    private static readonly Guid OtherVehicleId = Guid.Parse("c661ad43-4534-4207-b576-3dad157a4f1c");
    private static readonly Guid ServiceId = Guid.Parse("65dac346-aecb-4e69-921e-4dc4d1cdc0b0");
    private static readonly Guid MaterialId = Guid.Parse("2339fdd0-5dfc-4697-9a44-04ea3685e44f");
    private static readonly string DetailPath = $"/Orders/{OrderId:D}/details";

    [Test]
    public async Task DetailReadsOrderFirstAndFetchesFourComplementsInParallel()
    {
        var initialized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var paths = new ConcurrentBag<string>();
        var startCount = 0;
        await using var host = new CompositorHost(async (request, token) =>
        {
            var address = request.RequestUri!;
            Assert.That(request.Headers.Authorization?.Parameter, Is.EqualTo($"test-sa-{address.Host}"));
            paths.Add(address.PathAndQuery);
            if (address.Host == "os.test")
            {
                Assert.That(address.AbsolutePath, Is.EqualTo($"/internal/orders/{OrderId:D}"));
                initialized.SetResult();
                return Order(approved: 2);
            }

            Assert.That(initialized.Task.IsCompleted, Is.True);
            if (Interlocked.Increment(ref startCount) == 4)
                allStarted.SetResult();
            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(1), token);
            return address.Host switch
            {
                "atendimento.test" when address.AbsolutePath == "/Customers" => Customer(),
                "atendimento.test" => Vehicle(),
                "catalogo-estoque.test" => Reservation(),
                "pagamento.test" => Payment(2, "APPROVED", chargeVersion: 2, withPayment: true),
                _ => throw new AssertionException($"Destino inesperado {address.Host}.")
            };
        });
        using var client = host.CreateActorClient();
        using var response = await client.GetAsync(DetailPath);
        var detail = await ReadAsync(response);
        Assert.Multiple(() =>
        {
            Assert.That(paths, Has.Count.EqualTo(5));
            Assert.That(detail.GetProperty("partial").GetBoolean(), Is.False);
            Assert.That(detail.GetProperty("issues").GetArrayLength(), Is.Zero);
            Assert.That(detail.GetProperty("order").GetProperty("order_id").GetGuid(), Is.EqualTo(OrderId));
            Assert.That(detail.GetProperty("customer").GetProperty("name").GetString(), Is.EqualTo("Cliente"));
            Assert.That(detail.GetProperty("customer").TryGetProperty("email", out _), Is.False);
            Assert.That(detail.GetProperty("vehicle").GetProperty("license_plate").GetString(), Is.EqualTo("ABC1D23"));
            var reservation = detail.GetProperty("reservation");
            Assert.That(reservation.GetProperty("services")[0].GetProperty("reference_price_per_hour").GetDecimal(), Is.EqualTo(20m));
            Assert.That(reservation.GetProperty("materials")[0].GetProperty("reference_unit_price").GetDecimal(), Is.EqualTo(8m));
            var payment = detail.GetProperty("payment_details");
            var quote = payment.GetProperty("quote");
            Assert.That(quote.GetProperty("version").GetInt32(), Is.EqualTo(2));
            Assert.That(quote.GetProperty("items")[0].GetProperty("unit_price").GetDecimal(), Is.EqualTo(30m));
            Assert.That(payment.TryGetProperty("payment_instructions", out _), Is.False);
        });
    }

    [Test]
    public async Task MissingDataAndPendingBlocksDoNotMakeAnOtherwiseSuccessfulDetailPartial()
    {
        await using var host = new CompositorHost((request, _) => Task.FromResult(request.RequestUri!.Host switch
        {
            "os.test" => Order(),
            "atendimento.test" => Json("[]"),
            "catalogo-estoque.test" => new HttpResponseMessage(HttpStatusCode.NotFound),
            "pagamento.test" => Json($$"""{"order_id":"{{OrderId}}","quote":null,"charge":null,"payment":null}"""),
            _ => throw new AssertionException("Destino inesperado.")
        }));
        using var client = host.CreateActorClient();
        using var response = await client.GetAsync(DetailPath);
        var detail = await ReadAsync(response);
        var issues = Issues(detail);
        Assert.Multiple(() =>
        {
            Assert.That(detail.GetProperty("partial").GetBoolean(), Is.False);
            Assert.That(detail.GetProperty("customer").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(detail.GetProperty("reservation").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(issues["customer"], Is.EqualTo("DATA_MISSING"));
            Assert.That(issues["vehicle"], Is.EqualTo("DATA_MISSING"));
            Assert.That(issues["reservation"], Is.EqualTo("NOT_GENERATED"));
            Assert.That(issues["payment_details.quote"], Is.EqualTo("NOT_GENERATED"));
            Assert.That(issues["payment_details.charge"], Is.EqualTo("NOT_GENERATED"));
        });
    }

    [TestCase(null, 4, "AWAITING_DECISION")]
    [TestCase(null, 2, "CHANGES_REQUESTED")]
    [TestCase(3, 4, "AWAITING_DECISION")]
    public async Task DetailShowsTheApplicableQuoteOrSignalsAnInconsistentPaymentResponse(int? approved, int returned, string status)
    {
        await using var host = new CompositorHost((request, _) => Task.FromResult(request.RequestUri!.Host switch
        {
            "os.test" => Order(approved),
            "pagamento.test" => Payment(returned, status),
            "atendimento.test" when request.RequestUri.AbsolutePath == "/Customers" => Customer(),
            "atendimento.test" => Vehicle(),
            "catalogo-estoque.test" => Reservation(),
            _ => throw new AssertionException("Destino inesperado.")
        }));
        using var client = host.CreateActorClient();
        using var response = await client.GetAsync(DetailPath);
        var detail = await ReadAsync(response);
        if (approved is not null)
        {
            Assert.That(detail.GetProperty("payment_details").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(detail.GetProperty("partial").GetBoolean(), Is.True);
            Assert.That(Issues(detail)["payment_details"], Is.EqualTo("DEPENDENCY_UNAVAILABLE"));
        }
        else
        {
            Assert.That(detail.GetProperty("payment_details").GetProperty("quote").GetProperty("version").GetInt32(), Is.EqualTo(returned));
            Assert.That(detail.GetProperty("partial").GetBoolean(), Is.False);
            if (status == "CHANGES_REQUESTED")
                Assert.That(Issues(detail)["payment_details.next_quote"], Is.EqualTo("NOT_GENERATED"));
        }
    }

    [TestCase("AWAITING_DECISION", null, false)]
    [TestCase("APPROVED", 2, true)]
    [TestCase("APPROVED", null, true)]
    public async Task DetailKeepsTheOrderAndRejectsAnInconsistentFinancialBlock(string quoteStatus,
        int? chargeVersion, bool withPayment)
    {
        await using var host = new CompositorHost((request, _) => Task.FromResult(request.RequestUri!.Host switch
        {
            "os.test" => Order(approved: 3),
            "pagamento.test" => Payment(3, quoteStatus, chargeVersion, withPayment),
            "atendimento.test" when request.RequestUri.AbsolutePath == "/Customers" => Customer(),
            "atendimento.test" => Vehicle(),
            "catalogo-estoque.test" => Reservation(),
            _ => throw new AssertionException("Destino inesperado.")
        }));
        using var client = host.CreateActorClient();
        using var response = await client.GetAsync(DetailPath);
        var detail = await ReadAsync(response);

        Assert.Multiple(() =>
        {
            Assert.That(detail.GetProperty("order").GetProperty("order_id").GetGuid(), Is.EqualTo(OrderId));
            Assert.That(detail.GetProperty("customer").GetProperty("id").GetGuid(), Is.EqualTo(CustomerId));
            Assert.That(detail.GetProperty("vehicle").GetProperty("id").GetGuid(), Is.EqualTo(VehicleId));
            Assert.That(detail.GetProperty("reservation").ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(detail.GetProperty("payment_details").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(detail.GetProperty("partial").GetBoolean(), Is.True);
            Assert.That(Issues(detail), Is.EqualTo(new Dictionary<string, string>
                { ["payment_details"] = "DEPENDENCY_UNAVAILABLE" }));
        });
    }

    [Test]
    public async Task ASlowComplementReturnsPartialAndPreservesTheOtherBlocks()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = new CompositorHost(async (request, token) =>
        {
            switch (request.RequestUri!.Host)
            {
                case "os.test": return Order();
                case "atendimento.test" when request.RequestUri.AbsolutePath == "/Customers": return Customer();
                case "atendimento.test": return Vehicle();
                case "catalogo-estoque.test": return Reservation();
                case "pagamento.test":
                    try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                    finally { cancelled.TrySetResult(); }
                    throw new AssertionException("A chamada lenta deveria ter sido cancelada.");
                default: throw new AssertionException("Destino inesperado.");
            }
        });
        using var client = host.CreateActorClient();
        var elapsed = Stopwatch.StartNew();
        using var response = await client.GetAsync(DetailPath).WaitAsync(TimeSpan.FromSeconds(5));
        var detail = await ReadAsync(response);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Multiple(() =>
        {
            Assert.That(elapsed.Elapsed, Is.LessThan(TimeSpan.FromSeconds(4.5)));
            Assert.That(detail.GetProperty("partial").GetBoolean(), Is.True);
            Assert.That(detail.GetProperty("payment_details").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(detail.GetProperty("customer").ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(detail.GetProperty("reservation").ValueKind, Is.EqualTo(JsonValueKind.Object));
            Assert.That(Issues(detail)["payment_details"], Is.EqualTo("DEPENDENCY_UNAVAILABLE"));
        });
    }

    [Test]
    public async Task MalformedReservationIsUnavailableWithoutDiscardingTheOrder()
    {
        await using var host = new CompositorHost((request, _) => Task.FromResult(request.RequestUri!.Host switch
        {
            "os.test" => Order(),
            "atendimento.test" => Json("[]"),
            "catalogo-estoque.test" => Json($$"""
                {"order_id":"{{OrderId}}","status":"LOCKED","services":[null],"materials":[]}
                """),
            "pagamento.test" => Payment(1, "AWAITING_DECISION"),
            _ => throw new AssertionException("Destino inesperado.")
        }));
        using var client = host.CreateActorClient();
        using var response = await client.GetAsync(DetailPath);
        var detail = await ReadAsync(response);
        Assert.That(detail.GetProperty("order").GetProperty("order_id").GetGuid(), Is.EqualTo(OrderId));
        Assert.That(detail.GetProperty("reservation").ValueKind, Is.EqualTo(JsonValueKind.Null));
        Assert.That(Issues(detail)["reservation"], Is.EqualTo("DEPENDENCY_UNAVAILABLE"));
    }

    [Test]
    public async Task AnOrderTimeoutReturns503WithinItsOwnDeadline()
    {
        await using var host = new CompositorHost(async (request, token) =>
        {
            Assert.That(request.RequestUri!.Host, Is.EqualTo("os.test"));
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new AssertionException("A leitura de OS deveria ter sido cancelada.");
        });
        using var client = host.CreateActorClient();
        using var response = await client.GetAsync(DetailPath).WaitAsync(TimeSpan.FromSeconds(4));
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [TestCase(HttpStatusCode.NotFound, HttpStatusCode.NotFound)]
    [TestCase(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable)]
    [TestCase(HttpStatusCode.Forbidden, HttpStatusCode.ServiceUnavailable)]
    public async Task FailureToReadTheOrderSkipsComplementaryCalls(HttpStatusCode downstream, HttpStatusCode expected)
    {
        var calls = 0;
        await using var host = new CompositorHost((request, _) =>
        {
            Interlocked.Increment(ref calls);
            Assert.That(request.RequestUri!.Host, Is.EqualTo("os.test"));
            return Task.FromResult(new HttpResponseMessage(downstream));
        });
        using var client = host.CreateActorClient();
        using var response = await client.GetAsync(DetailPath);
        Assert.That(response.StatusCode, Is.EqualTo(expected));
        Assert.That(calls, Is.EqualTo(1));
    }

    [Test]
    public async Task UnrecognizedUserHeadersCannotReplaceTheGatewayContext()
    {
        await using var host = new WebApplicationFactory<Program>();
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Add("X-Role", "Mechanic");
        using var response = await client.GetAsync(DetailPath);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
    }

    [Test]
    public async Task EndpointsRequireTheMechanicRoleAndValidateTheQueryBeforeAnyOwnerRequest()
    {
        await using var host = new CompositorHost((_, _) => throw new AssertionException("Não deveria consultar um serviço."));
        using var anonymous = host.CreateClient();
        anonymous.DefaultRequestHeaders.Add("X-Role", "Mechanic");
        using var customer = host.CreateActorClient("Customer");
        using var mechanic = host.CreateActorClient();

        using var missingIdentity = await anonymous.GetAsync(DetailPath);
        using var wrongRole = await customer.GetAsync("/Orders/operational");
        using var invalidPlate = await mechanic.GetAsync("/Orders?vehicleLicensePlate=invalid");
        using var invalidPage = await mechanic.GetAsync("/Orders/operational?page=0");
        using var oversizedPage = await mechanic.GetAsync("/Orders?vehicleLicensePlate=ABC1D23&pageSize=101");
        Assert.Multiple(() =>
        {
            Assert.That(missingIdentity.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            Assert.That(wrongRole.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
            Assert.That(invalidPlate.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(invalidPage.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
            Assert.That(oversizedPage.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        });
    }

    [Test]
    public async Task QueueUsesOneBulkLookupForDistinctVehiclesAndPreservesOrderAndPagination()
    {
        var repeat = Guid.NewGuid();
        var third = Guid.NewGuid();
        var lookupCount = 0;
        await using var host = new CompositorHost(async (request, cancellationToken) =>
        {
            var url = request.RequestUri!;
            if (url.Host == "os.test")
            {
                Assert.That(url.PathAndQuery, Is.EqualTo("/internal/orders/operational?page=2&pageSize=3"));
                return Page(2, 3, 6, Summary(OrderId, VehicleId, "InExecution"),
                    Summary(repeat, VehicleId, "WaitingForExecution"), Summary(third, OtherVehicleId, "Received"));
            }
            Assert.That(url.Host, Is.EqualTo("atendimento.test"));
            Assert.That(url.AbsolutePath, Is.EqualTo("/internal/vehicles/lookup"));
            Assert.That(request.Method, Is.EqualTo(HttpMethod.Post));
            Interlocked.Increment(ref lookupCount);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            Assert.That(body.GetProperty("vehicle_ids").EnumerateArray().Select(item => item.GetGuid()),
                Is.EquivalentTo(new[] { VehicleId, OtherVehicleId }));
            return Json($$"""
                {"vehicles":[{"id":"{{VehicleId}}","license_plate":"ABC1D23"}],"missing_vehicle_ids":["{{OtherVehicleId}}"]}
                """);
        });
        using var client = host.CreateActorClient();
        using var response = await client.GetAsync("/Orders/operational?page=2&pageSize=3");
        var page = await ReadAsync(response);
        var items = page.GetProperty("items");
        Assert.Multiple(() =>
        {
            Assert.That(lookupCount, Is.EqualTo(1));
            Assert.That(page.GetProperty("page").GetInt32(), Is.EqualTo(2));
            Assert.That(page.GetProperty("page_size").GetInt32(), Is.EqualTo(3));
            Assert.That(page.GetProperty("total_count").GetInt32(), Is.EqualTo(6));
            Assert.That(page.GetProperty("partial").GetBoolean(), Is.False);
            Assert.That(items.EnumerateArray().Select(item => item.GetProperty("order_id").GetGuid()), Is.EqualTo(new[] { OrderId, repeat, third }));
            Assert.That(items[0].GetProperty("license_plate").GetString(), Is.EqualTo("ABC1D23"));
            Assert.That(items[1].GetProperty("license_plate").GetString(), Is.EqualTo("ABC1D23"));
            Assert.That(items[2].GetProperty("license_plate").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(Issues(page)["items[2].license_plate"], Is.EqualTo("DATA_MISSING"));
        });
    }

    [TestCase("unavailable")]
    [TestCase("duplicated")]
    [TestCase("unrequested")]
    [TestCase("omitted")]
    public async Task QueueKeepsTheOrdersWithNullPlatesWhenBatchLookupIsUnavailable(string outcome)
    {
        await using var host = new CompositorHost((request, _) =>
        {
            var url = request.RequestUri!;
            if (url.Host == "os.test")
                return Task.FromResult(Page(1, 20, 1, Summary(OrderId, VehicleId, "Received")));

            Assert.That(url.Host, Is.EqualTo("atendimento.test"));
            Assert.That(url.AbsolutePath, Is.EqualTo("/internal/vehicles/lookup"));
            return Task.FromResult(outcome switch
            {
                "unavailable" => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable),
                "duplicated" => Json($$"""
                    {"vehicles":[{"id":"{{VehicleId}}","license_plate":"ABC1D23"}],"missing_vehicle_ids":["{{VehicleId}}"]}
                    """),
                "unrequested" => Json($$"""
                    {"vehicles":[{"id":"{{OtherVehicleId}}","license_plate":"XYZ1A23"}],"missing_vehicle_ids":[]}
                    """),
                "omitted" => Json("""{"vehicles":[],"missing_vehicle_ids":[]}"""),
                _ => throw new AssertionException("Cenário inesperado.")
            });
        });
        using var client = host.CreateActorClient();
        using var response = await client.GetAsync("/Orders/operational");
        var page = await ReadAsync(response);
        Assert.Multiple(() =>
        {
            Assert.That(page.GetProperty("partial").GetBoolean(), Is.True);
            Assert.That(page.GetProperty("total_count").GetInt32(), Is.EqualTo(1));
            var item = page.GetProperty("items").EnumerateArray().Single();
            Assert.That(item.GetProperty("order_id").GetGuid(), Is.EqualTo(OrderId));
            Assert.That(item.GetProperty("license_plate").ValueKind, Is.EqualTo(JsonValueKind.Null));
            Assert.That(Issues(page), Is.EqualTo(new Dictionary<string, string>
                { ["items.license_plate"] = "DEPENDENCY_UNAVAILABLE" }));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AnEmptyPageOrFailedOrderReadDoesNotTriggerBatchLookup(bool emptyPage)
    {
        var primaryReads = 0;
        await using var host = new CompositorHost((request, _) =>
        {
            Assert.That(request.RequestUri!.Host, Is.EqualTo("os.test"));
            Assert.That(request.RequestUri.PathAndQuery, Is.EqualTo("/internal/orders/operational?page=4&pageSize=3"));
            Interlocked.Increment(ref primaryReads);
            return Task.FromResult(emptyPage ? Page(4, 3, 7) : new HttpResponseMessage(HttpStatusCode.Forbidden));
        });
        using var client = host.CreateActorClient();
        using var response = await client.GetAsync("/Orders/operational?page=4&pageSize=3");

        Assert.That(primaryReads, Is.EqualTo(1));
        if (!emptyPage)
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            return;
        }

        var page = await ReadAsync(response);
        Assert.Multiple(() =>
        {
            Assert.That(page.GetProperty("items").GetArrayLength(), Is.Zero);
            Assert.That(page.GetProperty("page").GetInt32(), Is.EqualTo(4));
            Assert.That(page.GetProperty("page_size").GetInt32(), Is.EqualTo(3));
            Assert.That(page.GetProperty("total_count").GetInt32(), Is.EqualTo(7));
            Assert.That(page.GetProperty("partial").GetBoolean(), Is.False);
            Assert.That(Issues(page), Is.Empty);
        });
    }

    [TestCase("abc1d23", "ABC1D23")]
    [TestCase("xyz1234", "XYZ1234")]
    public async Task SearchResolvesThePlateThenFiltersByUuidIncludingClosedOrders(string input, string plate)
    {
        var received = new ConcurrentQueue<string>();
        await using var host = new CompositorHost((request, _) =>
        {
            var url = request.RequestUri!;
            received.Enqueue(url.PathAndQuery);
            return Task.FromResult(url.Host == "atendimento.test"
                ? Vehicle(plate)
                : Page(2, 1, 2, $$"""
                    {"order_id":"{{OrderId}}","vehicle_id":"{{VehicleId}}","status":"Delivered",
                     "created_at":"2026-11-28T10:00:00Z","repair_completed_at":"2026-11-28T10:35:00Z",
                     "duration_seconds":2100}
                    """));
        });
        using var client = host.CreateActorClient();
        using var response = await client.GetAsync($"/Orders?vehicleLicensePlate={input}&page=2&pageSize=1");
        var page = await ReadAsync(response);
        var item = page.GetProperty("items")[0];
        Assert.Multiple(() =>
        {
            Assert.That(received, Is.EqualTo(new[]
                { $"/Vehicles?licensePlate={plate}", $"/internal/orders?vehicleId={VehicleId:D}&page=2&pageSize=1" }));
            Assert.That(item.EnumerateObject().Select(field => field.Name), Is.EquivalentTo(new[]
                { "order_id", "status", "created_at", "repair_completed_at", "duration_seconds", "license_plate" }));
            Assert.That(item.GetProperty("order_id").GetGuid(), Is.EqualTo(OrderId));
            Assert.That(item.GetProperty("created_at").GetDateTimeOffset(),
                Is.EqualTo(new DateTimeOffset(2026, 11, 28, 10, 0, 0, TimeSpan.Zero)));
            Assert.That(item.GetProperty("repair_completed_at").GetDateTimeOffset(),
                Is.EqualTo(new DateTimeOffset(2026, 11, 28, 10, 35, 0, TimeSpan.Zero)));
            Assert.That(item.GetProperty("duration_seconds").GetInt64(), Is.EqualTo(2100));
            Assert.That(item.GetProperty("status").GetString(), Is.EqualTo("Delivered"));
            Assert.That(item.GetProperty("license_plate").GetString(), Is.EqualTo(plate));
            Assert.That(page.GetProperty("total_count").GetInt32(), Is.EqualTo(2));
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task SearchWithoutAResolvedVehicleDoesNotAskOsForAnUnfilteredPage(bool missing)
    {
        await using var host = new CompositorHost((request, _) =>
        {
            Assert.That(request.RequestUri!.Host, Is.EqualTo("atendimento.test"));
            return Task.FromResult(missing ? Json("[]") : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        });
        using var client = host.CreateActorClient();
        using var response = await client.GetAsync("/Orders?vehicleLicensePlate=ABC1D23&page=3");
        if (missing)
        {
            var page = await ReadAsync(response);
            Assert.That(page.GetProperty("items").GetArrayLength(), Is.Zero);
            Assert.That(page.GetProperty("page").GetInt32(), Is.EqualTo(3));
        }
        else
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
    }

    [TestCase(1, true)]
    [TestCase(2, false)]
    public async Task SearchRejectsAnOrderPageWithTheWrongVehicleOrPageNumber(int returnedPage, bool matchingVehicle)
    {
        var paths = new ConcurrentQueue<string>();
        await using var host = new CompositorHost((request, _) =>
        {
            var url = request.RequestUri!;
            paths.Enqueue(url.PathAndQuery);
            return Task.FromResult(url.Host switch
            {
                "atendimento.test" => Vehicle(),
                "os.test" => Page(returnedPage, 1, 2,
                    Summary(OrderId, matchingVehicle ? VehicleId : OtherVehicleId, "Delivered")),
                _ => throw new AssertionException("Destino inesperado.")
            });
        });
        using var client = host.CreateActorClient();
        using var response = await client.GetAsync("/Orders?vehicleLicensePlate=ABC1D23&page=2&pageSize=1");
        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.ServiceUnavailable));
            Assert.That(paths, Is.EqualTo(new[]
                { "/Vehicles?licensePlate=ABC1D23", $"/internal/orders?vehicleId={VehicleId:D}&page=2&pageSize=1" }));
        });
    }

    [TestCase("Mechanic", "Mechanic", "match", HttpStatusCode.OK)]
    [TestCase("Customer", "Customer", "match", HttpStatusCode.Forbidden)]
    [TestCase("Customer", "Mechanic", "match", HttpStatusCode.OK)]
    [TestCase("Mechanic", "Mechanic", "wrong-id", HttpStatusCode.OK)]
    [TestCase("Mechanic", "Mechanic", "duplicate", HttpStatusCode.Unauthorized)]
    [TestCase("Mechanic", "Mechanic", "id-missing", HttpStatusCode.Unauthorized)]
    [TestCase(null, "Mechanic", "match", HttpStatusCode.OK)]
    public async Task GatewayContextIsAuthoritativeAndDownstreamUsesOnlyServiceIdentity(
        string? jwtRole, string headerRole, string identity, HttpStatusCode expected)
    {
        var calls = 0;
        await using var host = new CompositorHost((request, _) =>
        {
            calls++;
            Assert.That(request.Headers.Authorization?.Parameter, Is.EqualTo("test-sa-os.test"));
            Assert.That(request.Headers.Contains("X-Mecanica-User-Id"), Is.False);
            Assert.That(request.Headers.Contains("X-Mecanica-User-Role"), Is.False);
            return Task.FromResult(Page(1, 20, 0));
        });
        using var client = jwtRole is null ? host.CreateClient() : host.CreateActorClient(jwtRole, CustomerId);
        client.DefaultRequestHeaders.Remove("X-Mecanica-User-Id");
        client.DefaultRequestHeaders.Remove("X-Mecanica-User-Role");
        using var request = new HttpRequestMessage(HttpMethod.Get, "/Orders/operational");
        if (identity != "id-missing")
            request.Headers.Add("X-Mecanica-User-Id", (identity == "wrong-id" ? VehicleId : CustomerId).ToString("D"));
        request.Headers.Add("X-Mecanica-User-Role", headerRole);
        if (identity == "duplicate")
            request.Headers.Add("x-mecanica-user-role", headerRole);

        using var response = await client.SendAsync(request);
        Assert.That(response.StatusCode, Is.EqualTo(expected));
        Assert.That(calls, Is.EqualTo(expected == HttpStatusCode.OK ? 1 : 0));
    }

    [Test]
    public async Task ServiceAccountTokenIsRereadAfterRotation()
    {
        var tokens = new ConcurrentQueue<string?>();
        await using var host = new CompositorHost((request, _) =>
        {
            tokens.Enqueue(request.Headers.Authorization?.Parameter);
            return Task.FromResult(Page(1, 20, 0));
        });
        using var client = host.CreateActorClient();
        using var first = await client.GetAsync("/Orders/operational");
        await ReadAsync(first);
        host.WriteToken("os.test", "test-rotated-sa");
        using var next = await client.GetAsync("/Orders/operational");
        await ReadAsync(next);
        Assert.That(tokens, Is.EqualTo(new[] { "test-sa-os.test", "test-rotated-sa" }));
    }

    private static HttpResponseMessage Order(int? approved = null) => Json($$"""
        {"order_id":"{{OrderId}}","customer_id":"{{CustomerId}}","vehicle_id":"{{VehicleId}}","status":"InDiagnosis",
         "created_at":"2026-11-28T10:00:00Z","services":[{"service_id":"{{ServiceId}}","quantity":2}],"materials":[],
         "approved_quote_version":{{approved?.ToString() ?? "null"}}}
        """);

    private static HttpResponseMessage Customer() => Json($$"""
        [{"id":"{{CustomerId}}","name":"Cliente","document":"doc","email":"extra@example.com"}]
        """);

    private static HttpResponseMessage Vehicle(string plate = "ABC1D23") => Json($$"""
        [{"id":"{{VehicleId}}","licensePlate":"{{plate}}","brand":"Marca","model":"Modelo","year":2020}]
        """);

    private static HttpResponseMessage Reservation() => Json($$"""
        {"order_id":"{{OrderId}}","status":"LOCKED","services":[{"service_id":"{{ServiceId}}","quantity":2,
         "description":"Serviço","hours":1.5,"price_per_hour":20}],"materials":[{"material_id":"{{MaterialId}}",
         "quantity":1,"name":"Peça","unit_price":8}]}
        """);

    private static HttpResponseMessage Payment(int version, string status, int? chargeVersion = null, bool withPayment = false)
    {
        var charge = chargeVersion is not null ? $$"""
            {"charge_id":"{{Guid.NewGuid()}}","quote_version":{{chargeVersion}},"status":"PAID","amount":60,"currency":"BRL"}
            """ : "null";
        var payment = withPayment ? """{"status":"APPROVED","confirmed_at":"2026-11-28T11:00:00Z"}""" : "null";
        return Json($$"""
            {"order_id":"{{OrderId}}","quote":{"version":{{version}},"status":"{{status}}","issued_at":"2026-11-28T10:00:00Z",
             "currency":"BRL","items":[{"type":"SERVICE","description":"Serviço","quantity":2,"unit_price":30,"subtotal":60}],"total":60},
             "charge":{{charge}},"payment":{{payment}},"payment_instructions":"somente cliente"}
            """);
    }

    private static string Summary(Guid id, Guid vehicle, string status) => $$"""
        {"order_id":"{{id}}","vehicle_id":"{{vehicle}}","status":"{{status}}","created_at":"2026-11-28T10:00:00Z"}
        """;

    private static HttpResponseMessage Page(int number, int size, long total, params string[] items) =>
        Json($$"""{"items":[{{string.Join(",", items)}}],"page":{{number}},"page_size":{{size}},"total_count":{{total}}}""");

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage response)
    {
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static Dictionary<string, string> Issues(JsonElement response) =>
        response.GetProperty("issues").EnumerateArray().ToDictionary(
            item => item.GetProperty("path").GetString()!, item => item.GetProperty("code").GetString()!);
}
