using Amazon.SecretsManager;
using Amazon.SecretsManager.Model;
using System.Text.Json;

namespace GerenciamentoMecanica.Authentication;

internal static class RuntimeJwtSecret
{
    public static async Task<string> ReadAsync(IAmazonSecretsManager client, string secretId,
        CancellationToken cancellationToken)
    {
        var response = await client.GetSecretValueAsync(new GetSecretValueRequest { SecretId = secretId }, cancellationToken);
        try
        {
            using var document = JsonDocument.Parse(response.SecretString ?? string.Empty);
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("key", out var key)
                && key.ValueKind == JsonValueKind.String && key.GetString() is { Length: >= 32 } value
                && !string.IsNullOrWhiteSpace(value))
                return value;
        }
        catch (JsonException)
        {
            // A mensagem de erro não deve incluir dados do Secret.
        }

        throw new InvalidOperationException("The JWT runtime secret does not contain a valid signing key.");
    }
}
