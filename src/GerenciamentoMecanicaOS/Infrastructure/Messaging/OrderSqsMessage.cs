using System.Text.Json;
using GerenciamentoMecanicaOS.Domain;

namespace GerenciamentoMecanicaOS.Infrastructure.Messaging;

public sealed record OrderSqsMessage(SqsMessageEnvelope Envelope, OrderSignal Signal, DateTimeOffset? OccurredAt = null)
{
    public static OrderSqsMessage Read(string body) =>
        SqsContract.Read<OrderSqsMessage>(body, version => version == 1 ? ReadV1 : null);

    private static OrderSqsMessage ReadV1(SqsMessageEnvelope envelope, JsonElement payload)
    {
        var quoteVersion = SqsContract.PositiveInt(payload, "quote_version");
        return envelope.MessageType switch
        {
            "QuoteIssued" => new(envelope, new(OrderSignalKind.QuoteIssued, quoteVersion,
                OperationId: SqsContract.Uuid(payload, "operation_id")), SqsContract.Timestamp(payload, "issued_at")),
            "QuoteApproved" => new(envelope, new(OrderSignalKind.QuoteApproved, quoteVersion),
                SqsContract.Timestamp(payload, "decided_at")),
            "ReservationReleased" => new(envelope, new(OrderSignalKind.ReservationReleased, quoteVersion,
                OperationId: SqsContract.Uuid(payload, "lock_operation_id"))),
            "ReservationReopened" => new(envelope, new(OrderSignalKind.ReservationReopened, quoteVersion,
                OperationId: SqsContract.Uuid(payload, "lock_operation_id"))),
            "ReservationCompensated" => new(envelope, new(OrderSignalKind.ReservationCompensated, quoteVersion,
                OperationId: SqsContract.Uuid(payload, "lock_operation_id"), CompensationOutcome: CompensationOutcome(payload))),
            "PaymentConfirmed" => new(envelope, new(OrderSignalKind.PaymentConfirmed, quoteVersion,
                ChargeId: SqsContract.Uuid(payload, "charge_id")), SqsContract.Timestamp(payload, "confirmed_at")),
            _ => throw new JsonException("Tipo de mensagem SQS sem consumidor em OS.")
        };
    }

    private static ReservationCompensationOutcome CompensationOutcome(JsonElement payload) =>
        SqsContract.String(payload, "outcome") switch
        {
            "REOPENED" => ReservationCompensationOutcome.Reopened,
            "ABSENT" => ReservationCompensationOutcome.Absent,
            _ => throw new JsonException("Resultado inválido na confirmação da compensação da reserva.")
        };
}
