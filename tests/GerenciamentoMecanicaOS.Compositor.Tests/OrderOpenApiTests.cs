using System.Text.Json;
using GerenciamentoMecanica.OpenApi;
using GerenciamentoMecanicaOS.Compositor.Reads;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace GerenciamentoMecanicaOS.Compositor.Tests;

public sealed class OrderOpenApiTests
{
    [Test]
    public async Task DetailsContractDescribesPartialResponses()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthorization();
        builder.Services.AddScoped<OrderComposition>();
        builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower);
        builder.Services.AddPublicOpenApi(OrderOpenApi.Configure);

        await using var app = builder.Build();
        app.MapOrderComposition();
        app.MapOpenApi();
        await app.StartAsync();

        using var client = app.GetTestClient();
        using var contract = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var details = contract.RootElement.GetProperty("paths").GetProperty("/Orders/{id}/details").GetProperty("get");
        var responses = details.GetProperty("responses");
        var schemas = contract.RootElement.GetProperty("components").GetProperty("schemas");
        var schema = schemas.GetProperty("OrderDetails");
        var properties = schema.GetProperty("properties");
        var codes = schemas.GetProperty("CompositionIssue").GetProperty("properties").GetProperty("code").GetProperty("enum");

        Assert.Multiple(() =>
        {
            Assert.That(responses.GetProperty("200").GetProperty("description").GetString(), Does.Contain("partial"));
            Assert.That(responses.GetProperty("404").GetProperty("description").GetString(), Does.Contain("inexistente"));
            Assert.That(responses.GetProperty("503").GetProperty("description").GetString(), Does.Contain("consulta principal"));
            Assert.That(schema.GetProperty("required").EnumerateArray().Select(value => value.GetString()), Does.Contain("order"));
            foreach (var block in new[] { "customer", "vehicle", "reservation", "payment_details" })
                Assert.That(properties.GetProperty(block).GetProperty("nullable").GetBoolean(), Is.True, block);
            Assert.That(properties.GetProperty("partial").GetProperty("type").GetString(), Is.EqualTo("boolean"));
            Assert.That(properties.GetProperty("issues").GetProperty("type").GetString(), Is.EqualTo("array"));
            Assert.That(codes.EnumerateArray().Select(value => value.GetString()),
                Is.EquivalentTo(new[] { "DATA_MISSING", "NOT_GENERATED", "DEPENDENCY_UNAVAILABLE" }));
        });
    }
}
