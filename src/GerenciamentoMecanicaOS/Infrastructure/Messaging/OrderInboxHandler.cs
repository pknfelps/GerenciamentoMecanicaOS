using GerenciamentoMecanicaOS.Domain;

namespace GerenciamentoMecanicaOS.Infrastructure.Messaging;

internal sealed class OrderInboxHandler(PostgreSqlOrderStore orders, ILogger<OrderInboxHandler> logger) : IInboxHandler
{
    public async Task<bool> HandleAsync(string body, CancellationToken cancellationToken)
    {
        var message = OrderSqsMessage.Read(body);
        var result = await orders.ConsumeAsync(message.Envelope.OrderId, message.Envelope.MessageId,
            message.Signal, cancellationToken);
        if (result == SignalResult.AwaitingPrerequisite)
            logger.LogInformation("OS {OrderId} aguarda pré-requisito da mensagem {MessageId}.",
                message.Envelope.OrderId, message.Envelope.MessageId);
        return result != SignalResult.AwaitingPrerequisite;
    }
}
