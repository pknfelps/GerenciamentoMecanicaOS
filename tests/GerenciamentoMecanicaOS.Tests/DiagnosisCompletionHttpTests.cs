using GerenciamentoMecanica.GatewayTesting;
using Dapper;
using Npgsql;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace GerenciamentoMecanicaOS.Tests;

public partial class OrdersFlowTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task DiagnosisHttpRetriesTheSameLockAndAcceptsOnlyAfterCommittingTheQuoteRequest(bool trailingSlash)
    {
        var orderId = await OpenOrderAsync([new(ServiceId, 2)]);
        await PatchAsync(orderId, "diagnosis/start", HttpStatusCode.NoContent);
        var path = $"/Orders/{orderId:D}/diagnosis/complete" + (trailingSlash ? "/" : "");
        var locked = new TaskCompletionSource<StockHttpCall>(TaskCreationOptions.RunContinuationsAsynchronously);
        var loseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var transport = new CatalogStockTransport(async (request, cancellationToken) =>
        {
            if (request.Path.EndsWith("/lock", StringComparison.Ordinal))
            {
                if (locked.TrySetResult(request))
                {
                    await loseResponse.Task.WaitAsync(cancellationToken);
                    throw new TaskCanceledException("Resposta perdida depois de bloquear a reserva.");
                }
                return LockConfirmed(request);
            }

            return Adjustment(request, request.Body, HttpStatusCode.Created);
        }, [HttpMethod.Put, HttpMethod.Post]);

        var tokenFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tokenFile, "projected-catalog-stock-token");
            using var stockHost = new TestHost(connectionString, catalogStock: transport, stockTokenFile: tokenFile);
            using var mechanic = stockHost.CreateClient();
            mechanic.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
            mechanic.SetGatewayUser(client.DefaultRequestHeaders.GetValues("X-Mecanica-User-Role").Single(), Guid.Parse(client.DefaultRequestHeaders.GetValues("X-Mecanica-User-Id").Single()));
            await using var database = new NpgsqlConnection(connectionString);
            var closing = mechanic.PatchAsync(path, null);
            StockHttpCall firstLock;
            try
            {
                firstLock = await locked.Task.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.That(firstLock.Path, Is.EqualTo($"/internal/reservations/{orderId:D}/lock"));
                var service = firstLock.Body.GetProperty("services")[0];
                Assert.That(service.GetProperty("service_id").GetGuid(), Is.EqualTo(ServiceId));
                Assert.That(service.GetProperty("quantity").GetInt32(), Is.EqualTo(2));
                Assert.That(firstLock.Body.GetProperty("materials").GetArrayLength(), Is.Zero);
                await VerifyDiagnosisNotCompleted(database, orderId);
                Assert.That(await database.QuerySingleAsync<Guid>(
                    "SELECT (payload->>'operationId')::uuid FROM order_reservation_operations WHERE order_id = @Id",
                    new { Id = orderId }), Is.EqualTo(firstLock.OperationId));
            }
            finally
            {
                loseResponse.TrySetResult();
            }

            using var timeout = await closing;
            await ExpectReservationProblem(timeout, HttpStatusCode.GatewayTimeout, "RESERVATION_CONFIRMATION_PENDING");
            Assert.That(timeout.Headers.Location, Is.Null);
            Assert.That(transport.Calls, Has.Count.EqualTo(2));
            await VerifyDiagnosisNotCompleted(database, orderId);

            using var retried = await mechanic.PatchAsync(path, null);
            Assert.That(retried.StatusCode, Is.EqualTo(HttpStatusCode.Accepted), await retried.Content.ReadAsStringAsync());
            Assert.That(transport.Calls, Has.Count.EqualTo(3));
            Assert.That(transport.Calls[^1].OperationId, Is.EqualTo(firstLock.OperationId));
            Assert.That(transport.Calls[^1].Body.GetRawText(), Is.EqualTo(firstLock.Body.GetRawText()));

            var body = await retried.Content.ReadFromJsonAsync<JsonElement>();
            Assert.That(body.GetProperty("order_id").GetGuid(), Is.EqualTo(orderId));
            Assert.That(body.GetProperty("status").GetString(), Is.EqualTo("WaitingForQuote"));
            var gatewayUrl = new Uri("https://gateway.example.test/hom" + path);
            Assert.That(retried.Headers.Location?.IsAbsoluteUri, Is.False);
            Assert.That(new Uri(gatewayUrl, retried.Headers.Location!), Is.EqualTo(
                new Uri($"https://gateway.example.test/hom/Orders/{orderId:D}/status")));

            await VerifyDiagnosisCommitted(database, orderId, firstLock.OperationId);
            using var repeated = await mechanic.PatchAsync(path, null);
            Assert.That(repeated.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That(transport.Calls, Has.Count.EqualTo(3));
            await VerifyDiagnosisCommitted(database, orderId, firstLock.OperationId);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Test]
    public async Task DiagnosisHttpPreservesTheSurveyAfterLockRejectionAndAllowsANewOperation()
    {
        var orderId = await OpenOrderAsync([new(ServiceId, 1)]);
        await PatchAsync(orderId, "diagnosis/start", HttpStatusCode.NoContent);
        var path = $"/Orders/{orderId:D}/diagnosis/complete";
        var firstLock = true;
        using var transport = new CatalogStockTransport((request, _) =>
        {
            if (!request.Path.EndsWith("/lock", StringComparison.Ordinal))
                return Task.FromResult(Adjustment(request, request.Body, HttpStatusCode.Created));

            if (!firstLock)
                return Task.FromResult(LockConfirmed(request));

            firstLock = false;
            return Task.FromResult(Problem(HttpStatusCode.Conflict, "RESERVATION_ITEMS_MISMATCH",
                "O bloqueio exige a composição vigente e pelo menos um item."));
        }, [HttpMethod.Put, HttpMethod.Post]);

        var tokenFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tokenFile, "projected-catalog-stock-token");
            using var stockHost = new TestHost(connectionString, catalogStock: transport, stockTokenFile: tokenFile);
            using var mechanic = stockHost.CreateClient();
            mechanic.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
            mechanic.SetGatewayUser(client.DefaultRequestHeaders.GetValues("X-Mecanica-User-Role").Single(), Guid.Parse(client.DefaultRequestHeaders.GetValues("X-Mecanica-User-Id").Single()));

            using var rejected = await mechanic.PatchAsync(path, null);
            var problem = await ExpectReservationProblem(rejected, HttpStatusCode.Conflict, "RESERVATION_ITEMS_MISMATCH");
            Assert.That(problem.GetProperty("detail").GetString(), Is.EqualTo("O bloqueio exige a composição vigente e pelo menos um item."));
            Assert.That(rejected.Headers.Location, Is.Null);

            await using var database = new NpgsqlConnection(connectionString);
            await VerifyDiagnosisNotCompleted(database, orderId);
            await VerifyNoPendingAsync(database, orderId);
            Assert.That(await database.QuerySingleAsync<int>(
                "SELECT quantity FROM order_services WHERE order_id = @Id AND service_id = @ServiceId",
                new { Id = orderId, ServiceId }), Is.EqualTo(1));

            using var newAttempt = await mechanic.PatchAsync(path, null);
            Assert.That(newAttempt.StatusCode, Is.EqualTo(HttpStatusCode.Accepted));
            Assert.That(transport.Calls, Has.Count.EqualTo(3));
            Assert.That(transport.Calls[^1].OperationId, Is.Not.EqualTo(transport.Calls[^2].OperationId));
            await VerifyDiagnosisCommitted(database, orderId, transport.Calls[^1].OperationId);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Test]
    public async Task EmptyDiagnosisKeepsTheOrderOpenWithoutRequestingAReservationOrAQuote()
    {
        var orderId = await OpenOrderAsync();
        await PatchAsync(orderId, "diagnosis/start", HttpStatusCode.NoContent);

        using var response = await client.PatchAsync($"/Orders/{orderId:D}/diagnosis/complete", null);
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.UnprocessableEntity));
        Assert.That(host.Dependencies.Operations, Is.Empty);
        await using var database = new NpgsqlConnection(connectionString);
        await VerifyDiagnosisNotCompleted(database, orderId);
        await VerifyNoPendingAsync(database, orderId);
    }

    private static HttpResponseMessage LockConfirmed(StockHttpCall request) =>
        new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new { order_id = request.OrderId, status = "LOCKED", lock_operation_id = request.OperationId })
        };

    private static async Task VerifyDiagnosisNotCompleted(NpgsqlConnection database, Guid orderId)
    {
        Assert.That(await database.QuerySingleAsync<string>("SELECT status FROM orders WHERE id = @Id", new { Id = orderId }),
            Is.EqualTo("InDiagnosis"));
        Assert.That(await database.QuerySingleAsync<long>(
            "SELECT count(*) FROM order_outbox WHERE order_id = @Id AND message_type = 'GenerateQuote'", new { Id = orderId }), Is.Zero);
    }

    private static async Task VerifyDiagnosisCommitted(NpgsqlConnection database, Guid orderId, Guid lockOperationId)
    {
        var state = await database.QuerySingleAsync<DiagnosisState>("""
            SELECT status, quote_version AS "QuoteVersion", lock_operation_id AS "LockOperationId"
            FROM orders WHERE id = @Id
            """, new { Id = orderId });
        Assert.That(state, Is.EqualTo(new DiagnosisState("WaitingForQuote", 1, lockOperationId)));
        await VerifyNoPendingAsync(database, orderId);
        var history = await database.QuerySingleAsync<long>("""
            SELECT count(*) FROM order_status_history WHERE order_id = @Id AND reason = 'DiagnosisCompleted'
            """, new { Id = orderId });
        Assert.That(history, Is.EqualTo(1));
        var message = await database.QuerySingleAsync<QuoteRequest>("""
            SELECT message_id AS "MessageId", status, payload::text AS "Payload"
            FROM order_outbox WHERE order_id = @Id AND message_type = 'GenerateQuote'
            """, new { Id = orderId });
        var quote = JsonSerializer.Deserialize<JsonElement>(message.Payload);
        Assert.Multiple(() =>
        {
            Assert.That(message.Status, Is.EqualTo("PENDING"));
            Assert.That(quote.GetProperty("message_id").GetGuid(), Is.EqualTo(message.MessageId));
            Assert.That(quote.GetProperty("message_type").GetString(), Is.EqualTo("GenerateQuote"));
            Assert.That(quote.GetProperty("schema_version").GetInt32(), Is.EqualTo(1));
            Assert.That(quote.GetProperty("order_id").GetGuid(), Is.EqualTo(orderId));
            Assert.That(quote.GetProperty("quote_version").GetInt32(), Is.EqualTo(1));
            Assert.That(quote.GetProperty("operation_id").GetGuid(), Is.EqualTo(lockOperationId));
        });
    }

    private sealed record DiagnosisState(string Status, int QuoteVersion, Guid LockOperationId);
    private sealed record QuoteRequest(Guid MessageId, string Status, string Payload);
}
