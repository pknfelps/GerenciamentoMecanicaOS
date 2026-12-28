using GerenciamentoMecanica.GatewayTesting;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.IdentityModel.Tokens;

namespace GerenciamentoMecanicaOS.Compositor.Tests;

internal sealed class CompositorHost(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
    : WebApplicationFactory<Program>
{
    private const string Issuer = "compositor-tests";
    private const string Audience = "mecanica-tests";
    private static readonly SymmetricSecurityKey SigningKey =
        new(Encoding.UTF8.GetBytes("test-signing-key-for-local-compositor-123456"));
    private static readonly Dictionary<string, string> Owners = new()
    {
        ["Orders"] = "os.test",
        ["Attendance"] = "atendimento.test",
        ["CatalogStock"] = "catalogo-estoque.test",
        ["Payment"] = "pagamento.test"
    };
    private readonly DirectoryInfo tokenFiles = Directory.CreateTempSubdirectory("compositor-sa-");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
            builder.ConfigureServices(services => services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, GerenciamentoMecanica.GatewayTesting.GatewayTestListener>());
        builder.UseSetting("Jwt:Issuer", Issuer);
        builder.UseSetting("Jwt:Audience", Audience);
        builder.UseSetting("Jwt:Key", Encoding.UTF8.GetString(SigningKey.Key));
        foreach (var (service, host) in Owners)
        {
            builder.UseSetting($"ReadServices:{service}", $"https://{host}");
            builder.UseSetting($"ReadServices:ServiceAccountTokens:{service}", WriteToken(host, $"test-sa-{host}"));
        }
        builder.ConfigureServices(services => services.AddSingleton<IHttpMessageHandlerBuilderFilter>(new StubHttpFilter(send)));
    }

    public HttpClient CreateActorClient(string role = "Mechanic", Guid? userId = null)
    {
        var now = DateTime.UtcNow;
        var claims = new[] { new Claim(ClaimTypes.Role, role), new Claim(ClaimTypes.NameIdentifier, (userId ?? Guid.NewGuid()).ToString("D")) };
        var token = new JwtSecurityToken(Issuer, Audience, claims, now.AddMinutes(-1), now.AddMinutes(3),
            new SigningCredentials(SigningKey, SecurityAlgorithms.HmacSha256));
        var client = CreateClient();
        client.SetGatewayUser(role, userId ?? Guid.NewGuid());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new JwtSecurityTokenHandler().WriteToken(token));
        return client;
    }

    public string WriteToken(string host, string token)
    {
        var path = Path.Combine(tokenFiles.FullName, host);
        File.WriteAllText(path, token);
        return path;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (tokenFiles.Exists)
            tokenFiles.Delete(true);
    }

    private sealed class StubHttpFilter(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : IHttpMessageHandlerBuilderFilter
    {
        public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
        {
            next(builder);
            builder.PrimaryHandler.Dispose();
            builder.PrimaryHandler = new StubHttpHandler(send);
        };
    }

    private sealed class StubHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }
}
