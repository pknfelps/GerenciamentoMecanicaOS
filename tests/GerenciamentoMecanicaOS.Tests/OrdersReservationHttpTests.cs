using GerenciamentoMecanica.GatewayTesting;
using Dapper;
using GerenciamentoMecanicaOS.Domain;
using GerenciamentoMecanicaOS.Infrastructure;
using Npgsql;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace GerenciamentoMecanicaOS.Tests;

public partial class OrdersFlowTests
{
    [Test]
    public async Task ReservationHttpKeepsThePreviousSurveyAfterLostResponseAndOnlyRetriesOnTheSameEdit()
    {
        var orderId = await OpenOrderAsync();
        await PatchAsync(orderId, "diagnosis/start", HttpStatusCode.NoContent);
        var path = $"/Orders/{orderId:D}/materials";
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var responseLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var operations = new Dictionary<Guid, JsonElement>();
        var reserved = 0;

        using var transport = new CatalogStockTransport(async (request, cancellationToken) =>
        {
            if (operations.TryAdd(request.OperationId, request.Body))
                reserved = request.Body.GetProperty("materials").EnumerateArray()
                    .Sum(item => item.GetProperty("quantity").GetInt32());

            if (reserved == 3 && !committed.Task.IsCompleted)
            {
                committed.SetResult();
                await responseLost.Task.WaitAsync(cancellationToken);
                throw new TaskCanceledException("Resposta perdida após gravar a reserva.");
            }

            return Adjustment(request, operations[request.OperationId], HttpStatusCode.Created);
        });

        var tokenFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tokenFile, "projected-catalog-stock-token");
            using var stockHost = new TestHost(connectionString, catalogStock: transport, stockTokenFile: tokenFile);
            using var mechanic = stockHost.CreateClient();
            mechanic.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
            mechanic.SetGatewayUser(client.DefaultRequestHeaders.GetValues("X-Mecanica-User-Role").Single(), Guid.Parse(client.DefaultRequestHeaders.GetValues("X-Mecanica-User-Id").Single()));
            using var initial = await mechanic.PostAsJsonAsync(path, new { id = MaterialId, value = 1 });
            Assert.That(initial.StatusCode, Is.EqualTo(HttpStatusCode.OK));

            var change = mechanic.PostAsJsonAsync(path, new { id = MaterialId, value = 2 });
            try
            {
                await committed.Task.WaitAsync(TimeSpan.FromSeconds(5));
                using var concurrent = await mechanic.PostAsJsonAsync(path, new { id = MaterialId, value = 4 });
                await ExpectReservationProblem(concurrent, HttpStatusCode.Conflict, "RESERVATION_OPERATION_PENDING");
                using var complete = await mechanic.PatchAsync($"/Orders/{orderId:D}/diagnosis/complete", null);
                await ExpectReservationProblem(complete, HttpStatusCode.Conflict, "RESERVATION_OPERATION_PENDING");
            }
            finally
            {
                responseLost.TrySetResult();
            }

            using var timeout = await change;
            await ExpectReservationProblem(timeout, HttpStatusCode.GatewayTimeout, "RESERVATION_CONFIRMATION_PENDING");
            Assert.That(transport.Calls, Has.Count.EqualTo(2));
            var pending = transport.Calls[1];
            Assert.That(pending.Path, Is.EqualTo($"/internal/reservations/{orderId:D}"));
            Assert.That(pending.Body.GetProperty("services").GetArrayLength(), Is.Zero);
            Assert.That(pending.Body.GetProperty("materials")[0].GetProperty("material_id").GetGuid(), Is.EqualTo(MaterialId));
            Assert.That(pending.Body.GetProperty("materials")[0].GetProperty("quantity").GetInt32(), Is.EqualTo(3));

            await using var database = new NpgsqlConnection(connectionString);
            const string amountSql = "SELECT quantity FROM order_materials WHERE order_id = @Id AND material_id = @MaterialId";
            var keys = new { Id = orderId, MaterialId };
            Assert.That(await database.QuerySingleAsync<int>(amountSql, keys), Is.EqualTo(1));
            Assert.That(await database.QuerySingleAsync<Guid>(
                "SELECT (payload->>'operationId')::uuid FROM order_reservation_operations WHERE order_id = @Id", keys),
                Is.EqualTo(pending.OperationId));

            await File.WriteAllTextAsync(tokenFile, "rotated-catalog-stock-token");
            using var retry = await mechanic.PostAsJsonAsync(path, new { id = MaterialId, value = 2 });
            Assert.That(retry.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(transport.Calls[2].OperationId, Is.EqualTo(pending.OperationId));
            Assert.That(transport.Calls[2].Body.GetRawText(), Is.EqualTo(pending.Body.GetRawText()));
            Assert.That(transport.Calls[2].Token, Is.EqualTo("rotated-catalog-stock-token"));
            Assert.That(await database.QuerySingleAsync<int>(amountSql, keys), Is.EqualTo(3));
            Assert.That(operations, Has.Count.EqualTo(2));
            await VerifyNoPendingAsync(database, orderId);

            using var removed = await mechanic.PatchAsJsonAsync(path, new { id = MaterialId, value = 3 });
            Assert.That(removed.StatusCode, Is.EqualTo(HttpStatusCode.NoContent));
            Assert.That(transport.Calls[3].Body.GetProperty("materials").GetArrayLength(), Is.Zero);
            Assert.That(reserved, Is.Zero);
            Assert.That(await database.QuerySingleOrDefaultAsync<int?>(amountSql, keys), Is.Null);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [TestCase("wrong-operation")]
    [TestCase("wrong-composition")]
    [TestCase("unrecognized-conflict")]
    [TestCase("confirmed-rejection")]
    public async Task ReservationHttpClearsThePendingEditOnlyAfterAContractualResult(string scenario)
    {
        var orderId = await OpenOrderAsync([new(ServiceId, 1)]);
        await PatchAsync(orderId, "diagnosis/start", HttpStatusCode.NoContent);
        var path = $"/Orders/{orderId:D}/materials";
        var callCount = 0;
        using var transport = new CatalogStockTransport((request, _) =>
        {
            var response = ++callCount > 1 ? Adjustment(request, request.Body, HttpStatusCode.OK) : scenario switch
            {
                "wrong-operation" => Adjustment(request with { OperationId = Guid.NewGuid() },
                    request.Body, HttpStatusCode.Created),
                "wrong-composition" => Adjustment(request,
                    JsonSerializer.SerializeToElement(new { services = Array.Empty<object>(), materials = Array.Empty<object>() }),
                    HttpStatusCode.OK),
                "unrecognized-conflict" => Problem(HttpStatusCode.Conflict, "UNRELATED_CONFLICT", "Conflito sem relação com a reserva."),
                _ => Problem(HttpStatusCode.UnprocessableEntity, "INSUFFICIENT_STOCK", "Saldo insuficiente para reservar o material.")
            };
            return Task.FromResult(response);
        });
        var tokenFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tokenFile, "projected-catalog-stock-token");
            using var stockHost = new TestHost(connectionString, catalogStock: transport, stockTokenFile: tokenFile);
            using var mechanic = stockHost.CreateClient();
            mechanic.DefaultRequestHeaders.Authorization = client.DefaultRequestHeaders.Authorization;
            mechanic.SetGatewayUser(client.DefaultRequestHeaders.GetValues("X-Mecanica-User-Role").Single(), Guid.Parse(client.DefaultRequestHeaders.GetValues("X-Mecanica-User-Id").Single()));

            var confirmedRejection = scenario == "confirmed-rejection";
            var request = new { id = MaterialId, value = 2 };
            using var unresolved = await mechanic.PostAsJsonAsync(path, request);
            var problem = await ExpectReservationProblem(unresolved,
                confirmedRejection ? HttpStatusCode.UnprocessableEntity : HttpStatusCode.GatewayTimeout,
                confirmedRejection ? "INSUFFICIENT_STOCK" : "RESERVATION_CONFIRMATION_PENDING");
            if (confirmedRejection)
                Assert.That(problem.GetProperty("detail").GetString(), Is.EqualTo("Saldo insuficiente para reservar o material."));

            await using var database = new NpgsqlConnection(connectionString);
            var previous = await database.QuerySingleAsync<int>(
                "SELECT quantity FROM order_services WHERE order_id = @Id AND service_id = @ServiceId", new { Id = orderId, ServiceId });
            Assert.That(previous, Is.EqualTo(1));
            Assert.That(await database.QuerySingleAsync<long>(
                "SELECT count(*) FROM order_materials WHERE order_id = @Id", new { Id = orderId }), Is.Zero);

            using var sameEdit = await mechanic.PostAsJsonAsync(path, request);
            Assert.That(sameEdit.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            var first = transport.Calls[0];
            var second = transport.Calls[1];
            Assert.That(first.Body.GetProperty("services")[0].GetProperty("service_id").GetGuid(), Is.EqualTo(ServiceId));
            if (confirmedRejection)
                Assert.That(second.OperationId, Is.Not.EqualTo(first.OperationId));
            else
                Assert.That(second.OperationId, Is.EqualTo(first.OperationId));
            await VerifyNoPendingAsync(database, orderId);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task ReservationClientRequiresTheExpectedLockConfirmation(bool matching)
    {
        var orderId = Guid.NewGuid();
        var operationId = Guid.NewGuid();
        using var transport = new CatalogStockTransport((request, _) =>
        {
            Assert.That(request.Path, Is.EqualTo($"/internal/reservations/{orderId:D}/lock"));
            Assert.That(request.OperationId, Is.EqualTo(operationId));
            Assert.That(request.Body.GetProperty("services")[0].GetProperty("quantity").GetInt32(), Is.EqualTo(1));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { order_id = orderId, status = "LOCKED",
                    lock_operation_id = matching ? operationId : Guid.NewGuid() })
            });
        }, [HttpMethod.Post]);
        using var http = new HttpClient(transport) { BaseAddress = new("https://catalog-stock.example.test") };
        var tokenFile = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(tokenFile, "projected-catalog-stock-token");
            var catalogStock = new CatalogStockHttpClient(http, tokenFile);
            var result = await catalogStock.ApplyAsync(orderId,
                new(operationId, new(ReservationAction.Lock), [new(ServiceId, 1)], []), CancellationToken.None);

            Assert.That(result.Confirmed, Is.EqualTo(matching));
            Assert.That(result.Rejection, Is.Null);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    private static HttpResponseMessage Adjustment(StockHttpCall request, JsonElement body, HttpStatusCode status) =>
        new(status)
        {
            Content = JsonContent.Create(new
            {
                order_id = request.OrderId, operation_id = request.OperationId, status = "EDITABLE",
                services = body.GetProperty("services"), materials = body.GetProperty("materials")
            })
        };

    private static HttpResponseMessage Problem(HttpStatusCode status, string code, string detail) =>
        new(status)
        {
            Content = JsonContent.Create(new { status = (int)status, code, detail },
                new System.Net.Http.Headers.MediaTypeHeaderValue("application/problem+json"))
        };

    private static async Task<JsonElement> ExpectReservationProblem(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var content = await response.Content.ReadAsStringAsync();
        Assert.That(response.StatusCode, Is.EqualTo(status), content);
        Assert.That(response.Content.Headers.ContentType?.MediaType, Is.EqualTo("application/problem+json"));
        var problem = JsonSerializer.Deserialize<JsonElement>(content);
        Assert.That(problem.GetProperty("code").GetString(), Is.EqualTo(code));
        return problem;
    }

    private static async Task VerifyNoPendingAsync(NpgsqlConnection database, Guid orderId) =>
        Assert.That(await database.QuerySingleAsync<long>(
            "SELECT count(*) FROM order_reservation_operations WHERE order_id = @Id", new { Id = orderId }), Is.Zero);

    private sealed record StockHttpCall(Guid OrderId, Guid OperationId, string Path, string Token, JsonElement Body);

    private sealed class CatalogStockTransport(Func<StockHttpCall, CancellationToken, Task<HttpResponseMessage>> respond,
        HttpMethod[]? methods = null)
        : HttpMessageHandler
    {
        internal List<StockHttpCall> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.That(request.Method, Is.AnyOf(methods ?? [HttpMethod.Put]));
            Assert.That(uri.GetLeftPart(UriPartial.Authority), Is.EqualTo("https://catalog-stock.example.test"));
            Assert.That(request.Headers.Authorization?.Scheme, Is.EqualTo("Bearer"));
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            var reservationSegment = request.Method == HttpMethod.Post ? uri.Segments[^2].TrimEnd('/') : uri.Segments[^1];
            var call = new StockHttpCall(Guid.Parse(reservationSegment), body.GetProperty("operation_id").GetGuid(),
                uri.AbsolutePath, request.Headers.Authorization!.Parameter!, body);
            Calls.Add(call);
            return await respond(call, cancellationToken);
        }
    }
}
