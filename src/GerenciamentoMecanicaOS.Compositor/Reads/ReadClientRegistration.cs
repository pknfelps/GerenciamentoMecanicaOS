using GerenciamentoMecanica.Transport;

namespace GerenciamentoMecanicaOS.Compositor.Reads;

internal static class ReadClientRegistration
{
    public static void AddOrderReadClients(this IServiceCollection services)
    {
        Add<IOrderReader, OrderHttpReader>(services, "Orders", TimeSpan.FromSeconds(1));
        Add<IAttendanceReader, AttendanceHttpReader>(services, "Attendance", TimeSpan.FromSeconds(2));
        Add<IReservationReader, ReservationHttpReader>(services, "CatalogStock", TimeSpan.FromSeconds(2));
        Add<IPaymentReader, PaymentHttpReader>(services, "Payment", TimeSpan.FromSeconds(2));
    }

    private static void Add<TReader, TImplementation>(IServiceCollection services, string service, TimeSpan timeout)
        where TReader : class
        where TImplementation : class, TReader
    {
        services.AddHttpClient<TReader, TImplementation>((provider, client) =>
        {
            var key = $"ReadServices:{service}";
            var value = provider.GetRequiredService<IConfiguration>()[key];
            if (!Uri.TryCreate(value, UriKind.Absolute, out var address) ||
                (address.Scheme != Uri.UriSchemeHttps && !(address.Scheme == Uri.UriSchemeHttp && address.IsLoopback)) ||
                address.UserInfo.Length != 0 || address.AbsolutePath != "/" ||
                address.Query.Length != 0 || address.Fragment.Length != 0)
                throw new HttpRequestException($"Configure {key} com a URL base HTTPS da API ou HTTP local.");

            client.BaseAddress = address;
            client.Timeout = timeout;
        })
        .ConfigurePrimaryHttpMessageHandler(provider =>
            InternalServiceTransport.Create(provider.GetRequiredService<IConfiguration>(), useProxy: true))
        .AddHttpMessageHandler(provider =>
        {
            var settings = provider.GetRequiredService<IConfiguration>();
            var local = Uri.TryCreate(settings[$"ReadServices:{service}"], UriKind.Absolute, out var address) && address.IsLoopback;
            return new ServiceAccountReadHandler(settings[$"ReadServices:ServiceAccountTokens:{service}"], local);
        });
    }
}
