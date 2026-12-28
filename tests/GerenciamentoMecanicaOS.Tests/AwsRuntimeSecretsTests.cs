using Amazon;
using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using GerenciamentoMecanicaOS.Infrastructure.Configuration;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace GerenciamentoMecanicaOS.Tests;

public sealed class AwsRuntimeSecretsTests
{
    private const string DatabaseId = "/mecanica/hom/database/os";
    private const string DatabasePayload = """
        {"host":"database.example.test","port":5432,"dbname":"mecanica_owner","username":"owner_app","password":"local-test;password"}
        """;

    [Test]
    public async Task ReadsOnlyTheOwnersDatabaseSecretAndIgnoresObsoleteJwtSettings()
    {
        using var configuration = new ConfigurationManager
        {
            ["Runtime:DatabaseSecretId"] = DatabaseId,
            ["Runtime:JwtSecretId"] = "/obsolete/jwt/never-readable"
        };
        using var secrets = new SecretSource(DatabasePayload);
        await AwsRuntimeSecrets.ConfigureAsync(configuration, _ => secrets);
        var connection = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("DefaultConnection"));
        Assert.Multiple(() =>
        {
            Assert.That(secrets.Requests, Is.EqualTo(new[] { DatabaseId }));
            Assert.That(configuration["Jwt:Key"], Is.Null);
            Assert.That(connection.Host, Is.EqualTo("database.example.test"));
            Assert.That(connection.Database, Is.EqualTo("mecanica_owner"));
            Assert.That(connection.Username, Is.EqualTo("owner_app"));
            Assert.That(connection.Password, Is.EqualTo("local-test;password"));
            Assert.That(connection.SslMode, Is.EqualTo(SslMode.VerifyFull));
            Assert.That(connection.RootCertificate, Does.EndWith("rds-ca.pem"));
        });
    }

    [TestCase("{\"port\":\"private-value\"}")]
    [TestCase("{\"host\":\"database.example.test\",\"port\":0}")]
    [TestCase("{\"host\":\"database.example.test\",\"port\":5432}")]
    public void RejectsInvalidDatabaseDataWithoutApplyingOrExposingIt(string payload)
    {
        using var configuration = new ConfigurationManager { ["Runtime:DatabaseSecretId"] = DatabaseId };
        using var secrets = new SecretSource(payload);
        var error = Assert.ThrowsAsync<InvalidOperationException>(() => AwsRuntimeSecrets.ConfigureAsync(configuration, _ => secrets));
        Assert.That(error!.ToString(), Does.Not.Contain("private-value"));
        Assert.That(configuration.GetConnectionString("DefaultConnection"), Is.Null);
        Assert.That(secrets.Requests, Is.EqualTo(new[] { DatabaseId }));
    }

    [Test]
    public void RejectsAnEmptyDatabaseIdBeforeCreatingAClient()
    {
        using var configuration = new ConfigurationManager { ["Runtime:DatabaseSecretId"] = " " };
        Assert.ThrowsAsync<InvalidOperationException>(() => AwsRuntimeSecrets.ConfigureAsync(configuration,
            _ => throw new AssertionException("No AWS client expected.")));
    }

    [Test]
    public async Task LocalConfigurationDoesNotRequireAnyJwtOrAwsClient()
    {
        using var configuration = new ConfigurationManager
        {
            ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Database=local;Username=local",
            ["Runtime:JwtSecretId"] = "/obsolete/jwt/never-readable"
        };
        await AwsRuntimeSecrets.ConfigureAsync(configuration, _ => throw new AssertionException("No AWS client expected."));
        Assert.That(configuration["Jwt:Key"], Is.Null);
        Assert.That(configuration.GetConnectionString("DefaultConnection"), Does.Contain("Database=local"));
    }

    private sealed class SecretSource(string payload) : AmazonSecretsManagerClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        internal List<string> Requests { get; } = [];
        public override Task<GetSecretValueResponse> GetSecretValueAsync(GetSecretValueRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request.SecretId);
            Assert.That(request.SecretId, Is.EqualTo(DatabaseId), "JWT and cross-owner secrets must never be read.");
            return Task.FromResult(new GetSecretValueResponse { SecretString = payload });
        }
    }
}
