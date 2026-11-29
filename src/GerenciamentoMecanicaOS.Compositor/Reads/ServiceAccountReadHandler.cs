using System.Net.Http.Headers;

namespace GerenciamentoMecanicaOS.Compositor.Reads;

internal sealed class ServiceAccountReadHandler(string? tokenFile, bool local) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(tokenFile) && local)
            return await base.SendAsync(request, cancellationToken);

        if (string.IsNullOrWhiteSpace(tokenFile) || !Path.IsPathFullyQualified(tokenFile))
            throw Unavailable();

        string token;
        try
        {
            token = (await File.ReadAllTextAsync(tokenFile, cancellationToken)).Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw Unavailable();
        }

        if (token.Length == 0 || token.Any(char.IsWhiteSpace))
            throw Unavailable();

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await base.SendAsync(request, cancellationToken);
    }

    private static HttpRequestException Unavailable() => new("Token de leitura da ServiceAccount indisponível.");
}
