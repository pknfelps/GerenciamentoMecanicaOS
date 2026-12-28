using GerenciamentoMecanica.GatewayTesting;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using GerenciamentoMecanica.Transport;
using GerenciamentoMecanicaOS.Infrastructure.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GerenciamentoMecanicaOS.Tests;

public sealed class InternalServiceTransportTests
{
    [Test]
    public async Task UsesPrivateCaAndVerifiesTheCallerThroughTokenReview()
    {
        var directory = Directory.CreateTempSubdirectory("mecanica-tls-");
        var caFile = Path.Combine(directory.FullName, "ca.crt");
        var certFile = Path.Combine(directory.FullName, "tls.crt");
        var keyFile = Path.Combine(directory.FullName, "tls.key");
        var reviewerTokenFile = Path.Combine(directory.FullName, "reviewer-token");

        try
        {
            using var caKey = RSA.Create(2048);
            using var serverKey = RSA.Create(2048);
            var caRequest = new CertificateRequest("CN=Mecanica Test CA", caKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            caRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            caRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
            using var ca = caRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));

            var serverRequest = new CertificateRequest("CN=os.os.svc.cluster.local", serverKey,
                HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("os.os.svc.cluster.local");
            serverRequest.CertificateExtensions.Add(names.Build());
            serverRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
            using var certificate = serverRequest.Create(ca, DateTimeOffset.UtcNow.AddMinutes(-1),
                DateTimeOffset.UtcNow.AddDays(1), RandomNumberGenerator.GetBytes(16));

            File.WriteAllText(caFile, ca.ExportCertificatePem());
            File.WriteAllText(certFile, certificate.ExportCertificatePem());
            File.WriteAllText(keyFile, serverKey.ExportPkcs8PrivateKeyPem());
            File.WriteAllText(reviewerTokenFile, "test-reviewer-token");

            var token = WorkloadAuthorizationTests.CreateToken("compositor");
            var review = new WorkloadAuthorizationTests.ReviewEndpoint(token, "compositor", "valid");
            var builder = WebApplication.CreateBuilder();
            builder.Logging.ClearProviders();
            builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Kestrel:Endpoints:Internal:Url"] = "https://127.0.0.1:0",
                ["Kestrel:Endpoints:Internal:Certificate:Path"] = certFile,
                ["Kestrel:Endpoints:Internal:Certificate:KeyPath"] = keyFile,
                ["WorkloadIdentity:ReviewerTokenFile"] = reviewerTokenFile
            });
            builder.Services.AddWorkloadAuthorization();
            builder.Services.AddHttpClient(TokenReviewer.ClientName).ConfigurePrimaryHttpMessageHandler(() => review);
            await using var app = builder.Build();
            app.UseGatewayTestListener();
        app.UseAuthentication();
            app.UseAuthorization();
            app.MapGet("/internal/orders/id", () => "authorized").RequireAuthorization(WorkloadAuthorization.OrderRead);
            await app.StartAsync();
            var port = new Uri(app.Urls.Single()).Port;

            using var configured = CreateClient(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["InternalTls:CaFile"] = caFile }).Build());
            using var system = CreateClient(new ConfigurationBuilder().Build());
            var valid = $"https://os.os.svc.cluster.local:{port}/internal/orders/id";
            using (var unauthenticated = await configured.GetAsync(valid))
                Assert.That(unauthenticated.StatusCode, Is.EqualTo(HttpStatusCode.Unauthorized));
            configured.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            Assert.That(await configured.GetStringAsync(valid), Is.EqualTo("authorized"));
            Assert.ThrowsAsync<HttpRequestException>(async () =>
                await configured.GetStringAsync($"https://pagamento.pagamento.svc.cluster.local:{port}/internal/orders/id"));
            Assert.ThrowsAsync<HttpRequestException>(async () => await system.GetStringAsync(valid));
            Assert.That(review.Requests, Is.EqualTo(1));
        }
        finally
        {
            File.Delete(caFile);
            File.Delete(certFile);
            File.Delete(keyFile);
            File.Delete(reviewerTokenFile);
            directory.Delete();
        }
    }

    private static HttpClient CreateClient(IConfiguration configuration)
    {
        var handler = InternalServiceTransport.Create(configuration);
        handler.ConnectCallback = async (context, cancellationToken) =>
        {
            var socket = new System.Net.Sockets.Socket(
                System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, context.DnsEndPoint.Port, cancellationToken);
                return new System.Net.Sockets.NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
    }
}
