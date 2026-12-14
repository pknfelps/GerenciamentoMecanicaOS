using Amazon.SQS;
using GerenciamentoMecanicaOS.Infrastructure.Configuration;
using Npgsql;

namespace GerenciamentoMecanicaOS.Infrastructure.Messaging;

internal static class OutboxRegistration
{
    public static void AddOutbox(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = configuration.GetSection("Outbox");
        if (!settings.GetValue<bool>("Enabled"))
            return;

        var region = settings["Region"];
        if (string.IsNullOrWhiteSpace(region))
            throw new InvalidOperationException("Configure Outbox:Region para publicar mensagens.");

        var destinations = settings.GetSection("QueueNames").GetChildren()
            .Where(queue => !string.IsNullOrWhiteSpace(queue.Value))
            .ToDictionary(queue => queue.Key, queue => queue.Value!, StringComparer.OrdinalIgnoreCase);
        string[] required = ["GenerateQuote", "RepairCompleted", "SendEmail"];
        foreach (var type in required)
        {
            if (!destinations.ContainsKey(type))
                throw new InvalidOperationException($"Configure Outbox:QueueNames:{type}.");
        }

        services.AddSingleton(new OutboxDestinations(destinations));
        services.AddSingleton<IAmazonSQS>(_ => new AmazonSQSClient(new AmazonSQSConfig
        {
            RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(region),
            MaxErrorRetry = 0
        }));
        services.AddSingleton<OutboxPublisher>();
        services.AddHostedService<OutboxWorker>();
    }

    public static async Task<int> ResumeAsync(string[] args, ConfigurationManager configuration)
    {
        if (args is not [_, var id] || !Guid.TryParseExact(id, "D", out var messageId) || messageId == Guid.Empty)
        {
            Console.Error.WriteLine("Informe o UUID da mensagem após --resume-outbox.");
            return 2;
        }

        await AwsRuntimeSecrets.ConfigureAsync(configuration, readJwt: false);
        var connection = configuration.GetConnectionString("DefaultConnection")
            ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
        await using var dataSource = NpgsqlDataSource.Create(connection);
        if (!await OutboxPublisher.ResumeAsync(dataSource, messageId, TimeProvider.System, CancellationToken.None))
        {
            Console.Error.WriteLine($"Não há registro FAILED para a mensagem {messageId}.");
            return 1;
        }

        Console.WriteLine($"Publicação reagendada para a mensagem {messageId}.");
        return 0;
    }
}

internal sealed class OutboxWorker(OutboxPublisher publisher, ILogger<OutboxWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await publisher.PublishNextAsync(stoppingToken))
                    continue;
            }
            catch (NpgsqlException exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("Falha de acesso à outbox PostgreSQL. ExceptionType: {ExceptionType}",
                    exception.GetType().Name);
            }

            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
        }
    }
}
