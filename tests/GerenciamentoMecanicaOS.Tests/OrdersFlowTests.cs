using GerenciamentoMecanica.GatewayTesting;
using GerenciamentoMecanica.Observability;
using GerenciamentoMecanica.SignalTesting;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Dapper;
using GerenciamentoMecanicaOS.Application;
using GerenciamentoMecanicaOS.Domain;
using GerenciamentoMecanicaOS.Infrastructure;
using GerenciamentoMecanicaOS.Infrastructure.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using Testcontainers.PostgreSql;

namespace GerenciamentoMecanicaOS.Tests;

[NonParallelizable]
public partial class OrdersFlowTests
{
    private const string Document = "529.982.247-25";
    private static readonly Guid CustomerId = Guid.Parse("d4bdf92a-a365-40b2-aeb8-c4e7fe7a6a17");
    private static readonly Guid VehicleId = Guid.Parse("d824553c-29c7-4c0a-82c6-4d79ddcfc1f2");
    private static readonly Guid ServiceId = Guid.Parse("75ba280a-09ed-453e-a84b-af8a22f3ab2f");
    private static readonly Guid MaterialId = Guid.Parse("50353b80-1e11-40b7-b884-7b8952458ab5");
    private PostgreSqlContainer? postgres;
    private string initializerConnectionString = null!;
    private string connectionString = null!;
    private TestHost host = null!;
    private HttpClient client = null!;

    [OneTimeSetUp]
    public async Task InitializeDatabase()
    {
        var externalConnection = Environment.GetEnvironmentVariable("OS_TEST_DB_CONNECTION");
        if (string.IsNullOrWhiteSpace(externalConnection))
        {
            postgres = new PostgreSqlBuilder("postgres:16.15").WithDatabase("os_tests").Build();
            await postgres.StartAsync();
            initializerConnectionString = postgres.GetConnectionString();
        }
        else
            initializerConnectionString = externalConnection;

        await using var connection = new NpgsqlConnection(initializerConnectionString);
        await connection.OpenAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        var count = await connection.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = 'public'", transaction: transaction);
        Assert.That(count, Is.Zero, "Use um database PostgreSQL descartável e vazio.");
        await connection.ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Init.sql")),
            transaction: transaction);

        var applicationConnection = Environment.GetEnvironmentVariable("OS_TEST_APP_DB_CONNECTION");
        if (postgres is not null)
        {
            await connection.ExecuteAsync("CREATE ROLE mecanica_os_app NOLOGIN;", transaction: transaction);
            applicationConnection = new NpgsqlConnectionStringBuilder(initializerConnectionString)
            {
                Options = "-c role=mecanica_os_app"
            }.ConnectionString;
        }

        connectionString = initializerConnectionString;
        if (!string.IsNullOrWhiteSpace(applicationConnection))
        {
            await connection.ExecuteAsync(
                await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "GrantApplicationAccess.sql")),
                transaction: transaction);
            connectionString = applicationConnection;
        }

        await transaction.CommitAsync();
    }

    [TestCase("/health/startup", HttpStatusCode.OK)]
    [TestCase("/health/live", HttpStatusCode.OK)]
    [TestCase("/health/ready", HttpStatusCode.ServiceUnavailable)]
    public async Task ProbesDistinguishStartupAndLivenessFromPostgreSqlReadiness(string path, HttpStatusCode expected)
    {
        using var disconnectedHost = new TestHost("Host=127.0.0.1;Port=1;Database=os_tests;Username=tests");
        using var probeClient = disconnectedHost.CreateClient();
        using var response = await probeClient.GetAsync(path);

        Assert.That(response.StatusCode, Is.EqualTo(expected));
    }

    [Test]
    public async Task ReadinessSucceedsWithTheInitializedSchemaAndApplicationRole()
    {
        using var probeClient = host.CreateClient();
        using var response = await probeClient.GetAsync("/health/ready");

        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }

    [OneTimeTearDown]
    public async Task DisposeDatabase()
    {
        if (postgres is not null)
            await postgres.DisposeAsync();
    }

    [SetUp]
    public void OpenHttpClient()
    {
        host = new(connectionString);
        client = host.CreateClient();
        UseToken("Mechanic", Guid.NewGuid());
    }

    [TearDown]
    public void CloseHttpClient()
    {
        client.Dispose();
        host.Dispose();
    }

    [TestCase(0)]
    [TestCase(35)]
    public async Task MechanicCompletesRepairAndDeliveryOnlyAfterTheCorrelatedPayment(int repairMinutes)
    {
        var openedAt = host.Clock.GetUtcNow().UtcDateTime;
        var id = await OpenOrderAsync();

        await PatchAsync(id, "diagnosis/start", HttpStatusCode.NoContent);
        await PatchAsync(id, "diagnosis/complete", HttpStatusCode.UnprocessableEntity);
        using var added = await client.PostAsJsonAsync($"/Orders/{id}/services", new { id = ServiceId, value = 2 });
        Assert.That(added.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        using var edited = await client.PostAsJsonAsync($"/Orders/{id}/materials", new { id = MaterialId, value = 1 });
        Assert.That(edited.StatusCode, Is.EqualTo(HttpStatusCode.OK));

        var operation = await LockDiagnosisAsync(id);
        Assert.That(await ApplyAsync(id, new(OrderSignalKind.QuoteApproved, 1)), Is.EqualTo(SignalResult.AwaitingPrerequisite));
        Assert.That(await ApplyAsync(id, new(OrderSignalKind.QuoteIssued, 1, Guid.NewGuid())), Is.EqualTo(SignalResult.Obsolete));
        Assert.That(await ApplyAsync(id, new(OrderSignalKind.QuoteIssued, 1, operation)), Is.EqualTo(SignalResult.Applied));
        await VerifyStatusAsync(id, "WaitingForApproval");
        await PatchAsync(id, "execution/start", HttpStatusCode.UnprocessableEntity);
        Assert.That(await ApplyAsync(id, new(OrderSignalKind.QuoteApproved, 1)), Is.EqualTo(SignalResult.Applied));
        await PatchAsync(id, "execution/start", HttpStatusCode.NoContent);

        await using var database = new NpgsqlConnection(connectionString);
        Assert.That(await ReadTimelineAsync(database, id), Is.EqualTo(new TimelineRow(openedAt, null, null)));
        var repairDuration = TimeSpan.FromMinutes(repairMinutes);
        host.Clock.Advance(repairDuration);
        var repairCompletedAt = host.Clock.GetUtcNow().UtcDateTime;
        await PatchAsync(id, "execution/complete", HttpStatusCode.NoContent);
        await VerifyStatusAsync(id, "WaitingForPayment");
        await PatchAsync(id, "delivery", HttpStatusCode.UnprocessableEntity);

        host.Clock.Advance(TimeSpan.FromMinutes(5));
        var chargeId = Guid.NewGuid();
        Assert.That(await ApplyAsync(id, new(OrderSignalKind.PaymentConfirmed, 2, ChargeId: chargeId)), Is.EqualTo(SignalResult.Obsolete));
        Assert.That(await ApplyAsync(id, new(OrderSignalKind.PaymentConfirmed, 1, ChargeId: chargeId)), Is.EqualTo(SignalResult.Applied));
        Assert.That(await ApplyAsync(id, new(OrderSignalKind.PaymentConfirmed, 1, ChargeId: chargeId)), Is.EqualTo(SignalResult.Obsolete));
        await PatchAsync(id, "delivery", HttpStatusCode.NoContent);
        await VerifyStatusAsync(id, "Delivered");
        Assert.That(await ReadTimelineAsync(database, id),
            Is.EqualTo(new TimelineRow(openedAt, repairCompletedAt, repairDuration)));

        var history = (await database.QueryAsync<HistoryRow>("""
            SELECT sequence, previous_status AS "PreviousStatus", new_status AS "NewStatus",
                occurred_at AS "OccurredAt", reason, charge_id AS "ChargeId"
            FROM order_status_history WHERE order_id = @Id ORDER BY sequence
            """, new { Id = id })).ToArray();
        var messages = (await database.QueryAsync<string>(
            "SELECT payload::text FROM order_outbox WHERE order_id = @Id AND message_type <> 'SendEmail' ORDER BY message_type", new { Id = id })).ToArray();
        var ownership = await database.QuerySingleAsync<OwnerRow>("""
            SELECT customer_id AS "CustomerId", vehicle_id AS "VehicleId", approved_quote_version AS "QuoteVersion",
                lock_operation_id AS "LockOperationId"
            FROM orders WHERE id = @Id
            """, new { Id = id });
        var services = await database.QueryAsync<OrderItem>(
            "SELECT service_id AS id, quantity FROM order_services WHERE order_id = @Id", new { Id = id });
        var materials = await database.QueryAsync<OrderItem>(
            "SELECT material_id AS id, quantity FROM order_materials WHERE order_id = @Id", new { Id = id });
        Assert.Multiple(() =>
        {
            Assert.That(history.Select(row => row.Sequence), Is.EqualTo(Enumerable.Range(1, 9)));
            Assert.That(history.Select(row => row.NewStatus), Is.EqualTo(new[]
            {
                "Received", "InDiagnosis", "WaitingForQuote", "WaitingForApproval", "WaitingForExecution",
                "InExecution", "WaitingForPayment", "WaitingForDelivery", "Delivered"
            }));
            var expectedPreviousStatuses = new string?[] { null }.Concat(history.Take(8).Select(row => row.NewStatus));
            Assert.That(history.Select(row => row.PreviousStatus), Is.EqualTo(expectedPreviousStatuses));
            Assert.That(history.Select(row => row.OccurredAt), Is.Ordered);
            Assert.That(history.Single(row => row.Reason == "PaymentConfirmed").ChargeId, Is.EqualTo(chargeId));
            Assert.That(history.Single(row => row.Reason == "ServiceCompleted").NewStatus, Is.EqualTo("WaitingForPayment"));
            Assert.That(ownership, Is.EqualTo(new OwnerRow(CustomerId, VehicleId, 1, operation)));
            Assert.That(services, Is.EqualTo(new[] { new OrderItem(ServiceId, 2) }));
            Assert.That(materials, Is.EqualTo(new[] { new OrderItem(MaterialId, 1) }));
            Assert.That(messages, Has.Length.EqualTo(2));
        });
        using var quote = JsonDocument.Parse(messages[0]);
        using var repair = JsonDocument.Parse(messages[1]);
        Assert.Multiple(() =>
        {
            Assert.That(quote.RootElement.GetProperty("message_type").GetString(), Is.EqualTo("GenerateQuote"));
            Assert.That(quote.RootElement.GetProperty("operation_id").GetGuid(), Is.EqualTo(operation));
            Assert.That(repair.RootElement.GetProperty("message_type").GetString(), Is.EqualTo("RepairCompleted"));
            Assert.That(repair.RootElement.GetProperty("lock_operation_id").GetGuid(), Is.EqualTo(operation));
            Assert.That(repair.RootElement.GetProperty("completed_at").GetDateTime(),
                Is.EqualTo(history.Single(row => row.Reason == "ServiceCompleted").OccurredAt));
        });
    }

    [Test]
    public async Task OpeningAndStatusRequireMatchingActiveCustomer()
    {
        var id = await OpenOrderAsync();
        UseToken("Customer", CustomerId);
        await VerifyStatusAsync(id, "Received");
        using var noMutation = await client.PatchAsync($"/Orders/{id}/diagnosis/start", null);
        Assert.That(noMutation.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        UseToken("Customer", Guid.NewGuid());
        using var wrongOwner = await client.GetAsync($"/Orders/{id}/status");
        Assert.That(wrongOwner.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        host.Dependencies.Customer = host.Dependencies.Customer! with { Status = "Inactive" };
        UseToken("Customer", CustomerId);
        using var inactiveStatus = await client.GetAsync($"/Orders/{id}/status");
        Assert.That(inactiveStatus.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));

        UseToken("Mechanic", Guid.NewGuid());
        using var inactiveOpening = await client.PostAsJsonAsync("/Orders", new { customerId = CustomerId, vehicleId = VehicleId });
        Assert.That(inactiveOpening.StatusCode, Is.EqualTo(HttpStatusCode.Forbidden));
        host.Dependencies.Customer = host.Dependencies.Customer! with { Status = "Active" };
        host.Dependencies.Vehicle = host.Dependencies.Vehicle! with { CustomerDocument = "111.444.777-35" };
        using var mismatchedOpening = await client.PostAsJsonAsync("/Orders", new { customerId = CustomerId, vehicleId = VehicleId });
        Assert.That(mismatchedOpening.StatusCode, Is.EqualTo(HttpStatusCode.BadRequest));
        host.Dependencies.Vehicle = null;
        using var absentVehicle = await client.PostAsJsonAsync("/Orders", new { customerId = CustomerId, vehicleId = VehicleId });
        Assert.That(absentVehicle.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
        using var deleted = await client.DeleteAsync($"/Orders/{id}");
        Assert.That(deleted.StatusCode, Is.EqualTo(HttpStatusCode.NotFound));
    }

    [TestCase("valid", HttpStatusCode.Created, 2)]
    [TestCase("missing-customer", HttpStatusCode.NotFound, 1)]
    [TestCase("inactive-customer", HttpStatusCode.Forbidden, 1)]
    [TestCase("missing-vehicle", HttpStatusCode.NotFound, 2)]
    [TestCase("wrong-owner", HttpStatusCode.BadRequest, 2)]
    [TestCase("wrong-customer-id", HttpStatusCode.ServiceUnavailable, 1)]
    [TestCase("wrong-vehicle-id", HttpStatusCode.ServiceUnavailable, 2)]
    [TestCase("invalid-customer-body", HttpStatusCode.ServiceUnavailable, 1)]
    [TestCase("upstream-failure", HttpStatusCode.ServiceUnavailable, 1)]
    [TestCase("upstream-unauthorized", HttpStatusCode.ServiceUnavailable, 1)]
    [TestCase("upstream-timeout", HttpStatusCode.ServiceUnavailable, 1)]
    [TestCase("missing-token-file", HttpStatusCode.ServiceUnavailable, 0)]
    public async Task OpeningValidatesAttendanceHttpResponsesBeforeWriting(string scenario, HttpStatusCode expected, int calls)
    {
        var customerId = Guid.NewGuid();
        var vehicleId = Guid.NewGuid();
        var transport = new AttendanceTransport(customerId, vehicleId, scenario);
        var tokenFile = Path.GetTempFileName();
        try
        {
            if (scenario == "missing-token-file")
                File.Delete(tokenFile);
            else
                await File.WriteAllTextAsync(tokenFile, AttendanceTransport.ProjectedToken + "\n");

            using var httpHost = new TestHost(connectionString, transport, tokenFile);
            using var httpClient = httpHost.CreateClient();
            httpClient.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
            httpClient.SetGatewayUser(client.DefaultRequestHeaders.GetValues("X-Mecanica-User-Role").Single(), Guid.Parse(client.DefaultRequestHeaders.GetValues("X-Mecanica-User-Id").Single()));
            await using var database = new NpgsqlConnection(connectionString);
            var ordersBefore = await database.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM orders");
            using var response = await httpClient.PostAsJsonAsync("/Orders", new { customerId, vehicleId });
            Assert.That(response.StatusCode, Is.EqualTo(expected), await response.Content.ReadAsStringAsync());

            var expectedCalls = new[] { $"/Customers?id={customerId:D}", $"/Vehicles?id={vehicleId:D}" }.Take(calls);
            Assert.That(transport.Requests, Is.EqualTo(expectedCalls));

            var ordersAfter = await database.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM orders");
            Assert.That(ordersAfter - ordersBefore, Is.EqualTo(expected == HttpStatusCode.Created ? 1L : 0L));
            var orders = (await database.QueryAsync<Guid>("""
                SELECT id FROM orders WHERE customer_id = @CustomerId AND vehicle_id = @VehicleId
                """, new { CustomerId = customerId, VehicleId = vehicleId })).ToArray();
            if (expected != HttpStatusCode.Created)
            {
                Assert.That(orders, Is.Empty);
                var detail = scenario switch
                {
                    "missing-customer" => "Cliente não encontrado",
                    "inactive-customer" => "O cliente precisa estar ativo para abrir uma ordem",
                    "missing-vehicle" => "Veículo não encontrado",
                    "wrong-owner" => "O veículo informado não pertence ao cliente",
                    _ => "Integração com Atendimento indisponível."
                };
                using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                Assert.That(problem.RootElement.GetProperty("detail").GetString(), Is.EqualTo(detail));
                return;
            }

            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.That(orders, Is.EqualTo(new[] { body.RootElement.GetProperty("id").GetGuid() }));
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Test]
    public async Task ManualRetryReusesPendingAdjustmentAndKeepsOriginalItemsUntilConfirmation()
    {
        var id = await OpenOrderAsync();
        await PatchAsync(id, "diagnosis/start", HttpStatusCode.NoContent);
        host.Dependencies.Outcome = () => new(false);
        using var timedOut = await client.PostAsJsonAsync($"/Orders/{id}/materials", new { id = MaterialId, value = 3 });
        Assert.That(timedOut.StatusCode, Is.EqualTo(HttpStatusCode.GatewayTimeout));
        var firstOperation = host.Dependencies.Operations.Single().OperationId;
        await PatchAsync(id, "diagnosis/complete", HttpStatusCode.Conflict);
        using var otherEdit = await client.PostAsJsonAsync($"/Orders/{id}/materials", new { id = MaterialId, value = 4 });
        Assert.That(otherEdit.StatusCode, Is.EqualTo(HttpStatusCode.Conflict));

        await using var database = new NpgsqlConnection(connectionString);
        const string countSql = "SELECT COUNT(*) FROM order_materials WHERE order_id = @Id";
        Assert.That(await database.ExecuteScalarAsync<long>(countSql, new { Id = id }), Is.Zero);
        host.Dependencies.Outcome = () => new(true);
        using var retried = await client.PostAsJsonAsync($"/Orders/{id}/materials", new { id = MaterialId, value = 3 });
        Assert.That(retried.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        Assert.That(host.Dependencies.Operations, Has.Count.EqualTo(2));
        Assert.That(host.Dependencies.Operations[1].OperationId, Is.EqualTo(firstOperation));
        Assert.That(await database.ExecuteScalarAsync<int>("SELECT quantity FROM order_materials WHERE order_id = @Id", new { Id = id }), Is.EqualTo(3));

        host.Dependencies.Outcome = () => new(false, OrderFailureKind.Rule, "INSUFFICIENT_STOCK");
        using var rejected = await client.PostAsJsonAsync($"/Orders/{id}/materials", new { id = MaterialId, value = 1 });
        Assert.That(rejected.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
        using var error = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.That(error.RootElement.GetProperty("code").GetString(), Is.EqualTo("INSUFFICIENT_STOCK"));
        Assert.That(await database.ExecuteScalarAsync<int>("SELECT quantity FROM order_materials WHERE order_id = @Id", new { Id = id }), Is.EqualTo(3));
        Assert.That(await database.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM order_reservation_operations WHERE order_id = @Id", new { Id = id }), Is.Zero);

        host.Dependencies.Outcome = () => new(true);
        using var removed = await client.PatchAsJsonAsync($"/Orders/{id}/materials", new { id = MaterialId, value = 3 });
        Assert.That(removed.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
        Assert.That(host.Dependencies.Operations.Last().Materials, Is.Empty);
        Assert.That(await database.ExecuteScalarAsync<long>(countSql, new { Id = id }), Is.Zero);
        await PatchAsync(id, "diagnosis/complete", HttpStatusCode.UnprocessableEntity);
    }

    [Test]
    public async Task RevisionOnlyReturnsToDiagnosisAfterReopeningAndRejectionRequiresRelease()
    {
        var openedAt = host.Clock.GetUtcNow().UtcDateTime;
        var id = await OpenOrderAsync([new(ServiceId, 1)]);
        Assert.That(host.Dependencies.Operations, Is.Empty);
        await PatchAsync(id, "diagnosis/start", HttpStatusCode.NoContent);
        var first = await LockDiagnosisAsync(id);
        Assert.That(host.Dependencies.Operations.Select(op => op.Request.Action),
            Is.EqualTo(new[] { ReservationAction.Initialize, ReservationAction.Lock }));
        await ApplyAsync(id, new(OrderSignalKind.QuoteIssued, 1, first));
        Assert.That(await ApplyAsync(id, new(OrderSignalKind.ReservationReopened, 1, Guid.NewGuid())), Is.EqualTo(SignalResult.Obsolete));
        await VerifyStatusAsync(id, "WaitingForApproval");
        Assert.That(await ApplyAsync(id, new(OrderSignalKind.ReservationReopened, 1, first)), Is.EqualTo(SignalResult.Applied));
        await VerifyStatusAsync(id, "InDiagnosis");

        var second = await LockDiagnosisAsync(id);
        Assert.That(second, Is.Not.EqualTo(first));
        await ApplyAsync(id, new(OrderSignalKind.QuoteIssued, 2, second));
        Assert.That(await ApplyAsync(id, new(OrderSignalKind.ReservationReleased, 1, first)), Is.EqualTo(SignalResult.Obsolete));
        await VerifyStatusAsync(id, "WaitingForApproval");
        host.Clock.Advance(TimeSpan.FromMinutes(20));
        Assert.That(await ApplyAsync(id, new(OrderSignalKind.ReservationReleased, 2, second)), Is.EqualTo(SignalResult.Applied));
        await VerifyStatusAsync(id, "Finished");
        await PatchAsync(id, "delivery", HttpStatusCode.UnprocessableEntity);
        await using var database = new NpgsqlConnection(connectionString);
        Assert.That(await ReadTimelineAsync(database, id),
            Is.EqualTo(new TimelineRow(openedAt, null, null)));
    }

    [TestCase("""
        INSERT INTO public.order_services (order_id, service_id, quantity) VALUES (@Id, @ItemId, 1)
        """, "order_services_order_id_fkey")]
    [TestCase("""
        INSERT INTO public.order_materials (order_id, material_id, quantity) VALUES (@Id, @ItemId, 1)
        """, "order_materials_order_id_fkey")]
    public async Task SurveyItemsRequireAnOrderInTheLocalDatabase(string sql, string constraint)
    {
        await using var database = new NpgsqlConnection(connectionString);
        await database.OpenAsync();
        await using var transaction = await database.BeginTransactionAsync();
        var error = Assert.ThrowsAsync<PostgresException>(async () =>
            await database.ExecuteAsync(sql, new { Id = Guid.NewGuid(), ItemId = Guid.NewGuid() }, transaction))!;
        Assert.Multiple(() =>
        {
            Assert.That(error.SqlState, Is.EqualTo(PostgresErrorCodes.ForeignKeyViolation));
            Assert.That(error.ConstraintName, Is.EqualTo(constraint));
        });
    }

    [Test]
    public async Task HistoryRemainsCorrelatedAfterRemovingTheOperationalRow()
    {
        var id = await OpenOrderAsync();
        await using var database = new NpgsqlConnection(initializerConnectionString);
        await database.OpenAsync();
        await using var transaction = await database.BeginTransactionAsync();
        await database.ExecuteAsync("DELETE FROM order_outbox WHERE order_id = @Id", new { Id = id }, transaction);
        Assert.That(await database.ExecuteAsync("DELETE FROM orders WHERE id = @Id", new { Id = id }, transaction),
            Is.EqualTo(1));
        Assert.That(await database.QuerySingleAsync<string>(
            "SELECT new_status FROM order_status_history WHERE order_id = @Id AND sequence = 1",
            new { Id = id }, transaction), Is.EqualTo("Received"));
    }

    [Test]
    public async Task OutboxFailureRollsBackDiagnosisTransitionAndLeavesTheLockAvailableForRetry()
    {
        var id = await OpenOrderAsync();
        await PatchAsync(id, "diagnosis/start", HttpStatusCode.NoContent);
        using var added = await client.PostAsJsonAsync($"/Orders/{id}/services", new { id = ServiceId, value = 1 });
        Assert.That(added.StatusCode, Is.EqualTo(HttpStatusCode.OK));
        await using var database = new NpgsqlConnection(initializerConnectionString);
        await database.ExecuteAsync(
            $"ALTER TABLE order_outbox ADD CONSTRAINT reject_test_order CHECK (order_id <> '{id:D}'::uuid OR message_type <> 'GenerateQuote')");
        Guid pendingLock;
        try
        {
            await PatchAsync(id, "diagnosis/complete", HttpStatusCode.ServiceUnavailable);
            await VerifyStatusAsync(id, "InDiagnosis");
            pendingLock = host.Dependencies.Operations.Last().OperationId;
            var history = await database.QueryAsync<string>(
                "SELECT new_status FROM order_status_history WHERE order_id = @Id ORDER BY sequence", new { Id = id });
            Assert.That(history, Is.EqualTo(new[] { "Received", "InDiagnosis" }));
            Assert.That(await database.ExecuteScalarAsync<long>(
                "SELECT COUNT(*) FROM order_outbox WHERE order_id = @Id AND message_type = 'GenerateQuote'", new { Id = id }), Is.Zero);
        }
        finally
        {
            await database.ExecuteAsync("ALTER TABLE order_outbox DROP CONSTRAINT reject_test_order");
        }
        Assert.That(await LockDiagnosisAsync(id), Is.EqualTo(pendingLock));
        Assert.That(await database.ExecuteScalarAsync<long>(
            "SELECT COUNT(*) FROM order_outbox WHERE order_id = @Id AND message_type = 'GenerateQuote'", new { Id = id }), Is.EqualTo(1));
    }

    [Test]
    public async Task RepairCompletionRollsBackWithItsOutboxAndCanBeRetried()
    {
        var order = await OpenOrderAsync([new(ServiceId, 1)]);
        await PatchAsync(order, "diagnosis/start", HttpStatusCode.NoContent);
        var lockId = await LockDiagnosisAsync(order);
        Assert.That(await ApplyAsync(order, new(OrderSignalKind.QuoteIssued, 1, lockId)), Is.EqualTo(SignalResult.Applied));
        Assert.That(await ApplyAsync(order, new(OrderSignalKind.QuoteApproved, 1)), Is.EqualTo(SignalResult.Applied));
        await PatchAsync(order, "execution/start", HttpStatusCode.NoContent);

        await using var database = new NpgsqlConnection(initializerConnectionString);
        Task<long> CompletionEventsAsync() => database.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM order_outbox WHERE order_id = @Order AND message_type = 'RepairCompleted'", new { Order = order });

        await database.ExecuteAsync(
            $"ALTER TABLE order_outbox ADD CONSTRAINT reject_test_repair CHECK (order_id <> '{order:D}'::uuid OR message_type <> 'RepairCompleted')");
        try
        {
            await PatchAsync(order, "execution/complete", HttpStatusCode.ServiceUnavailable);
            await VerifyStatusAsync(order, "InExecution");
            Assert.That((await ReadTimelineAsync(database, order)).RepairCompletedAt, Is.Null);
            Assert.That(await CompletionEventsAsync(), Is.Zero);
        }
        finally
        {
            await database.ExecuteAsync("ALTER TABLE order_outbox DROP CONSTRAINT reject_test_repair");
        }

        await PatchAsync(order, "execution/complete", HttpStatusCode.NoContent);
        await VerifyStatusAsync(order, "WaitingForPayment");
        Assert.That((await ReadTimelineAsync(database, order)).RepairCompletedAt, Is.Not.Null);
        Assert.That(await CompletionEventsAsync(), Is.EqualTo(1));
    }

    [Test, Category("AwsEmulator")]
    public async Task InboxRetriesEarlyApprovalAndRedrivesAnAcknowledgementFailureWithoutRepeatingHistory()
    {
        await using var transport = await SagaInboxTransport.OpenAsync("os");
        using var inbox = new SqsInbox(transport.Client, new("local-os"),
            host.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqsInbox>.Instance);
        var id = await OpenOrderAsync([new(ServiceId, 1)]);
        await PatchAsync(id, "diagnosis/start", HttpStatusCode.NoContent);
        var reservation = await LockDiagnosisAsync(id);
        var approvalId = Guid.NewGuid();
        var issuedId = Guid.NewGuid();
        var lateId = Guid.NewGuid();

        string Approval() => JsonSerializer.Serialize(new
        {
            message_id = approvalId, message_type = "QuoteApproved", schema_version = 1, order_id = id,
            quote_version = 1, decided_at = DateTimeOffset.UtcNow
        });

        string Issued(Guid messageId) => JsonSerializer.Serialize(new
        {
            message_id = messageId, message_type = "QuoteIssued", schema_version = 1, order_id = id,
            quote_version = 1, operation_id = reservation, issued_at = DateTimeOffset.UtcNow
        });

        var approval = Approval();
        Task<bool> Poll() => inbox.PollOnceAsync(transport.QueueUrl, 1, default);
        await using var database = new NpgsqlConnection(initializerConnectionString);
        async Task<long> CountAsync() => await database.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM order_processed_messages WHERE order_id = @Id", new { Id = id });

        await transport.SendAsync(approval);
        Assert.That(await Poll(), Is.True);
        await VerifyStatusAsync(id, "WaitingForQuote");
        Assert.That(await CountAsync(), Is.Zero);

        using (var scope = host.Services.CreateScope())
            Assert.That(await scope.ServiceProvider.GetRequiredService<IInboxHandler>().HandleAsync(Issued(issuedId), default), Is.True);
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        await VerifyStatusAsync(id, "WaitingForExecution");
        var approved = await database.QuerySingleAsync<(int Version, Guid LockId)>(
            "SELECT approved_quote_version, lock_operation_id FROM orders WHERE id = @Id", new { Id = id });
        Assert.That(approved, Is.EqualTo((1, reservation)));
        Assert.That(await CountAsync(), Is.EqualTo(2));

        await transport.SendAsync(Issued(lateId));
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        Assert.That(await CountAsync(), Is.EqualTo(3));
        await transport.VerifyRedriveAsync(approval, approvalId, Poll);
        Assert.That(await CountAsync(), Is.EqualTo(3));
        Assert.That(await database.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM order_status_history WHERE order_id = @Id AND reason = 'QuoteApproved'", new { Id = id }),
            Is.EqualTo(1));
        await VerifyStatusAsync(id, "WaitingForExecution");
    }

    [Test, Category("AwsEmulator")]
    public async Task PaymentConfirmationFromSqsChecksTheVersionAndUnlocksDeliveryOnce()
    {
        await using var transport = await SagaInboxTransport.OpenAsync("os");
        using var inbox = new SqsInbox(transport.Client, new("local-os"),
            host.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqsInbox>.Instance);
        var order = await OpenOrderAsync([new(ServiceId, 1)]);
        await PatchAsync(order, "diagnosis/start", HttpStatusCode.NoContent);
        var lockId = await LockDiagnosisAsync(order);
        await ApplyAsync(order, new(OrderSignalKind.QuoteIssued, 1, lockId));
        await ApplyAsync(order, new(OrderSignalKind.QuoteApproved, 1));
        await PatchAsync(order, "execution/start", HttpStatusCode.NoContent);

        var charge = Guid.NewGuid();
        string Confirmation(Guid messageId, int version, Guid? chargeId = null) => JsonSerializer.Serialize(new
        {
            message_id = messageId, message_type = "PaymentConfirmed", schema_version = 1,
            order_id = order, quote_version = version, charge_id = chargeId ?? charge, confirmed_at = DateTimeOffset.UtcNow
        });
        Task<bool> Poll() => inbox.PollOnceAsync(transport.QueueUrl, 1, default);

        await transport.SendAsync(Confirmation(Guid.NewGuid(), 2));
        Assert.That(await Poll(), Is.True);
        await VerifyStatusAsync(order, "InExecution");

        var id = Guid.NewGuid();
        var matching = Confirmation(id, 1);
        await using var database = new NpgsqlConnection(initializerConnectionString);
        const string receiptSql = "SELECT count(*) FROM order_processed_messages WHERE message_id = @Id";
        await transport.SendAsync(matching);
        Assert.That(await Poll(), Is.True);
        await VerifyStatusAsync(order, "InExecution");
        Assert.That(await database.ExecuteScalarAsync<long>(receiptSql, new { Id = id }), Is.Zero);
        await PatchAsync(order, "delivery", HttpStatusCode.UnprocessableEntity);

        await PatchAsync(order, "execution/complete", HttpStatusCode.NoContent);
        await VerifyStatusAsync(order, "WaitingForPayment");
        await PatchAsync(order, "delivery", HttpStatusCode.UnprocessableEntity);
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        await VerifyStatusAsync(order, "WaitingForDelivery");
        Assert.That(await database.ExecuteScalarAsync<long>(receiptSql, new { Id = id }), Is.EqualTo(1));

        await transport.SendAsync(Confirmation(Guid.NewGuid(), 1, Guid.NewGuid()));
        Assert.That(await Poll(), Is.True);
        await VerifyStatusAsync(order, "WaitingForDelivery");

        await PatchAsync(order, "delivery", HttpStatusCode.NoContent);
        await transport.VerifyRedriveAsync(matching, id, Poll);
        await VerifyStatusAsync(order, "Delivered");

        var transition = await database.QuerySingleAsync<(string Previous, string Next, Guid Charge)>("""
            SELECT previous_status, new_status, charge_id FROM order_status_history
            WHERE order_id = @Order AND reason = 'PaymentConfirmed'
            """, new { Order = order });
        Assert.That(transition, Is.EqualTo(("WaitingForPayment", "WaitingForDelivery", charge)));
        Assert.That(await database.ExecuteScalarAsync<long>(receiptSql, new { Id = id }), Is.EqualTo(1));
    }

    [TestCase("ReservationReleased", "Finished", "BudgetRejected", false)]
    [TestCase("ReservationReopened", "InDiagnosis", "ReservationReopened", true)]
    [Category("AwsEmulator")]
    public async Task ConfirmationWaitsForQuoteIssuedAndOnlyChangesTheMatchingLockedOrder(
        string messageType, string expectedStatus, string reason, bool reservationConfirmed)
    {
        using var signals = new SignalRecording();
        await using var transport = await SagaInboxTransport.OpenAsync("os");
        using var inbox = new SqsInbox(transport.Client, new("local-os"),
            host.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqsInbox>.Instance);
        var id = await OpenOrderAsync([new(ServiceId, 1)]);
        await PatchAsync(id, "diagnosis/start", HttpStatusCode.NoContent);
        var lockId = await LockDiagnosisAsync(id);
        var confirmationId = Guid.NewGuid();

        string Confirmation(Guid messageId, Guid operationId) => JsonSerializer.Serialize(new
        {
            message_id = messageId, message_type = messageType, schema_version = 1, order_id = id,
            quote_version = 1, lock_operation_id = operationId
        });

        Task<bool> Poll() => inbox.PollOnceAsync(transport.QueueUrl, 1, default);
        await using var database = new NpgsqlConnection(initializerConnectionString);

        await transport.SendAsync(Confirmation(Guid.NewGuid(), Guid.NewGuid()));
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        await VerifyStatusAsync(id, "WaitingForQuote");

        var matching = Confirmation(confirmationId, lockId);
        await transport.SendAsync(matching);
        Assert.That(await Poll(), Is.True);
        await VerifyStatusAsync(id, "WaitingForQuote");
        Assert.That(await database.ExecuteScalarAsync<bool>(
            "SELECT EXISTS (SELECT 1 FROM order_processed_messages WHERE message_id = @MessageId)",
            new { MessageId = confirmationId }), Is.False);

        var issued = JsonSerializer.Serialize(new
        {
            message_id = Guid.NewGuid(), message_type = "QuoteIssued", schema_version = 1, order_id = id,
            quote_version = 1, operation_id = lockId, issued_at = DateTimeOffset.UtcNow
        });
        using (var scope = host.Services.CreateScope())
            Assert.That(await scope.ServiceProvider.GetRequiredService<IInboxHandler>().HandleAsync(issued, default), Is.True);
        await VerifyStatusAsync(id, "WaitingForApproval");

        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        await VerifyStatusAsync(id, expectedStatus);
        await transport.SendAsync(matching);
        Assert.That(await Poll(), Is.True);
        Assert.That(await Poll(), Is.False);
        await VerifyStatusAsync(id, expectedStatus);

        var reservationState = await database.QuerySingleAsync<(Guid? LockId, bool Confirmed)>(
            "SELECT lock_operation_id, reservation_confirmed FROM orders WHERE id = @Id", new { Id = id });
        Assert.That(reservationState, Is.EqualTo(((Guid?)null, reservationConfirmed)));
        Assert.That(await database.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM order_status_history WHERE order_id = @Id AND reason = @Reason",
            new { Id = id, Reason = reason }), Is.EqualTo(1));
        Assert.That(signals.Count(OperationSignals.Events, "order.transition", "business_rejected"), Is.EqualTo(reason == "BudgetRejected" ? 1 : 0));
        Assert.That(signals.Count(OperationSignals.TechnicalFailures, "order.transition"), Is.Zero);
        signals.Evidence("order-business-" + messageType);
    }

    [Test, Category("AwsEmulator")]
    public async Task OnlyTheMatchingQuoteIssuedAdvancesTheOrderOnce()
    {
        await using var transport = await SagaInboxTransport.OpenAsync("os");
        using var inbox = new SqsInbox(transport.Client, new("local-os"),
            host.Services.GetRequiredService<IServiceScopeFactory>(), NullLogger<SqsInbox>.Instance);
        var orderId = await OpenOrderAsync([new(ServiceId, 1)]);
        await PatchAsync(orderId, "diagnosis/start", HttpStatusCode.NoContent);
        var locked = await LockDiagnosisAsync(orderId);
        var confirmationId = Guid.NewGuid();

        async Task ProcessAsync(Guid messageId, int version, Guid operationId)
        {
            var body = JsonSerializer.Serialize(new
            {
                message_id = messageId, message_type = "QuoteIssued", schema_version = 1,
                order_id = orderId, quote_version = version, operation_id = operationId, issued_at = DateTimeOffset.UtcNow
            });
            await transport.SendAsync(body);
            Assert.That(await inbox.PollOnceAsync(transport.QueueUrl, 1, default), Is.True);
            Assert.That(await inbox.PollOnceAsync(transport.QueueUrl, 1, default), Is.False);
        }

        await ProcessAsync(Guid.NewGuid(), 2, locked);
        await VerifyStatusAsync(orderId, "WaitingForQuote");
        await ProcessAsync(Guid.NewGuid(), 1, Guid.NewGuid());
        await VerifyStatusAsync(orderId, "WaitingForQuote");

        await ProcessAsync(confirmationId, 1, locked);
        await VerifyStatusAsync(orderId, "WaitingForApproval");
        await ProcessAsync(confirmationId, 1, locked);
        await ProcessAsync(Guid.NewGuid(), 1, locked);
        await VerifyStatusAsync(orderId, "WaitingForApproval");

        await using var database = new NpgsqlConnection(connectionString);
        Assert.That(await database.ExecuteScalarAsync<long>("""
            SELECT count(*) FROM order_status_history WHERE order_id = @Id AND reason = 'QuoteIssued'
            """, new { Id = orderId }), Is.EqualTo(1));
    }

    [TestCase("QuoteIssued", "WaitingForApproval")]
    [TestCase("ReservationCompensated", "InDiagnosis")]
    public async Task InboxReceiptAndTransitionRollBackTogether(string messageType, string expectedStatus)
    {
        var order = await OpenOrderAsync([new(ServiceId, 1)]);
        await PatchAsync(order, "diagnosis/start", HttpStatusCode.NoContent);
        var reservation = await LockDiagnosisAsync(order);
        var message = Guid.NewGuid();
        var body = messageType == "ReservationCompensated"
            ? Compensation(order, message, 1, reservation, "ABSENT")
            : JsonSerializer.Serialize(new
            {
                message_id = message, message_type = messageType, schema_version = 1,
                order_id = order, quote_version = 1, operation_id = reservation, issued_at = DateTimeOffset.UtcNow
            });
        await using var database = new NpgsqlConnection(initializerConnectionString);
        await database.ExecuteAsync(
            $"ALTER TABLE order_status_history ADD CONSTRAINT reject_inbox_transition CHECK (order_id <> '{order:D}'::uuid OR reason <> '{messageType}')");
        using var scope = host.Services.CreateScope();
        var handler = scope.ServiceProvider.GetRequiredService<IInboxHandler>();
        long receiptCount = -1;
        try
        {
            var failure = Assert.ThrowsAsync<PostgresException>(async () => await handler.HandleAsync(body, default))!;
            Assert.That(failure.ConstraintName, Is.EqualTo("reject_inbox_transition"));
            receiptCount = await database.ExecuteScalarAsync<long>(
                "SELECT count(*) FROM order_processed_messages WHERE message_id = @Id", new { Id = message });
            await VerifyStatusAsync(order, "WaitingForQuote");
        }
        finally
        {
            await database.ExecuteAsync("ALTER TABLE order_status_history DROP CONSTRAINT reject_inbox_transition");
        }
        Assert.That(receiptCount, Is.Zero);
        Assert.That(await handler.HandleAsync(body, default), Is.True);
        await VerifyStatusAsync(order, expectedStatus);
        Assert.That(await database.ExecuteScalarAsync<long>(
            "SELECT count(*) FROM order_processed_messages WHERE message_id = @Id", new { Id = message }), Is.EqualTo(1));
    }

    private async Task<Guid> OpenOrderAsync(OrderItem[]? services = null)
    {
        using var response = await client.PostAsJsonAsync("/Orders", new
        {
            customerId = CustomerId, vehicleId = VehicleId,
            services = services?.Select(item => new { id = item.Id, value = item.Quantity })
        });
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Created),
            await response.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var id = body.RootElement.GetProperty("id").GetGuid();
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo($"Orders/{id}/status"));
        return id;
    }

    private async Task<Guid> LockDiagnosisAsync(Guid id)
    {
        using var response = await client.PatchAsync($"/Orders/{id}/diagnosis/complete", null);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.Accepted),
            await response.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.GetProperty("order_id").GetGuid(), Is.EqualTo(id));
        Assert.That(body.RootElement.GetProperty("status").GetString(), Is.EqualTo("WaitingForQuote"));
        Assert.That(response.Headers.Location?.OriginalString, Is.EqualTo("../status"));
        return host.Dependencies.Operations.Last().OperationId;
    }

    private async Task PatchAsync(Guid id, string path, HttpStatusCode expected)
    {
        using var response = await client.PatchAsync($"/Orders/{id}/{path}", null);
        Assert.That(response.StatusCode, Is.EqualTo(expected), await response.Content.ReadAsStringAsync());
    }

    private async Task VerifyStatusAsync(Guid id, string expected)
    {
        using var response = await client.GetAsync($"/Orders/{id}/status");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK), await response.Content.ReadAsStringAsync());
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.That(body.RootElement.GetProperty("status").GetString(), Is.EqualTo(expected));
    }

    private async Task<SignalResult> ApplyAsync(Guid id, OrderSignal signal)
    {
        using var scope = host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<OrdersService>().ApplySignalAsync(id, signal, default);
    }

    private void UseToken(string role, Guid identity)
    {
        client.SetGatewayUser(role, identity);
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestHost.Key)), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken(TestHost.Issuer, TestHost.Audience,
            [new(ClaimTypes.Role, role), new(ClaimTypes.NameIdentifier, identity.ToString())],
            expires: DateTime.UtcNow.AddMinutes(5), signingCredentials: credentials);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
    }

    private sealed record HistoryRow(int Sequence, string? PreviousStatus, string NewStatus, DateTime OccurredAt, string Reason, Guid? ChargeId);
    private sealed record OwnerRow(Guid CustomerId, Guid VehicleId, int QuoteVersion, Guid LockOperationId);
    private sealed record TimelineRow(DateTime OpenedAt, DateTime? RepairCompletedAt, TimeSpan? Duration);

    private static Task<TimelineRow> ReadTimelineAsync(NpgsqlConnection database, Guid id) =>
        database.QuerySingleAsync<TimelineRow>("""
            SELECT opened_at AS "OpenedAt", repair_completed_at AS "RepairCompletedAt", duration
            FROM order_timeline WHERE order_id = @Id
            """, new { Id = id });

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan duration) => now += duration;
    }

    private sealed class TestHost(string connection, AttendanceTransport? attendance = null, string? tokenFile = null,
        HttpMessageHandler? catalogStock = null, string? stockTokenFile = null)
        : WebApplicationFactory<Program>
    {
        internal const string Key = "order-tests-only-key-with-at-least-32-characters";
        internal const string Issuer = "order-tests";
        internal const string Audience = "order-tests";
        internal FakeDependencies Dependencies { get; } = new();
        internal TestClock Clock { get; } = new();

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.ConfigureServices(services => services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, GerenciamentoMecanica.GatewayTesting.GatewayTestListener>());
            builder.UseSetting("ConnectionStrings:DefaultConnection", connection);
            builder.UseSetting("Jwt:Key", Key);
            builder.UseSetting("Jwt:Issuer", Issuer);
            builder.UseSetting("Jwt:Audience", Audience);
            if (attendance is not null)
            {
                builder.UseSetting("Attendance:BaseUrl", "https://atendimento.example.test");
                builder.UseSetting("Attendance:ServiceAccountTokenFile", tokenFile);
            }
            if (catalogStock is not null)
            {
                builder.UseSetting("CatalogStock:BaseUrl", "https://catalog-stock.example.test");
                builder.UseSetting("CatalogStock:ServiceAccountTokenFile", stockTokenFile);
            }

            builder.ConfigureServices(services =>
            {
                services.AddScoped<IInboxHandler, OrderInboxHandler>();
                if (attendance is null)
                {
                    services.RemoveAll<IAttendance>();
                    services.AddSingleton<IAttendance>(Dependencies);
                }
                else
                    services.AddHttpClient("Attendance").ConfigurePrimaryHttpMessageHandler(() => attendance);

                if (catalogStock is null)
                {
                    services.RemoveAll<IReservations>();
                    services.AddSingleton<IReservations>(Dependencies);
                }
                else
                    services.AddHttpClient(CatalogStockHttpClient.ClientName)
                        .ConfigurePrimaryHttpMessageHandler(() => catalogStock);

                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(Clock);
            });
        }
    }


    private sealed class AttendanceTransport(Guid customerId, Guid vehicleId, string scenario) : HttpMessageHandler
    {
        internal const string ProjectedToken = "test-projected-attendance-token";
        internal List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri.PathAndQuery);
            Assert.Multiple(() =>
            {
                Assert.That(request.Method, Is.EqualTo(HttpMethod.Get));
                Assert.That(uri.GetLeftPart(UriPartial.Authority), Is.EqualTo("https://atendimento.example.test"));
                Assert.That(request.Headers.Authorization?.Scheme, Is.EqualTo("Bearer"));
                Assert.That(request.Headers.Authorization?.Parameter, Is.EqualTo(ProjectedToken));
            });

            if (scenario == "upstream-timeout")
                return Task.FromException<HttpResponseMessage>(new TaskCanceledException("Simulated HTTP timeout."));
            if (scenario == "upstream-failure")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (scenario == "upstream-unauthorized")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));

            return Task.FromResult(uri.AbsolutePath == "/Customers" ? CustomerResponse() : VehicleResponse());
        }

        private HttpResponseMessage CustomerResponse() => scenario switch
        {
            "missing-customer" => Json(Array.Empty<object>()),
            "invalid-customer-body" => Json(new[] { new { id = customerId, document = Document } }),
            _ => Json(new[]
            {
                new
                {
                    id = scenario == "wrong-customer-id" ? Guid.NewGuid() : customerId,
                    name = "Cliente de teste", document = Document, phone = "(11) 91234-5678",
                    email = "cliente@example.invalid", status = scenario == "inactive-customer" ? "Inactive" : "Active"
                }
            })
        };

        private HttpResponseMessage VehicleResponse() => scenario == "missing-vehicle"
            ? Json(Array.Empty<object>())
            : Json(new[]
            {
                new
                {
                    id = scenario == "wrong-vehicle-id" ? Guid.NewGuid() : vehicleId,
                    customerDocument = scenario == "wrong-owner" ? "111.444.777-35" : Document,
                    brand = "Marca", model = "Modelo", year = 2025, licensePlate = "ABC1D23"
                }
            });

        private static HttpResponseMessage Json<T>(T body) =>
            new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
    }

    private sealed class FakeDependencies : IAttendance, IReservations
    {
        internal CustomerReference? Customer { get; set; } = new(CustomerId, Document, "Active");
        internal VehicleReference? Vehicle { get; set; } = new(VehicleId, Document);
        internal List<PendingReservation> Operations { get; } = [];
        internal Func<ReservationResult> Outcome { get; set; } = () => new(true);

        public Task<CustomerReference?> GetCustomerAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(Customer?.Id == id ? Customer : null);

        public Task<VehicleReference?> GetVehicleAsync(Guid id, CancellationToken cancellationToken) =>
            Task.FromResult(Vehicle?.Id == id ? Vehicle : null);

        public Task<ReservationResult> ApplyAsync(Guid orderId, PendingReservation reservation, CancellationToken cancellationToken)
        {
            Operations.Add(reservation);
            return Task.FromResult(Outcome());
        }
    }
}
