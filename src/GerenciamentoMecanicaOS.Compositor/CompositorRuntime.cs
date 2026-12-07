using Amazon;
using Amazon.SecretsManager;
using GerenciamentoMecanica.Authentication;

namespace GerenciamentoMecanicaOS.Compositor;

internal static class CompositorRuntime
{
    public static async Task ConfigureAsync(ConfigurationManager configuration)
    {
        var jwtSecretId = configuration["Runtime:JwtSecretId"];
        if (jwtSecretId is null)
            return;

        if (string.IsNullOrWhiteSpace(jwtSecretId))
            throw new InvalidOperationException("Configure Runtime:JwtSecretId.");

        var region = configuration["AWS_REGION"] ?? "us-east-1";
        using var client = new AmazonSecretsManagerClient(RegionEndpoint.GetBySystemName(region));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        configuration["Jwt:Key"] = await RuntimeJwtSecret.ReadAsync(client, jwtSecretId, timeout.Token);
    }
}
