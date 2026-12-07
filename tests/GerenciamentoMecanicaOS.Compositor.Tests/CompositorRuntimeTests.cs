using Amazon;
using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Microsoft.Extensions.Configuration;

namespace GerenciamentoMecanicaOS.Compositor.Tests;

public sealed class CompositorRuntimeTests
{
    private const string SecretId = "/mecanica/hom/base/jwt";
    private const string SigningKey = "local-compositor-test-key-with-32-characters";

    [Test]
    public async Task ConfiguresTheSigningKeyFromTheEnvironmentSecret()
    {
        using var configuration = new ConfigurationManager
        {
            ["Runtime:JwtSecretId"] = SecretId,
            ["AWS_REGION"] = "us-east-1"
        };
        var client = new TestSecrets($$"""{"key":"{{SigningKey}}"}""");
        await CompositorRuntime.ConfigureAsync(configuration, region =>
        {
            Assert.That(region.SystemName, Is.EqualTo("us-east-1"));
            return client;
        });

        Assert.That(configuration["Jwt:Key"], Is.EqualTo(SigningKey));
    }

    [Test]
    public void RejectsAnEmptySecretIdWithoutCreatingAnAwsClient()
    {
        using var configuration = new ConfigurationManager { ["Runtime:JwtSecretId"] = " " };

        Assert.ThrowsAsync<InvalidOperationException>(() => CompositorRuntime.ConfigureAsync(configuration,
            _ => throw new AssertionException("The AWS client must not be created.")));
    }

    [Test]
    public void RejectsAnInvalidSecretWithoutReplacingLocalConfiguration()
    {
        using var configuration = new ConfigurationManager
        {
            ["Runtime:JwtSecretId"] = SecretId,
            ["Jwt:Key"] = SigningKey
        };

        var error = Assert.ThrowsAsync<InvalidOperationException>(() => CompositorRuntime.ConfigureAsync(configuration,
            _ => new TestSecrets("fake-private-value")));

        Assert.That(error!.ToString(), Does.Not.Contain("fake-private-value"));
        Assert.That(configuration["Jwt:Key"], Is.EqualTo(SigningKey));
    }

    private sealed class TestSecrets(string payload)
        : AmazonSecretsManagerClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public override Task<GetSecretValueResponse> GetSecretValueAsync(
            GetSecretValueRequest request, CancellationToken cancellationToken = default)
        {
            Assert.That(request.SecretId, Is.EqualTo(SecretId));
            return Task.FromResult(new GetSecretValueResponse { SecretString = payload });
        }
    }
}
