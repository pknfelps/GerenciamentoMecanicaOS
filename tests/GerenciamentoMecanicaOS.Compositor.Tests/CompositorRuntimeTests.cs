using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using System.Net;

namespace GerenciamentoMecanicaOS.Compositor.Tests;

public sealed class CompositorRuntimeTests
{
    [Test]
    public async Task StartsWithoutAwsOrJwtConfigurationEvenWithAnObsoleteSecretSetting()
    {
        await using var host = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.UseSetting("Runtime:JwtSecretId", "/obsolete/not-readable"));
        using var client = host.CreateClient();
        using var response = await client.GetAsync("/health/live");
        Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
    }
}
