using GerenciamentoMecanica.Observability;
using GerenciamentoMecanicaOS.Domain;

namespace GerenciamentoMecanicaOS.Infrastructure.Messaging;

internal sealed class OrderInboxHandler(PostgreSqlOrderStore orders, ILogger<OrderInboxHandler> logger) : IInboxHandler
{
    public async Task<bool> HandleAsync(string body, CancellationToken cancellationToken)
    {
        var message = OrderSqsMessage.Read(body);
        InboxTelemetry.Identify(message.Envelope.MessageId, message.Envelope.OrderId);
        try
        {
            var result = await orders.ConsumeAsync(message.Envelope.OrderId, message.Envelope.MessageId,
                message.Signal, cancellationToken);
            Log(message, result.ToString());
            return result != SignalResult.AwaitingPrerequisite;
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            Log(message, "failed", error.GetType().Name);
            throw;
        }
    }

    private void Log(OrderSqsMessage message, string outcome, string? errorType = null) =>
        logger.Log(errorType is null ? LogLevel.Information : LogLevel.Warning,
            "Consumo em OS {outcome}. OS {order_id}, evento {message_type}, mensagem {message_id}, versão {quote_version}, operação {operation_id}, cobrança {charge_id}, erro {error_type}.",
            outcome, message.Envelope.OrderId, message.Envelope.MessageType, message.Envelope.MessageId,
            message.Signal.QuoteVersion, message.Signal.OperationId, message.Signal.ChargeId, errorType);
}
