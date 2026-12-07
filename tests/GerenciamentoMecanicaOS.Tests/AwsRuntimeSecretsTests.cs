using Amazon;
using Amazon.Runtime;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using GerenciamentoMecanicaOS.Infrastructure.Configuration;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace GerenciamentoMecanicaOS.Tests;

public class AwsRuntimeSecretsTests
{
    private const string DatabaseId = "/mecanica/hom/database/os";
    private const string JwtId = "/mecanica/hom/base/jwt";
    private const string DatabasePayload = """
        {"engine":"postgres","host":"os.example.test","port":5432,"dbname":"mecanica_os","username":"mecanica_os_app","password":"local-test;password"}
        """;
    private const string SigningKey = "local-test-signing-key-only-00000000";

    [TestCase(true)]
    [TestCase(false)]
    public async Task LoadsTheDatabaseAndOnlyRequestsTheJwtSecretForTheWebProcess(bool readJwt)
    {
        using var secrets = new TestSecrets(DatabasePayload, $$"""{"key":"{{SigningKey}}"}""");

        var settings = await AwsRuntimeSecrets.ReadAsync(secrets, DatabaseId, readJwt ? JwtId : null, default);
        var connection = new NpgsqlConnectionStringBuilder(settings["ConnectionStrings:DefaultConnection"]);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(secrets.Requests, Is.EqualTo(readJwt ? new[] { DatabaseId, JwtId } : new[] { DatabaseId }));
            Assert.That(connection.Host, Is.EqualTo("os.example.test"));
            Assert.That(connection.Port, Is.EqualTo(5432));
            Assert.That(connection.Database, Is.EqualTo("mecanica_os"));
            Assert.That(connection.Username, Is.EqualTo("mecanica_os_app"));
            Assert.That(connection.Password, Is.EqualTo("local-test;password"));
            Assert.That(connection.SslMode, Is.EqualTo(SslMode.VerifyFull));
            Assert.That(connection.RootCertificate, Does.EndWith("rds-ca.pem"));
            Assert.That(settings.GetValueOrDefault("Jwt:Key"), Is.EqualTo(readJwt ? SigningKey : null));
        }
    }

    [TestCase("""{"port":"unexpected-password"}""")]
    [TestCase("""{"host":"os.example.test","port":5432}""")]
    public void RejectsInvalidDatabaseSecretsWithoutExposingTheirPayload(string payload)
    {
        using var secrets = new TestSecrets(payload, """{"key":"unused"}""");

        var error = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await AwsRuntimeSecrets.ReadAsync(secrets, DatabaseId, JwtId, default));

        Assert.That(error!.ToString(), Does.Not.Contain("unexpected-password"));
        Assert.That(secrets.Requests, Is.EqualTo(new[] { DatabaseId }));
    }

    [Test]
    public void RejectsASecretWithAShortSigningKey()
    {
        using var secrets = new TestSecrets(DatabasePayload, """{"key":"local-short-key"}""");

        var error = Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await AwsRuntimeSecrets.ReadAsync(secrets, DatabaseId, JwtId, default));

        Assert.That(error!.Message, Does.Contain("signing key"));
    }

    [Test]
    public void RejectsIncompleteAwsConfigurationBeforeCreatingAClient()
    {
        using var configuration = new ConfigurationManager();
        configuration["Runtime:DatabaseSecretId"] = DatabaseId;

        Assert.ThrowsAsync<InvalidOperationException>(() => AwsRuntimeSecrets.ConfigureAsync(configuration));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task AppliesAwsConfigurationForTheWebProcessOrOutboxRecovery(bool readJwt)
    {
        using var configuration = new ConfigurationManager
        {
            ["Runtime:DatabaseSecretId"] = DatabaseId,
            ["Runtime:JwtSecretId"] = JwtId
        };
        var secrets = new TestSecrets(DatabasePayload, $$"""{"key":"{{SigningKey}}"}""");

        await AwsRuntimeSecrets.ConfigureAsync(configuration, _ => secrets, readJwt);

        var connection = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("DefaultConnection"));
        Assert.That(connection.Database, Is.EqualTo("mecanica_os"));
        Assert.That(configuration["Jwt:Key"], Is.EqualTo(readJwt ? SigningKey : null));
        Assert.That(secrets.Requests, Is.EqualTo(readJwt ? new[] { DatabaseId, JwtId } : new[] { DatabaseId }));
    }

    private sealed class TestSecrets(string databasePayload, string jwtPayload)
        : AmazonSecretsManagerClient(new AnonymousAWSCredentials(), RegionEndpoint.USEast1)
    {
        public List<string> Requests { get; } = [];

        public override Task<GetSecretValueResponse> GetSecretValueAsync(
            GetSecretValueRequest request, CancellationToken cancellationToken = default)
        {
            Requests.Add(request.SecretId);
            return Task.FromResult(new GetSecretValueResponse
            {
                SecretString = request.SecretId == DatabaseId ? databasePayload : jwtPayload
            });
        }
    }
}
