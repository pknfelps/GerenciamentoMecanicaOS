using Amazon;
using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using Npgsql;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GerenciamentoMecanicaOS.Infrastructure.Configuration;

internal static class AwsRuntimeSecrets
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static Task ConfigureAsync(ConfigurationManager configuration) =>
        ConfigureAsync(configuration, region => new AmazonSecretsManagerClient(region));

    internal static async Task ConfigureAsync(ConfigurationManager configuration,
        Func<RegionEndpoint, IAmazonSecretsManager> createClient)
    {
        var databaseSecretId = configuration["Runtime:DatabaseSecretId"];
        if (databaseSecretId is null)
            return;

        if (string.IsNullOrWhiteSpace(databaseSecretId))
            throw new InvalidOperationException("Configure Runtime:DatabaseSecretId.");

        var regionName = configuration["AWS_REGION"] ?? "us-east-1";
        using var client = createClient(RegionEndpoint.GetBySystemName(regionName));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        var values = await ReadAsync(client, databaseSecretId, timeout.Token);
        configuration.AddInMemoryCollection(values);
    }

    internal static async Task<Dictionary<string, string?>> ReadAsync(
        IAmazonSecretsManager client, string databaseSecretId, CancellationToken cancellationToken)
    {
        var database = await ReadSecretAsync<DatabaseSecret>(client, databaseSecretId, cancellationToken);

        if (string.IsNullOrWhiteSpace(database.Host) || database.Port is < 1 or > 65535
            || string.IsNullOrWhiteSpace(database.Database) || string.IsNullOrWhiteSpace(database.Username)
            || string.IsNullOrWhiteSpace(database.Password))
            throw new InvalidOperationException("The PostgreSQL runtime secret is incomplete.");

        var connection = new NpgsqlConnectionStringBuilder
        {
            Host = database.Host,
            Port = database.Port,
            Database = database.Database,
            Username = database.Username,
            Password = database.Password,
            SslMode = SslMode.VerifyFull,
            GssEncryptionMode = GssEncryptionMode.Disable,
            RootCertificate = Path.Combine(AppContext.BaseDirectory, "certificates", "rds-ca.pem")
        };

        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:DefaultConnection"] = connection.ConnectionString
        };
        return values;
    }

    private static async Task<T> ReadSecretAsync<T>(
        IAmazonSecretsManager client, string secretId, CancellationToken cancellationToken) where T : class
    {
        var response = await client.GetSecretValueAsync(new GetSecretValueRequest { SecretId = secretId }, cancellationToken);

        try
        {
            if (response.SecretString is { Length: > 0 } payload
                && JsonSerializer.Deserialize<T>(payload, JsonOptions) is { } secret)
                return secret;
        }
        catch (JsonException)
        {
            // Mensagens do deserializador podem incluir conteúdo do secret.
        }

        throw new InvalidOperationException($"Invalid JSON in the {typeof(T).Name} runtime secret.");
    }

    private sealed record DatabaseSecret(
        string? Host, int Port, [property: JsonPropertyName("dbname")] string? Database, string? Username, string? Password);
}
